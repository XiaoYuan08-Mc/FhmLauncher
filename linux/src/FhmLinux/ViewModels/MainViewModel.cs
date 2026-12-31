using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using FhmLinux.Models;
using FhmLinux.Services;

namespace FhmLinux.ViewModels;

public sealed class MainViewModel : ObservableObject, IUiHost
{
    public LauncherSettings Settings { get; }
    public ApiClient Api { get; }
    public ModpackService Packs { get; }
    public LaunchCoordinator Coordinator { get; }

    public HomeViewModel Home { get; }
    public ProfileViewModel Profile { get; }
    public SettingsViewModel SettingsPage { get; }
    public ChangelogViewModel Changelog { get; }
    public AboutViewModel About { get; }
    public AppealPageViewModel Appeal { get; }
    public IReadOnlyList<PageViewModel> Pages { get; }

    public Window? Window { get; set; }

    private PageViewModel _currentPage;
    private int _selectedIndex;
    private string _accountName = "未登录";
    private string _accountSubtitle = "登录 Microsoft 账户";
    private string _avatarPath = "";
    private bool _hasAvatar;
    private DialogViewModel? _dialog;
    private string _toastText = "";
    private bool _hasToast;
    private bool _isUpdateVisible;
    private string _updateText = "";
    private bool _launchBlocked;

    private LauncherConfig? _config;
    private DateTime _configAt;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _statusTimer;
    private bool _refreshing;

    public MainViewModel(LauncherSettings settings)
    {
        Settings = settings;
        Api = new ApiClient();
        Packs = new ModpackService();
        Coordinator = new LaunchCoordinator(Api, Packs, settings);

        Home = new HomeViewModel(Api, this);
        Profile = new ProfileViewModel(this, Api);
        SettingsPage = new SettingsViewModel(this, settings);
        Changelog = new ChangelogViewModel(this);
        About = new AboutViewModel(this);
        Appeal = new AppealPageViewModel(this);
        Pages = new PageViewModel[] { Home, Profile, Changelog, SettingsPage, About, Appeal };
        _currentPage = Home;

        SelectPageCommand = new RelayCommand<int?>(i => SelectedIndex = i ?? 0);
        AppealCommand = new RelayCommand(() => SelectedIndex = 5);
        UpdateCommand = new AsyncCommand(() => CheckUpdateAsync(true));
        OpenAnnouncementCommand = new RelayCommand(() => { });
        _ = SettingsPage.RefreshAsync();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.8) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); HasToast = false; };

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _statusTimer.Tick += async (_, _) => await RefreshStatusSafeAsync();

        RefreshSidebarAccount();
    }

    public ICommand SelectPageCommand { get; }
    public ICommand UpdateCommand { get; }
    public ICommand AppealCommand { get; }
    public ICommand OpenAnnouncementCommand { get; }

    public PageViewModel CurrentPage
    {
        get => _currentPage;
        private set => Set(ref _currentPage, value);
    }

    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            var index = Math.Clamp(value, 0, Pages.Count - 1);
            if (!Set(ref _selectedIndex, index)) return;
            CurrentPage = Pages[index];
            RaiseAll(nameof(IsHomeSelected), nameof(IsProfileSelected), nameof(IsChangelogSelected),
                nameof(IsSettingsSelected), nameof(IsAboutSelected), nameof(IsAppealSelected));
            if (!IsMockMode) _ = RefreshPageSafeAsync(Pages[index]);
        }
    }

    private async Task RefreshPageSafeAsync(PageViewModel page)
    {
        try { await page.RefreshAsync(); }
        catch (Exception error) { Toast("页面刷新失败，请稍后重试：" + error.Message); }
    }

    public bool IsHomeSelected => SelectedIndex == 0;
    public bool IsProfileSelected => SelectedIndex == 1;
    public bool IsChangelogSelected => SelectedIndex == 2;
    public bool IsSettingsSelected => SelectedIndex == 3;
    public bool IsAboutSelected => SelectedIndex == 4;
    public bool IsAppealSelected => SelectedIndex == 5;

    public string AccountName { get => _accountName; private set => Set(ref _accountName, value); }
    public string AccountSubtitle { get => _accountSubtitle; private set => Set(ref _accountSubtitle, value); }
    public string AvatarPath { get => _avatarPath; private set => Set(ref _avatarPath, value); }
    public bool HasAvatar { get => _hasAvatar; private set => Set(ref _hasAvatar, value); }

    public DialogViewModel? Dialog
    {
        get => _dialog;
        private set
        {
            if (!Set(ref _dialog, value)) return;
            Raise(nameof(HasDialog));
        }
    }

    public bool HasDialog => Dialog != null;

    public string ToastText { get => _toastText; private set => Set(ref _toastText, value); }
    public bool HasToast { get => _hasToast; private set => Set(ref _hasToast, value); }

    public bool IsUpdateVisible { get => _isUpdateVisible; private set => Set(ref _isUpdateVisible, value); }
    public string UpdateText { get => _updateText; private set => Set(ref _updateText, value); }
    public bool IsLaunchBlocked { get => _launchBlocked; private set => Set(ref _launchBlocked, value); }
    public string VersionLabel => "v" + PlatformInfo.AppVersion + " · Linux";
    public bool IsMockMode { get; private set; }
    public string DataHint => DataPaths.Root;

    public async Task InitializeAsync()
    {
        ApplyTheme(Settings.Theme);
        var session = AuthService.Shared.LoadSaved();
        Profile.SetSession(session);
        RefreshSidebarAccount();

        try
        {
            var cfg = await GetConfigAsync(true);
            var gate = new UpdateService().EvaluateGate(cfg);
            IsLaunchBlocked = gate.Blocked;
            if (gate.Blocked)
            {
                var dialog = new MessageDialogViewModel
                {
                    Title = "需要更新启动器",
                    Subtitle = $"当前版本 {PlatformInfo.AppVersion} 低于服务器要求的 {gate.Required}。",
                    Body = "请下载新的 Linux 安装包后再启动游戏。旧版本已停止提供进服校验。",
                    Glyph = "!",
                    PrimaryText = "前往下载",
                    SecondaryText = "退出",
                    ShowClose = false,
                    LinkText = "打开发布页",
                    LinkUrl = UpdateService.ReleasesPage
                };
                var choice = await ShowDialogAsync(dialog);
                if (choice == 1) PlatformInfo.OpenUrl(gate.DownloadUrl);
                else Shutdown();
            }

            await Home.RefreshAsync();
            try { Home.SetRoute(await EndpointSelector.GetAsync()); } catch { }
            await Profile.RefreshAsync();
            await Changelog.RefreshAsync();
            await SettingsPage.RefreshAsync();

            if (cfg.Announcement.HasBody)
            {
                var key = AnnouncementGate.BuildKey(cfg.Announcement);
                if (!AnnouncementGate.IsConfirmed(key))
                {
                    var dialog = new MessageDialogViewModel
                    {
                        Title = string.IsNullOrWhiteSpace(cfg.Announcement.Title) ? "服务器公告" : cfg.Announcement.Title,
                        Subtitle = "来自繁花梦服务器",
                        Body = cfg.Announcement.Body,
                        Glyph = "!",
                        Badge = cfg.Announcement.Level == "warn" ? "重要" : null,
                        PrimaryText = "知道了",
                        LinkText = cfg.Announcement.HasLink ? cfg.Announcement.LinkText : null,
                        LinkUrl = cfg.Announcement.LinkUrl,
                        ScrollBody = cfg.Announcement.Body.Length > 260
                    };
                    await ShowDialogAsync(dialog);
                    AnnouncementGate.MarkConfirmed(key, cfg.Announcement);
                }
            }

            await CheckUpdateAsync(false, cfg);
        }
        catch (Exception ex)
        {
            Toast("初始化遇到问题：" + ex.Message);
        }
        finally
        {
            _statusTimer.Start();
        }
    }

    public async Task<LauncherConfig> GetConfigAsync(bool force = false)
    {
        if (!force && _config != null && DateTime.Now - _configAt < TimeSpan.FromMinutes(2)) return _config;
        try
        {
            var cfg = await Api.GetConfigAsync();
            if (string.IsNullOrWhiteSpace(cfg.ServerName)) cfg.ServerName = "繁花梦";
            if (string.IsNullOrWhiteSpace(cfg.ServerAddress)) cfg.ServerAddress = "mcfhm.cn";
            _config = cfg;
            _configAt = DateTime.Now;
            try
            {
                Directory.CreateDirectory(DataPaths.Config);
                await File.WriteAllTextAsync(Path.Combine(DataPaths.Config, "config-cache.json"),
                    System.Text.Json.JsonSerializer.Serialize(cfg, JsonOptions.Indented));
            }
            catch { }
            return cfg;
        }
        catch
        {
            if (_config != null) return _config;
            try
            {
                var path = Path.Combine(DataPaths.Config, "config-cache.json");
                if (File.Exists(path))
                {
                    var cached = System.Text.Json.JsonSerializer.Deserialize<LauncherConfig>(await File.ReadAllTextAsync(path));
                    if (cached != null) { _config = cached; _configAt = DateTime.Now; return cached; }
                }
            }
            catch { }
            _config = new LauncherConfig { ServerName = "繁花梦", ServerAddress = "mcfhm.cn" };
            _configAt = DateTime.Now;
            return _config;
        }
    }

    public async Task<bool> EnsureCanLaunchAsync()
    {
        var cfg = await GetConfigAsync();
        var gate = new UpdateService().EvaluateGate(cfg);
        if (!gate.Blocked) return true;
        IsLaunchBlocked = true;
        var dialog = new MessageDialogViewModel
        {
            Title = "需要更新启动器",
            Subtitle = $"当前版本 {PlatformInfo.AppVersion} 低于服务器要求的 {gate.Required}。",
            Body = "请下载新的 Linux 安装包后再启动游戏。",
            Glyph = "!",
            PrimaryText = "前往下载",
            SecondaryText = "取消",
            LinkText = "打开发布页",
            LinkUrl = UpdateService.ReleasesPage
        };
        if (await ShowDialogAsync(dialog) == 1) PlatformInfo.OpenUrl(gate.DownloadUrl);
        return false;
    }

    public async Task LoginAsync()
    {
        var session = await Coordinator.LoginAsync();
        if (session == null) return;
        Profile.SetSession(session);
        RefreshSidebarAccount();
        await Profile.RefreshAsync();
    }

    public async Task LogoutAsync()
    {
        if (!await Ui.ConfirmAsync("退出登录", "退出后需要重新登录 Microsoft 账户才能进入服务器。存档与设置会保留。", "退出登录", "取消")) return;
        AuthService.Shared.Logout();
        Profile.SetSession(null);
        RefreshSidebarAccount();
        Toast("已退出登录");
    }

    public async Task InstallPackWithUiAsync(ModpackInfo pack)
    {
        var dialog = new ProgressDialogViewModel
        {
            Title = "安装整合包",
            Subtitle = $"{pack.Name} {pack.Version} · Minecraft {pack.McVersion}",
            Stage = "连接下载源…"
        };
        using var cts = new CancellationTokenSource();
        dialog.CancelRequested += () => cts.Cancel();
        var dialogTask = ShowDialogAsync(dialog);
        try
        {
            var progress = new Progress<GameInstallProgress>(p => dialog.Report(p));
            var version = await Packs.InstallAsync(pack, progress, cts.Token);
            dialog.Close(1);
            await dialogTask;
            Toast($"{pack.Name} 已安装");
            await Home.RefreshAsync();
            await SettingsPage.RefreshAsync();
        }
        catch (OperationCanceledException)
        {
            dialog.Close(0);
            await dialogTask;
            Toast("已取消安装");
        }
        catch (Exception ex)
        {
            dialog.Close(0);
            await dialogTask;
            await ShowErrorAsync("安装失败", ex.Message);
        }
    }

    public async Task CheckUpdateAsync(bool manual, LauncherConfig? config = null)
    {
        var cfg = config ?? await GetConfigAsync();
        var service = new UpdateService();
        var result = service.Check(cfg);
        if (!result.HasUpdate)
        {
            IsUpdateVisible = false;
            if (manual) Toast("已经是最新版本");
            return;
        }
        UpdateText = $"发现新版本 v{result.Latest}";
        IsUpdateVisible = true;
        if (!manual && !result.Forced)
        {
            Toast("发现新版本 v" + result.Latest);
            return;
        }
        await service.ShowManualUpdateAsync(result);
    }

    public async Task ShowErrorAsync(string title, string message)
    {
        await ShowDialogAsync(new MessageDialogViewModel
        {
            Title = title,
            Body = message,
            Glyph = "!",
            PrimaryText = "知道了",
            ShowClose = false
        });
    }

    public void OpenSettings(string section)
    {
        SelectedIndex = 3;
        SettingsPage.SetSection(section);
    }

    public void ApplyTheme(string theme)
    {
        if (Application.Current == null) return;
        Application.Current.RequestedThemeVariant = theme switch
        {
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
    }

    public void RefreshSidebarAccount()
    {
        if (IsMockMode) return;
        var session = AuthService.Shared.LoadSaved();
        if (session?.IsLoggedIn == true)
        {
            AccountName = session.Name;
            AccountSubtitle = "Microsoft 正版";
            var skin = AuthService.SkinCachePath(session.Uuid);
            AvatarPath = skin;
            HasAvatar = File.Exists(skin);
        }
        else
        {
            AccountName = "未登录";
            AccountSubtitle = "登录 Microsoft 账户";
            AvatarPath = "";
            HasAvatar = false;
        }
        var nextName = session?.Name ?? "";
        var nextUuid = session?.Uuid ?? "";
        if (Settings.AccountName != nextName || Settings.AccountUuid != nextUuid) {
            Settings.AccountName = nextName; Settings.AccountUuid = nextUuid;
            SettingsStore.Save(Settings);
        }
        Profile.SetSession(session);
        SettingsPage.NotifyIdentityChanged();
        Appeal.UpdateAccount();
    }

    // ---------------- IUiHost ----------------

    public Task<int> ShowDialogAsync(DialogViewModel dialog)
    {
        var tcs = new TaskCompletionSource<int>();
        void Handler(int result)
        {
            dialog.CloseRequested -= Handler;
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(Dialog, dialog)) Dialog = null;
                tcs.TrySetResult(result);
            });
        }
        dialog.CloseRequested += Handler;
        Dialog = dialog;
        return tcs.Task;
    }

    public void Toast(string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ToastText = message;
            HasToast = true;
            _toastTimer.Stop();
            _toastTimer.Start();
        });
    }

    public void Shutdown()
    {
        if (Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
    }

    public async Task<string?> PickJavaExecutableAsync()
    {
        if (Window?.StorageProvider == null) return null;
        var files = await Window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择 Java 可执行文件",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Java 可执行文件") { Patterns = new[] { "java" } },
                new FilePickerFileType("所有文件") { Patterns = new[] { "*" } }
            }
        });
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    public void RefreshAccountUi() => RefreshSidebarAccount();
    public void RefreshStatusUi() => _ = RefreshStatusSafeAsync();

    public void SetAlwaysOnTop(bool topmost)
    {
        if (Window != null) Window.Topmost = topmost;
    }

    private async Task RefreshStatusSafeAsync()
    {
        if (IsMockMode || _refreshing) return;
        _refreshing = true;
        try { await Home.RefreshAsync(); }
        catch { }
        finally { _refreshing = false; }
    }

    // ---------------- 截图/演示数据 ----------------

    public void ApplyMock()
    {
        IsMockMode = true;
        Settings.LastLaunchAt = DateTime.Now.AddHours(-2).ToString("o");
        Settings.AccountName = "XiaoYuan";
        Settings.JavaMajor = 21;
        Settings.JavaPath = "";
        About.SetMockLinux();
        ApplyTheme(Environment.GetEnvironmentVariable("FHM_MOCK_THEME") is { Length: > 0 } mockTheme ? mockTheme : "light");
        var cfg = new LauncherConfig
        {
            ServerName = "繁花梦",
            ServerAddress = "mcfhm.cn",
            MinLauncherVersion = "1.4.0",
            Announcement = new AnnouncementInfo
            {
                Enabled = true,
                Title = "繁花梦 1.4.0 已上线",
                Level = "info",
                Body = "五端统一完成：Windows、Android、iOS、macOS 与 Linux 共用同一套账号、线路与封禁策略。首次进入请预留约 40 分钟下载整合包。",
                LinkText = "查看更新日志",
                LinkUrl = "https://ds.mcfhm.cn"
            },
            Modpacks = new ModpackManifest
            {
                Default = "fanhua",
                List =
                {
                    new ModpackInfo
                    {
                        Id = "fanhua", Name = "繁花梦整合包", McVersion = "26.3", Loader = "fabric", LoaderVersion = "0.17.3",
                        Version = "1.0.0", SizeBytes = 44564480, Recommended = true
                    }
                }
            }
        };

        var status = new ServerStatus
        {
            Online = true,
            Version = "26.3",
            PlayersOnline = 12,
            PlayersMax = 30,
            LatencyMs = 46,
            PlaytimeTotalSeconds = 5280,
            Worlds =
            {
                new WorldStatus { Name = "world", Environment = "overworld", Players = 9, Day = 318, Time = "清晨", Weather = "晴", Difficulty = "困难" },
                new WorldStatus { Name = "world_nether", Environment = "nether", Players = 2, Day = 318, Time = "夜晚", Weather = "—", Difficulty = "困难" },
                new WorldStatus { Name = "world_the_end", Environment = "the_end", Players = 1, Day = 318, Time = "—", Weather = "—", Difficulty = "困难" }
            }
        };

        var session = new AuthSession
        {
            Name = "XiaoYuan",
            Uuid = "7c1f0e2d9a4b4f6c8d3e5a1b2c3d4e5f",
            Xuid = "2535400000000000",
            McAccessToken = "mock",
            RefreshToken = "mock",
            SkinVariant = "classic",
            Capes = { new CapeInfo { Id = "mock-cape", Name = "繁花梦 · 2026", Url = "", Active = true } }
        };

        var stats = new PlayerStats
        {
            Found = true, Name = "XiaoYuan", Online = true, PlaytimeSeconds = 88200,
            TodaySeconds = 5400, WeekSeconds = 23400, FirstPlayed = new DateTime(2025, 8, 16)
        };

        _config = cfg;
        _configAt = DateTime.Now;
        Home.ApplyMock(cfg, status);
        Profile.ApplyMock(session, stats);
        Changelog.LoadMock();
        SettingsPage.Reload();
        AccountName = session.Name;
        AccountSubtitle = "Microsoft 正版";
        AvatarPath = AuthService.SkinCachePath(session.Uuid);
        HasAvatar = File.Exists(AvatarPath);
        UpdateText = "发现新版本 v1.4.0";
        IsUpdateVisible = false;
    }
}
