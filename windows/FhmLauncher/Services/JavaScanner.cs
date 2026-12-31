using System.IO;
using System.Runtime.InteropServices;

namespace FhmLauncher.Services;

/// <summary>本机硬件信息（物理内存总量），供设置页内存上限使用。</summary>
public static class HardwareInfo
{
    [StructLayout(LayoutKind.Sequential)]
    private class MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
        public MEMORYSTATUSEX() { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

    /// <summary>物理内存总量（MB）；取不到时回退到 GC 可用内存估算。</summary>
    public static int TotalPhysicalMb()
    {
        try
        {
            var status = new MEMORYSTATUSEX();
            if (GlobalMemoryStatusEx(status) && status.ullTotalPhys > 0)
                return (int)(status.ullTotalPhys / 1024 / 1024);
        }
        catch { /* 忽略，走兜底 */ }
        return (int)(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024 / 1024);
    }

    /// <summary>当前可用物理内存（MB）。启动前是否值得压缩工作集用它来判断。</summary>
    public static int AvailablePhysicalMb()
    {
        try
        {
            var status = new MEMORYSTATUSEX();
            if (GlobalMemoryStatusEx(status) && status.ullAvailPhys > 0)
                return (int)(status.ullAvailPhys / 1024 / 1024);
        }
        catch { /* 忽略 */ }
        return TotalPhysicalMb();
    }
}

/// <summary>扫描本机 Java 运行时（常见安装目录 + JAVA_HOME），用于设置页下拉选择。</summary>
public static class JavaScanner
{
    public record JavaRuntime(string Path, string Version);

    private static readonly (Environment.SpecialFolder Root, string Sub)[] Roots =
    {
        (Environment.SpecialFolder.ProgramFiles, "Java"),
        (Environment.SpecialFolder.ProgramFiles, "Eclipse Adoptium"),
        (Environment.SpecialFolder.ProgramFiles, "Zulu"),
        (Environment.SpecialFolder.ProgramFiles, "BellSoft"),
        (Environment.SpecialFolder.ProgramFiles, "Microsoft"),
        (Environment.SpecialFolder.ProgramFiles, "Amazon Corretto"),
        (Environment.SpecialFolder.ProgramFilesX86, "Java"),
        (Environment.SpecialFolder.LocalApplicationData, @"Programs\Eclipse Adoptium"),
        (Environment.SpecialFolder.LocalApplicationData, @"Programs\Microsoft")
    };

    private static List<JavaRuntime> _cache;
    private static DateTime _cacheAtUtc = DateTime.MinValue;
    private static readonly object CacheSync = new();
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(90);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> MajorCache = new();

    /// <summary>后台预热一次扫描，点启动时直接命中缓存。</summary>
    public static void Warm() => _ = Task.Run(() => Scan());

    public static void Invalidate()
    {
        lock (CacheSync)
        {
            _cache = null;
            _cacheAtUtc = DateTime.MinValue;
        }
    }

    /// <summary>扫描本机 Java；90 秒内重复调用走缓存，避免启动路径上重复扫盘、起子进程。</summary>
    public static List<JavaRuntime> Scan()
    {
        lock (CacheSync)
        {
            if (_cache != null && DateTime.UtcNow - _cacheAtUtc < CacheTtl)
                return _cache;
        }

        var list = ScanUncached();
        lock (CacheSync)
        {
            _cache = list;
            _cacheAtUtc = DateTime.UtcNow;
        }
        return list;
    }

    private static List<JavaRuntime> ScanUncached()
    {
        var list = new List<JavaRuntime>();

        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome)) AddIfRuntime(list, javaHome);

        foreach (var (root, sub) in Roots)
        {
            var dir = Path.Combine(Environment.GetFolderPath(root), sub);
            if (!Directory.Exists(dir)) continue;
            foreach (var child in Directory.EnumerateDirectories(dir)) AddIfRuntime(list, child);
        }

        ScanScoop(list);
        ScanPathJava(list);
        return list.OrderByDescending(r => r.Version).ToList();
    }

    /// <summary>scoop 安装的 JDK：apps\&lt;name&gt;\current 或 apps\&lt;name&gt;\&lt;version&gt;。</summary>
    private static void ScanScoop(List<JavaRuntime> list)
    {
        var roots = new List<string>();
        var scoop = Environment.GetEnvironmentVariable("SCOOP");
        if (!string.IsNullOrWhiteSpace(scoop)) roots.Add(Path.Combine(scoop, "apps"));
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        roots.Add(Path.Combine(profile, "scoop", "apps"));

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed) continue;
                roots.Add(Path.Combine(drive.RootDirectory.FullName, "scoop", "apps"));
            }
        }
        catch { /* 驱动器枚举失败忽略 */ }

        foreach (var root in roots)
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (var app in Directory.EnumerateDirectories(root))
                {
                    var name = Path.GetFileName(app);
                    if (!name.Contains("jdk", StringComparison.OrdinalIgnoreCase) &&
                        !name.Contains("java", StringComparison.OrdinalIgnoreCase)) continue;
                    AddIfRuntime(list, Path.Combine(app, "current"));
                    foreach (var version in Directory.EnumerateDirectories(app)) AddIfRuntime(list, version);
                }
            }
            catch { /* 单个目录读取失败忽略 */ }
        }
    }

    /// <summary>PATH 上的 java.exe：用于兜底识别未装进标准目录的 JDK。</summary>
    private static void ScanPathJava(List<JavaRuntime> list)
    {
        try
        {
            var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var segment in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var exe = Path.Combine(segment.Trim(), "java.exe");
                if (!File.Exists(exe)) continue;
                var home = Path.GetDirectoryName(segment.Trim());
                if (home != null) AddIfRuntime(list, home);
            }
        }
        catch { /* PATH 解析失败忽略 */ }
    }

    private static void AddIfRuntime(List<JavaRuntime> list, string dir)
    {
        try
        {
            var home = FindJavaHome(dir, 0);
            if (home == null) return;
            if (list.Any(r => string.Equals(r.Path, home, StringComparison.OrdinalIgnoreCase))) return;
            list.Add(new JavaRuntime(home, ReadVersion(home)));
        }
        catch { /* 单个目录读取失败忽略 */ }
    }

    /// <summary>兼容 scoop 版本目录里再套一层 JDK 根目录的情况（如 jdk-25.0.5.1+2\bin\java.exe）。</summary>
    private static string FindJavaHome(string dir, int depth)
    {
        if (string.IsNullOrWhiteSpace(dir)) return null;
        if (File.Exists(Path.Combine(dir, "bin", "javaw.exe")) ||
            File.Exists(Path.Combine(dir, "bin", "java.exe")))
            return dir;
        if (depth >= 2) return null;
        try
        {
            foreach (var child in Directory.EnumerateDirectories(dir))
            {
                var found = FindJavaHome(child, depth + 1);
                if (found != null) return found;
            }
        }
        catch { }
        return null;
    }

    private static string ReadVersion(string dir)
    {
        try
        {
            var release = Path.Combine(dir, "release");
            if (File.Exists(release))
            {
                foreach (var line in File.ReadLines(release))
                {
                    if (!line.StartsWith("JAVA_VERSION=")) continue;
                    return line.Substring("JAVA_VERSION=".Length).Trim('"');
                }
            }

            // 有些 scoop 解压目录没有 release 文件，直接问 java 自己
            var exe = Path.Combine(dir, "bin", "java.exe");
            if (!File.Exists(exe)) return "";
            var psi = new System.Diagnostics.ProcessStartInfo(exe, "-version")
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p == null) return "";
            var stderrTask = p.StandardError.ReadToEndAsync();
            // 个别被杀毒/安全软件挂钩的 java.exe 会卡住不退，ReadToEnd 会把调用它的线程（可能正是界面线程）拖死，
            // 这里限时 8 秒，超时直接杀进程。
            if (!p.WaitForExit(8000))
            {
                try { p.Kill(true); } catch { }
            }
            string text;
            try
            {
                text = stderrTask.Wait(TimeSpan.FromSeconds(2)) ? stderrTask.Result : "";
            }
            catch { text = ""; }
            var m = System.Text.RegularExpressions.Regex.Match(text, "version \"([^\"]+)\"");
            return m.Success ? m.Groups[1].Value : "";
        }
        catch { /* 读取失败忽略 */ }
        return "";
    }

    /// <summary>把 "17.0.21" / "1.8.0_362" 这样的版本串转成主版本号。</summary>
    public static int MajorFromVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version)) return 0;
        var parts = version.Split('.');
        int.TryParse(parts[0], out var first);
        if (first == 1 && parts.Length > 1) int.TryParse(parts[1], out first);
        return first;
    }

    /// <summary>从 java.exe 路径反查主版本号（读同目录上一级的 release 文件），结果按路径缓存。</summary>
    public static int MajorVersion(string javaExe)
    {
        if (string.IsNullOrWhiteSpace(javaExe)) return 0;
        var key = javaExe.ToLowerInvariant();
        if (MajorCache.TryGetValue(key, out var cached)) return cached;
        var home = Path.GetDirectoryName(Path.GetDirectoryName(javaExe));
        if (string.IsNullOrWhiteSpace(home)) return 0;
        var major = MajorFromVersion(ReadVersion(home));
        if (major > 0) MajorCache[key] = major;
        return major;
    }
}
