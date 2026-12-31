using System.Diagnostics;
using System.IO;
using System.Text.Json;
using FhmLauncher.Models;

namespace FhmLauncher.Services;

/// <summary>
/// 点启动之前的预热层：配置、版本清单、Java 扫描、natives 解压都在启动器空闲时就做完，
/// 点下按钮时这些步骤命中缓存，只剩鉴权和拉起 java。
/// </summary>
public static class LaunchPreload
{
    private static readonly object Sync = new();
    private static LauncherConfig _config;
    private static DateTime _configAtUtc = DateTime.MinValue;
    private static Task<LauncherConfig> _inflight;
    private static readonly TimeSpan ConfigTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ConfigStaleMax = TimeSpan.FromMinutes(30);
    private static readonly string ConfigCacheFile = Path.Combine(DataPaths.Config, "launcher-config.json");
    private static volatile bool _launching;

    /// <summary>用户点了启动：磁盘预热这类后台活立刻让路，避免和游戏抢 I/O。</summary>
    public static void NotifyLaunchStarted() => _launching = true;
    public static void NotifyLaunchFinished() => _launching = false;
    public static bool IsLaunching => _launching;

    static LaunchPreload()
    {
        // 启动器一打开就先用上次落盘的配置顶着，网络刷新在后台跑；
        // 这样哪怕开机后第一次点启动，也不用等 /api/config 的网络往返。
        try
        {
            if (File.Exists(ConfigCacheFile))
            {
                _config = JsonSerializer.Deserialize<LauncherConfig>(File.ReadAllText(ConfigCacheFile));
                _configAtUtc = DateTime.UtcNow - ConfigTtl;
            }
        }
        catch { /* 缓存损坏就按没有处理 */ }
    }

    public static LauncherConfig PeekConfig()
    {
        lock (Sync) return _config;
    }

    public static void SetConfig(LauncherConfig cfg)
    {
        if (cfg == null) return;
        lock (Sync)
        {
            _config = cfg;
            _configAtUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// 取配置：有缓存立刻返回，过期就在后台刷新。启动器打开期间每 4 分钟主动刷一次，
    /// 所以正常点击启动不会为了配置等网络。
    /// </summary>
    public static Task<LauncherConfig> ConfigAsync(ApiClient api)
    {
        Task<LauncherConfig> task;
        lock (Sync)
        {
            if (_config != null && DateTime.UtcNow - _configAtUtc < ConfigStaleMax)
            {
                if (DateTime.UtcNow - _configAtUtc >= ConfigTtl && _inflight == null)
                    StartFetchLocked(api);
                return Task.FromResult(_config);
            }
            task = _inflight ?? StartFetchLocked(api);
        }
        return AwaitAsync(task);
    }

    /// <summary>强制刷新一次配置，供启动器打开期间的后台轮询使用。</summary>
    public static async Task<LauncherConfig> RefreshConfigAsync(ApiClient api)
    {
        Task<LauncherConfig> task;
        lock (Sync) task = _inflight ?? StartFetchLocked(api);
        return await AwaitAsync(task);
    }

    private static Task<LauncherConfig> StartFetchLocked(ApiClient api)
    {
        var task = FetchAsync(api);
        _inflight = task;
        _ = task.ContinueWith(_ =>
        {
            lock (Sync)
            {
                if (ReferenceEquals(_inflight, task)) _inflight = null;
            }
        }, TaskScheduler.Default);
        return task;
    }

    private static async Task<LauncherConfig> AwaitAsync(Task<LauncherConfig> task)
    {
        try
        {
            return await task;
        }
        catch
        {
            LauncherConfig stale;
            lock (Sync) stale = _config;
            if (stale != null) return stale;
            throw;
        }
    }

    private static async Task<LauncherConfig> FetchAsync(ApiClient api)
    {
        var cfg = await api.GetConfigAsync();
        SetConfig(cfg);
        try
        {
            Directory.CreateDirectory(DataPaths.Config);
            File.WriteAllText(ConfigCacheFile, JsonSerializer.Serialize(cfg));
        }
        catch { /* 落盘失败不影响本次使用 */ }
        return cfg;
    }

    /// <summary>启动器打开后调用一次：后台把启动要用的东西提前做掉，并持续保鲜。</summary>
    public static void Warmup(ApiClient api, LauncherSettings settings)
    {
        EndpointSelector.WarmPeriodic();

        _ = Task.Run(async () =>
        {
            // 配置网络请求先发出去，但绝不让它挡版本清单和 natives 的预热
            var configTask = RefreshConfigAsync(api);

            // 设置里已有可用 Java 就不扫盘；扫描只用于首次安装/路径失效的兜底
            var javaPath = (settings?.JavaPath ?? "").Trim();
            try
            {
                if (javaPath.Length == 0 || !File.Exists(javaPath)) JavaScanner.Warm();
                else if (settings.JavaMajor <= 0) settings.JavaMajor = JavaScanner.MajorVersion(javaPath);
            }
            catch { }

            var version = (settings?.GameVersion ?? "").Trim();
            try
            {
                if (version.Length > 0 && GameInstaller.IsInstalled(version))
                {
                    GameLauncher.GetPlan(version);
                    GameLauncher.PrepareVersion(version);
                }
            }
            catch { /* 版本没装好时跳过 */ }

            try { await configTask; } catch { /* 预热失败不影响后面重试 */ }

            try
            {
                // 等界面稳定几秒再读盘；用户已经点启动就直接跳过
                await Task.Delay(6000);
                if (_launching) return;
                var instanceId = (settings?.InstanceId ?? "").Trim();
                var gameDir = instanceId.Length > 0 && instanceId != "vanilla"
                    ? DataPaths.InstanceDir(instanceId)
                    : DataPaths.GameRoot;
                GameLauncher.WarmFileCache(version, gameDir);
            }
            catch { /* 缓存预热失败不影响启动 */ }

            try
            {
                var auth = MicrosoftAuthService.LoadSaved();
                if (auth != null && !string.IsNullOrWhiteSpace(auth.RefreshToken))
                {
                    var expires = DateTimeOffset.FromUnixTimeSeconds(auth.McTokenExpiresAtUtc);
                    if (expires <= DateTimeOffset.UtcNow.AddMinutes(15))
                        await MicrosoftAuthService.EnsureValidAsync();
                }
            }
            catch { /* 令牌刷新失败留给点启动时提示 */ }

            // 配置和线路常驻保鲜：隔几分钟重拉一次，点启动永远拿到最近的结果
            while (true)
            {
                await Task.Delay(TimeSpan.FromMinutes(4));
                try { await RefreshConfigAsync(api); } catch { }
            }
        });
    }

    internal static void LogTiming(string detail)
    {
        try
        {
            Directory.CreateDirectory(DataPaths.Logs);
            File.AppendAllText(Path.Combine(DataPaths.Logs, "launch-timing.log"),
                $"{DateTime.Now:s} {detail}{Environment.NewLine}");
        }
        catch { }
    }
}
