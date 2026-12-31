using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using FhmLauncher.Services;
namespace FhmLauncher.Views;

public partial class AppealView : UserControl
{
    public event Action LoginRequested;
    public bool AutoQuery { get; set; } = true;
    private string owner = "";
    private string queriedOwner = "";
    private bool busy;
    private bool hasPending;
    private int generation;
    private CancellationTokenSource request;
    public AppealView()
    {
        InitializeComponent();
        Loaded += async (_, _) => {
            UpdateAccount();
            if (AutoQuery && owner.Length > 0 && queriedOwner != owner) await RequestAsync(false);
        };
        Unloaded += (_, _) => { generation++; var active = request; request = null; active?.Cancel(); busy = false; };
    }
    private static string AccountId() => (MicrosoftAuthService.LoadSaved()?.Uuid ?? "").Replace("-", "").ToLowerInvariant();
    public void UpdateAccount()
    {
        var current = AccountId();
        if (current != owner) {
            generation++; var active = request; request = null; active?.Cancel(); busy = false;
            owner = current; hasPending = false; queriedOwner = ""; Records.Children.Clear(); Contact.Clear(); Message.Clear(); Status.Text = "";
            Empty.Visibility = Visibility.Visible;
        }
        var auth = MicrosoftAuthService.LoadSaved();
        AccountTitle.Text = current.Length > 0 ? "当前账户 · " + auth.Name : "尚未登录";
        AccountHint.Text = current.Length > 0 ? "申诉与此正版账户绑定，仅自己和管理员可查看。" : "请先到个人主页登录 Microsoft 正版账户。";
        LoginButton.Visibility = current.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Text = current.Length > 0 ? "暂无申诉记录，可在上方提交。" : "登录后可查询自己的申诉记录。";
        SetBusy(busy);
    }
    private void SetBusy(bool value) {
        busy = value;
        Refresh.IsEnabled = owner.Length > 0 && !value;
        Submit.IsEnabled = Contact.IsEnabled = Message.IsEnabled = owner.Length > 0 && !value && !hasPending;
        Submit.Content = hasPending ? "已有待处理申诉" : value ? "正在处理…" : "提交申诉";
    }
    private void Message_Changed(object sender, TextChangedEventArgs e) { if (Counter != null) Counter.Text = $"{Message.Text.Length} / 2000"; }
    private void Login_Click(object sender, RoutedEventArgs e) => LoginRequested?.Invoke();
    private async void Submit_Click(object sender, RoutedEventArgs e) => await RequestAsync(true);
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RequestAsync(false);
    private async Task RequestAsync(bool send)
    {
        UpdateAccount();
        if (busy || owner.Length == 0) return;
        if (send && (Contact.Text.Trim().Length < 2 || Message.Text.Trim().Length < 10)) { Status.Text = "请填写联系方式和至少 10 字的申诉说明。"; return; }
        var expectedOwner = owner; var expectedGeneration = generation;
        var submittedMessage = send ? Message.Text.Trim() : "";
        using var operation = new CancellationTokenSource(TimeSpan.FromSeconds(45)); request = operation;
        SetBusy(true); Status.Text = send ? "正在提交申诉…" : "正在查询处理进度…";
        try {
            var result = send
                ? await AppealClient.SubmitAsync(Contact.Text.Trim(), submittedMessage, operation.Token)
                : await AppealClient.ListAsync(operation.Token);
            if (generation != expectedGeneration || AccountId() != expectedOwner) { UpdateAccount(); return; }
            if (send) {
                hasPending = true; Message.Clear(); Status.Text = "提交成功 · 编号 " + result["id"];
                // 只用提交结果生成本地回执，不额外请求造成提交成功被查询错误覆盖。
                Empty.Visibility = Visibility.Collapsed;
                var receipt = new JsonObject { ["id"] = result["id"]?.ToString(), ["at"] = DateTimeOffset.Now.ToString("o"), ["status"] = "open", ["message"] = submittedMessage, ["reply"] = "" };
                Records.Children.Insert(0, BuildRecord(receipt));
            } else {
                Records.Children.Clear();
                hasPending = (result["appeals"] as JsonArray)?.Any(row => row?["status"]?.ToString() is "open" or "reviewing") == true;
                if (result["appeals"] is JsonArray rows) foreach (var row in rows) if (row is JsonObject item) Records.Children.Add(BuildRecord(item));
                Empty.Visibility = Records.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                queriedOwner = owner; Status.Text = hasPending ? "已有申诉正在处理，可在下方查看进度。" : "处理进度已更新。";
            }
        } catch (OperationCanceledException) { if (generation == expectedGeneration && IsLoaded) Status.Text = "请求超时或取消，填写内容已保留。提交结果不确定时，请先刷新进度。"; }
        catch (Exception ex) { if (generation == expectedGeneration && AccountId() == expectedOwner) Status.Text = ex.Message; }
        finally { if (ReferenceEquals(request, operation)) request = null; if (generation == expectedGeneration) SetBusy(false); }
    }
    internal void SeedLayoutCheck()
    {
        Records.Children.Add(BuildRecord(new JsonObject { ["id"] = "LAYOUT-TEST-0001", ["status"] = "reviewing", ["at"] = "2026-12-17T00:00:00Z", ["message"] = new string('测', 2000), ["reply"] = new string('复', 2000) }));
    }
    private static FrameworkElement BuildRecord(JsonObject item)
    {
        var body = new StackPanel();
        var state = item["status"]?.ToString() switch { "open" => "待审核", "reviewing" => "审核中", "accepted" => "申诉通过", "rejected" => "申诉驳回", _ => "处理中" };
        body.Children.Add(new TextBlock { Text = state + " · " + item["id"], FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        var date = item["at"]?.ToString() ?? "";
        if (DateTimeOffset.TryParse(date, out var parsed)) date = parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        var time = new TextBlock { Text = date, Margin = new Thickness(0,5,0,10), FontSize = 12 }; time.SetResourceReference(TextBlock.ForegroundProperty, "Text3"); body.Children.Add(time);
        body.Children.Add(new TextBlock { Text = item["message"]?.ToString(), TextWrapping = TextWrapping.Wrap });
        var reply = item["reply"]?.ToString();
        body.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(reply) ? "等待管理员回复" : "管理员回复\n" + reply, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,12,0,0) });
        if (item["status"]?.ToString() == "accepted") body.Children.Add(new TextBlock { Text = "处罚处理以服务器实际状态为准。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,8,0,0) });
        return new Border { Style = (Style)Application.Current.FindResource("Card"), Padding = new Thickness(18), Margin = new Thickness(0,0,0,12), Child = body };
    }
}
