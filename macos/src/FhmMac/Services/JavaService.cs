using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FhmMac.Models;

namespace FhmMac.Services;

/// <summary>
/// Java 运行时：优先用设置里指定的、其次扫本机 JDK，最后从 Adoptium 下载对应大版本。
/// macOS 的 JDK 在 Contents/Home/bin/java，扫描时要认这一层。
/// </summary>
public static class JavaService
{
    private static readonly List<JavaRuntime> Cache = new();
    private static readonly object Gate = new();

    public static async Task<List<JavaRuntime>> ScanAsync(bool force = false, CancellationToken ct = default)
    {
        lock (Gate)
        {
            if (!force && Cache.Count > 0) return Cache.ToList();
        }

        var candidates = new List<(string Path, string Source)>();
        void Add(string path, string source)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            if (candidates.Any(c => string.Equals(c.Path, path, StringComparison.Ordinal))) return;
            candidates.Add((path, source));
        }

        // 启动器自带
        try
        {
            if (Directory.Exists(DataPaths.Jre))
            {
                foreach (var java in Directory.EnumerateFiles(DataPaths.Jre, "java", SearchOption.AllDirectories))
                {
                    var normalized = java.Replace('\\', '/');
                    if (normalized.EndsWith("/bin/java", StringComparison.Ordinal)) Add(java, "内置");
                }
            }
        }
        catch { }

        // macOS 标准 JDK 目录
        foreach (var root in new[]
                 {
                     "/Library/Java/JavaVirtualMachines",
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Java", "JavaVirtualMachines")
                 })
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (var home in Directory.EnumerateDirectories(root))
                {
                    Add(Path.Combine(home, "Contents", "Home", "bin", "java"), "系统 JDK");
                }
            }
            catch { }
        }

        // Homebrew（Apple Silicon / Intel）
        foreach (var root in new[] { "/opt/homebrew/opt", "/usr/local/opt" })
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (var dir in Directory.EnumerateDirectories(root, "openjdk*"))
                {
                    Add(Path.Combine(dir, "bin", "java"), "Homebrew");
                    Add(Path.Combine(dir, "libexec", "openjdk.jdk", "Contents", "Home", "bin", "java"), "Homebrew");
                }
            }
            catch { }
        }

        // /usr/libexec/java_home
        try
        {
            var home = await RunCaptureAsync("/usr/libexec/java_home", "", ct);
            var path = Path.Combine(home.Trim(), "bin", "java");
            Add(path, "java_home");
        }
        catch { }

        // PATH 里的 java（经 which 解析）
        try
        {
            var which = await RunCaptureAsync("/usr/bin/which", "java", ct);
            Add(which.Trim(), "PATH");
        }
        catch { }

        var result = new List<JavaRuntime>();
        foreach (var (path, source) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var version = await VersionAsync(path, ct);
            var major = ParseMajor(version);
            if (major <= 0) continue;
            result.Add(new JavaRuntime(RealPath(path), version, major, source));
        }

        result = result
            .GroupBy(r => r.Path, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderBy(r => r.Major)
            .ThenBy(r => r.Path, StringComparer.Ordinal)
            .ToList();

        lock (Gate)
        {
            Cache.Clear();
            Cache.AddRange(result);
        }
        return result;
    }

    public static async Task<JavaRuntime?> FindSuitableAsync(int required, CancellationToken ct = default)
    {
        if (required <= 0) required = 21;
        var runtimes = await ScanAsync(false, ct);
        return runtimes.Where(r => r.Major >= required).OrderBy(r => r.Major).FirstOrDefault();
    }

    public static async Task<int> MajorVersionAsync(string javaPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(javaPath) || !File.Exists(javaPath)) return 0;
        var version = await VersionAsync(javaPath, ct);
        return ParseMajor(version);
    }

    public static async Task<string> VersionAsync(string javaPath, CancellationToken ct = default)
    {
        try
        {
            var psi = new ProcessStartInfo(javaPath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-version");
            using var p = Process.Start(psi);
            if (p == null) return "";
            var stderr = p.StandardError.ReadToEndAsync(ct);
            var stdout = p.StandardOutput.ReadToEndAsync(ct);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            try { await p.WaitForExitAsync(cts.Token); } catch { try { p.Kill(true); } catch { } }
            // 进程被杀或提前退出时，读流有可能一直不结束：单独限时，别把调用方（可能是 UI 线程）卡死
            var text = await CombinedOutputAsync(stderr, stdout);
            var m = Regex.Match(text, "version \"(?<v>[^\"]+)\"");
            return m.Success ? m.Groups["v"].Value : text.Split('\n').FirstOrDefault()?.Trim() ?? "";
        }
        catch { return ""; }
    }

    private static async Task<string> CombinedOutputAsync(Task<string> stderr, Task<string> stdout)
    {
        var text = await Task.WhenAll(ReadWithTimeoutAsync(stderr), ReadWithTimeoutAsync(stdout));
        return text[0] + text[1];
    }

    private static async Task<string> ReadWithTimeoutAsync(Task<string> read)
    {
        try { return await read.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch { return ""; }
    }

    public static int ParseMajor(string version)
    {
        if (string.IsNullOrWhiteSpace(version)) return 0;
        var m = Regex.Match(version, @"^(?<a>\d+)(?:\.(?<b>\d+))?");
        if (!m.Success) return 0;
        var a = int.Parse(m.Groups["a"].Value);
        if (a == 1 && m.Groups["b"].Success && int.TryParse(m.Groups["b"].Value, out var b)) return b;
        return a;
    }

    /// <summary>确保有可用 Java；没有就下载 Adoptium JDK。返回 java 可执行文件路径。</summary>
    public static async Task<string> EnsureAsync(int required, IProgress<LaunchProgressInfo>? progress, CancellationToken ct)
    {
        if (required <= 0) required = 21;
        var found = await FindSuitableAsync(required, ct);
        if (found != null) return found.Path;

        progress?.Report(new LaunchProgressInfo("java", 0, $"准备下载 Java {required}…"));
        Directory.CreateDirectory(DataPaths.Jre);
        Directory.CreateDirectory(DataPaths.Downloads);

        var api = $"https://api.adoptium.net/v3/assets/latest/{required}/hotspot?architecture={PlatformInfo.AdoptiumArch}&image_type=jdk&os=mac&vendor=eclipse";
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("FhmLauncher/" + PlatformInfo.AppVersion);
        var jsonText = await http.GetStringAsync(api, ct);
        var root = JsonNode.Parse(jsonText);
        var first = J.Array(root).FirstOrDefault();
        var pkg = J.Node(J.Node(first, "binary"), "package");
        var name = J.Str(J.Node(pkg, "name"));
        var link = J.Str(J.Node(pkg, "link"));
        var checksum = J.Str(J.Node(pkg, "checksum")).Trim();
        var size = J.Long(J.Node(pkg, "size"));
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(link))
            throw new InvalidOperationException("没有拿到 Java 下载地址，请检查网络后重试");

        var archive = Path.Combine(DataPaths.Downloads, $"jdk-{required}-{PlatformInfo.AdoptiumArch}.tar.gz");
        var ok = File.Exists(archive) && (size <= 0 || new FileInfo(archive).Length == size);
        if (ok && checksum.Length > 0)
        {
            var actual = await Sha256Async(archive, ct);
            if (!string.Equals(actual, checksum, StringComparison.OrdinalIgnoreCase)) { TryDelete(archive); ok = false; }
        }
        if (!ok)
        {
            var urls = new List<string> { link };
            if (link.Contains("github.com", StringComparison.OrdinalIgnoreCase))
                urls.Add("https://gh-proxy.com/" + link);
            var client = new ApiClient();
            Exception? last = null;
            foreach (var url in urls)
            {
                try
                {
                    var progressReporter = progress == null
                        ? null
                        : new Progress<(long d, long t)>(p => progress.Report(new LaunchProgressInfo("java",
                            p.t > 0 ? Math.Min(95, p.d * 95.0 / p.t) : 0,
                            $"下载 Java {FormatSize(p.d)} / {FormatSize(p.t)}")));
                    await client.DownloadFileAsync(url, archive, progressReporter, ct, size, segmentCap: 8);
                    last = null;
                    break;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    last = ex;
                    TryDelete(archive);
                }
            }
            if (last != null) throw new InvalidOperationException("Java 下载失败：" + last.Message, last);
            if (checksum.Length > 0)
            {
                var actual = await Sha256Async(archive, ct);
                if (!string.Equals(actual, checksum, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(archive);
                    throw new InvalidOperationException("Java 安装包 SHA256 校验失败，请重试");
                }
            }
        }

        progress?.Report(new LaunchProgressInfo("java", 96, "解压 Java 运行环境…"));
        var dest = Path.Combine(DataPaths.Jre, $"jdk-{required}-{PlatformInfo.AdoptiumArch}");
        var temp = Path.Combine(DataPaths.Jre, $".extract-{Guid.NewGuid():N}");
        try
        {
            if (Directory.Exists(dest)) Directory.Delete(dest, true);
            Directory.CreateDirectory(temp);
            var extracted = await ExtractTarGzAsync(archive, temp, ct);
            var java = Directory.EnumerateFiles(temp, "java", SearchOption.AllDirectories)
                .FirstOrDefault(p => p.Replace('\\', '/').EndsWith("/bin/java", StringComparison.Ordinal));
            if (java == null) throw new InvalidOperationException("Java 压缩包结构异常，未找到 bin/java");
            var javaDir = Path.GetDirectoryName(java)!;
            var binDir = Path.GetDirectoryName(javaDir)!;
            var home = Path.GetDirectoryName(binDir)!;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            Directory.Move(home, dest);
            var finalJava = Path.Combine(dest, "bin", "java");
            if (!File.Exists(finalJava)) throw new InvalidOperationException("Java 安装后未找到 bin/java");
            TryDelete(archive);
            progress?.Report(new LaunchProgressInfo("java", 100, $"Java {required} 已就绪"));
            lock (Gate) Cache.Clear();
            return finalJava;
        }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
        }
    }

    private static async Task<string> ExtractTarGzAsync(string archive, string targetDir, CancellationToken ct)
    {
        var tar = PlatformInfo.IsMac ? "/usr/bin/tar" : "tar";
        try
        {
            var psi = new ProcessStartInfo(tar)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-xzf");
            psi.ArgumentList.Add(archive);
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(targetDir);
            using var p = Process.Start(psi);
            if (p != null)
            {
                // 重定向了管道却没人读，输出超过管道缓冲（约 64K）时 tar 会阻塞，WaitForExitAsync 永远等下去
                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                await p.WaitForExitAsync(ct);
                await Task.WhenAll(outTask, errTask);
                if (p.ExitCode == 0) return targetDir;
            }
        }
        catch { }

        // 没有 tar 或执行失败时用 .NET 解压（保留目录与文件，符号链接降级为跳过）
        await using var file = File.OpenRead(archive);
        await using var gz = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new TarReader(gz);
        var root = Path.GetFullPath(targetDir);
        TarEntry? entry;
        while ((entry = reader.GetNextEntry()) != null)
        {
            ct.ThrowIfCancellationRequested();
            var name = entry.Name.Replace('\\', '/').TrimStart('/');
            if (name.Length == 0 || name.Contains("..")) continue;
            var full = Path.GetFullPath(Path.Combine(root, name));
            if (!full.StartsWith(root, StringComparison.Ordinal)) continue;
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(full);
                    break;
                case TarEntryType.RegularFile:
                case TarEntryType.V7RegularFile:
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    entry.ExtractToFile(full, overwrite: true);
                    break;
            }
        }
        return targetDir;
    }

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "未知";
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.0") + " KB";
        if (bytes < 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024).ToString("0.0") + " MB";
        return (bytes / 1024.0 / 1024.0 / 1024.0).ToString("0.00") + " GB";
    }

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static string RealPath(string path)
    {
        try { return new FileInfo(path).ResolveLinkTarget(true)?.FullName ?? Path.GetFullPath(path); }
        catch { return path; }
    }

    private static async Task<string> RunCaptureAsync(string file, string args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (!string.IsNullOrEmpty(args)) psi.ArgumentList.Add(args);
        using var p = Process.Start(psi);
        if (p == null) return "";
        // 探测命令（java -version、update-alternatives …）遇到坏掉的运行时可能一直不回话，必须给个上限
        var stdout = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try { await p.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            return "";
        }
        return stdout.Wait(1000) ? stdout.Result : "";
    }
}
