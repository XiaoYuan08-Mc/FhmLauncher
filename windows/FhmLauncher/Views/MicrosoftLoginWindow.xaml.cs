using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using FhmLauncher.Services;

namespace FhmLauncher.Views;

/// <summary>微软设备代码登录窗口：展示验证码、拉起浏览器，并在后台轮询授权结果。</summary>
public partial class MicrosoftLoginWindow : Window
{
    private CancellationTokenSource _cts;
    private MicrosoftAuthService.DeviceCodePrompt _prompt;
    private bool _finished;
    private bool _closed;

    public MicrosoftAuthService.AuthSession Session { get; private set; }
    private bool _saveOnSuccess;

    public MicrosoftLoginWindow()
    {
        InitializeComponent();
        UiMotion.DialogIn(this);
        Loaded += (_, _) => StartAsync();
        Closed += (_, _) => { _closed = true; _cts?.Cancel(); };

        if (Environment.GetEnvironmentVariable("FHM_MS_MOCK") == "1")
        {
            // 仅用于离屏截图：不联网，也不轮询。
            ShowPrompt(new MicrosoftAuthService.DeviceCodePrompt
            {
                UserCode = "ABCDEFGH",
                VerificationUri = "https://www.microsoft.com/link",
                Message = "预览"
            });
            SetStatus("等待你在浏览器中完成授权…");
        }
    }

    public static MicrosoftAuthService.AuthSession Login(Window owner)
    {
        var win = new MicrosoftLoginWindow { Owner = owner, _saveOnSuccess = true };
        return win.ShowDialog() == true ? win.Session : null;
    }

    private async void StartAsync()
    {
        if (Environment.GetEnvironmentVariable("FHM_MS_MOCK") == "1") return;

        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        RetryButton.Visibility = Visibility.Collapsed;
        CopyButton.IsEnabled = false;
        OpenButton.IsEnabled = false;
        SetStatus("正在获取登录代码…");
        CopyHint.Text = "正在连接微软登录服务…";

        try
        {
            _prompt = await MicrosoftAuthService.RequestDeviceCodeAsync(_cts.Token);
            if (_closed) return;
            ShowPrompt(_prompt);
            SetStatus("等待你在浏览器中完成授权…");
            CopyButton.IsEnabled = true;
            OpenButton.IsEnabled = true;
            _ = PollAsync(_prompt, _cts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closed) ShowError(ErrorText(ex));
        }
    }

    private async Task PollAsync(MicrosoftAuthService.DeviceCodePrompt prompt, CancellationToken ct)
    {
        try
        {
            var session = await MicrosoftAuthService.WaitForLoginAsync(prompt, SetStatus, ct);
            if (_closed || ct.IsCancellationRequested) return;
            if (_saveOnSuccess) MicrosoftAuthService.SaveLogin(session);
            Session = session;
            _finished = true;
            CopyHint.Text = "登录成功";
            SetStatus($"欢迎回来，{session.Name}");
            if (!_saveOnSuccess) await Task.Delay(350, ct);
            if (_closed) return;
            DialogResult = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closed && !_finished) ShowError(ErrorText(ex));
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void ShowPrompt(MicrosoftAuthService.DeviceCodePrompt prompt)
    {
        CodeText.Text = FormatCode(prompt.UserCode);
        CopyHint.Text = "代码已复制，可直接粘贴";
        OpenButton.IsEnabled = true;
        CopyButton.IsEnabled = true;
        try { Clipboard.SetText(prompt.UserCode); } catch { CopyHint.Text = "请点击“复制代码”"; }
    }

    private static string FormatCode(string code)
    {
        var text = (code ?? "").Trim();
        return text.Length == 8 ? text[..4] + " " + text[4..] : text;
    }

    private void SetStatus(string text)
    {
        if (_closed) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => SetStatus(text));
            return;
        }
        StatusText.Foreground = (Brush)FindResource("Text2");
        StatusText.Text = text;
    }

    private void ShowError(string text)
    {
        StatusText.Foreground = (Brush)FindResource("Orange");
        StatusText.Text = text;
        RetryButton.Visibility = Visibility.Visible;
        CopyButton.IsEnabled = false;
        OpenButton.IsEnabled = false;
    }

    private static string ErrorText(Exception ex)
    {
        if (ex is MicrosoftAuthService.AuthException) return ex.Message;
        return "无法连接微软登录服务，请检查网络后重试";
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_prompt == null) return;
        try
        {
            Clipboard.SetText(_prompt.UserCode);
            SetStatus("代码已复制到剪贴板，请在浏览器中粘贴");
        }
        catch { SetStatus("复制失败，请手动选中代码"); }
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (_prompt == null) return;
        try { Clipboard.SetText(_prompt.UserCode); } catch { }
        try
        {
            var url = string.IsNullOrWhiteSpace(_prompt.VerificationUri)
                ? "https://www.microsoft.com/link"
                : _prompt.VerificationUri;
            if (!UiDialog.OpenExternal(url))
            {
                ShowError("无法打开浏览器，请手动访问 microsoft.com/link");
                return;
            }
            SetStatus("浏览器已打开，输入代码完成登录后本窗口会自动继续");
        }
        catch { ShowError("无法打开浏览器，请手动访问 microsoft.com/link"); }
    }

    private void Retry_Click(object sender, RoutedEventArgs e) => StartAsync();

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        DialogResult = false;
    }
}
