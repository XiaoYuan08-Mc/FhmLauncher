using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FhmLauncher.Models;
using FhmLauncher.Services;
using FhmLauncher.Views;

namespace FhmLauncher;

public partial class App : Application
{
    /// <summary>启动器当前版本号，与服务端 minLauncherVersion / update.latestVersion 比对。</summary>
    public const string AppVersion = "1.4.2";

    private static Mutex _singleInstance;
    private static bool _ownsSingleInstance;

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
    private const int SwRestore = 9;

    /// <summary>第二个实例不弹阻塞对话框，直接把已有窗口叫到前面再退出。</summary>
    private static void ActivateExistingWindow()
    {
        var name = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "");
        if (string.IsNullOrWhiteSpace(name)) return;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                foreach (var process in System.Diagnostics.Process.GetProcessesByName(name))
                {
                    try
                    {
                        if (process.Id == Environment.ProcessId) continue;
                        var handle = process.MainWindowHandle;
                        if (handle == IntPtr.Zero) continue;
                        ShowWindow(handle, SwRestore);
                        SetForegroundWindow(handle);
                        return;
                    }
                    finally { process.Dispose(); }
                }
            }
            catch { /* 找不到或已退出都不影响第二个进程退出 */ }
            Thread.Sleep(200);
        }
    }

    public static new App Current => (App)Application.Current;

    public App()
    {
        // 未处理异常兜底。单文件发布下 UI 线程异常默认直接结束进程，玩家只看到闪退、
        // 连日志都没有。这里至少落一份 crash.log，首次异常弹窗后继续运行，连续崩溃则放行退出。
        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash("UI", args.Exception);
            if (Interlocked.Increment(ref _uiCrashCount) > 2)
            {
                args.Handled = false;
                return;
            }
            try
            {
                MessageBox.Show(
                    "启动器遇到了一个问题，已记录到日志：\n" + CrashLogPath +
                    "\n\n" + args.Exception.Message +
                    "\n\n如果界面显示不正常，请重启启动器。",
                    "繁花梦启动器", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch { /* 连弹窗都失败就只留日志 */ }
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            LogCrash("AppDomain", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash("Task", args.Exception);
            args.SetObserved();
        };

        // 单文件发布不会自动带上 WPF 动态加载的 Accessibility（MSAA）桥接程序集。
        // 从内嵌资源按需载入，避免第一次打开下拉框或提示层时进程崩溃。
        AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
        {
            if (!args.Name.StartsWith("Accessibility,", StringComparison.OrdinalIgnoreCase)) return null;
            try
            {
                using var stream = typeof(App).Assembly
                    .GetManifestResourceStream("FhmLauncher.Assets.Accessibility.dll");
                if (stream == null) return null;
                var bytes = new byte[stream.Length];
                stream.ReadExactly(bytes, 0, bytes.Length);
                return Assembly.Load(bytes);
            }
            catch { return null; }
        };
    }

    private static int _uiCrashCount;
    private static readonly object CrashLogGate = new();

    private static string CrashLogPath
    {
        get
        {
            try { return Path.Combine(DataPaths.Logs, "crash.log"); }
            catch { return Path.Combine(Path.GetTempPath(), "fhm-crash.log"); }
        }
    }

    /// <summary>把未处理异常写到 logs\crash.log；文件超过 512KB 时覆盖重写，避免无限增长。</summary>
    private static void LogCrash(string source, Exception ex)
    {
        try
        {
            var text = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source} v{AppVersion}{Environment.NewLine}"
                       + (ex?.ToString() ?? "(no exception object)") + Environment.NewLine + Environment.NewLine;
            lock (CrashLogGate)
            {
                var path = CrashLogPath;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var info = new FileInfo(path);
                    if (info.Exists && info.Length > 512 * 1024) File.WriteAllText(path, text);
                    else File.AppendAllText(path, text);
                }
                catch
                {
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), "fhm-crash.log"), text);
                }
            }
        }
        catch { /* 崩溃处理本身不能再抛 */ }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_ownsSingleInstance) _singleInstance?.ReleaseMutex();
        }
        catch { /* 进程退出时系统也会释放 */ }
        base.OnExit(e);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 单实例：第二个进程必须退出，避免两个启动器同时写 settings、实例和更新缓存。
        // 自动化自检模式允许并行，避免无人值守截图/安装测试被已有窗口挡住。
        if (!FhmLauncher.MainWindow.IsAutomationMode())
        {
            _singleInstance = new Mutex(false, @"Local\FhmLauncher.SingleInstance");
            try
            {
                _ownsSingleInstance = _singleInstance.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                _ownsSingleInstance = true;
            }

            // 设置页“重启启动器”会先拉起新进程、旧进程随后退出。
            // 新进程如果抢在旧进程释放互斥体之前，就等一小会儿再接管，避免两个都退出。
            if (!_ownsSingleInstance && e.Args.Any(a => string.Equals(a, "--restart", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    _ownsSingleInstance = _singleInstance.WaitOne(TimeSpan.FromSeconds(10));
                }
                catch (AbandonedMutexException)
                {
                    _ownsSingleInstance = true;
                }
            }

            if (!_ownsSingleInstance)
            {
                ActivateExistingWindow();
                Shutdown();
                return;
            }
        }

        // 上次自动更新若在替换阶段中断，这里恢复备份或清掉残留。
        UpdateService.CleanupLeftovers();

        var startupSettings = SettingsStore.Load();
        // Rust 核心只影响安装（资源下载），加载失败自动回退 C# 实现，不阻断启动。
        RustCore.Initialize(startupSettings);
        var themeOverride = Environment.GetEnvironmentVariable("FHM_THEME");
        ThemeManager.Apply(string.IsNullOrWhiteSpace(themeOverride) ? startupSettings.Theme : themeOverride);

        if (e.Args.Contains("--ui-audit"))
        {
            try { new MainWindow().VerifyAllPages(); Shutdown(0); }
            catch (Exception error) { Console.Error.WriteLine(error); Shutdown(1); }
            return;
        }

        // 无窗口布局测试，不触发 Loaded 或联网操作。
        if (e.Args.Contains("--appeal-layout-test"))
        {
            try { new MainWindow().VerifyAppealLayout(); Shutdown(0); }
            catch (Exception error) { Console.Error.WriteLine(error); Shutdown(1); }
            return;
        }

        // 本地界面验收入口：不读取正版身份、不请求申诉服务。
        if (e.Args.Contains("--appeal-preview"))
        {
            var preview = new AppealWindow(false);
            MainWindow = preview;
            preview.Show();
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();

        // 首次启动先过用户协议：不同意直接退出，同意后才继续进入主界面。
        // 自动化自检模式不弹协议，避免无人值守测试被阻塞。
        if (!FhmLauncher.MainWindow.IsAutomationMode() && !startupSettings.AgreementAccepted)
        {
            if (!AgreementWindow.Ask(window))
            {
                Shutdown();
                return;
            }

            window.ResumeAfterAgreement();
        }

        // 弹层自检：单文件发布下验证 WPF 动态加载 Accessibility 后 Popup 可正常打开
        if (Environment.GetEnvironmentVariable("FHM_TEST_POPUP") == "1")
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                await Task.Delay(3000);
                var logPath = Path.Combine(Path.GetTempPath(), "fhm-popup-test.log");
                try
                {
                    var tip = new ToolTip { Content = "popup ok", PlacementTarget = window, IsOpen = true };
                    await Task.Delay(600);
                    tip.IsOpen = false;
                    File.WriteAllText(logPath, $"{DateTime.Now:HH:mm:ss} popup ok{Environment.NewLine}");
                }
                catch (Exception ex)
                {
                    File.WriteAllText(logPath, $"{DateTime.Now:HH:mm:ss} popup failed: {ex}{Environment.NewLine}");
                }
                Shutdown();
            }), DispatcherPriority.ApplicationIdle);
        }

        // 对话框自检：FHM_SHOT_DIALOG 输出目录，渲染安装/协议/Java 三个窗口后退出
        var dialogDir = Environment.GetEnvironmentVariable("FHM_SHOT_DIALOG");
        if (!string.IsNullOrWhiteSpace(dialogDir))
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                await Task.Delay(3000);
                try
                {
                    Directory.CreateDirectory(dialogDir);
                    Shot(new InstallWindow("26.3", "vanilla"), "install.png");
                    Shot(new AgreementWindow(), "agreement.png");
                    Shot(new AppealWindow(false), "appeal.png");
                    Shot(new BanNoticeWindow(new BanStatus
                    {
                        Fresh = true,
                        LastSyncAt = DateTime.Now.ToString("o"),
                        Name = "XiaoYuan08",
                        Banned = true,
                        Ban = new BanEntryInfo
                        {
                            Name = "XiaoYuan08",
                            Reason = "使用外挂（飞行、加速）",
                            Source = "Console",
                            Created = DateTime.Now.AddDays(-2).ToString("o"),
                            Permanent = true
                        },
                        Notice = new BanNoticeInfo
                        {
                            Enabled = true,
                            Title = "繁花梦 · 封禁通知",
                            Intro = "你已被繁花梦服务器封禁。如对处罚有疑问，请通过申诉地址提交申诉。",
                            AppealUrl = "https://ss.mcfhm.cn",
                            AppealText = "前往申诉"
                        }
                    }), "ban.png");
                    Shot(new AnnouncementWindow(new AnnouncementInfo
                    {
                        Enabled = true,
                        Title = "周五晚间维护公告",
                        Level = "warning",
                        Body = "为了给大家更稳定的游戏环境，服务器计划于本周五 22:00 至 23:30 进行例行维护。\n\n维护内容：\n· 更新服务端核心到 26.3 最新构建\n· 修复末地传送门偶发失效的问题\n· 调整主城商店部分商品价格\n\n维护期间服务器将无法进入，已在线玩家会在维护前 10 分钟收到游戏内提醒。请提前安排下线时间，避免进度丢失。\n\n维护完成后会在官网和启动器同步开放通知，感谢大家的理解与支持。",
                        LinkText = "查看公告帖",
                        LinkUrl = "https://mcfhm.cn/news/1",
                        UpdatedAt = DateTime.Now.ToString("o")
                    }), "announcement.png");
                    Shot(new JavaSetupWindow(25), "javasetup.png");
                    Shot(new UpdateWindow(new UpdateInfo
                    {
                        LatestVersion = "1.3.0",
                        DownloadUrl = "https://example.com/FhmLauncher.exe",
                        ReleaseNotes = "自动下载 exe、覆盖当前版本并重启，更新地址可填任意直链。"
                    }, false, false), "update.png");
                }
                catch { /* 自检失败不影响主流程 */ }
                Shutdown();
            }), DispatcherPriority.ApplicationIdle);
        }

        // 微软设备代码接口自检：只申请代码，不等待授权，用于验证网络与 JSON 解析
        var msDeviceTest = Environment.GetEnvironmentVariable("FHM_TEST_MSDEVICE");
        if (!string.IsNullOrWhiteSpace(msDeviceTest))
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                await Task.Delay(1500);
                var logPath = Path.Combine(Path.GetTempPath(), "fhm-msdevice-test.log");
                try
                {
                    var prompt = await MicrosoftAuthService.RequestDeviceCodeAsync();
                    File.WriteAllText(logPath,
                        $"ok code={prompt.UserCode} uri={prompt.VerificationUri} expires={prompt.ExpiresIn} interval={prompt.Interval}{Environment.NewLine}");
                }
                catch (Exception ex)
                {
                    File.WriteAllText(logPath, "failed: " + ex + Environment.NewLine);
                }
                Shutdown();
            }), DispatcherPriority.ApplicationIdle);
        }

        // 登录窗口自检：FHM_SHOT_LOGIN 输出目录；使用本地预览码，不请求微软接口
        var loginShotDir = Environment.GetEnvironmentVariable("FHM_SHOT_LOGIN");
        if (!string.IsNullOrWhiteSpace(loginShotDir))
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                await Task.Delay(3000);
                try
                {
                    Directory.CreateDirectory(loginShotDir);
                    if (Environment.GetEnvironmentVariable("FHM_MS_LIVE") != "1")
                        Environment.SetEnvironmentVariable("FHM_MS_MOCK", "1");
                    var login = new MicrosoftLoginWindow
                    {
                        WindowStartupLocation = WindowStartupLocation.CenterScreen
                    };
                    login.Show();
                    login.UpdateLayout();
                    login.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
                    System.Threading.Thread.Sleep(320);
                    login.UpdateLayout();
                    login.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
                    var bmp = new RenderTargetBitmap((int)Math.Ceiling(login.ActualWidth),
                        (int)Math.Ceiling(login.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                    if (login.Content is Visual visual) bmp.Render(visual);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bmp));
                    using (var fs = File.Create(Path.Combine(loginShotDir, "login.png"))) encoder.Save(fs);
                    login.Close();
                }
                catch { /* 自检失败不影响主流程 */ }
                Shutdown();
            }), DispatcherPriority.ApplicationIdle);
        }

        void Shot(Window w, string name)
        {
            w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            w.Show();
            w.UpdateLayout();
            w.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
            System.Threading.Thread.Sleep(320);
            w.UpdateLayout();
            w.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
            var bmp = new RenderTargetBitmap((int)Math.Ceiling(w.ActualWidth), (int)Math.Ceiling(w.ActualHeight),
                96, 96, PixelFormats.Pbgra32);
            if (w.Content is Visual visual) bmp.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(Path.Combine(dialogDir, name))) encoder.Save(fs);
            w.Close();
        }
        var shotDir = Environment.GetEnvironmentVariable("FHM_SHOT");
        if (!string.IsNullOrWhiteSpace(shotDir))
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                await Task.Delay(4000);
                try { window.CaptureShots(shotDir); }
                catch { /* 自检失败不影响主流程 */ }
                Shutdown();
            }), DispatcherPriority.ApplicationIdle);
        }

        // 启动链路自检：FHM_TEST_COORDINATOR 走完整 LaunchCoordinator（含设置、Java 选择、进程拉起）
        var testCoordinator = Environment.GetEnvironmentVariable("FHM_TEST_COORDINATOR");
        if (!string.IsNullOrWhiteSpace(testCoordinator))
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                var logPath = Path.Combine(Path.GetTempPath(), "fhm-self-test.log");
                var before = System.Diagnostics.Process.GetProcessesByName("java").Select(p => p.Id).ToHashSet();
                try
                {
                    File.WriteAllText(logPath, "");
                    var settings = SettingsStore.Load();
                    settings.AgreementAccepted = true;
                    settings.GameVersion = testCoordinator;
                    settings.AutoConnect = true;
                    var api = new ApiClient(ApiClient.DefaultBaseUrl);
                    var ok = await LaunchCoordinator.LaunchAsync(window, api, settings);
                    File.AppendAllText(logPath, $"{DateTime.Now:HH:mm:ss} coordinator ok={ok}{Environment.NewLine}");
                    await Task.Delay(15000);
                    foreach (var p in System.Diagnostics.Process.GetProcessesByName("java"))
                    {
                        if (before.Contains(p.Id)) continue;
                        try { p.Kill(true); File.AppendAllText(logPath, $"{DateTime.Now:HH:mm:ss} killed java {p.Id}{Environment.NewLine}"); } catch { }
                    }
                }
                catch (Exception ex)
                {
                    File.AppendAllText(logPath, $"{DateTime.Now:HH:mm:ss} FAILED: {ex}{Environment.NewLine}");
                }
                Shutdown();
            }), DispatcherPriority.ApplicationIdle);
        }

        // 整合包安装自检：FHM_TEST_MODPACK=<packId>，按服务端清单走完整安装链路并写日志。
        var testModpack = Environment.GetEnvironmentVariable("FHM_TEST_MODPACK");
        if (!string.IsNullOrWhiteSpace(testModpack))
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                var logPath = Path.Combine(Path.GetTempPath(), "fhm-modpack-test.log");
                void Log(string line)
                {
                    try { File.AppendAllText(logPath, $"{DateTime.Now:HH:mm:ss} {line}{Environment.NewLine}"); } catch { }
                }
                try
                {
                    File.WriteAllText(logPath, "");
                    Log("data root = " + DataPaths.Root);
                    var api = new ApiClient(ApiClient.DefaultBaseUrl);
                    var cfg = await api.GetConfigAsync();
                    var pack = cfg?.Modpacks?.List?.FirstOrDefault(p =>
                        string.Equals(p.Id, testModpack, StringComparison.OrdinalIgnoreCase));
                    if (pack == null)
                    {
                        Log("pack not found in config: " + testModpack);
                        Shutdown();
                        return;
                    }
                    Log($"pack={pack.Id} ver={pack.Version} size={pack.SizeBytes} sha1={pack.Sha1} url={pack.DownloadUrl}");
                    var service = new ModpackService(api);
                    var progress = new Progress<ModpackProgress>(p => Log($"[{p.Stage} {p.Percent:0.0}] {p.Message}"));
                    var started = DateTime.UtcNow;
                    var inst = await service.InstallFullAsync(pack, progress, CancellationToken.None);
                    Log($"ok {DateTime.UtcNow.Subtract(started).TotalSeconds:0.0}s version={inst?.Version} versionId={inst?.VersionId} ready={service.IsReady(pack.Id)}");
                }
                catch (Exception ex)
                {
                    Log("FAILED: " + ex);
                }
                Shutdown();
            }), DispatcherPriority.ApplicationIdle);
        }

        // 命令行自检：FHM_TEST_INSTALL / FHM_TEST_LAUNCH 用于在无人值守环境验证下载与启动链路。
        var testInstall = Environment.GetEnvironmentVariable("FHM_TEST_INSTALL");
        var testLaunch = Environment.GetEnvironmentVariable("FHM_TEST_LAUNCH");
        if (!string.IsNullOrWhiteSpace(testInstall) || !string.IsNullOrWhiteSpace(testLaunch))
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                var logPath = Path.Combine(Path.GetTempPath(), "fhm-self-test.log");
                void Log(string line)
                {
                    try { File.AppendAllText(logPath, $"{DateTime.Now:HH:mm:ss} {line}{Environment.NewLine}"); } catch { }
                }
                try
                {
                    File.WriteAllText(logPath, "");
                    Log("start test, data root = " + DataPaths.Root);

                    if (!string.IsNullOrWhiteSpace(testInstall))
                    {
                        var progress = new Progress<GameInstallProgress>(p =>
                        {
                            if (p.Percent < 0 || Math.Abs(p.Percent % 10) < 0.5) Log($"[install {p.Percent:0}] {p.Stage} {p.Message}");
                        });
                        var installer = new GameInstaller();
                        var loader = Environment.GetEnvironmentVariable("FHM_TEST_LOADER") ?? "vanilla";
                        var loaderVersion = loader == "fabric"
                            ? await installer.GetLatestFabricLoaderAsync(testInstall)
                            : "";
                        Log($"loader={loader} {loaderVersion}");
                        var id = await installer.EnsureVersionAsync(testInstall, loader, loaderVersion, progress, CancellationToken.None);
                        Log("install ok: " + id);
                    }

                    if (!string.IsNullOrWhiteSpace(testLaunch))
                    {
                        var options = new LaunchOptions
                        {
                            VersionId = testLaunch,
                            PlayerName = "TestPlayer",
                            GameDir = DataPaths.Root,
                            MemoryMb = 2048,
                            Width = 1280,
                            Height = 720,
                            ServerAddress = "mcfhm.cn",
                            AutoConnect = true
                        };
                        var process = GameLauncher.Launch(options, out var cmd);
                        Log("[cmd] " + cmd);
                        await Task.Delay(40000);
                        Log("hasExited=" + process.HasExited + (process.HasExited ? " code=" + process.ExitCode : ""));
                        if (!process.HasExited) { process.Kill(true); Log("killed after smoke test"); }
                        var logFile = Path.Combine(DataPaths.Logs, "launcher.log");
                        if (File.Exists(logFile))
                        {
                            var lines = File.ReadAllLines(logFile);
                            var start = Math.Max(0, lines.Length - 40);
                            Log("---- launcher.log tail ----" + Environment.NewLine + string.Join(Environment.NewLine, lines[start..]));
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log("FAILED: " + ex);
                }
                Shutdown();
            }), DispatcherPriority.ApplicationIdle);
        }
    }
}


