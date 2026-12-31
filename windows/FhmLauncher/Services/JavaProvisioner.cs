using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace FhmLauncher.Services;

/// <summary>
/// Java 运行环境准备：优先用本机已安装的 Java，其次用启动器文件夹里已下载的 JDK，
/// 都没有时自动从 Adoptium 镜像下载对应大版本（默认 Java 25），解压到 FhmLauncher\runtime。
/// 这样交付物只需要一个 exe，玩家不用自己装 Java。
/// </summary>
public static class JavaProvisioner
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(20)
    };

    /// <summary>找本机/内置的可用 Java（主版本 >= required），返回 java.exe，找不到返回 null。</summary>
    public static string FindSuitable(int required)
    {
        if (required <= 0) required = 21;

        // 1. 启动器自带 runtime
        try
        {
            if (Directory.Exists(DataPaths.Jre))
            {
                foreach (var exe in Directory.EnumerateFiles(DataPaths.Jre, "java.exe", SearchOption.AllDirectories))
                {
                    if (JavaScanner.MajorVersion(exe) >= required) return exe;
                }
            }
        }
        catch { }

        // 2. 本机扫描结果，取满足要求的最低版本
        try
        {
            return JavaScanner.Scan()
                .Select(rt => Path.Combine(rt.Path, "bin", "java.exe"))
                .Where(File.Exists)
                .Where(exe => JavaScanner.MajorVersion(exe) >= required)
                .OrderBy(JavaScanner.MajorVersion)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    public static string BundledJava(int required) => FindSuitable(required);

    /// <summary>
    /// 确保有可用 Java。返回 java.exe 绝对路径。
    /// </summary>
    public static async Task<string> EnsureAsync(int required, IProgress<(double Percent, string Message)> progress, CancellationToken ct)
    {
        var found = FindSuitable(required);
        if (found != null) return found;

        Directory.CreateDirectory(DataPaths.Jre);
        Directory.CreateDirectory(DataPaths.Downloads);

        progress?.Report((0, $"获取 Java {required} 下载信息…"));
        var api = $"https://api.adoptium.net/v3/assets/latest/{required}/hotspot?architecture=x64&image_type=jdk&os=windows&vendor=eclipse";
        using var apiRes = await Http.GetAsync(api, ct);
        apiRes.EnsureSuccessStatusCode();
        var arr = JsonNode.Parse(await apiRes.Content.ReadAsStringAsync(ct)) as JsonArray;
        var pkg = arr?.FirstOrDefault()?["binary"]?["package"];
        var name = pkg?["name"]?.ToString();
        var link = pkg?["link"]?.ToString();
        var size = pkg?["size"]?.GetValue<long>() ?? 0;
        var checksum = pkg?["checksum"]?.ToString()?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(link))
            throw new InvalidOperationException("没有拿到 Java 下载地址，请检查网络后重试");

        var zip = Path.Combine(DataPaths.Downloads, $"jdk-{required}.zip");
        var zipOk = File.Exists(zip) && (size <= 0 || new FileInfo(zip).Length == size);
        if (zipOk && checksum.Length > 0)
        {
            var actual = await ComputeSha256Async(zip, ct);
            if (!string.Equals(actual, checksum, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(zip); } catch { }
                zipOk = false;
            }
        }
        if (!zipOk)
        {
            // 国内优先清华镜像（同文件名），失败再回 GitHub
            var urls = new[]
            {
                $"https://mirrors.tuna.tsinghua.edu.cn/Adoptium/{required}/jdk/x64/windows/{name}",
                link
            };
            Exception last = null;
            foreach (var url in urls)
            {
                try
                {
                    await DownloadFileAsync(url, zip, size, checksum, progress, ct);
                    last = null;
                    break;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    last = ex;
                    try { File.Delete(zip); } catch { }
                }
            }
            if (last != null) throw new InvalidOperationException("Java 下载失败：" + last.Message, last);
        }

        progress?.Report((1, "正在解压 Java 运行环境…"));
        var dest = Path.Combine(DataPaths.Jre, $"jdk-{required}");
        var temp = Path.Combine(DataPaths.Jre, $".extract-{Guid.NewGuid():N}");
        try
        {
            await Task.Run(() => ZipFile.ExtractToDirectory(zip, temp, true), ct);
            var exe = Directory.EnumerateFiles(temp, "java.exe", SearchOption.AllDirectories)
                .FirstOrDefault(p => string.Equals(Path.GetFileName(Path.GetDirectoryName(p)), "bin", StringComparison.OrdinalIgnoreCase));
            if (exe == null) throw new InvalidOperationException("Java 压缩包结构异常，未找到 bin\\java.exe");

            // exe = <jdk根>\bin\java.exe
            var root = Directory.GetParent(Path.GetDirectoryName(exe)!)!.FullName;
            Directory.CreateDirectory(dest);
            foreach (var entry in Directory.EnumerateFileSystemEntries(root))
            {
                var target = Path.Combine(dest, Path.GetFileName(entry));
                if (Directory.Exists(entry))
                {
                    if (Directory.Exists(target)) Directory.Delete(target, true);
                    Directory.Move(entry, target);
                }
                else
                {
                    File.Copy(entry, target, true);
                }
            }
            var java = Path.Combine(dest, "bin", "java.exe");
            if (!File.Exists(java)) throw new InvalidOperationException("Java 安装后未找到 bin\\java.exe");
            try { File.Delete(zip); } catch { }
            progress?.Report((1, $"Java {required} 已就绪"));
            return java;
        }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
        }
    }

    private static async Task DownloadFileAsync(string url, string path, long expectedSize, string expectedSha256,
        IProgress<(double Percent, string Message)> progress, CancellationToken ct)
    {
        using var res = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();
        var total = res.Content.Headers.ContentLength ?? expectedSize;
        await using var input = await res.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[81920];
        long done = 0;
        var last = -1L;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await using (var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
        {
            while (true)
            {
                var read = await input.ReadAsync(buffer, ct);
                if (read <= 0) break;
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                var ms = clock.ElapsedMilliseconds;
                if (ms - last >= 300)
                {
                    last = ms;
                    var pct = total > 0 ? done / (double)total : 0;
                    progress?.Report((pct, $"下载 Java {FormatSize(done)} / {FormatSize(total)}"));
                }
            }
        }
        if (total > 0 && done < total)
            throw new IOException($"下载不完整（{FormatSize(done)} / {FormatSize(total)}）");
        if (expectedSha256.Length > 0)
        {
            var actual = await ComputeSha256Async(path, ct);
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Java 安装包 SHA256 校验失败");
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024 / 1024).ToString("0.0") + " GB";
        if (bytes >= 1024L * 1024) return (bytes / 1024.0 / 1024).ToString("0.0") + " MB";
        if (bytes >= 1024) return (bytes / 1024.0).ToString("0") + " KB";
        return bytes + " B";
    }
}
