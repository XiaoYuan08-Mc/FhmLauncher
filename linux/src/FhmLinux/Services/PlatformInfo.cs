using System.Runtime.InteropServices;

namespace FhmLinux.Services;

/// <summary>
/// Linux 数据布局（遵循 XDG）：
///   $XDG_DATA_HOME/FhmLauncher/minecraft   游戏数据（versions/libraries/assets/instances/saves）
///   $XDG_DATA_HOME/FhmLauncher/launcher    启动器数据（settings/auth/logs/cache/runtime）
/// 默认 $XDG_DATA_HOME 缺省为 ~/.local/share。可用 FHM_DATA_ROOT 覆盖，便于便携部署与自动化测试。
/// </summary>
public static class DataPaths
{
    public static readonly string Root;
    public static readonly string GameRoot;
    public static readonly string LauncherRoot;
    public static readonly string Versions;
    public static readonly string Instances;
    public static readonly string Libraries;
    public static readonly string Assets;
    public static readonly string Mods;
    public static readonly string Saves;
    public static readonly string Resourcepacks;
    public static readonly string Shaderpacks;
    public static readonly string Screenshots;
    public static readonly string GameLogs;
    public static readonly string Logs;
    public static readonly string Downloads;
    public static readonly string Jre;
    public static readonly string Config;
    public static readonly string Cache;

    static DataPaths()
    {
        var env = Environment.GetEnvironmentVariable("FHM_DATA_ROOT");
        Root = string.IsNullOrWhiteSpace(env) ? DefaultRoot() : env.Trim();

        GameRoot = Path.Combine(Root, "minecraft");
        LauncherRoot = Path.Combine(Root, "launcher");
        Versions = Path.Combine(GameRoot, "versions");
        Instances = Path.Combine(GameRoot, "instances");
        Libraries = Path.Combine(GameRoot, "libraries");
        Assets = Path.Combine(GameRoot, "assets");
        Mods = Path.Combine(GameRoot, "mods");
        Saves = Path.Combine(GameRoot, "saves");
        Resourcepacks = Path.Combine(GameRoot, "resourcepacks");
        Shaderpacks = Path.Combine(GameRoot, "shaderpacks");
        Screenshots = Path.Combine(GameRoot, "screenshots");
        GameLogs = Path.Combine(GameRoot, "logs");
        Logs = Path.Combine(LauncherRoot, "logs");
        Downloads = Path.Combine(LauncherRoot, "cache", "downloads");
        Cache = Path.Combine(LauncherRoot, "cache");
        Jre = Path.Combine(LauncherRoot, "runtime");
        Config = Path.Combine(LauncherRoot, "config");

        foreach (var dir in new[]
                 {
                     GameRoot, Versions, Instances, Libraries, Assets, Mods, Saves,
                     Resourcepacks, Shaderpacks, Screenshots, GameLogs,
                     LauncherRoot, Logs, Downloads, Jre, Config, Cache
                 })
        {
            try { Directory.CreateDirectory(dir); } catch { }
        }
    }

    private static string DefaultRoot()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (!string.IsNullOrWhiteSpace(xdg) && Path.IsPathRooted(xdg))
                return Path.Combine(xdg.Trim(), "FhmLauncher");
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, ".local", "share", "FhmLauncher");
        }
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, "Library", "Application Support", "FhmLauncher");
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FhmLauncher");
    }

    public static string InstanceDir(string id) => Path.Combine(Instances, Sanitize(id));
    public static string InstanceFile(string id) => Path.Combine(InstanceDir(id), "instance.json");
    public static string DownloadCache(string id, string version) =>
        Path.Combine(Downloads, Sanitize(id) + "-" + Sanitize(version) + ".zip");

    public static bool IsSafeId(string? id)
    {
        var text = (id ?? "").Trim();
        if (text.Length is 0 or > 128 || text is "." or "..") return false;
        return text.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-');
    }

    public static string Sanitize(string? name)
    {
        var parts = (name ?? "").Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries);
        var result = string.Join("_", parts).Trim();
        if (result.Length == 0) return "_";
        if (result is "." or "..") return "_" + result;
        return result;
    }
}

public static class PlatformInfo
{
    public static bool IsLinux { get; } = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
    public static bool IsMac { get; } = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
    public static bool IsWindows { get; } = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
    public static bool IsArm64 { get; } = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    public static string OsName => IsLinux ? "linux" : IsMac ? "osx" : "windows";
    public static string ArchRule => IsArm64 ? "arm64" : "x86_64";
    public static string ArchLabel => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
    public static string AdoptiumArch => IsArm64 ? "aarch64" : "x64";
    public static string AppVersion => "1.4.0";
    public static string BuildLabel => $"1.4.0 · Linux {ArchLabel}";

    public static string UiFont => IsLinux
        ? "Noto Sans CJK SC, Source Han Sans SC, Noto Sans SC, WenQuanYi Micro Hei, DejaVu Sans"
        : IsMac
            ? "SF Pro Text, PingFang SC, Helvetica Neue"
            : "Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI";

    /// <summary>Wayland / X11 会话，仅用于「关于」页展示，判断失败不影响功能。</summary>
    public static string SessionText
    {
        get
        {
            if (!IsLinux) return "";
            var type = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE");
            var desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP");
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(type)) parts.Add(type.ToUpperInvariant());
            if (!string.IsNullOrWhiteSpace(desktop)) parts.Add(desktop!.Split(':').FirstOrDefault() ?? desktop);
            return string.Join(" · ", parts);
        }
    }

    /// <summary>AppImage 运行时会把挂载点放进 APPDIR；用于「关于」页与更新提示。</summary>
    public static bool IsAppImage => IsLinux && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("APPDIR"));

    private static long? _physicalMb;

    public static long TotalPhysicalMb()
    {
        if (_physicalMb is { } cached) return cached;
        long mb = 0;
        try
        {
            if (IsLinux)
            {
                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    if (!line.StartsWith("MemTotal:", StringComparison.Ordinal)) continue;
                    var digits = new string(line.Skip(9).TakeWhile(c => char.IsDigit(c) || c == ' ').Where(char.IsDigit).ToArray());
                    if (long.TryParse(digits, out var kb) && kb > 0) mb = kb / 1024;
                    break;
                }
            }
            else if (IsMac)
            {
                var output = RunCapture("/usr/sbin/sysctl", "-n hw.memsize");
                if (long.TryParse(output.Trim(), out var bytes) && bytes > 0) mb = bytes / 1024 / 1024;
            }
            else
            {
                mb = (long)(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024 / 1024);
            }
        }
        catch { }
        if (mb <= 0) mb = (long)(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024 / 1024);
        _physicalMb = Math.Max(2048, mb);
        return _physicalMb.Value;
    }

    public static int RecommendedMemoryMb()
    {
        var physical = TotalPhysicalMb();
        var target = physical >= 15000 ? 4096 : physical >= 7000 ? 3072 : 2048;
        return (int)Math.Min(target, Math.Max(1536, physical - 2048));
    }

    public static void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            if (IsMac) { RunDetached("/usr/bin/open", url); return; }
            if (IsWindows) { RunDetached("cmd", "/c", "start", "", url); return; }
            // 桌面环境差异大，按顺序试到第一个能启动的
            foreach (var (file, args) in new[]
                     {
                         ("xdg-open", new[] { url }),
                         ("gio", new[] { "open", url }),
                         ("kde-open5", new[] { url }),
                         ("kde-open", new[] { url }),
                         ("x-www-browser", new[] { url }),
                         ("sensible-browser", new[] { url })
                     })
            {
                if (RunDetached(file, args)) return;
            }
        }
        catch { }
    }

    public static void OpenPath(string path)
    {
        if (!Directory.Exists(path) && !File.Exists(path)) return;
        try
        {
            if (IsMac) { RunDetached("/usr/bin/open", path); return; }
            if (IsWindows) { RunDetached("explorer", path); return; }
            if (RunDetached("xdg-open", path)) return;
            RunDetached("gio", "open", path);
        }
        catch { }
    }

    public static string ReadLogTail(string path, int lines)
    {
        try
        {
            if (!File.Exists(path)) return "";
            var all = File.ReadAllLines(path);
            return string.Join(Environment.NewLine, all.Skip(Math.Max(0, all.Length - lines)));
        }
        catch { return ""; }
    }

    /// <summary>PATH 里找可执行文件；找不到返回 null。</summary>
    public static string? Which(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (name.Contains('/')) return File.Exists(name) ? name : null;
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    private static bool RunDetached(string file, params string[] args)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(file)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            System.Diagnostics.Process.Start(psi);
            return true;
        }
        catch { return false; }
    }

    private static string RunCapture(string file, string args)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(file, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p == null) return "";
            // 原来的 ReadToEnd() 是同步阻塞的，子进程挂住时会把 UI 线程一起卡死（WaitForExit 的超时等于没写）
            var stdout = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(4000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return "";
            }
            return stdout.Wait(1000) ? stdout.Result : "";
        }
        catch { return ""; }
    }
}
