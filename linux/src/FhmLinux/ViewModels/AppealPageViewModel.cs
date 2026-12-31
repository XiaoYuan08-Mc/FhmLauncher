using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using System.Windows.Input;
using FhmLinux.Services;
namespace FhmLinux.ViewModels;

public sealed class AppealRecordViewModel
{
    public string Id { get; init; } = "";
    public string At { get; init; } = "";
    public string State { get; init; } = "";
    public string Message { get; init; } = "";
    public string Reply { get; init; } = "";
    public bool IsPending { get; init; }
    public ICommand CopyCommand => new RelayCommand(() => Ui.Copy(Id));
}

public sealed class AppealPageViewModel : PageViewModel
{
    public override string NavTitle => "作弊封禁申诉";
    private string contact = "", message = "", status = "", ownerId = "", name = "未登录";
    private bool busy;
    private int generation;
    private CancellationTokenSource? request;
    public ObservableCollection<AppealRecordViewModel> Records { get; } = new();
    public string Contact { get => contact; set => Set(ref contact, value); }
    public string Message { get => message; set { if (Set(ref message,value)) Raise(nameof(CharacterCount)); } }
    public string Status { get => status; set => Set(ref status, value); }
    public string AccountName { get => name; private set => Set(ref name, value); }
    public string CharacterCount => $"{Message.Length} / 2000";
    public bool IsLoggedIn => ownerId.Length > 0;
    public bool IsAvailable => IsLoggedIn && !busy;
    public bool IsEmpty => Records.Count == 0;
    public bool CanSubmit => IsAvailable && !Records.Any(item => item.IsPending);
    public string EmptyText => IsLoggedIn ? "暂无申诉记录，可在上方提交。" : "登录后可查询自己的申诉记录。";
    public ICommand SubmitCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand LoginCommand { get; }
    public AppealPageViewModel(MainViewModel main)
    {
        Records.CollectionChanged += (_, _) => RaiseAll(nameof(CanSubmit), nameof(IsEmpty));
        SubmitCommand = new AsyncCommand(() => RequestAsync(true));
        RefreshCommand = new AsyncCommand(() => RequestAsync(false));
        LoginCommand = new RelayCommand(() => main.SelectedIndex = 1);
    }
    private static string CurrentId() => (AuthService.Shared.LoadSaved()?.Uuid ?? "").Replace("-", "").ToLowerInvariant();
    public void UpdateAccount()
    {
        var current = CurrentId();
        if (current != ownerId) { Suspend(); ownerId = current; Contact = ""; Message = ""; Status = ""; Records.Clear(); }
        AccountName = AuthService.Shared.LoadSaved()?.Name ?? "未登录";
        RaiseAll(nameof(IsLoggedIn),nameof(IsAvailable),nameof(CanSubmit),nameof(IsEmpty),nameof(EmptyText));
    }
    public void Suspend() { generation++; var active = request; request = null; active?.Cancel(); busy = false; RaiseAll(nameof(IsAvailable),nameof(CanSubmit)); }
    public override async Task RefreshAsync() { UpdateAccount(); if (IsLoggedIn) await RequestAsync(false); }
    private async Task RequestAsync(bool send)
    {
        UpdateAccount(); if (busy || !IsLoggedIn) return;
        if (send && (Contact.Trim().Length < 2 || Message.Trim().Length < 10)) { Status = "请填写联系方式和至少 10 字的申诉说明。"; return; }
        var expected = ownerId; var version = generation;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45)); request = timeout;
        busy = true; RaiseAll(nameof(IsAvailable),nameof(CanSubmit)); Status = send ? "正在提交申诉…" : "正在查询处理进度…";
        try {
            var result = await AppealClient.RequestAsync(send ? "submit" : "list", Contact.Trim(), Message.Trim(), timeout.Token);
            if (generation != version || CurrentId() != expected) { UpdateAccount(); return; }
            if (send) {
                Records.Insert(0, new AppealRecordViewModel { Id = result["id"]?.ToString() ?? "", At = DateTime.Now.ToString("yyyy-MM-dd HH:mm"), State = "待审核", IsPending = true, Message = Message.Trim(), Reply = "等待管理员回复" });
                Message = ""; Status = "提交成功，申诉编号已保存在下方。";
            } else {
                Records.Clear();
                if (result["appeals"] is JsonArray rows) foreach (var row in rows) {
                    var state = row?["status"]?.ToString() switch { "open" => "待审核", "reviewing" => "审核中", "accepted" => "申诉通过 · 处罚处理以服务器实际状态为准", "rejected" => "申诉驳回", _ => "处理中" };
                    var date = row?["at"]?.ToString() ?? "";
                    if (DateTimeOffset.TryParse(date,out var parsed)) date = parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                    var reply = row?["reply"]?.ToString();
                    Records.Add(new AppealRecordViewModel { Id = row?["id"]?.ToString() ?? "", At = date, State = state, IsPending = row?["status"]?.ToString() is "open" or "reviewing", Message = row?["message"]?.ToString() ?? "", Reply = string.IsNullOrWhiteSpace(reply) ? "等待管理员回复" : "管理员回复\n" + reply });
                }
                Status = "处理进度已更新。";
            }
            Raise(nameof(IsEmpty));
        } catch (OperationCanceledException) { if (generation == version) Status = "请求超时或取消，填写内容已保留。提交结果不确定时，请先刷新进度。"; }
        catch (Exception ex) { if (generation == version && CurrentId() == expected) Status = ex.Message; }
        finally { if (ReferenceEquals(request, timeout)) request = null; if (generation == version) { busy = false; RaiseAll(nameof(IsAvailable),nameof(CanSubmit)); } }
    }
}
