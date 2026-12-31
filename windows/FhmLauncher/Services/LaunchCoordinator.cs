using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using FhmLauncher.Models;
using FhmLauncher.Views;

namespace FhmLauncher.Services;

/// <summary>
/// 把「点启动」到「游戏进程起来」的整条链路收在一处，侧栏与主页共用。
/// 配置、Java、natives 尽量并行；准入票据在 Java 就绪后签发，并在拉起前等待成功。
/// 点击后不再等固定时间收尾，进程一起来就把界面还给用户。
/// </summary>
public static class LaunchCoordinator
{
    private static readonly SemaphoreSlim LaunchGate = new(1, 1);

    /// <summary>启动游戏。返回 false 表示用户主动取消（协议不同意/安装取消/正在启动）。失败抛异常。</summary>
    public static async Task<bool> LaunchAsync(Window owner, ApiClient api, LauncherSettings settings)
    {
        // 上一次启动已经拉起游戏、进程还没退出时，不再重复开一份。
        if (LaunchPreload.IsLaunching)
        {
            NotifyCenter.Show("游戏已经在启动，请稍候");
            return false;
        }

        if (!await LaunchGate.WaitAsync(0))
        {
            NotifyCenter.Show("正在启动，请稍候");
            return false;
        }

        try
        {
            var launched = await LaunchCoreAsync(owner, api, settings);
            if (!launched) LaunchPreload.NotifyLaunchFinished();
            return launched;
        }
        catch
        {
            LaunchPreload.NotifyLaunchFinished();
            throw;
        }
        finally
        {
            LaunchGate.Release();
        }
    }

    private static async Task<bool> LaunchCoreAsync(Window owner, ApiClient api, LauncherSettings settings)
    {
        var clock = Stopwatch.StartNew();
        var marks = new List<string>();
        void Mark(string stage) => marks.Add($"{stage}={clock.ElapsedMilliseconds}ms");

        LaunchProgress.Begin();
        LaunchProgress.Report("校验账号");
        LaunchPreload.NotifyLaunchStarted();

        // 配置请求先发出去，后面校验登录、看协议、判断整合包的时间足够它跑完
        var configTask = LaunchPreload.ConfigAsync(api);
        // 线路在启动器打开后已经后台测好，这里直接拿缓存，几乎不花时间
        var routeTask = EndpointSelector.GetAsync();

        var auth = MicrosoftAuthService.LoadSaved();
        if (auth == null || string.IsNullOrWhiteSpace(auth.McAccessToken))
        {
            auth = MicrosoftLoginWindow.Login(owner);
            if (auth == null) return false;
        }
        else
        {
            try
            {
                auth = await MicrosoftAuthService.EnsureValidAsync();
            }
            catch (MicrosoftAuthService.AuthException ex) when (ex.Message.Contains("重新登录") || ex.Message.Contains("过期"))
            {
                auth = MicrosoftLoginWindow.Login(owner);
                if (auth == null) return false;
            }
        }
        Mark("auth");

        settings.AccountType = "msa";
        settings.AccountName = auth.Name;
        settings.AccountUuid = auth.Uuid;
        settings.AccountXuid = auth.Xuid;
        SettingsStore.Save(settings);

        var name = (settings.AccountName ?? "").Trim();
        if (!Regex.IsMatch(name, "^[A-Za-z0-9_]{3,16}$"))
            throw new InvalidOperationException("Microsoft 账户没有返回有效玩家名，请重新登录");

        // 封禁名单：命中就直接弹公告并终止启动，不下载游戏文件、不申请进服票据。
        LaunchProgress.Report("检查封禁名单");
        BanStatus banStatus = null;
        try { banStatus = await api.GetBanStatusAsync(name, auth.Uuid); } catch { /* 查询失败不阻断，进服时服务端还会拦 */ }
        if (banStatus != null && banStatus.Banned)
        {
            Mark("ban");
            BanNoticeWindow.ShowBan(owner, banStatus);
            return false;
        }
        Mark("ban-check");

        if (!settings.AgreementAccepted && !SettingsStore.Load().AgreementAccepted)
        {
            if (!AgreementWindow.Ask(owner)) return false;
        }
        settings.AgreementAccepted = true;

        // 服务器地址与整合包清单：优先服务端下发，失败退回缓存/内置
        var address = "mcfhm.cn";
        LauncherConfig cfg = null;
        try
        {
            cfg = await configTask;
            if (!string.IsNullOrWhiteSpace(cfg.ServerAddress)) address = cfg.ServerAddress;
        }
        catch
        {
            cfg = LaunchPreload.PeekConfig();
            if (cfg != null && !string.IsNullOrWhiteSpace(cfg.ServerAddress)) address = cfg.ServerAddress;
        }
        Mark("config");

        // 服务端下发了线路就探线路；只给了 serverAddress（或线路被清空）就直连，不再回退内置线上入口
        if ((cfg?.Endpoints.Count ?? 0) > 0 || EndpointSelector.IsAuto(address))
        {
            EndpointSelector.Configure(cfg?.Endpoints, address);
            routeTask = EndpointSelector.GetAsync();
        }

        if (EndpointSelector.IsAuto(address) || (cfg?.Endpoints.Count ?? 0) > 0)
        {
            EndpointSelector.Choice route = null;
            try { route = await routeTask; } catch { }
            if (route != null)
            {
                address = route.Address;
                var detail = route.Kind == "ipv6"
                    ? $"IPv6 直连 {route.Ms}ms"
                    : $"中转 {route.Ms}ms" + (route.Ipv6Ms.HasValue ? $"（IPv6 {route.Ipv6Ms}ms）" : "（无 IPv6）");
                Mark("route:" + route.Kind);
                LaunchProgress.Report("线路：" + detail);
            }
            else
            {
                // 一条线路都没通：优先用服务端给的地址；连配置都没拿到才用内置兜底
                var serverAddress = cfg?.ServerAddress;
                address = string.IsNullOrWhiteSpace(serverAddress) || EndpointSelector.IsAuto(serverAddress)
                    ? EndpointSelector.Ipv4Address
                    : serverAddress;
                Mark("route:fallback");
                LaunchProgress.Report("线路探测失败，改用 " + address);
            }
        }

        var modpacks = new ModpackService(api);
        var targetPack = ResolveTargetPack(cfg, settings, modpacks);

        var versionId = settings.GameVersion;
        var gameDir = DataPaths.GameRoot;

        if (targetPack != null)
        {
            var installed = modpacks.GetInstalled(targetPack.Id);

            // 旧版只装了整合包、没回写 VersionId：若设置里记录的版本目录已经存在，直接补登记，
            // 不再为同一份已装好的实例弹“准备整合包”。
            if (installed != null
                && string.IsNullOrWhiteSpace(installed.VersionId)
                && VersionCompare.Equivalent(installed.Version, targetPack.Version)
                && string.Equals(settings.InstanceId, targetPack.Id, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(settings.GameVersion)
                && GameInstaller.IsInstalled(settings.GameVersion))
            {
                modpacks.SetVersionId(targetPack.Id, settings.GameVersion);
                installed = modpacks.GetInstalled(targetPack.Id);
            }

            var needsPrepare = installed == null ||
                               !VersionCompare.Equivalent(installed.Version, targetPack.Version) ||
                               !modpacks.IsReady(targetPack.Id);

            if (needsPrepare)
            {
                // 本地没有整合包（或版本不完整）时，直接从 api 拉取并装配，玩家不需要先去设置页
                var packDialog = new PackInstallWindow(targetPack, modpacks) { Owner = owner };
                if (packDialog.ShowDialog() != true) return false;
                versionId = packDialog.VersionId;
            }
            else
            {
                versionId = installed.VersionId;
            }

            gameDir = DataPaths.InstanceDir(targetPack.Id);
            var installedMeta = modpacks.GetInstalled(targetPack.Id);
            settings.InstanceId = targetPack.Id;
            settings.GameVersion = versionId;
            settings.McVersion = !string.IsNullOrWhiteSpace(installedMeta?.McVersion)
                ? installedMeta.McVersion
                : targetPack.McVersion;
            settings.Loader = !string.IsNullOrWhiteSpace(installedMeta?.Loader)
                ? installedMeta.Loader
                : targetPack.Loader;
            settings.LoaderVersion = !string.IsNullOrWhiteSpace(installedMeta?.LoaderVersion)
                ? installedMeta.LoaderVersion
                : targetPack.LoaderVersion;
            SettingsStore.Save(settings);
        }
        else if (!GameInstaller.IsInstalled(versionId))
        {
            var mc = string.IsNullOrWhiteSpace(settings.McVersion) ? "26.3" : settings.McVersion;
            var dialog = new InstallWindow(mc, settings.Loader) { Owner = owner };
            if (dialog.ShowDialog() != true) return false;
            versionId = dialog.InstalledVersion;
            settings.GameVersion = versionId;
            settings.McVersion = dialog.McVersion;
            settings.Loader = dialog.Loader;
            settings.LoaderVersion = dialog.LoaderVersion;
            settings.InstanceId = "vanilla";
            SettingsStore.Save(settings);
        }
        Mark("pack");
        LaunchProgress.Report("准备游戏文件");

        if (targetPack != null)
        {
            try { modpacks.RemoveLegacyHandshakeMods(targetPack.Id); }
            catch { /* 清理旧握手 mod 失败不影响启动 */ }
        }
        Mark("clean");

        var (width, height) = ParseResolution(settings.Resolution);
        Directory.CreateDirectory(gameDir);

        // 整合包 100+ 个 mod 只给 1GB 堆是纯拖慢自己：低于推荐值就抬上去（只升不降）
        var recommendedMb = RecommendedMemoryMb();
        if (settings.MemoryMb < recommendedMb)
        {
            LaunchPreload.LogTiming($"raise heap {settings.MemoryMb} -> {recommendedMb}MB");
            settings.MemoryMb = recommendedMb;
        }

        Mark("files-ready");
        var handshakeCfg = cfg ?? new LauncherConfig { ServerAddress = address };

        // 先把 Java 准备好，再申请进服票据：票据有效期只有 180 秒，
        // 不能被首次安装 141 MB JDK 的下载和解压耗掉。
        var javaTask = ResolveJavaAsync(versionId, settings);
        try { GameLauncher.PrepareVersion(versionId); } catch { }
        Mark("prep");

        // 内存压缩是给低内存机器兜底的，放到后台和 Java 准备并行，不再挡住拉起进程
        if (settings.OptimizeMemoryBeforeLaunch && MemoryOptimizer.ShouldTrim())
        {
            _ = Task.Run(() =>
            {
                var trimClock = Stopwatch.StartNew();
                var trimmed = MemoryOptimizer.TrimWorkingSets();
                try
                {
                    Directory.CreateDirectory(DataPaths.Logs);
                    File.AppendAllText(Path.Combine(DataPaths.Logs, "memory.log"),
                        $"{DateTime.Now:s} trimmed={trimmed} {trimClock.ElapsedMilliseconds}ms{Environment.NewLine}");
                }
                catch { }
            });
        }
        Mark("memory");

        LaunchProgress.Report("准备 Java");
        var ready = await javaTask;
        if (ready == null)
        {
            var javaDialog = new JavaSetupWindow(Math.Max(21, GameLauncher.RequiredJavaMajor(versionId))) { Owner = owner };
            if (javaDialog.ShowDialog() != true) return false;
            ready = javaDialog.JavaExe;
        }
        settings.JavaPath = ready;
        try { settings.JavaMajor = settings.JavaMajor > 0 ? settings.JavaMajor : JavaScanner.MajorVersion(ready); } catch { }
        Mark("java");
        Mark("natives");

        // 票据在 Java 就绪后签发，并等待 API 明确返回成功后再拉起游戏。
        // 之前只检查“是否立刻报错”，接口慢时游戏会先开、随后才提示进服失败。
        LaunchProgress.Report("进服校验");
        auth = MicrosoftAuthService.RequireCurrentLogin(auth);
        using var handshakeCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var handshakeTask = LauncherHandshake.SendAsync(handshakeCfg, auth, handshakeCts.Token);
        LauncherHandshake.VerifiedProfile verifiedProfile;
        try
        {
            verifiedProfile = await handshakeTask;
        }
        catch (OperationCanceledException) when (handshakeCts.IsCancellationRequested)
        {
            throw new InvalidOperationException("启动器准入校验超时，请检查网络后重试");
        }
        catch (LauncherHandshake.BanRejectedException banEx)
        {
            // 启动前查询还没同步到，但插件在握手时已认出封禁：用同一套公告窗口拦下。
            Mark("ban-handshake");
            BanNoticeWindow.ShowBan(owner, new BanStatus
            {
                Fresh = true,
                Banned = true,
                Ban = banEx.Ban,
                Notice = handshakeCfg.BanNotice ?? new BanNoticeInfo()
            });
            return false;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("启动器准入校验失败：" + ex.Message);
        }
        Mark("handshake");

        // 以服务器验证 access token 后返回的当前档案为准，防止账户改名后
        // 票据绑定新名字、客户端却仍用缓存旧名字启动而被准入插件拒绝。
        auth = MicrosoftAuthService.CommitVerifiedProfile(auth, verifiedProfile.Name, verifiedProfile.Uuid);
        name = verifiedProfile.Name;
        settings.AccountType = "msa";
        settings.AccountName = verifiedProfile.Name;
        settings.AccountUuid = verifiedProfile.Uuid;
        settings.AccountXuid = auth.Xuid;
        SettingsStore.Save(settings);

        var options = new LaunchOptions
        {
            VersionId = versionId,
            PlayerName = name,
            Uuid = auth.Uuid,
            AccessToken = auth.McAccessToken,
            UserType = "msa",
            PremiumVerified = true,
            Xuid = auth?.Xuid ?? "0",
            GameDir = gameDir,
            MemoryMb = Math.Max(512, settings.MemoryMb),
            Width = width,
            Height = height,
            Fullscreen = settings.Fullscreen,
            JvmArgs = settings.JvmArgs,
            JavaPath = settings.JavaPath,
            JavaMajor = settings.JavaMajor,
            ServerAddress = address,
            AutoConnect = settings.AutoConnect
        };

        LaunchProgress.Report("拉起游戏");
        var process = GameLauncher.Launch(options, out _);
        Mark("spawn");
        try
        {
            // 游戏退出后解除启动中标记，玩家可以再次点启动。
            process.EnableRaisingEvents = true;
            if (process.HasExited) LaunchPreload.NotifyLaunchFinished();
            else process.Exited += (_, _) => LaunchPreload.NotifyLaunchFinished();
        }
        catch
        {
            // 拿不到进程事件时不能永远卡住“启动中”，后台等进程退出兜底。
            _ = Task.Run(async () =>
            {
                try { await process.WaitForExitAsync(); }
                catch { }
                finally { LaunchPreload.NotifyLaunchFinished(); }
            });
        }
        LaunchProgress.Report("游戏加载中");
        _ = LaunchProgress.WatchGameAsync(gameDir, CancellationToken.None);

        // 进程起来了就交还界面；早期崩溃由后台监视，日志尾部直接提示，不再固定阻塞 2.5 秒
        _ = MonitorStartupAsync(process, versionId);

        settings.LastLaunchAt = DateTime.Now.ToString("s");
        SettingsStore.Save(settings);
        LaunchPreload.LogTiming($"launch {versionId} total={clock.ElapsedMilliseconds}ms " + string.Join(" ", marks));
        return true;
    }

    private static async Task<string> ResolveJavaAsync(string versionId, LauncherSettings settings)
    {
        // 快路径完全同步：版本要求来自磁盘预构建计划，Java 版本用上次确认的结果，
        // 不再起 java -version 子进程（这一步在部分 JDK 目录能占到 70ms）。
        var required = GameLauncher.RequiredJavaMajor(versionId);
        if (required <= 0) return settings.JavaPath;

        var preferred = settings.JavaPath;
        if (!string.IsNullOrWhiteSpace(preferred) && File.Exists(preferred))
        {
            var major = settings.JavaMajor > 0 ? settings.JavaMajor : JavaScanner.MajorVersion(preferred);
            if (major >= required)
            {
                settings.JavaMajor = major;
                return preferred;
            }
        }

        return await Task.Run(() => JavaProvisioner.FindSuitable(required));
    }

    /// <summary>整合包场景的推荐堆：物理内存 16G 给 4G，8G 给 3G，再低就给 2G。</summary>
    private static int RecommendedMemoryMb()
    {
        var physical = HardwareInfo.TotalPhysicalMb();
        var target = physical >= 15000 ? 4096 : physical >= 7000 ? 3072 : 2048;
        return Math.Min(target, Math.Max(1024, physical - 2048));
    }

    /// <summary>
    /// 后台盯着刚拉起的进程：3 秒内异常退出就抓日志尾部提示；
    /// 进服票据还没回来时也在这里收尾，失败就在游戏加载期间告诉玩家。
    /// </summary>
    private static async Task MonitorStartupAsync(Process process, string versionId)
    {
        try
        {
            var exitTask = process.WaitForExitAsync();
            var probe = Task.Delay(3000);
            await Task.WhenAny(exitTask, probe);
            if (process.HasExited && process.ExitCode != 0)
            {
                var tail = ReadLogTail(8);
                var message = $"游戏进程启动后立即退出（退出码 {process.ExitCode}）";
                LaunchPreload.LogTiming($"{message} version={versionId} tail={tail.Replace(Environment.NewLine, " / ")}");
                NotifyCenter.Show(tail.Length == 0
                    ? message + "，请查看 logs/latest.log"
                    : message + "：" + tail.Split(Environment.NewLine).LastOrDefault());
            }
        }
        catch { /* 监视失败不影响游戏本身 */ }
    }

    private static (int Width, int Height) ParseResolution(string text)
    {
        var m = Regex.Match(text ?? "", "(\\d{3,5})\\s*[×xX]\\s*(\\d{3,5})");
        if (m.Success) return (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
        return (1280, 720);
    }

    /// <summary>
    /// 决定本次启动用哪个整合包：
    /// - 实例设置指向某个包：优先服务端清单里的最新版本，清单里没有就用本地登记；
    /// - 默认状态：取服务端默认 / 推荐包，本地没有就自动拉取；
    /// - 明确选过原版版本（InstanceId = vanilla）：不碰整合包。
    /// </summary>
    private static ModpackInfo ResolveTargetPack(LauncherConfig cfg, LauncherSettings settings, ModpackService modpacks)
    {
        var id = (settings.InstanceId ?? "").Trim();
        if (id.Equals("vanilla", StringComparison.OrdinalIgnoreCase)) return null;

        var list = cfg?.Modpacks?.List ?? new List<ModpackInfo>();
        if (id.Length > 0 && !id.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            var remote = list.FirstOrDefault(pack => string.Equals(pack.Id, id, StringComparison.OrdinalIgnoreCase));
            if (remote != null) return remote;

            var local = modpacks.GetInstalled(id);
            if (local != null)
            {
                return new ModpackInfo
                {
                    Id = local.Id,
                    Name = local.Name,
                    McVersion = local.McVersion,
                    Loader = local.Loader,
                    LoaderVersion = "",
                    Version = local.Version,
                    DownloadUrl = "",
                    ReleaseNotes = ""
                };
            }
            return null;
        }

        if (list.Count > 0)
        {
            var preferId = cfg?.Modpacks?.Default ?? "";
            return list.FirstOrDefault(item => string.Equals(item.Id, preferId, StringComparison.OrdinalIgnoreCase))
                   ?? list.FirstOrDefault(item => item.Recommended)
                   ?? list.FirstOrDefault();
        }
        return null;
    }

    private static string ReadLogTail(int lines)
    {
        try
        {
            // 优先游戏自身日志；进程级输出在 launcher.log
            var gameLog = Path.Combine(DataPaths.GameLogs, "latest.log");
            var path = File.Exists(gameLog) ? gameLog : Path.Combine(DataPaths.Logs, "launcher.log");
            if (!File.Exists(path)) return "";
            var all = File.ReadAllLines(path);
            var start = Math.Max(0, all.Length - lines);
            return string.Join(Environment.NewLine, all[start..]);
        }
        catch { return ""; }
    }
}
