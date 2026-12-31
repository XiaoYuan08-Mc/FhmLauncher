using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FhmLauncher.Models;
using FhmLauncher.Services;

namespace FhmLauncher.Views;

public partial class SettingsView : UserControl
{
    private LauncherSettings _settings;
    private bool _bound;
    private bool _loadingJava;
    private bool _binding;
    private bool _javaPickerOpen;

    /// <summary>玩家名/游戏版本等全局设置变更，外层窗口据此刷新侧栏与个人页。</summary>
    public event Action SettingsChanged;

    public SettingsView(ModpackService modpacks)
    {
        InitializeComponent();
        var modpackView = new ModpackView(modpacks);
        modpackView.InstanceChanged += () => SettingsChanged?.Invoke();
        DownloadHost.Content = modpackView;
        Loaded += (_, _) =>
        {
            var sub = Environment.GetEnvironmentVariable("FHM_SHOT_SUB");
            if (sub is "download" or "ui" or "tools") SelectSub(sub);
        };
    }

    public void Bind(LauncherConfig cfg, ServerStatus status, LauncherSettings settings)
    {
        BindSettings(settings);
        if (DownloadHost.Content is ModpackView mv) mv.Bind(cfg, status, settings);
    }

    public void BindSettings(LauncherSettings settings)
    {
        _settings = settings;
        _binding = true;
        if (!_bound)
        {
            FullscreenToggle.Checked += (_, _) => Save();
            FullscreenToggle.Unchecked += (_, _) => Save();
            AutoConnectToggle.Checked += (_, _) => Save();
            AutoConnectToggle.Unchecked += (_, _) => Save();
            MemoryTrimToggle.Checked += (_, _) => Save();
            MemoryTrimToggle.Unchecked += (_, _) => Save();
            ResCombo.SelectionChanged += (_, _) => Save();
            JavaCombo.SelectionChanged += JavaCombo_SelectionChanged;
            VersionCombo.SelectionChanged += (_, _) =>
            {
                if (_settings == null || _binding) return;
                // 手动选择原版版本即退出整合包实例，避免下次启动又被默认包覆盖
                _settings.InstanceId = "vanilla";
                Save();
                SettingsChanged?.Invoke();
            };
            _bound = true;

            var totalMb = HardwareInfo.TotalPhysicalMb();
            // 上限跟着物理内存走，但要给系统留 1/8 或 1G（取大者），与 GameLauncher 启动时的 clamp 保持一致，
            // 否则滑块能拉到「把整机内存都给 JVM」的值，反而会把刚启动的游戏顶到换页
            var maxHeapMb = totalMb < 2048
                ? 8192
                : Math.Max(1024, totalMb - Math.Max(1024, totalMb / 8));
            MemRange.Maximum = Math.Max(1024, maxHeapMb / 256 * 256);
        }

        LoadJava();
        var signedIn = MicrosoftAuthService.LoadSaved() != null;
        PlayerNameBox.Text = signedIn ? _settings.AccountName : "未登录";
        RefreshVersions();
        MemRange.Value = Math.Min(_settings.MemoryMb, MemRange.Maximum);
        MemVal.Text = _settings.MemoryMb + " MB";

        foreach (ComboBoxItem item in ResCombo.Items)
        {
            if (item.Content?.ToString() == _settings.Resolution) { ResCombo.SelectedItem = item; break; }
        }
        if (ResCombo.SelectedItem == null && ResCombo.Items.Count > 0) ResCombo.SelectedIndex = 0;

        FullscreenToggle.IsChecked = _settings.Fullscreen;
        JvmArgsBox.Text = _settings.JvmArgs;
        AutoConnectToggle.IsChecked = _settings.AutoConnect;
        MemoryTrimToggle.IsChecked = _settings.OptimizeMemoryBeforeLaunch;
        MotionToggle.IsChecked = _settings.ReduceMotion;
        TopmostToggle.IsChecked = _settings.AlwaysOnTop;
        RustCoreToggle.IsChecked = _settings.UseRustCore;
        RustCoreToggle.IsEnabled = RustCore.Available;
        RustCoreToggle.ToolTip = RustCore.Available
            ? $"用 Rust 核心并发下载资源（fhm-core {RustCore.Version}）"
            : "fhm_core.dll 未加载，仅可使用内置下载器";
        ThemeToggle.IsChecked = ThemeManager.Normalize(_settings.Theme) == ThemeManager.Dark;
        GameDirText.Text = DataPaths.GameRoot;
        LauncherDirText.Text = DataPaths.LauncherRoot;
        LogDirText.Text = DataPaths.Logs;
        DataDirDot.ToolTip = "与 exe 同目录：.minecraft（游戏）/ FhmLauncher（启动器）";
        SyncMemoryUi();
        RefreshTools();
        _binding = false;
    }

    private void JavaCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settings == null || _binding || _loadingJava || _javaPickerOpen) return;
        if (JavaCombo.SelectedItem is ComboBoxItem item && string.IsNullOrEmpty(item.Tag as string))
        {
            PickJavaPath();
            return;
        }
        Save();
    }

    /// <summary>“手动指定路径…”：打开文件选择框；取消就恢复到原选项，不把 JavaPath 清空。</summary>
    private void PickJavaPath()
    {
        var previous = _settings.JavaPath;
        _javaPickerOpen = true;
        try
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择 java.exe",
                Filter = "java.exe|java.exe|所有可执行文件|*.exe",
                CheckFileExists = true,
                Multiselect = false
            };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            {
                RestoreJavaSelection(previous);
                return;
            }

            var path = dialog.FileName;
            var major = JavaScanner.MajorVersion(path);
            if (major <= 0)
            {
                UiDialog.Warn(Window.GetWindow(this), "Java 路径无效", "没有识别出这个文件的 Java 版本，请确认选择的是 bin\\java.exe。");
                RestoreJavaSelection(previous);
                return;
            }

            _settings.JavaPath = path;
            _settings.JavaMajor = major;

            var existing = JavaCombo.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(x => string.Equals(x.Tag as string, path, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                existing = new ComboBoxItem { Content = $"Java {major} · 手动指定", Tag = path };
                JavaCombo.Items.Insert(Math.Max(0, JavaCombo.Items.Count - 1), existing);
            }
            _binding = true;
            JavaCombo.SelectedItem = existing;
            _binding = false;

            SettingsStore.Save(_settings);
            RefreshTools();
            var required = _settings.McVersion.StartsWith("26.", StringComparison.Ordinal) ? 25 : 21;
            if (major < required)
                UiDialog.Warn(Window.GetWindow(this), "Java 版本偏低",
                    $"当前选择的 Java {major} 低于该版本建议的 Java {required}，启动时可能仍会提示更换运行时。");
        }
        finally
        {
            _javaPickerOpen = false;
        }
    }

    private void RestoreJavaSelection(string path)
    {
        _binding = true;
        try
        {
            var item = JavaCombo.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(x => string.Equals(x.Tag as string, path, StringComparison.OrdinalIgnoreCase));
            if (item != null && !string.IsNullOrWhiteSpace(path)) JavaCombo.SelectedItem = item;
            else if (JavaCombo.Items.Count > 0) JavaCombo.SelectedIndex = 0;
        }
        finally
        {
            _binding = false;
        }
    }

    /// <summary>扫描本机 Java 并填充下拉；保持已选路径。</summary>
    private void LoadJava()
    {
        _loadingJava = true;
        var keep = _settings.JavaPath;
        JavaCombo.Items.Clear();

        // 26.3 需要 Java 25；把最贴近所需版本的运行时排在最前，避免默认选中过低版本
        var required = _settings.McVersion.StartsWith("26.") ? 25 : 21;
        var runtimes = JavaScanner.Scan()
            .OrderBy(rt => Math.Abs(JavaScanner.MajorFromVersion(rt.Version) - required))
            .ThenByDescending(rt => JavaScanner.MajorFromVersion(rt.Version))
            .ToList();
        foreach (var rt in runtimes)
        {
            var label = string.IsNullOrWhiteSpace(rt.Version)
                ? rt.Path
                : "Java " + rt.Version + " · 自动检测";
            var item = new ComboBoxItem { Content = label, Tag = rt.Path };
            JavaCombo.Items.Add(item);
        }

        JavaCombo.Items.Add(new ComboBoxItem { Content = "手动指定路径…", Tag = "" });

        var selected = false;
        if (!string.IsNullOrWhiteSpace(keep))
        {
            foreach (ComboBoxItem item in JavaCombo.Items)
            {
                if (item.Tag as string == keep) { JavaCombo.SelectedItem = item; selected = true; break; }
            }
        }
        if (!selected) JavaCombo.SelectedIndex = 0;
        _loadingJava = false;
    }

    private void ScanJava_Click(object sender, RoutedEventArgs e)
    {
        LoadJava();
        RefreshTools();
        var count = JavaCombo.Items.Count - 1;
        UiDialog.Info(Window.GetWindow(this), "扫描本机",
            $"已扫描到 {Math.Max(0, count)} 个 Java 运行时。");
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start("explorer.exe", DataPaths.GameRoot); }
        catch { /* 资源管理器拉起失败忽略 */ }
    }

    private void SyncMemoryUi()
    {
        MemVal.Text = _settings.MemoryMb + " MB";
        foreach (var child in MemSeg.Children)
        {
            if (child is Button b && b.Tag is string mb)
            {
                var active = int.TryParse(mb, out var wanted) && wanted == _settings.MemoryMb;
                b.Background = active ? (Brush)FindResource("Primary") : Brushes.Transparent;
                b.Foreground = active ? Brushes.White : (Brush)FindResource("Text2");
                b.BorderBrush = active ? (Brush)FindResource("Primary") : Brushes.Transparent;
                b.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            }
        }
    }

    private void MemSeg_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        _settings.MemoryMb = int.TryParse(button.Tag as string, out var mb) ? mb : _settings.MemoryMb;
        MemRange.Value = _settings.MemoryMb;
        SyncMemoryUi();
        Save();
    }

    private void MemRange_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_settings == null) return;
        _settings.MemoryMb = (int)Math.Round(MemRange.Value);
        SyncMemoryUi();
        Save();
    }

    private void JvmArgs_Changed(object sender, TextChangedEventArgs e)
    {
        if (_settings == null) return;
        _settings.JvmArgs = JvmArgsBox.Text;
        Save();
    }

    private void SubNav_Click(object sender, RoutedEventArgs e)
        => SelectSub((string)((Button)sender).Tag);

    internal void SelectAuditSection(string key) => SelectSub(key);

    private void SelectSub(string key)
    {
        // 同级按钮统一换肤
        foreach (var b in FindSiblings(NavLaunch))
        {
            var active = (string)b.Tag == key;
            b.Background = active ? (Brush)FindResource("PrimarySoft") : Brushes.Transparent;
            b.Foreground = active ? (Brush)FindResource("Primary") : (Brush)FindResource("Text2");
            b.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }

        PanelLaunch.Visibility = key == "launch" ? Visibility.Visible : Visibility.Collapsed;
        PanelDownload.Visibility = key == "download" ? Visibility.Visible : Visibility.Collapsed;
        PanelInterface.Visibility = key == "ui" ? Visibility.Visible : Visibility.Collapsed;
        PanelTools.Visibility = key == "tools" ? Visibility.Visible : Visibility.Collapsed;

        if (key is "ui" or "tools") RefreshTools();
    }

    /// <summary>取同一父级 StackPanel 下的兄弟按钮。</summary>
    private static IEnumerable<Button> FindSiblings(Button button)
    {
        if (button.Parent is Panel panel)
        {
            foreach (var child in panel.Children)
                if (child is Button b) yield return b;
        }
    }

    /// <summary>刷新游戏版本下拉：只列本地已安装版本，未安装的当前版本保留一条提示项。</summary>
    private void RefreshVersions()
    {
        var keep = _settings.GameVersion;
        var prevBinding = _binding;
        _binding = true;
        VersionCombo.Items.Clear();
        var installed = GameInstaller.InstalledVersions();
        foreach (var id in installed) VersionCombo.Items.Add(new ComboBoxItem { Content = id, Tag = id });

        if (!installed.Contains(keep, StringComparer.OrdinalIgnoreCase))
        {
            var label = string.IsNullOrWhiteSpace(keep) ? "未选择版本" : keep + "（未安装）";
            VersionCombo.Items.Insert(0, new ComboBoxItem { Content = label, Tag = keep });
        }

        foreach (ComboBoxItem item in VersionCombo.Items)
        {
            if (string.Equals(item.Tag as string, keep, StringComparison.OrdinalIgnoreCase))
            {
                VersionCombo.SelectedItem = item;
                break;
            }
        }
        if (VersionCombo.SelectedItem == null && VersionCombo.Items.Count > 0) VersionCombo.SelectedIndex = 0;

        VersionHint.Text = installed.Count == 0
            ? "尚无本地版本，点右侧安装后可启动"
            : $"已安装 {installed.Count} 个版本";
        _binding = prevBinding;
    }

    private async void InstallVersion_Click(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var dialog = new InstallWindow(_settings.McVersion, _settings.Loader) { Owner = owner };
        if (dialog.ShowDialog() != true) return;

        _settings.GameVersion = dialog.InstalledVersion;
        _settings.McVersion = dialog.McVersion;
        _settings.Loader = dialog.Loader;
        _settings.LoaderVersion = dialog.LoaderVersion;
        _settings.InstanceId = "vanilla";
        SettingsStore.Save(_settings);
        RefreshVersions();
        SettingsChanged?.Invoke();
    }

    private void RepairGameFiles_Click(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        if (string.IsNullOrWhiteSpace(_settings.GameVersion))
        {
            UiDialog.Info(owner, "校验游戏文件", "还没有可校验的游戏版本，请先安装整合包或选择版本。");
            return;
        }

        // 只修当前游戏版本，不改 InstanceId；整合包实例的存档和 mods 不会被碰。
        var dialog = new InstallWindow(_settings.McVersion, _settings.Loader, _settings.LoaderVersion) { Owner = owner };
        if (dialog.ShowDialog() != true) return;

        _settings.GameVersion = dialog.InstalledVersion;
        _settings.McVersion = dialog.McVersion;
        _settings.Loader = dialog.Loader;
        _settings.LoaderVersion = dialog.LoaderVersion;
        SettingsStore.Save(_settings);
        RefreshVersions();
        SettingsChanged?.Invoke();
    }

    private void ResetDefaults_Click(object sender, RoutedEventArgs e)
    {
        _settings.MemoryMb = 2048;
        _settings.Resolution = "1280 × 720";
        _settings.Fullscreen = false;
        _settings.JvmArgs = "";
        _settings.AutoConnect = true;
        // 先让控件同步到默认值，再保存；否则 Save() 会把控件里的旧勾选状态写回去。
        BindSettings(_settings);
        Save();
    }

    private void MotionToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_settings == null || _binding) return;
        _settings.ReduceMotion = MotionToggle.IsChecked == true;
        Save();
        SettingsChanged?.Invoke();
    }

    private void ThemeToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_settings == null || _binding) return;
        var theme = ThemeToggle.IsChecked == true ? ThemeManager.Dark : ThemeManager.Light;
        if (ThemeManager.Normalize(_settings.Theme) == theme) return;
        _settings.Theme = theme;
        Save();

        var owner = Window.GetWindow(this);
        if (UiDialog.Confirm(owner, "夜间模式", "主题需要重启启动器才能完整应用，是否立即重启？",
                "立即重启", "稍后"))
        {
            if (!ThemeManager.Restart())
                UiDialog.Info(owner, "夜间模式", "主题已保存，下次启动启动器时生效。");
        }
    }

    private void TopmostToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_settings == null || _binding) return;
        _settings.AlwaysOnTop = TopmostToggle.IsChecked == true;
        Save();
        SettingsChanged?.Invoke();
    }

    private void RustCoreToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_settings == null || _binding) return;
        _settings.UseRustCore = RustCoreToggle.IsChecked == true;
        Save();
        // 开关要下次启动才重新初始化，界面先给个明确提示。
        NotifyCenter.Show(_settings.UseRustCore
            ? "Rust 下载器已保存，下次安装时生效"
            : "已切回内置下载器");
    }

    private void OpenGameFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(DataPaths.GameRoot);

    private void OpenLauncherFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(DataPaths.LauncherRoot);

    private void OpenLogFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(DataPaths.Logs);

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start("explorer.exe", path);
        }
        catch { /* 资源管理器拉起失败忽略 */ }
    }

    private void CopyDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        var java = JavaCombo.SelectedItem is ComboBoxItem item ? item.Content?.ToString() : "未检测到";
        var text = new StringBuilder()
            .AppendLine($"繁花梦启动器 v{App.AppVersion}")
            .AppendLine($"玩家名：{_settings.AccountName}")
            .AppendLine($"游戏版本：{_settings.GameVersion} · {_settings.Loader}")
            .AppendLine($"Java：{java}")
            .AppendLine($"内存：{_settings.MemoryMb} MB")
            .AppendLine($"游戏目录：{DataPaths.GameRoot}")
            .AppendLine($"启动器目录：{DataPaths.LauncherRoot}")
            .AppendLine($"日志目录：{DataPaths.Logs}")
            .AppendLine($"最近启动：{(string.IsNullOrWhiteSpace(_settings.LastLaunchAt) ? "暂无记录" : _settings.LastLaunchAt)}")
            .ToString();

        try
        {
            Clipboard.SetText(text);
            NotifyCenter.Show("诊断信息已复制到剪贴板");
        }
        catch (Exception ex)
        {
            UiDialog.Warn(Window.GetWindow(this), "复制失败", ex.Message);
        }
    }

    private void RefreshTools()
    {
        if (_settings == null) return;
        var java = JavaCombo.SelectedItem is ComboBoxItem item ? item.Content?.ToString() : "未检测到可用 Java";
        var totalGb = HardwareInfo.TotalPhysicalMb() / 1024.0;
        ToolsSummary.Text =
            $"运行时：{java}\n" +
            $"物理内存：{totalGb:0.#} GB · 已分配 {_settings.MemoryMb} MB\n" +
            "数据目录：exe 同目录下的 .minecraft 与 FhmLauncher";
    }

    private void Save()
    {
        if (_settings == null || _binding) return;
        if (!_loadingJava && JavaCombo.SelectedItem is ComboBoxItem javaItem)
        {
            var newPath = javaItem.Tag as string ?? "";
            if (!string.Equals(newPath, _settings.JavaPath, StringComparison.OrdinalIgnoreCase))
                _settings.JavaMajor = 0;
            _settings.JavaPath = newPath;
        }
        if (VersionCombo.SelectedItem is ComboBoxItem verItem && verItem.Tag is string verId && !string.IsNullOrWhiteSpace(verId))
            _settings.GameVersion = verId;
        if (ResCombo.SelectedItem is ComboBoxItem resItem) _settings.Resolution = resItem.Content?.ToString() ?? "";
        _settings.Fullscreen = FullscreenToggle.IsChecked == true;
        _settings.AutoConnect = AutoConnectToggle.IsChecked == true;
        _settings.OptimizeMemoryBeforeLaunch = MemoryTrimToggle.IsChecked == true;
        _settings.ReduceMotion = MotionToggle.IsChecked == true;
        _settings.AlwaysOnTop = TopmostToggle.IsChecked == true;
        _settings.UseRustCore = RustCoreToggle.IsChecked == true;
        _settings.Theme = ThemeToggle.IsChecked == true ? ThemeManager.Dark : ThemeManager.Light;
        if (!SettingsStore.Save(_settings))
            NotifyCenter.Show("设置保存失败，请检查启动器目录是否可写");
    }
}


