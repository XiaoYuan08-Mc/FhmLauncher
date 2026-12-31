using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using FhmLauncher.Models;
using FhmLauncher.Services;
using FhmLauncher.Views;

namespace FhmLauncher;

public partial class MainWindow : Window
{
    // Windows 11 DWM 圆角（DWMWA_WINDOW_CORNER_PREFERENCE）
    private const int DwmWindowCornerPreference = 33;
    private const int CornerRound = 2;
    private const int CornerDoNotRound = 1;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);


    private readonly ApiClient _api;
    private readonly ModpackService _modpacks;
    private readonly Dictionary<string, UserControl> _views = new();

    private LauncherSettings _settings = new();
    private LauncherConfig _config = new();
    private ServerStatus _status = new();
    private DispatcherTimer _poll;
    private DispatcherTimer _toastTimer;
    private bool _noAnimation;
    private bool _refreshStarted;
    private bool _refreshInFlight;
    private bool _configLoaded;
    private DateTime _nextConfigRefreshUtc = DateTime.MinValue;
    private static readonly TimeSpan ConfigRefreshInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ConfigRetryInterval = TimeSpan.FromMinutes(1);
    private string _lastUpdatePrompt = "";
    private AnnouncementInfo _pendingAnnouncement;
    private string _pendingAnnouncementKey = "";
    private string _lastAnnouncementKey = "";
    private bool _announcementOpen;
    private DispatcherTimer _announcementTimer;
    private CancellationTokenSource _avatarCts;
    private string _avatarKey = "__init__";

    private static readonly (string Key, string Label)[] NavItems =
    {
        ("home", "主页"),
        ("profile", "个人主页"),
        ("changelog", "繁花更新日志"),
        ("appeal", "作弊封禁申诉"),
        ("settings", "设置"),
        ("about", "关于")
    };

    public MainWindow()
    {
        _api = new ApiClient(ApiClient.DefaultBaseUrl);
        _modpacks = new ModpackService(_api);
        InitializeComponent();
        TitleMeta.Text = $"v{App.AppVersion}";
        Loaded += OnLoaded;
        Closed += (_, _) => NotifyCenter.Message -= ShowToast;
        NotifyCenter.Message += ShowToast;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(180));
            ToastHost.BeginAnimation(OpacityProperty, fadeOut);
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _settings = SettingsStore.Load();
        RestoreAuthIdentity();
        _noAnimation = _settings.ReduceMotion;
        UiMotion.Enabled = !_settings.ReduceMotion;
        Topmost = _settings.AlwaysOnTop;
        RefreshAccountUi();
        // 空闲时把配置、Java、版本清单、natives 预热好，点启动只剩鉴权和拉起 java。
        LaunchPreload.Warmup(_api, _settings);
        LaunchProgress.Changed += OnLaunchStage;
        var stagePreview = Environment.GetEnvironmentVariable("FHM_STAGE");
        if (!string.IsNullOrWhiteSpace(stagePreview)) OnLaunchStage(stagePreview, false);

        if (!_noAnimation)
        {
            Opacity = 0;
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }

        BuildNav();
        if (_settings.AgreementAccepted || IsAutomationMode())
        {
            StartRefreshOnce();
            StartPolling();
            if (_settings.AgreementAccepted) ScheduleInitialLogin();
        }

        // exe 所在目录不可写时数据被放到 %AppData%，不说明的话玩家会以为存档和设置丢了。
        if (DataPaths.IsFallback && !IsAutomationMode())
        {
            Dispatcher.BeginInvoke(new Action(() =>
                NotifyCenter.Show("当前目录不可写，游戏数据已保存到 " + DataPaths.GameRoot)),
                DispatcherPriority.ApplicationIdle);
        }
    }

    /// <summary>用户刚同意启动协议：同步内存设置并继续进入正常流程。</summary>
    internal void ResumeAfterAgreement()
    {
        var saved = SettingsStore.Load();
        _settings.AgreementAccepted = true;
        if (!string.IsNullOrWhiteSpace(saved.AgreementAcceptedAt))
            _settings.AgreementAcceptedAt = saved.AgreementAcceptedAt;

        StartRefreshOnce();
        StartPolling();
        ScheduleInitialLogin();
    }

    private bool _loginPromptScheduled;
    private void ScheduleInitialLogin()
    {
        if (_loginPromptScheduled || IsAutomationMode()) return;
        if (Environment.GetEnvironmentVariable("FHM_NO_LOGIN") == "1") return;
        if (MicrosoftAuthService.LoadSaved() != null) return;
        _loginPromptScheduled = true;
        Dispatcher.BeginInvoke(new Action(PromptLogin), DispatcherPriority.ApplicationIdle);
    }

    internal static bool IsAutomationMode()
    {
        var names = new[]
        {
            "FHM_SHOT", "FHM_SHOT_LOGIN", "FHM_SHOT_DIALOG", "FHM_TEST_POPUP",
            "FHM_TEST_COORDINATOR", "FHM_TEST_INSTALL", "FHM_TEST_LAUNCH",
            "FHM_TEST_MSDEVICE", "FHM_TEST_CERT", "FHM_TEST_AGREEMENT", "FHM_TEST_MODPACK"
        };
        foreach (var name in names)
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name))) return true;
        return Environment.GetCommandLineArgs().Any(arg => arg is "--appeal-layout-test" or "--ui-audit");
    }

    private void PromptLogin()
    {
        if (MicrosoftAuthService.LoadSaved() != null) return;
        var session = MicrosoftLoginWindow.Login(this);
        if (session == null) return;

        var settings = SettingsStore.Load();
        settings.AccountType = "msa";
        settings.AccountName = session.Name;
        settings.AccountUuid = session.Uuid;
        settings.AccountXuid = session.Xuid;
        SettingsStore.Save(settings);
        _settings = settings;

        NotifyCenter.Show($"已登录 Microsoft 账户：{session.Name}");
        OnAuthChanged();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyWindowCorners(WindowState);
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        ApplyWindowCorners(WindowState);
    }

    /// <summary>Windows 11 上用 DWM 给无边框窗口加系统圆角；最大化时保持直角。</summary>
    private void ApplyWindowCorners(WindowState state)
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            var pref = state == WindowState.Maximized ? CornerDoNotRound : CornerRound;
            DwmSetWindowAttribute(hwnd, DwmWindowCornerPreference, ref pref, sizeof(int));
        }
        catch
        {
            // 非 Win11 或 dwmapi 不可用时静默忽略
        }
    }

    private void BuildNav()
    {
        NavPanel.Children.Clear();
        foreach (var (key, label) in NavItems)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var icon = BuildIcon(key);
            Grid.SetColumn(icon, 0);
            grid.Children.Add(icon);

            var labelBlock = new TextBlock
            {
                Text = label,
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 15,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            labelBlock.SetBinding(TextBlock.ForegroundProperty, AncestorBrush("Foreground", typeof(Button)));
            labelBlock.SetBinding(TextBlock.FontWeightProperty, AncestorBrush("FontWeight", typeof(Button)));
            Grid.SetColumn(labelBlock, 1);
            grid.Children.Add(labelBlock);

            var button = new Button
            {
                Tag = key,
                Content = grid,
                Style = (Style)FindResource("NavBtn"),
                Margin = new Thickness(0, 1, 0, 1)
            };
            System.Windows.Automation.AutomationProperties.SetName(button, label);
            button.Click += NavButton_Click;
            NavPanel.Children.Add(button);
        }
        SetView("home");
    }

    private static System.Windows.Data.Binding AncestorBrush(string path, Type owner) =>
        new(path) { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, owner, 1) };

    /// <summary>导航图标：17×17 线框，颜色跟随按钮前景色，避免位图图标在不同状态下发灰。</summary>
    private FrameworkElement BuildIcon(string key)
    {
        var canvas = new Canvas { Width = 17, Height = 17, VerticalAlignment = VerticalAlignment.Center };
        // 原图标按 17px 画，等比放大到 ~19px，线条不糊
        canvas.LayoutTransform = new ScaleTransform(1.24, 1.24);

        FrameworkElement Stroke(Geometry data, double thickness = 1.4)
        {
            var path = new System.Windows.Shapes.Path
            {
                Data = data,
                StrokeThickness = thickness,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            path.SetBinding(Shape.StrokeProperty, AncestorBrush("Foreground", typeof(Button)));
            return path;
        }

        FrameworkElement EllipseShape(double x, double y, double size, double thickness)
        {
            var ellipse = new System.Windows.Shapes.Ellipse
            {
                Width = size, Height = size, StrokeThickness = thickness
            };
            Canvas.SetLeft(ellipse, x);
            Canvas.SetTop(ellipse, y);
            ellipse.SetBinding(Shape.StrokeProperty, AncestorBrush("Foreground", typeof(Button)));
            return ellipse;
        }

        switch (key)
        {
            case "home":
                canvas.Children.Add(Stroke(Geometry.Parse("M1.6,7.6 L8.5,1.6 L15.4,7.6")));
                canvas.Children.Add(Stroke(Geometry.Parse("M3.5,6.4 V15.2 H13.5 V6.4")));
                break;

            case "profile":
                canvas.Children.Add(EllipseShape(5.7, 1.6, 5.6, 1.3));
                canvas.Children.Add(Stroke(Geometry.Parse("M2.4,15.2 C2.4,11.6 5,9.6 8.5,9.6 C12,9.6 14.6,11.6 14.6,15.2")));
                break;

            case "changelog":
                canvas.Children.Add(Stroke(Geometry.Parse("M2.4,3.2 H14.6 M2.4,8.5 H14.6 M2.4,13.8 H10")));
                break;

            case "appeal":
                canvas.Children.Add(Stroke(Geometry.Parse("M3,2 H14 V12 H9 L5,16 V12 H3 Z")));
                canvas.Children.Add(Stroke(Geometry.Parse("M6,5 H11 M6,8 H10")));
                break;

            case "settings":
                canvas.Children.Add(Stroke(Geometry.Parse("M2,5.6 H15 M2,11.4 H15"), 1.3));
                canvas.Children.Add(EllipseShape(4.2, 3.9, 3.4, 1.3));
                canvas.Children.Add(EllipseShape(9.6, 9.7, 3.4, 1.3));
                break;

            default: // about
                canvas.Children.Add(EllipseShape(1.6, 1.6, 13.8, 1.25));
                var dot = new System.Windows.Shapes.Ellipse { Width = 1.8, Height = 1.8, Fill = Brushes.Transparent };
                dot.SetBinding(Shape.FillProperty, AncestorBrush("Foreground", typeof(Button)));
                Canvas.SetLeft(dot, 7.6);
                Canvas.SetTop(dot, 4.6);
                canvas.Children.Add(dot);
                canvas.Children.Add(Stroke(Geometry.Parse("M8.5,7.4 V12.4"), 1.25));
                break;
        }

        return canvas;
    }

    private void AccountCard_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (MicrosoftAuthService.LoadSaved() == null) PromptLogin();
        else SetView("profile");
    }

    private void AccountCard_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e) =>
        AccountCard.Background = (Brush)FindResource("HoverBg");

    private void AccountCard_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e) =>
        AccountCard.Background = Brushes.Transparent;

    private void NavButton_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        SetView((string)button.Tag);
    }

    public void OpenAppeals() => SetView("appeal");

    internal void VerifyAllPages()
    {
        _noAnimation = true;
        int cases = 0;
        var root = (Grid)Content;
        foreach (var theme in new[] { "light", "dark" }) {
            ThemeManager.Apply(theme); _views.Clear(); BuildNav();
            foreach (var (key, _) in NavItems) {
                SetView(key);
                var page = (FrameworkElement)ViewHost.Content;
                var sections = key == "settings" ? new[] { "launch", "download", "ui", "tools" } : new[] { "main" };
                foreach (var section in sections) {
                    if (page is SettingsView settings) settings.SelectAuditSection(section);
                    foreach (var size in new[] { new Size(980,640), new Size(1100,704), new Size(1440,900) }) {
                        root.Measure(size); root.Arrange(new Rect(size)); root.UpdateLayout();
                        if (page.ActualWidth <= 0 || page.ActualWidth > size.Width - 220 + 1) throw new InvalidOperationException("页面越过主内容边界：" + key);
                        var nav = NavPanel.Children.OfType<Button>().Single(button => (string)button.Tag == key);
                        if (nav.FocusVisualStyle == null || nav.Content is not Grid) throw new InvalidOperationException("导航缺少统一布局或键盘焦点：" + key);
                        cases++;
                        Console.WriteLine($"PASS {theme} {key}/{section} {size.Width}x{size.Height} content={page.ActualWidth:0}");
                    }
                }
            }
        }
        Console.WriteLine($"ALL PASS {cases} layout cases");
    }

    internal void VerifyAppealLayout()
    {
        _noAnimation = true;
        BuildNav();
        OpenAppeals();
        if (ViewHost.Content is not AppealView page) throw new InvalidOperationException("申诉未进入主窗口页面路由");
        var buttons = NavPanel.Children.OfType<Button>().ToArray();
        if (buttons.Length != 6 || buttons.Any(button => button.Content is not Grid)) throw new InvalidOperationException("导航项图标与文字布局不统一");
        if (buttons.Count(button => (string)button.Tag == "appeal") != 1) throw new InvalidOperationException("申诉导航数量错误");
        page.SeedLayoutCheck();
        var grid = (Grid)Content;
        foreach (var size in new[] { new Size(980, 640), new Size(1100, 704), new Size(1440, 900) }) {
            grid.Measure(size); grid.Arrange(new Rect(size)); grid.UpdateLayout();
            var input = (TextBox)page.FindName("Message");
            if (page.ActualWidth <= 0 || input.ActualWidth > page.ActualWidth + 1 || input.ActualHeight < 140)
                throw new InvalidOperationException("申诉表单尺寸或多行输入布局错误");
            input.ApplyTemplate();
            if (input.Template.FindName("PART_ContentHost", input) is ScrollViewer host && host.VerticalAlignment != VerticalAlignment.Top)
                throw new InvalidOperationException("多行输入没有顶部对齐");
            Console.WriteLine($"PASS 页面布局 {size.Width}x{size.Height}，内容宽 {page.ActualWidth:0}，多行框高 {input.ActualHeight:0}");
        }
        OpenAppeals();
        if (!ReferenceEquals(ViewHost.Content, page)) throw new InvalidOperationException("页面切换丢失表单实例");
        Console.WriteLine("PASS 正式页面路由、统一导航图标布局、页面实例缓存");
    }

    private void SetView(string key)
    {
        foreach (var child in NavPanel.Children)
        {
            if (child is Button b)
            {
                var active = (string)b.Tag == key;
                AnimateNavBackground(b, active);
                b.Foreground = active ? (Brush)FindResource("PrimaryText") : (Brush)FindResource("Text2");
                b.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            }
        }
        ViewHost.Content = GetView(key);
        PageScroll.ScrollToTop();
        // 缓存页面在配置/状态刷新后可能已经过期；切回来时按当前数据重绑一次。
        if (ViewHost.Content is UserControl view) BindView(view);

        if (!_noAnimation && ViewHost.Content != null)
        {
            ViewHost.Opacity = 0;
            var tt = ViewHost.RenderTransform as TranslateTransform ?? new TranslateTransform();
            ViewHost.RenderTransform = tt;
            tt.Y = 10;
            ViewHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(210))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
            tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(230))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
    }

    /// <summary>导航选中底色渐变，避免切换时生硬跳色。</summary>
    private void AnimateNavBackground(Button button, bool active)
    {
        var to = active ? ((SolidColorBrush)FindResource("PrimarySoft")).Color : Colors.Transparent;
        var from = button.Background is SolidColorBrush current ? current.Color : Colors.Transparent;
        var brush = new SolidColorBrush(from);
        button.Background = brush;

        if (_noAnimation)
        {
            brush.Color = to;
            return;
        }

        brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(to, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    /// <summary>底部浮层提示：160ms 淡入 + 上浮，2.2s 后自动淡出。</summary>
    private void ShowToast(string text)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => ShowToast(text));
            return;
        }
        ToastText.Text = text;
        ToastHost.BeginAnimation(OpacityProperty, null);
        ToastOffset.BeginAnimation(TranslateTransform.YProperty, null);
        ToastHost.Opacity = 1;
        ToastOffset.Y = 0;
        ToastHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        ToastOffset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(170))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private UserControl GetView(string key)
    {
        if (_views.TryGetValue(key, out var existing)) return existing;
        UserControl view = key switch
        {
            "appeal" => new AppealView(),
            "profile" => new ProfileView(),
            "changelog" => new ChangelogView(),
            "settings" => new SettingsView(_modpacks),
            "about" => new AboutView(),
            _ => new HomeView()
        };
        if (view is AppealView av) av.LoginRequested += () => SetView("profile");
        if (view is HomeView hv) hv.AuthChanged += OnAuthChanged;
        if (view is ProfileView pv) pv.AuthChanged += OnAuthChanged;
        if (view is SettingsView sv) sv.SettingsChanged += OnSettingsChanged;
        if (view is ChangelogView cv) cv.RefreshRequested += RefreshConfigAsync;
        _views[key] = view;
        return view;
    }

    /// <summary>设置页改动玩家名/版本后：刷新侧栏，并让个人页按最新数据重绑。</summary>
    private void OnSettingsChanged()
    {
        _noAnimation = _settings.ReduceMotion;
        UiMotion.Enabled = !_settings.ReduceMotion;
        Topmost = _settings.AlwaysOnTop;
        RefreshAccountUi();
        if (_views.TryGetValue("profile", out var pv)) BindView(pv);
        if (_views.TryGetValue("home", out var hv)) BindView(hv);
        if (_views.TryGetValue("settings", out var sv)) BindView(sv);
    }

    /// <summary>正版登录/退出后：刷新侧栏、账号卡，并让已创建的页面都重绑。</summary>
    private void OnAuthChanged()
    {
        RefreshAccountUi();
        foreach (var view in _views.Values) BindView(view);
    }

    /// <summary>侧栏账号块：Microsoft 账户名、登录状态与皮肤头像。</summary>
    private void RefreshAccountUi()
    {
        var latest = SettingsStore.Load();
        var auth = MicrosoftAuthService.LoadSaved();
        var signedIn = auth != null && !string.IsNullOrWhiteSpace(auth.Name);
        _settings.AccountType = "msa";
        _settings.AccountName = signedIn ? auth.Name : "";
        _settings.AccountUuid = signedIn ? auth.Uuid : "";
        _settings.AccountXuid = signedIn ? auth.Xuid : "";
        _settings.GameVersion = latest.GameVersion;
        _settings.McVersion = latest.McVersion;
        _settings.Loader = latest.Loader;
        _settings.LoaderVersion = latest.LoaderVersion;

        var name = signedIn ? auth.Name : "未登录";
        if (signedIn)
        {
            AccountName.Text = name;
            SidebarAvatar.Text = name[..1].ToUpperInvariant();
        }
        else
        {
            AccountName.Text = "点击登录";
            SidebarAvatar.Text = "?";
        }
        AccountStatusDot.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        AccountCard.ToolTip = signedIn ? "Microsoft 账户 · 已登录" : "点击登录 Microsoft 账户";
        _ = RefreshSidebarAvatarAsync(auth, signedIn, name);
    }

    private async Task RefreshSidebarAvatarAsync(MicrosoftAuthService.AuthSession auth, bool signedIn, string name)
    {
        var key = signedIn ? auth.Uuid + "|" + auth.SkinUrl : "";
        if (key == _avatarKey) return;
        _avatarKey = key;
        _avatarCts?.Cancel();
        var cts = new CancellationTokenSource();
        _avatarCts = cts;

        SidebarAvatarImage.Source = null;
        SidebarAvatarImage.Visibility = Visibility.Collapsed;
        SidebarAvatar.Visibility = Visibility.Visible;
        SidebarAvatar.Text = signedIn ? name[..1].ToUpperInvariant() : "?";

        if (!signedIn || string.IsNullOrWhiteSpace(auth.SkinUrl) || string.IsNullOrWhiteSpace(auth.Uuid)) return;
        var set = await SkinService.LoadAsync(auth.SkinUrl, auth.Uuid);
        if (cts.IsCancellationRequested || _avatarKey != key) return;
        if (set == null)
        {
            _avatarKey = "";
            return;
        }
        SidebarAvatarImage.Source = set.Avatar;
        SidebarAvatarImage.Visibility = Visibility.Visible;
        SidebarAvatar.Visibility = Visibility.Collapsed;
    }

    /// <summary>启动时核对本地 Microsoft 令牌；没有令牌就进入未登录状态，不使用离线账号。</summary>
    private void RestoreAuthIdentity()
    {
        var session = MicrosoftAuthService.LoadSaved();
        _settings.AccountType = "msa";
        if (session == null)
        {
            _settings.AccountName = "";
            _settings.AccountUuid = "";
            _settings.AccountXuid = "0";
            SettingsStore.Save(_settings);
            return;
        }
        _settings.AccountName = session.Name;
        _settings.AccountUuid = session.Uuid;
        _settings.AccountXuid = session.Xuid;
        SettingsStore.Save(_settings);
    }

    private void BindView(UserControl view)
    {
        switch (view)
        {
            case HomeView v: v.Bind(_config, _status, _settings); break;
            case ProfileView v: v.Bind(_config, _status, _settings); break;
            case ChangelogView v: v.Bind(_config, _status, _settings); break;
            case SettingsView v: v.Bind(_config, _status, _settings); break;
            case AboutView v: v.Bind(_config, _status, _settings); break;
            case AppealView v: v.UpdateAccount(); break;
        }
    }

    private void StartRefreshOnce()
    {
        if (_refreshStarted) return;
        _refreshStarted = true;
        _ = RefreshAsync();
    }

    private void StartPolling()
    {
        if (_poll != null) return;
        _poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _poll.Tick += async (_, _) => await RefreshStatusAsync();
        _poll.Start();
    }

    private async Task RefreshAsync()
    {
        if (_refreshInFlight) return;
        _refreshInFlight = true;
        try
        {
            await RefreshCoreAsync();
        }
        catch (Exception ex)
        {
            // 单次刷新失败不能让后台任务静默炸掉；保留上一份配置/状态即可。
            try
            {
                Directory.CreateDirectory(DataPaths.Logs);
                File.AppendAllText(System.IO.Path.Combine(DataPaths.Logs, "refresh-error.log"),
                    $"{DateTime.Now:s} {ex}{Environment.NewLine}");
            }
            catch { }
        }
        finally
        {
            _refreshInFlight = false;
        }
    }

    private async Task RefreshCoreAsync()
    {
        // 离线预览：抓图 / 无网络环境自检时用固定示例数据，不影响正常联网流程。
        if (Environment.GetEnvironmentVariable("FHM_MOCK") == "1")
        {
            _config = new LauncherConfig
            {
                ServerName = "繁花梦服务器",
                ServerAddress = "mcfhm.cn",
                Address = "114.97.245.25"
            };
            _status = new ServerStatus
            {
                Online = true,
                Host = "114.97.245.25",
                Port = 25565,
                Version = "26.3",
                PlayersOnline = 12,
                PlayersMax = 50,
                LatencyMs = 24,
                PlaytimeTotalSeconds = 3 * 3600 + 12 * 60,
                Source = "plugin"
            };
            _configLoaded = true;
            _nextConfigRefreshUtc = DateTime.UtcNow + ConfigRefreshInterval;
            PushToCurrent();
            return;
        }

        Exception configError = null;
        Exception statusError = null;
        var configTask = _api.GetConfigAsync();
        var statusTask = _api.GetStatusAsync();

        // 配置和状态互不依赖：某个接口失败时保留另一个的结果和上一次的数据，
        // 不要因为 /api/status 短暂故障把公告、整合包清单和更新信息一起丢掉。
        try
        {
            _config = await configTask;
            _configLoaded = true;
            _nextConfigRefreshUtc = DateTime.UtcNow + ConfigRefreshInterval;
        }
        catch (Exception ex)
        {
            configError = ex;
            _configLoaded = false;
            _nextConfigRefreshUtc = DateTime.UtcNow + ConfigRetryInterval;
        }

        try { _status = await statusTask; }
        catch (Exception ex) { statusError = ex; }

        if (configError != null || statusError != null)
        {
            try
            {
                Directory.CreateDirectory(DataPaths.Logs);
                File.AppendAllText(System.IO.Path.Combine(DataPaths.Logs, "net-error.log"),
                    $"{DateTime.Now:s} config={configError} status={statusError}{Environment.NewLine}");
            }
            catch { /* 日志写入失败忽略 */ }
        }
        PushToCurrent();
        CheckUpdate();
        ScheduleAnnouncementCheck();
        try
        {
            Directory.CreateDirectory(DataPaths.Logs);
            File.AppendAllText(System.IO.Path.Combine(DataPaths.Logs, "refresh.log"),
                $"{DateTime.Now:s} addr={_config.ServerAddress} online={_status.Online} players={_status.PlayersOnline} ver={_status.Version} latency={_status.LatencyMs}{Environment.NewLine}");
        }
        catch { /* 诊断日志写入失败忽略 */ }
    }

    /// <summary>手动刷新日志：重新请求配置，成功后让当前页面（通常是更新日志）重绑。</summary>
    private async Task RefreshConfigAsync()
    {
        // 状态轮询正在跑时等它结束，避免两个请求互相覆盖 _config / _status。
        for (var i = 0; i < 100 && _refreshInFlight; i++)
            await Task.Delay(100);
        if (_refreshInFlight)
        {
            NotifyCenter.Show("正在刷新，请稍候");
            return;
        }

        _refreshInFlight = true;
        try
        {
            _config = await _api.GetConfigAsync();
            _configLoaded = true;
            _nextConfigRefreshUtc = DateTime.UtcNow + ConfigRefreshInterval;
            PushToCurrent();
            CheckUpdate();
            ScheduleAnnouncementCheck();
            try
            {
                Directory.CreateDirectory(DataPaths.Logs);
                File.AppendAllText(System.IO.Path.Combine(DataPaths.Logs, "refresh.log"),
                    $"{DateTime.Now:s} manual-config changelog={_config.Changelog?.Count ?? 0}{Environment.NewLine}");
            }
            catch { }
            NotifyCenter.Show("更新日志已刷新");
        }
        catch (Exception ex)
        {
            _configLoaded = false;
            _nextConfigRefreshUtc = DateTime.UtcNow + ConfigRetryInterval;
            try
            {
                Directory.CreateDirectory(DataPaths.Logs);
                File.AppendAllText(System.IO.Path.Combine(DataPaths.Logs, "net-error.log"),
                    $"{DateTime.Now:s} manual-config={ex}{Environment.NewLine}");
            }
            catch { }
            NotifyCenter.Show("刷新失败：" + ex.Message);
        }
        finally
        {
            _refreshInFlight = false;
        }
    }

    private async Task RefreshStatusAsync()
    {
        if (_refreshInFlight) return;
        _refreshInFlight = true;
        try
        {
            Exception configError = null;
            if (!_configLoaded || DateTime.UtcNow >= _nextConfigRefreshUtc)
            {
                try
                {
                    _config = await _api.GetConfigAsync();
                    _configLoaded = true;
                    _nextConfigRefreshUtc = DateTime.UtcNow + ConfigRefreshInterval;
                    CheckUpdate();
                }
                catch (Exception ex)
                {
                    configError = ex;
                    _nextConfigRefreshUtc = DateTime.UtcNow + ConfigRetryInterval;
                }
            }

            _status = await _api.GetStatusAsync();
            PushToCurrent(statusOnly: true);
            ScheduleAnnouncementCheck();

            if (configError != null)
            {
                try
                {
                    Directory.CreateDirectory(DataPaths.Logs);
                    File.AppendAllText(System.IO.Path.Combine(DataPaths.Logs, "net-error.log"),
                        $"{DateTime.Now:s} poll-config={configError}{Environment.NewLine}");
                }
                catch { }
            }
        }
        catch { /* 轮询失败静默保留上一次状态 */ }
        finally
        {
            _refreshInFlight = false;
        }
    }

    /// <summary>只刷新当前可见视图，避免后台视图重复绑定重建控件。</summary>
    private void PushToCurrent(bool statusOnly = false)
    {
        // 状态轮询不重绑设置页：BindSettings 会重新扫 Java、重建版本下拉并重置控件，
        // 玩家停在设置页时每 20 秒被打断一次。
        if (!(statusOnly && ViewHost.Content is FhmLauncher.Views.SettingsView))
        {
            if (ViewHost.Content is UserControl view) BindView(view);
        }
        TitleMeta.Text = $"v{App.AppVersion}";
    }

    private void CheckUpdate()
    {
        if (IsAutomationMode()) return;

        var min = _config.MinLauncherVersion;
        var update = _config.Update;

        var belowMin = !string.IsNullOrWhiteSpace(min) && VersionCompare.IsLower(App.AppVersion, min);
        var hasNewer = !string.IsNullOrWhiteSpace(update.LatestVersion) &&
                       VersionCompare.IsLower(App.AppVersion, update.LatestVersion);

        if (!belowMin && !hasNewer) return;

        var force = belowMin || update.ForceUpdate;
        var promptKey = (belowMin ? min : update.LatestVersion) + "|" + force;
        if (promptKey == _lastUpdatePrompt) return;
        _lastUpdatePrompt = promptKey;

        if (!string.IsNullOrWhiteSpace(update.DownloadUrl) && UpdateService.CanSelfUpdate)
        {
            // 直接下载 exe 覆盖当前版本，不再跳浏览器；可选更新允许取消，强制更新只能退出。
            var window = new UpdateWindow(update, force) { Owner = this };
            window.ShowDialog();
            return;
        }

        var title = force ? "需要更新启动器" : "发现新版本";
        var body = belowMin
            ? $"当前版本 {App.AppVersion} 低于最低要求 {min}，请更新后再启动游戏。"
            : $"发现新版本 {update.LatestVersion}。"
              + (string.IsNullOrWhiteSpace(update.ReleaseNotes) ? "" : "\n" + update.ReleaseNotes);
        if (force) UiDialog.Warn(this, title, body + "\n\n服务端还没有配置 exe 更新直链，请联系管理员。");
        else UiDialog.Info(this, title, body + "\n\n服务端还没有配置 exe 更新直链，请联系管理员。");
    }

    /// <summary>服务端公告更新后检查是否需要弹窗；交给空闲时段，不打断本轮刷新。</summary>
    private void ScheduleAnnouncementCheck()
    {
        if (IsAutomationMode()) return;
        Dispatcher.BeginInvoke(new Action(TryShowAnnouncement), DispatcherPriority.ApplicationIdle);
    }

    /// <summary>取当前最新公告：状态接口优先；手动刷新配置后按 updatedAt 取较新的一份。</summary>
    private AnnouncementInfo ResolveAnnouncement()
    {
        var fromStatus = _status?.AnnouncementInfo;
        var fromConfig = _config?.Announcement is { Enabled: true } cfg && !string.IsNullOrWhiteSpace(cfg.Body)
            ? cfg
            : null;

        AnnouncementInfo ann;
        if (fromStatus != null && fromStatus.Enabled && !string.IsNullOrWhiteSpace(fromStatus.Body))
            ann = fromStatus;
        else
            ann = fromConfig;

        // 状态轮询带的是上一次配置，手动刷新后配置可能更新，按时间取较新的一份。
        if (fromStatus != null && fromConfig != null && fromStatus != fromConfig &&
            ParseAnnouncementTime(fromConfig.UpdatedAt) > ParseAnnouncementTime(fromStatus.UpdatedAt))
            ann = fromConfig;

        if (ann == null && !string.IsNullOrWhiteSpace(_status?.Announcement))
            ann = new AnnouncementInfo { Enabled = true, Title = "公告", Level = "info", Body = _status.Announcement };

        return ann != null && ann.Enabled && !string.IsNullOrWhiteSpace(ann.Body) ? ann : null;
    }

    private static DateTime ParseAnnouncementTime(string iso) =>
        DateTime.TryParse(iso, out var time) ? time.ToUniversalTime() : DateTime.MinValue;

    /// <summary>公告弹窗主流程：同一份公告确认过就不再打扰，其他对话框开着时排队等它关闭。</summary>
    private void TryShowAnnouncement()
    {
        if (IsAutomationMode()) return;

        var ann = ResolveAnnouncement();
        if (ann == null)
        {
            _pendingAnnouncement = null;
            _pendingAnnouncementKey = "";
            _announcementTimer?.Stop();
            return;
        }

        var key = AnnouncementGate.BuildKey(ann);
        if (key == _lastAnnouncementKey || AnnouncementGate.IsConfirmed(key))
        {
            _pendingAnnouncement = null;
            _pendingAnnouncementKey = "";
            return;
        }

        _pendingAnnouncement = ann;
        _pendingAnnouncementKey = key;

        // 弹窗已经开着时只更新待显示内容，关闭后会再检查一次。
        if (_announcementOpen) return;
        if (HasOpenDialog())
        {
            StartAnnouncementTimer();
            return;
        }
        ShowPendingAnnouncement();
    }

    private void ShowPendingAnnouncement()
    {
        if (_announcementOpen || _pendingAnnouncement == null) return;
        if (HasOpenDialog())
        {
            StartAnnouncementTimer();
            return;
        }

        var ann = _pendingAnnouncement;
        var key = _pendingAnnouncementKey;
        _pendingAnnouncement = null;
        _pendingAnnouncementKey = "";
        _announcementTimer?.Stop();

        _announcementOpen = true;
        try
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            var window = new AnnouncementWindow(ann) { Owner = this };
            window.ShowDialog();

            // 关闭和确认都算已读：同一份公告不再重复弹，主页公告栏仍可回看。
            _lastAnnouncementKey = key;
            AnnouncementGate.MarkConfirmed(key, ann);
        }
        catch (Exception ex)
        {
            try
            {
                Directory.CreateDirectory(DataPaths.Logs);
                File.AppendAllText(System.IO.Path.Combine(DataPaths.Logs, "announcement-error.log"),
                    $"{DateTime.Now:s} {ex}{Environment.NewLine}");
            }
            catch { /* 弹窗失败不能影响主流程 */ }
        }
        finally
        {
            _announcementOpen = false;
            // 弹窗期间服务端可能又下发了新公告。
            Dispatcher.BeginInvoke(new Action(TryShowAnnouncement), DispatcherPriority.ApplicationIdle);
        }
    }

    /// <summary>安装、更新、登录等窗口正开着时不抢焦点，等它关掉再弹公告。</summary>
    private bool HasOpenDialog()
    {
        foreach (Window window in Application.Current.Windows)
        {
            if (ReferenceEquals(window, this) || !window.IsVisible) continue;
            if (ReferenceEquals(window.Owner, this) || window.Owner == null) return true;
        }
        return false;
    }

    private void StartAnnouncementTimer()
    {
        if (_announcementTimer == null)
        {
            _announcementTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            _announcementTimer.Tick += (_, _) =>
            {
                if (_pendingAnnouncement == null)
                {
                    _announcementTimer.Stop();
                    return;
                }
                if (_announcementOpen || HasOpenDialog()) return;
                _announcementTimer.Stop();
                ShowPendingAnnouncement();
            };
        }
        if (!_announcementTimer.IsEnabled) _announcementTimer.Start();
    }

    private DispatcherTimer _launchTicker;
    private DispatcherTimer _launchHideTimer;
    private string _launchStage = "准备启动";

    /// <summary>启动阶段广播：侧栏显示转圈 + 当前阶段 + 已耗时；完成/进服后收成对勾。</summary>
    private void OnLaunchStage(string text, bool done)
    {
        Dispatcher.InvokeAsync(() =>
        {
            _launchHideTimer?.Stop();
            LaunchStatusPanel.Visibility = Visibility.Visible;
            _launchStage = text;
            LaunchStageText.Text = text;

            if (done)
            {
                LaunchSpin.BeginAnimation(RotateTransform.AngleProperty, null);
                LaunchSpinner.Visibility = Visibility.Collapsed;
                LaunchDoneMark.Visibility = Visibility.Visible;
                _launchTicker?.Stop();
                SetButtonBusy(false);
                _launchHideTimer ??= CreateLaunchHideTimer();
                _launchHideTimer.Interval = TimeSpan.FromSeconds(6);
                _launchHideTimer.Start();
                return;
            }

            LaunchDoneMark.Visibility = Visibility.Collapsed;
            if (UiMotion.Enabled)
            {
                LaunchSpinner.Visibility = Visibility.Visible;
                var spin = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.05))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                };
                LaunchSpin.BeginAnimation(RotateTransform.AngleProperty, spin);
            }
            else
            {
                LaunchSpinner.Visibility = Visibility.Collapsed;
            }

            _launchTicker ??= CreateLaunchTicker();
            _launchTicker.Start();
        });
    }

    private DispatcherTimer CreateLaunchTicker()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) =>
        {
            var seconds = LaunchProgress.ElapsedSeconds;
            if (seconds > 0) LaunchStageText.Text = $"{_launchStage} · {seconds}s";
        };
        return timer;
    }

    private DispatcherTimer CreateLaunchHideTimer()
    {
        var timer = new DispatcherTimer();
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            LaunchStatusPanel.Visibility = Visibility.Collapsed;
            LaunchDoneMark.Visibility = Visibility.Collapsed;
            LaunchStageText.Text = "准备启动";
        };
        return timer;
    }

    private async void SidebarLaunch_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.IsEnabled = false;
        SetButtonBusy(true);
        try
        {
            var launched = await LaunchCoordinator.LaunchAsync(this, _api, _settings);
            if (launched)
            {
                OnAuthChanged();
                SidebarLaunchText.Text = "已启动";
                ShowToast($"{_settings.AccountName} 正在进入繁花梦 · {_settings.GameVersion}");
                await Task.Delay(1600);
            }
        }
        catch (Exception ex)
        {
            UiDialog.Warn(this, "启动失败", ex.Message);
        }
        finally
        {
            SidebarLaunchText.Text = "启动游戏";
            SetButtonBusy(false);
            button.IsEnabled = true;
        }
    }

    /// <summary>按钮内的小转圈：启动期间持续旋转，结束后收回。</summary>
    private void SetButtonBusy(bool busy)
    {
        if (busy && UiMotion.Enabled)
        {
            BtnSpinner.Visibility = Visibility.Visible;
            var spin = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.95))
            {
                RepeatBehavior = RepeatBehavior.Forever
            };
            BtnSpin.BeginAnimation(RotateTransform.AngleProperty, spin);
        }
        else
        {
            BtnSpin.BeginAnimation(RotateTransform.AngleProperty, null);
            BtnSpinner.Visibility = Visibility.Collapsed;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    /// <summary>自检用：把五个页面依次离屏渲染成 PNG，便于比对设计稿。</summary>
    internal void CaptureShots(string dir)
    {
        Directory.CreateDirectory(dir);
        _noAnimation = true;
        foreach (var (key, _) in NavItems)
        {
            SetView(key);
            UpdateLayout();
            Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
            if (key == "profile") PumpFor(2500);

            var target = (FrameworkElement)Content;
            var w = (int)Math.Ceiling(ActualWidth);
            var h = (int)Math.Ceiling(ActualHeight);
            var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(target);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(System.IO.Path.Combine(dir, key + ".png"));
            encoder.Save(fs);
        }
    }

    /// <summary>自检截图时让 UI 线程继续跑消息，等待头像/皮肤/披风的异步加载完成。</summary>
    private static void PumpFor(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}


