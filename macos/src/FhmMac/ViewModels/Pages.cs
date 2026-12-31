using System.Collections.ObjectModel;
using System.Windows.Input;
using Avalonia.Media;
using FhmMac.Models;
using FhmMac.Services;

namespace FhmMac.ViewModels;

public abstract class PageViewModel : ObservableObject
{
    public abstract string NavTitle { get; }
    public virtual Task RefreshAsync() => Task.CompletedTask;
}

public static class Fmt
{
    public static string Duration(long seconds)
    {
        if (seconds <= 0) return "0 分钟";
        var span = TimeSpan.FromSeconds(seconds);
        if (span.TotalDays >= 1) return $"{(int)span.TotalDays} 天 {span.Hours} 小时";
        if (span.TotalHours >= 1) return $"{(int)span.TotalHours} 小时 {span.Minutes} 分";
        return $"{Math.Max(1, span.Minutes)} 分钟";
    }

    public static string ShortDate(DateTime? time) =>
        time == null ? "—" : time.Value.ToString("yyyy.MM.dd");

    public static string DateTimeText(DateTime? time) =>
        time == null ? "—" : time.Value.ToString("yyyy.MM.dd HH:mm");

    public static string Size(long bytes) => JavaService.FormatSize(bytes);

    public static string Relative(DateTime time)
    {
        var delta = DateTime.Now - time;
        if (delta.TotalMinutes < 1) return "刚刚";
        if (delta.TotalHours < 1) return $"{(int)delta.TotalMinutes} 分钟前";
        if (delta.TotalDays < 1) return $"{(int)delta.TotalHours} 小时前";
        if (delta.TotalDays < 30) return $"{(int)delta.TotalDays} 天前";
        return time.ToString("yyyy.MM.dd");
    }
}

public sealed class WorldRowViewModel
{
    public string Name { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Players { get; init; } = "—";
    public string Day { get; init; } = "—";
    public string Time { get; init; } = "—";
    public string Weather { get; init; } = "—";
    public string Difficulty { get; init; } = "—";
}

public sealed class HomeViewModel : PageViewModel
{
    private readonly ApiClient _api;
    private readonly MainViewModel _main;
    private bool _busy;
    private bool _launching;
    private bool _routeKnown;
    private bool _routeAvailable = true;
    private int? _routeLatencyMs;

    public override string NavTitle => "主页";

    public string ServerName { get; private set; } = "繁花梦";
    public string ServerSubtitle { get; private set; } = "Minecraft 26.3 · 正版服务器";
    public string AddressText { get; private set; } = "自动选路";
    public string VersionChip { get; private set; } = "26.3";
    public string RouteText { get; private set; } = "";
    public string StatusText { get; private set; } = "检测中";
    public string OnlineText { get; private set; } = "—";
    public string OnlineSub { get; private set; } = "在线玩家";
    public string MaxText { get; private set; } = "—";
    public string PlaytimeText { get; private set; } = "—";
    public string LatencyText { get; private set; } = "—";
    public string LatencySub { get; private set; } = "当前线路";
    public string UpdatedText { get; private set; } = "尚未刷新";
    public string LaunchText { get; private set; } = "启动游戏";
    public bool IsLaunching { get => _launching; private set => Set(ref _launching, value); }
    public bool IsBusy { get => _busy; private set => Set(ref _busy, value); }

    public bool AnnouncementVisible { get; private set; }
    public string AnnouncementTitle { get; private set; } = "";
    public string AnnouncementBody { get; private set; } = "";
    public string AnnouncementLink { get; private set; } = "";
    public bool AnnouncementHasLink { get; private set; }

    public ObservableCollection<WorldRowViewModel> Worlds { get; } = new();
    public bool WorldsVisible => Worlds.Count > 0;

    public string PackName { get; private set; } = "";
    public string PackMeta { get; private set; } = "";
    public string PackStatus { get; private set; } = "";
    public string PackButtonText { get; private set; } = "管理";
    public bool PackVisible { get; private set; }
    public bool PackInstalled { get; private set; }

    public IBrush StatusBrush => StatusText switch
    {
        "在线" => Brush.Parse("#1D9A6C"),
        "离线" => Brush.Parse("#D84A4A"),
        _ => Brush.Parse("#8A919E")
    };

    public IBrush LatencyBrush => LatencySub == "线路不可用" ? Brush.Parse("#D84A4A")
        : LatencyText == "—" ? Brush.Parse("#8A919E")
        : (LatencySub == "线路优秀" ? Brush.Parse("#1D9A6C") : LatencySub == "线路良好" ? Brush.Parse("#C7791A") : Brush.Parse("#D84A4A"));

    public ICommand RefreshCommand { get; }
    public ICommand LaunchCommand { get; }
    public ICommand CopyAddressCommand { get; }
    public ICommand AnnouncementCommand { get; }
    public ICommand PackCommand { get; }

    public HomeViewModel(ApiClient api, MainViewModel main)
    {
        _api = api;
        _main = main;
        RefreshCommand = new AsyncCommand(() => RefreshAsync());
        LaunchCommand = new AsyncCommand(() => LaunchAsync(), () => !IsLaunching);
        CopyAddressCommand = new RelayCommand(() => Ui.Copy(AddressText));
        AnnouncementCommand = new RelayCommand(() =>
        {
            if (AnnouncementHasLink) PlatformInfo.OpenUrl(AnnouncementLink);
        });
        PackCommand = new RelayCommand(() => _main.OpenSettings("download"));
    }

    public override async Task RefreshAsync()
    {
        if (_main.IsMockMode || IsBusy) return;
        IsBusy = true;
        try
        {
            var cfg = await _main.GetConfigAsync();
            var status = await _api.GetStatusAsync();
            ApplyConfig(cfg);
            ApplyStatus(status);

            var player = AuthService.Shared.LoadSaved();
            var stats = await _api.GetPlayerStatsAsync(player?.Name ?? "");
            if (stats.Found && player != null && AuthService.Shared.LoadSaved()?.Uuid == player.Uuid)
            {
                PlaytimeText = Fmt.Duration(stats.PlaytimeSeconds);
            }
            UpdatedText = "更新于 " + DateTime.Now.ToString("HH:mm");

            if (status.AnnouncementInfo is { HasBody: true } ann) ApplyAnnouncement(ann);
            else if (cfg.Announcement.HasBody) ApplyAnnouncement(cfg.Announcement);
            else AnnouncementVisible = false;
            RaiseAll(nameof(AnnouncementVisible), nameof(AnnouncementTitle), nameof(AnnouncementBody),
                nameof(AnnouncementHasLink), nameof(AnnouncementLink));
        }
        catch (Exception ex)
        {
            StatusText = "离线";
            UpdatedText = "刷新失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
            RaiseAll(nameof(ServerName), nameof(ServerSubtitle), nameof(AddressText), nameof(VersionChip),
                nameof(RouteText), nameof(StatusText), nameof(OnlineText), nameof(OnlineSub), nameof(MaxText),
                nameof(PlaytimeText), nameof(LatencyText), nameof(LatencySub), nameof(UpdatedText),
                nameof(WorldsVisible), nameof(PackName), nameof(PackMeta), nameof(PackStatus),
                nameof(PackButtonText), nameof(PackVisible), nameof(PackInstalled), nameof(LaunchText),
                nameof(StatusBrush), nameof(LatencyBrush));
        }
    }

    private void ApplyConfig(LauncherConfig cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.ServerName)) ServerName = cfg.ServerName;
        var address = string.IsNullOrWhiteSpace(cfg.ServerAddress) ? "mcfhm.cn" : cfg.ServerAddress;
        AddressText = EndpointSelector.IsAuto(address) ? "自动选路" : address;
        PackVisible = false; PackName = PackMeta = PackStatus = ""; PackInstalled = false;
        var packs = cfg.Modpacks.List;
        var pack = packs.FirstOrDefault(p => p.Recommended) ?? packs.FirstOrDefault();
        if (pack != null)
        {
            PackVisible = true;
            PackName = pack.Name;
            PackMeta = $"Minecraft {pack.McVersion} · {pack.Loader.ToUpperInvariant()} · {pack.Version} · {Fmt.Size(pack.SizeBytes)}";
            var installed = ModpackService.GetInstalled(pack.Id);
            PackInstalled = installed != null && VersionCompare.Equivalent(installed.Version, pack.Version);
            PackStatus = PackInstalled ? "已安装" : installed == null ? "未安装" : "有更新";
            PackButtonText = PackInstalled ? "管理" : "安装";
        }
    }

    private void ApplyStatus(ServerStatus status)
    {
        OnlineText = status.PlayersOnline.ToString();
        OnlineSub = status.PlayersMax > 0 ? $"/ {status.PlayersMax} 在线" : "在线";
        MaxText = status.PlayersMax > 0 ? status.PlayersMax.ToString() : "—";
        PlaytimeText = status.PlaytimeTotalSeconds > 0 ? Fmt.Duration(status.PlaytimeTotalSeconds) : "—";
        ApplyLatency(status.LatencyMs);
        StatusText = status.Online ? "在线" : "离线";
        if (!string.IsNullOrWhiteSpace(status.Version)) VersionChip = status.Version.Replace("Paper ", "").Replace("Purpur ", "");

        Worlds.Clear();
        foreach (var world in status.Worlds.Take(6))
        {
            Worlds.Add(new WorldRowViewModel
            {
                Name = world.Name,
                Kind = world.EnvironmentKey.ToUpperInvariant() switch
                {
                    "NETHER" => "下界",
                    "THE_END" or "END" => "末地",
                    "NORMAL" or "OVERWORLD" => "主世界",
                    _ => string.IsNullOrWhiteSpace(world.Environment) ? "—" : world.Environment
                },
                Players = world.Players?.ToString() ?? "—",
                Day = world.Day?.ToString() ?? "—",
                Time = string.IsNullOrWhiteSpace(world.Time) ? "—" : world.Time,
                Weather = string.IsNullOrWhiteSpace(world.Weather) ? "—" : world.Weather,
                Difficulty = string.IsNullOrWhiteSpace(world.Difficulty) ? "—" : world.Difficulty
            });
        }
        Raise(nameof(WorldsVisible));
    }

    private void ApplyLatency(double? apiLatencyMs)
    {
        if (_routeKnown && !_routeAvailable)
        {
            LatencyText = "—";
            LatencySub = "线路不可用";
            return;
        }

        var ms = _routeKnown && _routeLatencyMs.HasValue ? _routeLatencyMs : apiLatencyMs;
        LatencyText = ms is { } value ? $"{value:0} ms" : "—";
        LatencySub = ms is { } m
            ? (m < 120 ? "线路优秀" : m < 400 ? "线路良好" : "线路一般")
            : (_routeKnown ? "线路未测速" : "服务器接口");
    }

    private void ApplyAnnouncement(AnnouncementInfo ann)
    {
        AnnouncementVisible = ann.HasBody;
        AnnouncementTitle = string.IsNullOrWhiteSpace(ann.Title) ? "服务器公告" : ann.Title;
        AnnouncementBody = ann.Body;
        AnnouncementLink = ann.LinkUrl;
        AnnouncementHasLink = ann.HasLink && !string.IsNullOrWhiteSpace(ann.LinkText);
    }

    public void SetRoute(EndpointSelector.Choice? route)
    {
        if (route == null) return;
        _routeKnown = true;
        _routeAvailable = route.Available;
        _routeLatencyMs = route.Kind == "ipv6" ? route.Ipv6Ms : route.Ipv4Ms;
        RouteText = route.Detail;
        ApplyLatency(null);
        RaiseAll(nameof(RouteText), nameof(AddressText), nameof(LatencyText), nameof(LatencySub), nameof(LatencyBrush));
    }

    private async Task LaunchAsync()
    {
        if (IsLaunching) return;
        if (!await _main.EnsureCanLaunchAsync()) return;
        IsLaunching = true;
        LaunchText = "启动中…";
        try
        {
            var ok = await _main.Coordinator.LaunchAsync(() => _main.GetConfigAsync());
            if (ok) LaunchText = "已启动";
        }
        catch (Exception ex)
        {
            await _main.ShowErrorAsync("启动失败", ex.Message);
        }
        finally
        {
            IsLaunching = false;
            LaunchText = "启动游戏";
            _ = RefreshAsync();
        }
    }

    public void ApplyMock(LauncherConfig cfg, ServerStatus status)
    {
        ApplyConfig(cfg);
        ApplyStatus(status);
        ApplyAnnouncement(cfg.Announcement);
        RouteText = "IPv6 直连 · 46ms";
        AddressText = "自动选路";
        UpdatedText = "更新于 20:14";
        PlaytimeText = Fmt.Duration(5280);
        RaiseAll(nameof(AnnouncementVisible), nameof(AnnouncementTitle), nameof(AnnouncementBody),
            nameof(AnnouncementHasLink), nameof(AnnouncementLink), nameof(RouteText), nameof(AddressText),
            nameof(UpdatedText), nameof(PlaytimeText), nameof(ServerName), nameof(ServerSubtitle),
            nameof(VersionChip), nameof(StatusText), nameof(OnlineText), nameof(OnlineSub), nameof(MaxText),
            nameof(LatencyText), nameof(LatencySub), nameof(WorldsVisible), nameof(PackName),
            nameof(PackMeta), nameof(PackStatus), nameof(PackButtonText), nameof(PackVisible),
            nameof(PackInstalled));
    }
}

public sealed class CapeRowViewModel
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string ImagePath { get; init; } = "";
    public bool HasImage => File.Exists(ImagePath);
    public bool IsActive { get; init; }
    public string ActionText => IsActive ? "使用中" : "启用";
    public ICommand? Command { get; init; }
}

public sealed class ProfileViewModel : PageViewModel
{
    private readonly MainViewModel _main;
    private readonly ApiClient _api;
    private AuthSession? _session;
    private PlayerStats _stats = new();
    private int _statsRequestVersion;

    public override string NavTitle => "个人主页";

    public bool IsLoggedIn => _session?.IsLoggedIn == true;
    public bool NotLoggedIn => !IsLoggedIn;
    public string Name => _session?.Name ?? "未登录";
    public string Uuid => _session?.Uuid ?? "";
    public string UuidShort => string.IsNullOrWhiteSpace(Uuid) ? "—" : Uuid;
    public string AvatarPath => IsLoggedIn ? AuthService.SkinCachePath(Uuid) : "";
    public string SkinPath => IsLoggedIn ? AuthService.SkinCachePath(Uuid) : "";
    public bool HasSkin => IsLoggedIn && File.Exists(SkinPath);
    public bool IsSlim => _session?.SkinVariant == "slim";
    public string SkinVariant => _session == null ? "—" : _session.SkinVariant == "slim" ? "Slim（Alex）" : "Classic（Steve）";
    public string AccountType => IsLoggedIn ? "Microsoft 正版" : "尚未登录";
    public string OnlineText => _stats.Found ? (_stats.Online ? "在线" : "离线") : "—";
    public string TotalText => _stats.Found ? Fmt.Duration(_stats.PlaytimeSeconds) : "—";
    public string TodayText => _stats.Found ? Fmt.Duration(_stats.TodaySeconds) : "—";
    public string WeekText => _stats.Found ? Fmt.Duration(_stats.WeekSeconds) : "—";
    public string FirstText => _stats.Found ? Fmt.ShortDate(_stats.FirstPlayed) : "—";
    public string LastLaunchText => string.IsNullOrWhiteSpace(_main.Settings.LastLaunchAt) ? "从未启动" : Fmt.Relative(DateTime.TryParse(_main.Settings.LastLaunchAt, out var t) ? t : DateTime.Now);
    public ObservableCollection<CapeRowViewModel> Capes { get; } = new();
    public bool HasCapes => Capes.Count > 0;
    public bool NoCapes => IsLoggedIn && Capes.Count == 0;

    public ICommand LoginCommand { get; }
    public ICommand LogoutCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand CopyUuidCommand { get; }
    public ICommand RefreshProfileCommand { get; }

    public ProfileViewModel(MainViewModel main, ApiClient api)
    {
        _main = main;
        _api = api;
        LoginCommand = new AsyncCommand(() => _main.LoginAsync());
        LogoutCommand = new AsyncCommand(() => _main.LogoutAsync());
        RefreshCommand = new AsyncCommand(() => RefreshAsync());
        CopyUuidCommand = new RelayCommand(() => Ui.Copy(Uuid));
        RefreshProfileCommand = new AsyncCommand(async () =>
        {
            if (_session == null) return;
            try
            {
                await AuthService.Shared.RefreshProfileAsync(_session);
                Ui.Toast("资料已刷新");
                Reload();
            }
            catch (Exception ex) { Ui.Toast("刷新资料失败：" + ex.Message); }
        });
    }

    public void SetSession(AuthSession? session)
    {
        if ((_session?.Uuid ?? "") != (session?.Uuid ?? "")) { _statsRequestVersion++; _stats = new(); }
        _session = session;
        Reload();
    }

    public void Reload()
    {
        Capes.Clear();
        if (_session != null)
        {
            foreach (var cape in _session.Capes)
            {
                var id = cape.Id;
                Capes.Add(new CapeRowViewModel
                {
                    Id = cape.Id,
                    Name = cape.Name,
                    ImagePath = AuthService.CapeCachePath(cape.Id),
                    IsActive = cape.Active,
                    Command = new AsyncCommand(() => UseCapeAsync(id))
                });
            }
        }
        RaiseAll(nameof(IsLoggedIn), nameof(NotLoggedIn), nameof(Name), nameof(Uuid), nameof(UuidShort),
            nameof(AvatarPath), nameof(SkinPath), nameof(HasSkin), nameof(IsSlim), nameof(SkinVariant), nameof(AccountType),
            nameof(OnlineText), nameof(TotalText), nameof(TodayText), nameof(WeekText), nameof(FirstText),
            nameof(LastLaunchText), nameof(HasCapes), nameof(NoCapes));
    }

    private async Task UseCapeAsync(string id)
    {
        if (_session == null) return;
        try
        {
            await AuthService.Shared.SetCapeAsync(_session, id);
            Reload();
            Ui.Toast("披风已切换，重新进入服务器后生效");
        }
        catch (Exception ex) { Ui.Toast(ex.Message); }
    }

    public override async Task RefreshAsync()
    {
        if (_main.IsMockMode) { Reload(); return; }
        var session = AuthService.Shared.LoadSaved();
        SetSession(session);
        if (session == null) return;
        var version = ++_statsRequestVersion;
        var stats = await _api.GetPlayerStatsAsync(session.Name);
        if (version != _statsRequestVersion || AuthService.Shared.LoadSaved()?.Uuid != session.Uuid) return;
        _stats = stats;
        Reload();
        _main.RefreshSidebarAccount();
    }

    public void ApplyMock(AuthSession session, PlayerStats stats)
    {
        _session = session;
        _stats = stats;
        Reload();
    }
}

public sealed class ChangelogItemVm
{
    public string Text { get; init; } = "";
    public string Type { get; init; } = "";
    public string TypeText => Type switch
    {
        "add" or "added" or "new" or "新增" => "新增",
        "fix" or "fixed" or "修复" => "修复",
        "tweak" or "changed" or "improve" or "优化" or "调整" => "优化",
        "remove" or "removed" or "移除" => "移除",
        "server" or "服务端" => "服务端",
        _ => "变更"
    };
    public IBrush TypeBrush => Type switch
    {
        "add" or "added" or "new" or "新增" => Brush.Parse("#1D9A6C"),
        "fix" or "fixed" or "修复" => Brush.Parse("#C7791A"),
        "remove" or "removed" or "移除" => Brush.Parse("#D84A4A"),
        "server" or "服务端" => Brush.Parse("#6B7280"),
        _ => Brush.Parse("#5E6AD2")
    };
    public IBrush TypeBg => Type switch
    {
        "add" or "added" or "new" or "新增" => Brush.Parse("#1A1D9A6C"),
        "fix" or "fixed" or "修复" => Brush.Parse("#1AC7791A"),
        "remove" or "removed" or "移除" => Brush.Parse("#1AD84A4A"),
        "server" or "服务端" => Brush.Parse("#148A919E"),
        _ => Brush.Parse("#1A5E6AD2")
    };
}

public sealed class ChangelogReleaseVm
{
    public string Version { get; init; } = "";
    public string Date { get; init; } = "";
    public string Label { get; init; } = "";
    public bool IsCurrent { get; init; }
    public List<ChangelogItemVm> Items { get; init; } = new();
}

public sealed class ChangelogViewModel : PageViewModel
{
    private readonly MainViewModel _main;
    public override string NavTitle => "繁花更新日志";
    public ObservableCollection<ChangelogReleaseVm> Releases { get; } = new();
    public bool IsEmpty => Releases.Count == 0;
    public ICommand RefreshCommand { get; }

    public ChangelogViewModel(MainViewModel main)
    {
        _main = main;
        RefreshCommand = new AsyncCommand(() => RefreshAsync());
    }

    public override async Task RefreshAsync()
    {
        if (_main.IsMockMode) return;
        var cfg = await _main.GetConfigAsync();
        Releases.Clear();
        foreach (var r in cfg.Changelog)
        {
            Releases.Add(new ChangelogReleaseVm
            {
                Version = r.Version,
                Date = r.Date,
                Label = r.Label,
                IsCurrent = r.Current || VersionCompare.Equivalent(r.Version, PlatformInfo.AppVersion),
                Items = r.Items.Select(i => new ChangelogItemVm { Text = i.Text, Type = i.Type }).ToList()
            });
        }
        Raise(nameof(IsEmpty));
    }

    public void LoadMock()
    {
        Releases.Clear();
        Releases.Add(new ChangelogReleaseVm
        {
            Version = "1.4.0", Date = "2026.11.28", Label = "三端统一", IsCurrent = true,
            Items =
            {
                new ChangelogItemVm { Type = "add", Text = "Windows / Android / iOS 共用同一套服务器地址、版本闸门与封禁名单" },
                new ChangelogItemVm { Type = "add", Text = "整合包分发：首次启动自动下载并装配，更新时保留存档" },
                new ChangelogItemVm { Type = "fix", Text = "修复 IPv6 直连失败时没有及时切到樱花线路的问题" },
                new ChangelogItemVm { Type = "tweak", Text = "主页信息层级重排，公告与启动按钮更靠前" }
            }
        });
        Releases.Add(new ChangelogReleaseVm
        {
            Version = "1.3.2", Date = "2026.10.16", Label = "维护",
            Items =
            {
                new ChangelogItemVm { Type = "fix", Text = "修复部分网络环境下资源索引下载卡住的问题" },
                new ChangelogItemVm { Type = "tweak", Text = "Java 扫描支持 Homebrew 安装的 JDK" }
            }
        });
        Releases.Add(new ChangelogReleaseVm
        {
            Version = "1.3.0", Date = "2026.09.20", Label = "版本更新",
            Items =
            {
                new ChangelogItemVm { Type = "add", Text = "新增自动选路：IPv6 直连优先，失败时切到樱花穿透" },
                new ChangelogItemVm { Type = "add", Text = "服务器状态页加入维度、在线玩家与开服时间" },
                new ChangelogItemVm { Type = "fix", Text = "修复 macOS 上皮肤预览偶发空白的问题" },
                new ChangelogItemVm { Type = "tweak", Text = "启动参数改用 G1 与 Aikar 旗标，降低卡顿" }
            }
        });
        Raise(nameof(IsEmpty));
    }
}

public sealed class ModpackRowViewModel : ObservableObject
{
    private string _status = "";
    private string _button = "";
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Meta { get; init; } = "";
    public string Size { get; init; } = "";
    public string Status { get => _status; set => Set(ref _status, value); }
    public string ButtonText { get => _button; set => Set(ref _button, value); }
    public bool Installed { get; set; }
    public ICommand? Command { get; init; }
}

public sealed class AboutViewModel : PageViewModel
{
    private readonly MainViewModel _main;
    private bool _mockMac;
    public override string NavTitle => "关于";
    public string Version => PlatformInfo.AppVersion;
    public string Build => _mockMac ? $"{PlatformInfo.AppVersion} · macOS arm64" : PlatformInfo.BuildLabel;
    public string OsText => _mockMac
        ? "macOS 15.1 · Apple Silicon"
        : PlatformInfo.IsMac ? $"macOS · {PlatformInfo.ArchLabel}" : $"{(PlatformInfo.IsWindows ? "Windows" : "Linux")} · {PlatformInfo.ArchLabel}";
    public string DataPath => _mockMac ? "~/Library/Application Support/FhmLauncher" : DataPaths.Root;
    public string GamePath => _mockMac ? "~/Library/Application Support/FhmLauncher/minecraft" : DataPaths.GameRoot;
    public string JavaPath => _mockMac ? "自动选择（Adoptium 21）" : string.IsNullOrWhiteSpace(_main.Settings.JavaPath) ? "自动选择" : _main.Settings.JavaPath;
    public string MemoryText => $"{_main.Settings.MemoryMb} MB · Minecraft {_main.Settings.McVersion}";
    public string McVersion => "Minecraft " + _main.Settings.McVersion + " · " + _main.Settings.Loader.ToUpperInvariant();
    public ICommand OpenDataCommand { get; }
    public ICommand OpenGameCommand { get; }
    public ICommand CopyDiagCommand { get; }
    public ICommand CheckUpdateCommand { get; }
    public ICommand OpenSiteCommand { get; }
    public ICommand OpenReleasesCommand { get; }
    public ICommand OpenCommunityCommand { get; }

    public AboutViewModel(MainViewModel main)
    {
        _main = main;
        OpenDataCommand = new RelayCommand(() => PlatformInfo.OpenPath(DataPaths.Root));
        OpenGameCommand = new RelayCommand(() => PlatformInfo.OpenPath(DataPaths.GameRoot));
        CopyDiagCommand = new RelayCommand(() => Ui.Copy(Diagnostics()));
        CheckUpdateCommand = new AsyncCommand(() => _main.CheckUpdateAsync(true));
        OpenSiteCommand = new RelayCommand(() => PlatformInfo.OpenUrl("https://ds.mcfhm.cn"));
        OpenReleasesCommand = new RelayCommand(() => PlatformInfo.OpenUrl(UpdateService.ReleasesPage));
        OpenCommunityCommand = new RelayCommand(() => PlatformInfo.OpenUrl("https://ss.mcfhm.cn"));
    }

    public void SetMockMac() => _mockMac = true;

    public string Diagnostics() 
    {
        var session = AuthService.Shared.LoadSaved();
        var system = _mockMac ? "macOS 15.1 / arm64" : $"{Environment.OSVersion.VersionString} / {PlatformInfo.ArchLabel}";
        var java = _mockMac ? "21 / 自动选择" : $"{_main.Settings.JavaMajor} / {_main.Settings.JavaPath}";
        var account = _mockMac ? $"{_main.AccountName}（Microsoft 正版）" : AuthService.Shared.Diagnostics(session);
        return string.Join(Environment.NewLine, new[]
        {
            $"繁花梦启动器 {PlatformInfo.AppVersion} (macOS)",
            $"构建: {Build}",
            $"系统: {system}",
            $"物理内存: {PlatformInfo.TotalPhysicalMb()} MB",
            $"Java: {java}",
            $"内存: {_main.Settings.MemoryMb} MB",
            $"服务器: {_main.Settings.McVersion} / {_main.Settings.Loader}",
            $"数据目录: {DataPath}",
            $"账户: {account}"
        });
    }

    public string DiagnosticsText => Diagnostics();

    public override Task RefreshAsync()
    {
        RaiseAll(nameof(JavaPath), nameof(MemoryText), nameof(McVersion), nameof(Build), nameof(OsText),
            nameof(DataPath), nameof(GamePath), nameof(DiagnosticsText));
        return Task.CompletedTask;
    }
}
