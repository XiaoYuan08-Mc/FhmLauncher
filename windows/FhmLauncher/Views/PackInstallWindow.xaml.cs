using System.Threading;
using System.Windows;
using System.Windows.Input;
using FhmLauncher.Models;
using FhmLauncher.Services;

namespace FhmLauncher.Views;

/// <summary>
/// 首次启动或整合包缺失时的准备窗口：先拉整合包，再把对应的游戏版本与加载器装配好。
/// 玩家不需要先去设置页手动安装，点启动即可。
/// </summary>
public partial class PackInstallWindow : Window
{
    private readonly ModpackInfo _pack;
    private readonly ModpackService _modpacks;
    private CancellationTokenSource _cts;
    private bool _running;
    private bool _closed;

    /// <summary>装配完成的游戏版本目录 id。</summary>
    public string VersionId { get; private set; } = "";

    public PackInstallWindow(ModpackInfo pack, ModpackService modpacks)
    {
        InitializeComponent();
        _pack = pack;
        _modpacks = modpacks;
        var installed = modpacks.GetInstalled(pack.Id);
        var samePack = installed != null && VersionCompare.Equivalent(installed.Version, pack.Version);
        HeadingText.Text = samePack ? "装配游戏版本" : "准备整合包";
        Title = HeadingText.Text;
        PackName.Text = pack.Name + "  v" + pack.Version;
        PackMeta.Text = BuildMeta(samePack);
        Closing += (_, _) => { _closed = true; try { _cts?.Cancel(); } catch { } };
        Loaded += (_, _) => RunAsync();
    }

    private string BuildMeta(bool samePack)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(_pack.McVersion)) parts.Add("Minecraft " + _pack.McVersion);
        if (!string.IsNullOrWhiteSpace(_pack.Loader)) parts.Add("加载器 " + _pack.Loader);
        if (samePack)
        {
            parts.Add("整合包已下载，只装配游戏版本与加载器");
        }
        else
        {
            if (_pack.SizeBytes > 0) parts.Add("下载约 " + FormatSize(_pack.SizeBytes));
            parts.Add("支持 .mrpack，逐文件校验后装配独立实例");
        }
        return string.Join(" · ", parts);
    }

    private async void RunAsync()
    {
        if (_running) return;
        _running = true;
        _cts = new CancellationTokenSource();
        RetryButton.Visibility = Visibility.Collapsed;
        CancelButton.Content = "取消";
        ErrorText.Visibility = Visibility.Collapsed;
        Bar.Value = 0;
        PercentText.Text = "0%";
        StageText.Text = "正在检查本地文件…";
        DetailText.Text = "正在准备下载…";

        try
        {
            var progress = new Progress<ModpackProgress>(p =>
            {
                Bar.Value = p.Percent;
                PercentText.Text = ((int)p.Percent) + "%";
                StageText.Text = p.Stage switch
                {
                    InstallStage.Download => "下载整合包",
                    InstallStage.Verify => "校验文件",
                    InstallStage.Extract => "合并配置",
                    InstallStage.Assembly => "装配游戏版本",
                    InstallStage.Done => "准备完成",
                    _ => "准备中"
                };
                DetailText.Text = p.Message;
            });

            var installed = await _modpacks.InstallFullAsync(_pack, progress, _cts.Token);
            VersionId = installed?.VersionId ?? "";
            if (string.IsNullOrWhiteSpace(VersionId) || !GameInstaller.IsInstalled(VersionId))
                throw new InvalidOperationException("游戏版本没有装配完成，请重试");

            if (_closed) return;
            Bar.Value = 100;
            PercentText.Text = "100%";
            StageText.Text = "准备完成";
            DetailText.Text = "游戏版本 " + VersionId + " 已就绪，马上进入服务器。";
            await Task.Delay(500);
            if (_closed) return;
            DialogResult = true;
        }
        catch (OperationCanceledException)
        {
            if (_closed) return;
            StageText.Text = "已取消";
            DetailText.Text = "取消后已下载的文件会保留，下次继续。";
            CancelButton.Content = "关闭";
            _running = false;
            _cts?.Dispose();
            _cts = null;
        }
        catch (Exception ex)
        {
            if (_closed) return;
            StageText.Text = "准备失败";
            DetailText.Text = "可以检查网络后重试。";
            ErrorText.Text = ex.Message;
            ErrorText.Visibility = Visibility.Visible;
            RetryButton.Visibility = Visibility.Visible;
            CancelButton.Content = "关闭";
            _running = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        RunAsync();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            _cts?.Cancel();
            return;
        }
        DialogResult = false;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_running) _cts?.Cancel();
        else DialogResult = false;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.0") + " KB";
        if (bytes < 1024 * 1024 * 1024) return (bytes / 1024.0 / 1024.0).ToString("0.0") + " MB";
        return (bytes / 1024.0 / 1024.0 / 1024.0).ToString("0.00") + " GB";
    }
}
