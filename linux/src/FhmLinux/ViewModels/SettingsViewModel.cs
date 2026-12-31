using System.Collections.ObjectModel;
using System.Windows.Input;
using Avalonia.Threading;
using FhmLinux.Models;
using FhmLinux.Services;

namespace FhmLinux.ViewModels;

public sealed class SettingsViewModel : PageViewModel
{
    private readonly MainViewModel _main;
    private readonly LauncherSettings S;
    private int _section;
    private bool _loading;
    private int _selectedJavaIndex;
    private double _memory;
    private int _selectedResolution;
    private bool _fullscreen;
    private bool _autoConnect;
    private string _jvmArgs = "";
    private bool _optimizeMemory;
    private int _themeIndex;
    private bool _reduceMotion;
    private bool _alwaysOnTop;
    private int _sourceIndex;
    private string _cacheSize = "—";

    public override string NavTitle => "设置";

    public bool IsLaunchSection => _section == 0;
    public bool IsDownloadSection => _section == 1;
    public bool IsUiSection => _section == 2;
    public bool IsToolSection => _section == 3;

    public ObservableCollection<JavaRuntime> JavaRuntimes { get; } = new();
    public List<string> JavaOptions { get; private set; } = new() { "自动选择（推荐）" };
    public int SelectedJavaIndex { get => _selectedJavaIndex; set { if (Set(ref _selectedJavaIndex, value)) ApplyJavaSelection(); } }
    public string PlayerName => string.IsNullOrWhiteSpace(S.AccountName) ? "未登录" : S.AccountName;
    public string JavaHint => JavaRuntimes.Count == 0 ? "未检测到本机 Java，可在启动时自动下载" : $"已检测 {JavaRuntimes.Count} 个 Java 运行时";

    public double MemoryValue
    {
        get => _memory;
        set
        {
            var rounded = Math.Round(value / 256) * 256;
            if (rounded < 512) rounded = 512;
            if (!Set(ref _memory, rounded)) return;
            S.MemoryMb = (int)rounded;
            RaiseAll(nameof(MemoryText), nameof(MemoryCaption));
            Save();
        }
    }
    public double MaxMemory => Math.Max(2048, Math.Min(16384, PlatformInfo.TotalPhysicalMb() - 1024));
    public string MemoryText => $"{(int)MemoryValue} MB";
    public string MemoryCaption => $"物理内存 {PlatformInfo.TotalPhysicalMb() / 1024.0:0.#} GB · 建议 {PlatformInfo.RecommendedMemoryMb()} MB";

    public List<string> Resolutions { get; } = new() { "1280 × 720", "1440 × 900", "1600 × 900", "1920 × 1080", "2560 × 1440" };
    public int SelectedResolution
    {
        get => _selectedResolution;
        set
        {
            if (!Set(ref _selectedResolution, value)) return;
            S.Resolution = Resolutions[Math.Clamp(value, 0, Resolutions.Count - 1)];
            Save();
        }
    }
    public bool Fullscreen { get => _fullscreen; set { if (Set(ref _fullscreen, value)) { S.Fullscreen = value; Save(); } } }
    public bool AutoConnect { get => _autoConnect; set { if (Set(ref _autoConnect, value)) { S.AutoConnect = value; Save(); } } }
    public string JvmArgs
    {
        get => _jvmArgs;
        set { if (Set(ref _jvmArgs, value)) { S.JvmArgs = value; Save(); } }
    }
    public bool OptimizeMemory { get => _optimizeMemory; set { if (Set(ref _optimizeMemory, value)) { S.OptimizeMemoryBeforeLaunch = value; Save(); } } }

    public List<string> Themes { get; } = new() { "跟随系统", "浅色", "深色" };
    public int ThemeIndex
    {
        get => _themeIndex;
        set
        {
            if (!Set(ref _themeIndex, value)) return;
            S.Theme = value switch { 1 => "light", 2 => "dark", _ => "system" };
            _main.ApplyTheme(S.Theme);
            RaiseAll(nameof(IsThemeSystem), nameof(IsThemeLight), nameof(IsThemeDark));
            Save();
        }
    }
    public bool ReduceMotion { get => _reduceMotion; set { if (Set(ref _reduceMotion, value)) { S.ReduceMotion = value; Save(); } } }
    public bool IsThemeSystem => _themeIndex == 0;
    public bool IsThemeLight => _themeIndex == 1;
    public bool IsThemeDark => _themeIndex == 2;
    public bool AlwaysOnTop
    {
        get => _alwaysOnTop;
        set
        {
            if (!Set(ref _alwaysOnTop, value)) return;
            S.AlwaysOnTop = value;
            Ui.Host?.SetAlwaysOnTop(value);
            Save();
        }
    }

    public List<string> DownloadSources { get; } = new() { "BMCLAPI 镜像（推荐）", "Mojang 官方源" };
    public int SourceIndex
    {
        get => _sourceIndex;
        set
        {
            if (!Set(ref _sourceIndex, value)) return;
            S.DownloadSource = value == 1 ? "official" : "mirror";
            new GameInstaller().UseMirror = value != 1;
            Save();
        }
    }

    public ObservableCollection<ModpackRowViewModel> Modpacks { get; } = new();
    public bool HasModpacks => Modpacks.Count > 0;
    public string CacheSize { get => _cacheSize; private set => Set(ref _cacheSize, value); }

    public ICommand SectionCommand { get; }
    public ICommand SetThemeCommand { get; }
    public ICommand ScanJavaCommand { get; }
    public ICommand PickJavaCommand { get; }
    public ICommand OpenDataCommand { get; }
    public ICommand OpenGameCommand { get; }
    public ICommand OpenLauncherLogCommand { get; }
    public ICommand OpenGameLogCommand { get; }
    public ICommand CopyDiagCommand { get; }
    public ICommand ClearCacheCommand { get; }
    public ICommand CheckUpdateCommand { get; }
    public ICommand ResetCommand { get; }
    public ICommand RefreshPacksCommand { get; }

    public SettingsViewModel(MainViewModel main, LauncherSettings settings)
    {
        _main = main;
        S = settings;
        SectionCommand = new RelayCommand<int?>(i => SetSection(i ?? 0));
        SetThemeCommand = new RelayCommand<int?>(i => ThemeIndex = i ?? 0);
        ScanJavaCommand = new AsyncCommand(ScanJavaAsync);
        PickJavaCommand = new AsyncCommand(PickJavaAsync);
        OpenDataCommand = new RelayCommand(() => PlatformInfo.OpenPath(DataPaths.Root));
        OpenGameCommand = new RelayCommand(() => PlatformInfo.OpenPath(DataPaths.GameRoot));
        OpenLauncherLogCommand = new RelayCommand(() => PlatformInfo.OpenPath(Path.Combine(DataPaths.Logs, "launcher.log")));
        OpenGameLogCommand = new RelayCommand(() => PlatformInfo.OpenPath(DataPaths.GameLogs));
        CopyDiagCommand = new RelayCommand(() => Ui.Copy(_main.About.Diagnostics()));
        ClearCacheCommand = new AsyncCommand(ClearCacheAsync);
        CheckUpdateCommand = new AsyncCommand(() => _main.CheckUpdateAsync(true));
        ResetCommand = new AsyncCommand(ResetAsync);
        RefreshPacksCommand = new AsyncCommand(() => RefreshPackRowsAsync(true));
        LoadFromSettings();
        _ = ScanJavaAsync();
        _ = RefreshPackRowsAsync(false);
        _ = UpdateCacheSizeAsync();
    }

    private void LoadFromSettings()
    {
        _loading = true;
        _memory = S.MemoryMb;
        _fullscreen = S.Fullscreen;
        _autoConnect = S.AutoConnect;
        _jvmArgs = S.JvmArgs;
        _optimizeMemory = S.OptimizeMemoryBeforeLaunch;
        _themeIndex = S.Theme switch { "light" => 1, "dark" => 2, _ => 0 };
        _reduceMotion = S.ReduceMotion;
        _alwaysOnTop = S.AlwaysOnTop;
        _sourceIndex = S.DownloadSource == "official" ? 1 : 0;
        var idx = Resolutions.IndexOf(S.Resolution);
        _selectedResolution = idx >= 0 ? idx : 0;
        if (idx < 0) S.Resolution = Resolutions[0];
        _loading = false;
        RaiseAll(nameof(MemoryValue), nameof(MemoryText), nameof(MemoryCaption), nameof(MaxMemory),
            nameof(Fullscreen), nameof(AutoConnect), nameof(JvmArgs), nameof(OptimizeMemory),
            nameof(ThemeIndex), nameof(ReduceMotion), nameof(AlwaysOnTop), nameof(SelectedResolution),
            nameof(SourceIndex), nameof(PlayerName), nameof(JavaHint));
    }

    public void SetSection(string key)
    {
        var index = key switch { "download" => 1, "ui" => 2, "tools" => 3, _ => 0 };
        SetSection(index);
        if (index == 1) _ = UpdateCacheSizeAsync();
    }

    public void SetSection(int index)
    {
        _section = Math.Clamp(index, 0, 3);
        RaiseAll(nameof(IsLaunchSection), nameof(IsDownloadSection), nameof(IsUiSection), nameof(IsToolSection));
    }

    public void Reload() => LoadFromSettings();
    public void NotifyIdentityChanged() => Raise(nameof(PlayerName));

    private void ApplyJavaSelection()
    {
        if (_loading) return;
        if (_selectedJavaIndex <= 0 || _selectedJavaIndex > JavaRuntimes.Count)
        {
            S.JavaPath = "";
            S.JavaMajor = 0;
        }
        else
        {
            var runtime = JavaRuntimes[_selectedJavaIndex - 1];
            S.JavaPath = runtime.Path;
            S.JavaMajor = runtime.Major;
        }
        Save();
        Raise(nameof(JavaHint));
    }

    private async Task ScanJavaAsync()
    {
        try
        {
            var list = await JavaService.ScanAsync(true);
            JavaRuntimes.Clear();
            foreach (var item in list.OrderBy(j => j.Major).ThenBy(j => j.Path)) JavaRuntimes.Add(item);
            JavaOptions = new List<string> { "自动选择（推荐）" };
            JavaOptions.AddRange(JavaRuntimes.Select(j => j.Display));
            _loading = true;
            var index = 0;
            if (!string.IsNullOrWhiteSpace(S.JavaPath))
            {
                var found = JavaRuntimes.ToList().FindIndex(j => string.Equals(j.Path, S.JavaPath, StringComparison.Ordinal));
                if (found >= 0) index = found + 1;
            }
            _selectedJavaIndex = index;
            _loading = false;
            RaiseAll(nameof(JavaOptions), nameof(SelectedJavaIndex), nameof(JavaHint));
        }
        catch (Exception ex) { Ui.Toast("扫描 Java 失败：" + ex.Message); }
    }

    private async Task PickJavaAsync()
    {
        var path = await Ui.PickJavaAsync();
        if (string.IsNullOrWhiteSpace(path)) return;
        var major = await JavaService.MajorVersionAsync(path);
        if (major <= 0)
        {
            Ui.Toast("这个文件不是可用的 Java 可执行文件");
            return;
        }
        S.JavaPath = path;
        S.JavaMajor = major;
        Save();
        await ScanJavaAsync();
        Ui.Toast($"已选择 Java {major}");
        RaiseAll(nameof(JavaHint), nameof(PlayerName));
    }

    private async Task RefreshPackRowsAsync(bool force)
    {
        try
        {
            var cfg = await _main.GetConfigAsync(force);
            Modpacks.Clear();
            foreach (var pack in cfg.Modpacks.List)
            {
                var installed = ModpackService.GetInstalled(pack.Id);
                var ready = installed != null && VersionCompare.Equivalent(installed.Version, pack.Version) && ModpackService.IsReady(pack.Id, pack);
                var row = new ModpackRowViewModel
                {
                    Id = pack.Id,
                    Name = pack.Name,
                    Meta = $"Minecraft {pack.McVersion} · {pack.Loader.ToUpperInvariant()} · v{pack.Version}",
                    Size = Fmt.Size(pack.SizeBytes),
                    Status = ready ? "已安装" : installed == null ? "未安装" : "有更新",
                    ButtonText = ready ? "重新安装" : installed == null ? "安装" : "更新",
                    Installed = ready,
                    Command = new AsyncCommand(() => _main.InstallPackWithUiAsync(pack))
                };
                Modpacks.Add(row);
            }
            Raise(nameof(HasModpacks));
        }
        catch { }
    }

    private async Task UpdateCacheSizeAsync()
    {
        try
        {
            long total = 0;
            if (Directory.Exists(DataPaths.Downloads))
                foreach (var file in Directory.EnumerateFiles(DataPaths.Downloads, "*", SearchOption.AllDirectories))
                    try { total += new FileInfo(file).Length; } catch { }
            CacheSize = Fmt.Size(total);
        }
        catch { CacheSize = "—"; }
        await Task.CompletedTask;
    }

    private async Task ClearCacheAsync()
    {
        try
        {
            if (Directory.Exists(DataPaths.Downloads))
                foreach (var file in Directory.EnumerateFiles(DataPaths.Downloads, "*", SearchOption.AllDirectories))
                    try { File.Delete(file); } catch { }
            await UpdateCacheSizeAsync();
            Ui.Toast("下载缓存已清理");
        }
        catch (Exception ex) { Ui.Toast("清理失败：" + ex.Message); }
    }

    private async Task ResetAsync()
    {
        if (!await Ui.ConfirmAsync("恢复默认设置", "将重置内存、分辨率、Java 与界面选项。账号、整合包与存档不会受影响。", "恢复默认", "取消")) return;
        S.MemoryMb = PlatformInfo.RecommendedMemoryMb();
        S.Resolution = "1280 × 720";
        S.Fullscreen = false;
        S.AutoConnect = true;
        S.JvmArgs = "";
        S.JavaPath = "";
        S.JavaMajor = 0;
        S.Theme = "system";
        S.ReduceMotion = false;
        S.AlwaysOnTop = false;
        S.DownloadSource = "mirror";
        Save();
        LoadFromSettings();
        _main.ApplyTheme(S.Theme);
        Ui.Host?.SetAlwaysOnTop(false);
        await ScanJavaAsync();
        Ui.Toast("已恢复默认设置");
    }

    private void Save()
    {
        if (_loading) return;
        SettingsStore.Save(S);
    }

    public override async Task RefreshAsync()
    {
        Raise(nameof(PlayerName));
        await UpdateCacheSizeAsync();
    }
}
