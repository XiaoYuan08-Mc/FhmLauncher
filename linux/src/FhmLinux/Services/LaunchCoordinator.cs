using System.Diagnostics;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using FhmLinux.Models;
using FhmLinux.ViewModels;

namespace FhmLinux.Services;

/// <summary>
/// 点下启动到游戏进程起来的完整链路：
/// 登录 → 封禁预查 → 协议 → 配置/选路 → 整合包装配 → Java/natives → 进服票据 → 拉起。
/// </summary>
public sealed class LaunchCoordinator
{
    private readonly ApiClient _api;
    private readonly ModpackService _packs;
    private readonly LauncherSettings _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public LaunchCoordinator(ApiClient api, ModpackService packs, LauncherSettings settings)
    {
        _api = api;
        _packs = packs;
        _settings = settings;
    }

    public bool IsLaunching { get; private set; }

    public async Task<bool> LaunchAsync(Func<Task<LauncherConfig>> loadConfig)
    {
        if (IsLaunching)
        {
            Ui.Toast("正在启动，请稍候");
            return false;
        }
        if (!await _gate.WaitAsync(0))
        {
            Ui.Toast("正在启动，请稍候");
            return false;
        }

        IsLaunching = true;
        var clock = Stopwatch.StartNew();
        try
        {
            var configTask = loadConfig();
            var routeTask = EndpointSelector.GetAsync();

            var auth = AuthService.Shared.LoadSaved();
            if (auth == null || !auth.IsLoggedIn)
            {
                auth = await LoginAsync();
                if (auth == null) return false;
            }
            else
            {
                try { auth = await AuthService.Shared.EnsureValidAsync(auth); }
                catch (AuthService.AuthException)
                {
                    auth = await LoginAsync();
                    if (auth == null) return false;
                }
            }

            var name = (auth.Name ?? "").Trim();
            if (!Regex.IsMatch(name, "^[A-Za-z0-9_]{3,16}$"))
                throw new InvalidOperationException("Microsoft 账户没有返回有效玩家名，请重新登录");

            _settings.AccountType = "msa";
            _settings.AccountName = name;
            _settings.AccountUuid = auth.Uuid;
            _settings.AccountXuid = auth.Xuid;
            SettingsStore.Save(_settings);
            Ui.Host?.RefreshAccountUi();

            // 封禁名单先查，命中就不下载文件、不申请票据
            BanStatus? banStatus = null;
            try { banStatus = await _api.GetBanStatusAsync(name, auth.Uuid); } catch { }
            if (banStatus is { Banned: true })
            {
                await ShowBanAsync(banStatus);
                return false;
            }

            if (!_settings.AgreementAccepted)
            {
                if (!await AskAgreementAsync()) { Ui.Shutdown(); return false; }
                _settings.AgreementAccepted = true;
                _settings.AgreementAcceptedAt = DateTime.Now.ToString("o");
                SettingsStore.Save(_settings);
            }

            var cfg = await configTask;
            var address = string.IsNullOrWhiteSpace(cfg.ServerAddress) ? "mcfhm.cn" : cfg.ServerAddress;
            if (cfg.Endpoints.Count > 0 || EndpointSelector.IsAuto(address))
            {
                // 服务端下发了线路就探线路；只给了 serverAddress（或线路被清空）就直连，不再回退内置线上入口
                EndpointSelector.Configure(cfg.Endpoints, address);
                routeTask = EndpointSelector.GetAsync();
            }
            if (EndpointSelector.IsAuto(address) || cfg.Endpoints.Count > 0)
            {
                EndpointSelector.Choice? route = null;
                try { route = await routeTask; } catch { }
                if (route is null || !route.Available)
                {
                    Ui.Toast(route?.Detail ?? "当前没有可用的服务器线路");
                    return false;
                }
                address = route.Address;
                Log($"route={route.Kind} {route.Detail}");
            }

            var pack = ResolveTargetPack(cfg);
            var versionId = _settings.GameVersion;
            var gameDir = DataPaths.GameRoot;

            if (pack != null)
            {
                var installed = ModpackService.GetInstalled(pack.Id);
                var needsPrepare = installed == null ||
                                   !VersionCompare.Equivalent(installed.Version, pack.Version) ||
                                   !ModpackService.IsReady(pack.Id, pack);
                if (needsPrepare)
                {
                    versionId = await InstallPackAsync(pack);
                    if (versionId == null) return false;
                }
                else
                {
                    versionId = installed!.VersionId;
                }

                gameDir = DataPaths.InstanceDir(pack.Id);
                var meta = ModpackService.GetInstalled(pack.Id);
                _settings.InstanceId = pack.Id;
                _settings.GameVersion = versionId;
                _settings.McVersion = meta?.McVersion ?? pack.McVersion;
                _settings.Loader = meta?.Loader ?? pack.Loader;
                _settings.LoaderVersion = meta?.LoaderVersion ?? pack.LoaderVersion;
            }
            else if (!GameInstaller.IsInstalled(versionId))
            {
                var mc = string.IsNullOrWhiteSpace(_settings.McVersion) ? "26.3" : _settings.McVersion;
                versionId = await InstallVanillaAsync(mc);
                if (versionId == null) return false;
                _settings.GameVersion = versionId;
                _settings.InstanceId = "vanilla";
            }
            SettingsStore.Save(_settings);

            var (width, height) = ParseResolution(_settings.Resolution);
            Directory.CreateDirectory(gameDir);

            var physical = PlatformInfo.TotalPhysicalMb();
            var target = physical >= 15000 ? 4096 : physical >= 7000 ? 3072 : 2048;
            var recommended = (int)Math.Min(target, Math.Max(1024L, physical - 2048));
            if (_settings.MemoryMb < recommended) _settings.MemoryMb = recommended;

            // natives 预热与 Java 解析并行；票据最后签发，避免 180 秒有效期被下载吃掉
            var prepTask = Task.Run(() => { try { GameLauncher.PrepareVersion(versionId); } catch { } });
            var requiredJava = GameLauncher.RequiredJavaMajor(versionId);
            if (requiredJava <= 0) requiredJava = 21;
            var java = await ResolveJavaAsync(requiredJava);
            if (java == null) return false;
            try { await prepTask; } catch { }

            var handshakeCfg = cfg;
            using var handshakeCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                var verified = await LauncherHandshake.SendAsync(handshakeCfg, auth, handshakeCts.Token);
                name = verified.Name;
                auth.Name = verified.Name;
                auth.Uuid = verified.Uuid;
                _settings.AccountName = verified.Name;
                _settings.AccountUuid = verified.Uuid;
                AuthService.Shared.Save(auth);
            }
            catch (OperationCanceledException)
            {
                throw new InvalidOperationException("启动器准入校验超时，请检查网络后重试");
            }
            catch (LauncherHandshake.BanRejectedException ex)
            {
                await ShowBanAsync(new BanStatus
                {
                    Fresh = true,
                    Banned = true,
                    Ban = ex.Ban,
                    Notice = cfg.BanNotice
                });
                return false;
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException("启动器准入校验失败：" + ex.Message);
            }

            var options = new LaunchOptions
            {
                VersionId = versionId,
                PlayerName = name,
                Uuid = auth.Uuid,
                AccessToken = auth.McAccessToken,
                UserType = "msa",
                Xuid = auth.Xuid,
                GameDir = gameDir,
                MemoryMb = Math.Max(512, _settings.MemoryMb),
                Width = width,
                Height = height,
                Fullscreen = _settings.Fullscreen,
                JvmArgs = _settings.JvmArgs,
                JavaPath = _settings.JavaPath,
                JavaMajor = _settings.JavaMajor,
                ServerAddress = address,
                AutoConnect = _settings.AutoConnect
            };

            var process = GameLauncher.Launch(options, out var commandLine);
            _settings.LastLaunchAt = DateTime.Now.ToString("o");
            SettingsStore.Save(_settings);
            Log($"launch {versionId} in {clock.ElapsedMilliseconds}ms; cmd={commandLine}");

            _ = WatchAsync(process, name);
            Ui.Toast($"正在进入繁花梦 · {_settings.McVersion}");
            return true;
        }
        finally
        {
            IsLaunching = false;
            _gate.Release();
        }
    }

    private async Task WatchAsync(Process process, string player)
    {
        try
        {
            await process.WaitForExitAsync();
            await Task.Delay(800);
            if (process.ExitCode == 0)
                Ui.Toast("游戏已退出");
            else
                Ui.Toast($"游戏异常退出（代码 {process.ExitCode}），日志在 logs/launcher.log");
        }
        catch { }
        finally
        {
            try { process.Dispose(); } catch { }
        }
    }

    private static ModpackInfo? ResolveTargetPack(LauncherConfig cfg)
    {
        var list = cfg.Modpacks.List;
        if (list.Count == 0) return null;
        var id = cfg.Modpacks.Default;
        return list.FirstOrDefault(p => p.Recommended)
               ?? list.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
               ?? list.FirstOrDefault();
    }

    private async Task<string?> InstallPackAsync(ModpackInfo pack)
    {
        var dialog = new ProgressDialogViewModel
        {
            Title = "准备整合包",
            Subtitle = $"{pack.Name} {pack.Version} · Minecraft {pack.McVersion}",
            Stage = "连接下载源…"
        };
        using var cts = new CancellationTokenSource();
        dialog.CancelRequested += () => cts.Cancel();
        var dialogTask = Ui.ShowAsync(dialog);
        try
        {
            var progress = new Progress<GameInstallProgress>(p => dialog.Report(p));
            var versionId = await _packs.InstallAsync(pack, progress, cts.Token);
            dialog.Close(1);
            await dialogTask;
            return versionId;
        }
        catch (OperationCanceledException)
        {
            dialog.Close(0);
            await dialogTask;
            Ui.Toast("已取消安装");
            return null;
        }
        catch (Exception ex)
        {
            dialog.Close(0);
            await dialogTask;
            await ShowErrorAsync("整合包安装失败", ex.Message);
            return null;
        }
    }

    private async Task<string?> InstallVanillaAsync(string mcVersion)
    {
        var dialog = new ProgressDialogViewModel
        {
            Title = "安装游戏版本",
            Subtitle = $"Minecraft {mcVersion} · 首次启动需要下载客户端与资源",
            Stage = "准备安装…"
        };
        using var cts = new CancellationTokenSource();
        dialog.CancelRequested += () => cts.Cancel();
        var dialogTask = Ui.ShowAsync(dialog);
        try
        {
            var progress = new Progress<GameInstallProgress>(p => dialog.Report(p));
            var versionId = await new GameInstaller().EnsureVersionAsync(mcVersion, _settings.Loader, _settings.LoaderVersion, progress, cts.Token);
            dialog.Close(1);
            await dialogTask;
            return versionId;
        }
        catch (OperationCanceledException)
        {
            dialog.Close(0);
            await dialogTask;
            return null;
        }
        catch (Exception ex)
        {
            dialog.Close(0);
            await dialogTask;
            await ShowErrorAsync("安装失败", ex.Message);
            return null;
        }
    }

    private async Task<string?> ResolveJavaAsync(int required)
    {
        if (!string.IsNullOrWhiteSpace(_settings.JavaPath) && File.Exists(_settings.JavaPath))
        {
            var major = _settings.JavaMajor > 0 ? _settings.JavaMajor : await JavaService.MajorVersionAsync(_settings.JavaPath);
            if (major >= required) return _settings.JavaPath;
        }

        var found = await JavaService.FindSuitableAsync(required);
        if (found != null)
        {
            _settings.JavaPath = found.Path;
            _settings.JavaMajor = found.Major;
            SettingsStore.Save(_settings);
            return found.Path;
        }

        var dialog = new JavaDialogViewModel(required);
        var choice = await Ui.ShowAsync(dialog);
        if (choice == 1 && !string.IsNullOrWhiteSpace(dialog.ResultJavaPath))
        {
            _settings.JavaPath = dialog.ResultJavaPath!;
            _settings.JavaMajor = dialog.ResultMajor;
            SettingsStore.Save(_settings);
            return dialog.ResultJavaPath;
        }
        return null;
    }

    public async Task<AuthSession?> LoginAsync()
    {
        var dialog = new LoginDialogViewModel();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        dialog.Cancelled += () => cts.Cancel();
        var dialogTask = Ui.ShowAsync(dialog);
        try
        {
            var session = await AuthService.Shared.DeviceLoginAsync(prompt =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    dialog.Title = "登录 Microsoft 账户";
                    dialog.UserCode = prompt.UserCode;
                    dialog.VerificationUri = prompt.VerificationUri;
                    dialog.Status = "在浏览器打开链接，输入下面的代码完成登录。";
                    dialog.Busy = false;
                    dialog.Countdown = $"{Math.Max(1, prompt.ExpiresIn / 60)} 分钟内有效";
                });
            }, cts.Token);
            dialog.Close(1);
            await dialogTask;
            Ui.Host?.RefreshAccountUi();
            Ui.Toast($"已登录：{session.Name}");
            return session;
        }
        catch (OperationCanceledException)
        {
            dialog.Close(0);
            await dialogTask;
            return null;
        }
        catch (AuthService.AuthException ex)
        {
            dialog.Close(0);
            await dialogTask;
            await ShowErrorAsync("登录失败", ex.Message);
            return null;
        }
        catch (Exception ex)
        {
            dialog.Close(0);
            await dialogTask;
            await ShowErrorAsync("登录失败", ex.Message);
            return null;
        }
    }

    private async Task<bool> AskAgreementAsync()
    {
        var dialog = new MessageDialogViewModel
        {
            Title = "繁花梦启动器用户协议",
            Subtitle = "首次使用前请阅读并同意以下条款。",
            Glyph = "§",
            ScrollBody = true,
            PrimaryText = "同意并继续",
            SecondaryText = "不同意并退出",
            ShowClose = false,
            Body = """
                   一、服务说明
                   本启动器用于下载、校验并启动「繁花梦」Minecraft 服务器客户端。服务器由繁花梦团队运营，与 Mojang Studios、Microsoft 无隶属关系。

                   二、账户与登录
                   使用正版 Microsoft 账户登录。登录令牌仅保存在本机（系统密钥环），不会上传到繁花梦服务器；进服校验时，启动器会把 Minecraft access token 交给繁花梦 API 向 Mojang 校验档案。

                   三、游戏文件
                   启动器会从 Mojang、FabricMC、Modrinth 及镜像站下载游戏与模组文件，并校验哈希。整合包更新时会保留你的存档、截图与个性化设置。

                   四、行为规范
                   禁止使用作弊客户端、外挂、宏、恶意模组或漏洞破坏服务器公平性；禁止利用启动器或服务器漏洞获取不当利益。违规账户可能被临时或永久封禁。

                   五、隐私
                   启动器只采集运行所必需的信息：玩家名、UUID、启动时间、崩溃日志与版本号。不会读取与游戏无关的个人文件，不会上传浏览器记录、通讯录或位置。

                   六、免责
                   游戏与模组由第三方提供，繁花梦不对第三方内容导致的存档损坏、性能问题或数据丢失承担超出法律强制规定的责任。请自行备份重要存档。

                   七、变更
                   本协议可能随版本更新调整，更新后会在启动器内提示。继续使用视为接受更新后的条款。
                   """
        };
        return await Ui.ShowAsync(dialog) == 1;
    }

    private async Task ShowBanAsync(BanStatus status)
    {
        var ban = status.Ban;
        var notice = status.Notice ?? new BanNoticeInfo();
        var body = new System.Text.StringBuilder();
        if (!string.IsNullOrWhiteSpace(ban?.Reason)) body.AppendLine("原因：" + ban!.Reason);
        if (!string.IsNullOrWhiteSpace(ban?.Source)) body.AppendLine("来源：" + ban!.Source);
        if (!string.IsNullOrWhiteSpace(ban?.Created)) body.AppendLine("时间：" + ban!.Created);
        body.AppendLine(ban?.IsPermanent == true ? "期限：永久" : "期限：" + (string.IsNullOrWhiteSpace(ban?.Expires) ? "以服务器记录为准" : ban!.Expires));
        if (!string.IsNullOrWhiteSpace(notice.Intro)) body.AppendLine().AppendLine(notice.Intro);
        body.AppendLine().AppendLine("如果你认为这是误封，可以带上下面的信息前往申诉。");
        body.AppendLine("玩家名：" + (ban?.Name ?? status.Name));

        var dialog = new MessageDialogViewModel
        {
            Title = string.IsNullOrWhiteSpace(notice.Title) ? "封禁通知" : notice.Title,
            Subtitle = "该账户暂时无法进入繁花梦服务器。",
            Body = body.ToString().Trim(),
            Glyph = "!",
            PrimaryText = "提交作弊申诉",
            SecondaryText = "关闭",

            PrimaryIsDestructive = false
        };
        if (await Ui.ShowAsync(dialog) == 1)
            if (Ui.Host is MainViewModel main) main.SelectedIndex = 5;
    }

    private static async Task ShowErrorAsync(string title, string message)
    {
        await Ui.ShowAsync(new MessageDialogViewModel
        {
            Title = title,
            Body = message,
            Glyph = "!",
            PrimaryText = "知道了",
            ShowClose = false
        });
    }

    public static (int Width, int Height) ParseResolution(string? text)
    {
        var match = Regex.Match(text ?? "", "(\\d{3,4})\\s*[x×*]\\s*(\\d{3,4})");
        if (match.Success &&
            int.TryParse(match.Groups[1].Value, out var w) &&
            int.TryParse(match.Groups[2].Value, out var h))
        {
            return (Math.Clamp(w, 320, 7680), Math.Clamp(h, 240, 4320));
        }
        return (1280, 720);
    }

    private static void Log(string text)
    {
        try
        {
            Directory.CreateDirectory(DataPaths.Logs);
            File.AppendAllText(Path.Combine(DataPaths.Logs, "launcher.log"),
                $"{DateTime.Now:s} {text}{Environment.NewLine}");
        }
        catch { }
    }
}
