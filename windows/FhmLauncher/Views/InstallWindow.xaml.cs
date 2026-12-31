using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FhmLauncher.Services;

namespace FhmLauncher.Views;

/// <summary>版本安装对话框：选择 MC 版本与加载器，显示下载进度，可取消。</summary>
public partial class InstallWindow : Window
{
    private readonly GameInstaller _installer = new();
    private readonly string _presetMc;
    private readonly string _presetLoader;
    private readonly string _presetLoaderVersion;
    private CancellationTokenSource _cts;
    private bool _running;
    private bool _closed;

    public string InstalledVersion { get; private set; } = "";
    public string McVersion { get; private set; } = "";
    public string Loader { get; private set; } = "vanilla";
    public string LoaderVersion { get; private set; } = "";

    public InstallWindow(string mc = "", string loader = "vanilla", string loaderVersion = "")
    {
        InitializeComponent();
        _presetMc = mc;
        _presetLoader = loader;
        _presetLoaderVersion = loaderVersion;
        // 版本清单是异步拉的，先放一条预置项避免空白
        VersionCombo.Items.Add(string.IsNullOrWhiteSpace(mc) ? "26.3" : mc);
        VersionCombo.SelectedIndex = 0;
        LoaderCombo.SelectedIndex = loader.Equals("fabric", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        UiMotion.DialogIn(this);
        Loaded += OnLoaded;
        Closing += (_, _) => { _closed = true; try { _cts?.Cancel(); } catch { } };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var releases = await _installer.GetReleaseVersionsAsync();
            if (_closed) return;
            if (releases.Count == 0)
            {
                ErrorText.Text = "版本清单获取失败，可手动填写版本号。";
                ErrorText.Visibility = Visibility.Visible;
                return;
            }
            VersionCombo.Items.Clear();
            foreach (var id in releases) VersionCombo.Items.Add(id);

            var preset = string.IsNullOrWhiteSpace(_presetMc) ? "26.3" : _presetMc;
            var matched = false;
            foreach (var item in VersionCombo.Items)
            {
                if (string.Equals(item?.ToString(), preset, StringComparison.Ordinal)) { VersionCombo.SelectedItem = item; matched = true; break; }
            }
            if (!matched)
            {
                VersionCombo.Items.Insert(0, preset);
                VersionCombo.SelectedIndex = 0;
            }
            VersionCombo.Text = preset;

            LoaderCombo.SelectedIndex = _presetLoader.Equals("fabric", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        }
        catch (Exception ex)
        {
            if (_closed) return;
            ErrorText.Text = "读取版本清单失败：" + ex.Message;
            ErrorText.Visibility = Visibility.Visible;
        }
    }

    private void Loader_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (LoaderHint == null) return;
        var fabric = (LoaderCombo.SelectedItem as ComboBoxItem)?.Tag as string == "fabric";
        LoaderHint.Text = fabric
            ? "将自动解析该版本可用的最新 Fabric 加载器"
            : "原版不做任何修改；繁花整合包地址由 api.mcfhm.cn 下发";
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;

        var mc = VersionCombo.Text?.Trim();
        if (string.IsNullOrWhiteSpace(mc) && VersionCombo.SelectedItem != null)
            mc = VersionCombo.SelectedItem.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(mc))
        {
            ShowError("请选择或输入游戏版本");
            return;
        }

        var loader = (LoaderCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "vanilla";
        McVersion = mc;
        Loader = loader;

        _running = true;
        _cts = new CancellationTokenSource();
        Picker.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        InstallButton.IsEnabled = false;
        CancelButton.Content = "取消安装";
        ErrorText.Visibility = Visibility.Collapsed;
        StageText.Text = "准备中…";
        Bar.Value = 0;

        try
        {
            var loaderVersion = "";
            if (loader == "fabric")
            {
                var keepPreset = string.Equals(mc, _presetMc, StringComparison.OrdinalIgnoreCase)
                                 && string.Equals(loader, _presetLoader, StringComparison.OrdinalIgnoreCase);
                loaderVersion = keepPreset ? _presetLoaderVersion : "";
                if (string.IsNullOrWhiteSpace(loaderVersion))
                {
                    StageText.Text = "解析 Fabric 加载器…";
                    loaderVersion = await _installer.GetLatestFabricLoaderAsync(mc);
                }
                if (string.IsNullOrWhiteSpace(loaderVersion))
                    throw new InvalidOperationException($"{mc} 暂无可用的 Fabric 加载器");
            }
            LoaderVersion = loaderVersion;

            var progress = new Progress<GameInstallProgress>(p =>
            {
                Bar.Value = Math.Min(100, Math.Max(0, p.Percent));
                PercentText.Text = ((int)Bar.Value) + "%";
                StageText.Text = p.Stage switch
                {
                    "meta" => "读取版本信息",
                    "client" => "下载客户端",
                    "libs" => "下载依赖库",
                    "natives" => "解压 natives",
                    "assets" => "下载资源索引",
                    "fabric" => "装配 Fabric",
                    "check" => "检查本地文件",
                    _ => "安装"
                };
                DetailText.Text = p.Message;
            });

            var id = await _installer.EnsureVersionAsync(mc, loader, loaderVersion, progress, _cts.Token);
            InstalledVersion = id;
            LoaderVersion = loaderVersion;
            if (_closed) return;
            Bar.Value = 100;
            PercentText.Text = "100%";
            StageText.Text = "安装完成";
            DetailText.Text = "版本 " + id + " 已就绪，可直接启动。";
            await Task.Delay(600);
            if (_closed) return;
            DialogResult = true;
        }
        catch (OperationCanceledException)
        {
            if (_closed) return;
            StageText.Text = "已取消";
            DetailText.Text = "安装已取消，已下载的文件会保留。";
            Picker.Visibility = Visibility.Visible;
            (_cts).Dispose();
            _cts = null;
            _running = false;
            InstallButton.IsEnabled = true;
            CancelButton.Content = "关闭";
        }
        catch (Exception ex)
        {
            if (_closed) return;
            ShowError("安装失败：" + ex.Message);
            Picker.Visibility = Visibility.Visible;
            ProgressPanel.Visibility = Visibility.Visible;
            _running = false;
            InstallButton.IsEnabled = true;
            InstallButton.Content = "重试";
            CancelButton.Content = "关闭";
            if (_cts != null) { _cts.Dispose(); _cts = null; }
        }
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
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
        if (_running)
        {
            _cts?.Cancel();
            return;
        }
        DialogResult = false;
    }

    private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
