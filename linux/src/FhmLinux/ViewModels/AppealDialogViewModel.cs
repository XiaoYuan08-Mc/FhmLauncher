using System.Windows.Input;
using FhmLinux.Services;
namespace FhmLinux.ViewModels;
public sealed class AppealDialogViewModel : DialogViewModel
{
    private string _contact = "", _message = "", _status = "请登录 Microsoft 正版账户后提交或查询。", _history = "";
    private bool _busy;
    private readonly CancellationTokenSource lifetime = new();
    public string Contact { get => _contact; set => Set(ref _contact, value); }
    public string Message { get => _message; set => Set(ref _message, value); }
    public string Status { get => _status; set => Set(ref _status, value); }
    public string History { get => _history; set => Set(ref _history, value); }
    public bool IsAvailable => !_busy;
    public ICommand SubmitCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand CloseCommand { get; }
    public AppealDialogViewModel()
    {
        Title = "作弊封禁申诉";
        SubmitCommand = new AsyncCommand(() => RequestAsync(true));
        RefreshCommand = new AsyncCommand(() => RequestAsync(false));
        CloseCommand = new RelayCommand(() => Close(0));
        CloseRequested += _ => lifetime.Cancel();
    }
    private async Task RequestAsync(bool send)
    {
        if (_busy) return;
        if (send && (Contact.Trim().Length < 2 || Message.Trim().Length < 10)) { Status = "请填写联系方式和至少 10 字的申诉说明。"; return; }
        _busy = true; Raise(nameof(IsAvailable));
        Status = send ? "正在提交…" : "正在查询…";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try {
            var result = await AppealClient.RequestAsync(send ? "submit" : "list", Contact.Trim(), Message.Trim(), timeout.Token);
            if (send) { Status = "已提交，编号：" + result["id"] + "。可点击查看处理进度。"; Message = ""; }
            else { History = AppealClient.FormatHistory(result); Status = "处理进度已更新。"; }
        } catch (OperationCanceledException) { if (!lifetime.IsCancellationRequested) Status = "请求超时，已保留内容。提交结果不确定时，请先查询进度。"; }
        catch (Exception ex) { Status = ex.Message; }
        finally { _busy = false; Raise(nameof(IsAvailable)); }
    }
}
