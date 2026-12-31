using System.Windows;
using System.Windows.Input;
using FhmLauncher.Models;
using FhmLauncher.Services;

namespace FhmLauncher.Views;

/// <summary>自动更新进度：下载 → 校验 → 覆盖 → 重启。关闭窗口即放弃本次可选更新。</summary>
public partial class UpdateWindow : Window
{
    private readonly UpdateInfo _update;
    private readonly bool _force;
    private readonly bool _autoStart;
    private CancellationTokenSource _cts = new();
    private bool _applying;
    private bool _failed;
    private bool _forceExit;
    private long _lastUiTick;
    private string _lastStage = "";

    public UpdateWindow(UpdateInfo update, bool force, bool autoStart = true)
    {
        InitializeComponent();
        _update = update;
        _force = force;
        _autoStart = autoStart;

        CurrentVersionText.Text = $"v{App.AppVersion}";
        NewVersionText.Text = $"→  v{update.LatestVersion}";
        if (!string.IsNullOrWhiteSpace(update.ReleaseNotes))
        {
            ReleaseNotesText.Text = update.ReleaseNotes;
            ReleaseNotesText.Visibility = Visibility.Visible;
        }

        if (_force)
        {
            CloseButton.Visibility = Visibility.Collapsed;
            CancelButton.Content = "退出启动器";
        }

        if (_autoStart) Loaded += async (_, _) => await RunAsync();
        Closing += (_, e) =>
        {
            if (_applying) return;
            _cts.Cancel();

            // 强制更新时不能靠 Alt+F4 把更新窗关掉再回主界面；
            // 先拦住这次关闭，再在下一个消息循环退出启动器。
            if (_force && !_forceExit)
            {
                e.Cancel = true;
                _forceExit = true;
                Dispatcher.BeginInvoke(new Action(() => Application.Current.Shutdown()));
            }
        };
    }

    private async Task RunAsync()
    {
        _failed = false;
        ErrorText.Visibility = Visibility.Collapsed;
        RetryButton.Visibility = Visibility.Collapsed;
        CancelButton.Content = _force ? "退出启动器" : "取消下载";
        CancelButton.IsEnabled = true;
        ProgressPanel.Visibility = Visibility.Visible;
        Bar.IsIndeterminate = true;
        Bar.Value = 0;
        StageText.Text = "准备下载…";
        PercentText.Text = "";
        DetailText.Text = "正在连接下载源…";
        _cts = new CancellationTokenSource();

        if (string.IsNullOrWhiteSpace(_update.DownloadUrl))
        {
            ShowError("服务端没有填写更新下载地址，请联系管理员。");
            return;
        }

        try
        {
            var path = await UpdateService.DownloadAsync(_update.DownloadUrl, _update.LatestVersion,
                _update.Sha256, _update.Signature, new Progress<UpdateProgress>(OnProgress), _cts.Token);
            if (_cts.IsCancellationRequested) return;

            StageText.Text = "正在覆盖安装…";
            DetailText.Text = "启动器即将退出，替换完成后会自动重新打开。";
            Bar.IsIndeterminate = false;
            Bar.Value = 100;
            PercentText.Text = "100%";
            _applying = true;
            CancelButton.IsEnabled = false;
            CloseButton.IsEnabled = false;

            UpdateService.ApplyAndRestart(path);
            await Task.Delay(500);
            Application.Current.Shutdown();
        }
        catch (OperationCanceledException)
        {
            if (_applying) return;
            Close();
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    private void OnProgress(UpdateProgress p)
    {
        var now = Environment.TickCount64;
        if (p.Stage != _lastStage || now - _lastUiTick >= 120 || (p.Total > 0 && p.Downloaded >= p.Total))
        {
            _lastUiTick = now;
            _lastStage = p.Stage;
            StageText.Text = p.Stage;
            if (p.Total > 0)
            {
                Bar.IsIndeterminate = false;
                Bar.Value = Math.Clamp(p.Downloaded * 100.0 / p.Total, 0, 100);
                PercentText.Text = $"{Bar.Value:0}%";
                DetailText.Text = $"{Mb(p.Downloaded)} / {Mb(p.Total)}";
            }
            else
            {
                Bar.IsIndeterminate = true;
                PercentText.Text = "下载中";
                DetailText.Text = Mb(p.Downloaded);
            }
        }
    }

    private void ShowError(string message)
    {
        _failed = true;
        _applying = false;
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
        RetryButton.Visibility = Visibility.Visible;
        CancelButton.Content = _force ? "退出启动器" : "关闭";
        CancelButton.IsEnabled = true;
        CloseButton.IsEnabled = true;
        StageText.Text = "更新失败";
        Bar.IsIndeterminate = false;
        PercentText.Text = "";
        DetailText.Text = "可以重试，或手动到下载地址获取新版";
    }

    private static string Mb(long bytes) => bytes <= 0 ? "0 MB" : (bytes / 1048576.0).ToString("0.0") + " MB";

    private async void Retry_Click(object sender, RoutedEventArgs e)
    {
        RetryButton.IsEnabled = false;
        try
        {
            await RunAsync();
        }
        catch
        {
            // 重试本身出错也不能让按钮永久灰着：恢复可用，让用户能再点或直接关窗
        }
        finally
        {
            RetryButton.IsEnabled = true;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_applying) return;

        if (_force)
        {
            _cts.Cancel();
            Application.Current.Shutdown();
            return;
        }

        if (_failed)
        {
            Close();
            return;
        }

        _cts.Cancel();
        CancelButton.IsEnabled = false;
        StageText.Text = "正在取消…";
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Cancel_Click(sender, e);

    private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
