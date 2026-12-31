using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using FhmLauncher.Models;

namespace FhmLauncher.Services;

internal sealed class MrpackResult
{
    public string Name { get; init; } = "";
    public string Version { get; init; } = "";
    public string McVersion { get; init; } = "";
    public string Loader { get; init; } = "fabric";
    public string LoaderVersion { get; init; } = "";
    public int FileCount { get; init; }
}

/// <summary>
/// Modrinth .mrpack 安装器：解析 modrinth.index.json，逐文件下载并校验 SHA1/SHA256，
/// 再合并 overrides / client-overrides；不再向实例补装握手 mod。
/// </summary>
internal static class MrpackInstaller
{
    private sealed class PackFile
    {
        public string Path { get; init; } = "";
        public string Url { get; init; } = "";
        public string Sha1 { get; init; } = "";
        public string Sha512 { get; init; } = "";
        public long Size { get; init; }
    }

    private sealed class PackPlan
    {
        public string Name { get; init; } = "";
        public string Version { get; init; } = "";
        public string McVersion { get; set; } = "";
        public string LoaderVersion { get; init; } = "";
        public List<PackFile> Files { get; } = new();
        public long KnownBytes { get; set; }
    }

    private sealed class PreparedFile
    {
        public PackFile File { get; init; } = null!;
        public string Relative { get; init; } = "";
        public string Dest { get; init; } = "";
        public string Part { get; init; } = "";
    }

    private static long _lastUiReportTicks;

    /// <summary>
    /// 进度回调轻量节流。64 个文件并发时每个文件都往 UI 线程投递进度，
    /// 不节流会把消息队列塞满、界面明显掉帧。字节数累加不受影响，只压显示频率。
    /// </summary>
    private static bool ThrottleUiReport(int minIntervalMs = 80)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastUiReportTicks);
        if (now - last < minIntervalMs) return false;
        return Interlocked.CompareExchange(ref _lastUiReportTicks, now, last) == last;
    }

    public static bool HasIndex(string archivePath)
    {
        try
        {
            using var archive = ZipSupport.OpenRead(archivePath);
            return FindIndex(archive) != null;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<MrpackResult> InstallAsync(string archivePath, string instanceDir, ModpackInfo pack,
        ApiClient api, IProgress<ModpackProgress> progress, CancellationToken ct)
    {
        using var archive = ZipSupport.OpenRead(archivePath);
        var indexEntry = FindIndex(archive) ?? throw new InvalidOperationException("整合包不是有效的 mrpack：缺少 modrinth.index.json");
        var plan = ParsePlan(indexEntry);
        if (string.IsNullOrWhiteSpace(plan.McVersion)) plan.McVersion = pack.McVersion;
        if (string.IsNullOrWhiteSpace(plan.McVersion))
            throw new InvalidOperationException("mrpack 没有声明 Minecraft 版本，无法装配客户端");

        Directory.CreateDirectory(instanceDir);
        var root = Path.GetFullPath(instanceDir);
        var files = plan.Files;
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        progress.Report(new ModpackProgress(InstallStage.Verify, 45,
            "mrpack 清单校验通过，开始校验整合包文件…", 0, plan.KnownBytes));

        var prepared = new List<PreparedFile>(files.Count);
        for (var i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var file = files[i];
            var relative = SafeRelative(file.Path);
            if (!hashes.Add(relative))
                throw new InvalidOperationException($"mrpack 包含重复路径：{relative}");
            var dest = SafeCombine(root, relative);
            EnsureParent(dest);
            prepared.Add(new PreparedFile
            {
                File = file,
                Relative = relative,
                Dest = dest,
                Part = dest + ".fhm-part"
            });
        }

        // 大文件先下：按清单顺序下的话，最后往往剩几个几十 MB 的 mod 单独跑，
        // 前面几十个小文件早跑完了，连接空转等尾巴。
        prepared.Sort((a, b) => b.File.Size.CompareTo(a.File.Size));

        // cdn.modrinth.com 走的是 Fastly 边缘，同一 IP 上并发连接一多就集体不回包
        // （实测 16 条并发里有 13 条卡满 60 秒）。原来的 64 个文件同时下、每个再切
        // 24 段，等于瞬间几百条连接，必然大面积超时；第一条报错又会取消整批，
        // 玩家只看到「连接 cdn.modrinth.com 失败」。现在改成按文件限流、单文件单连接，
        // 失败的文件降并发重试，不再让一个文件把整包装备推倒重来。
        var totalFiles = prepared.Count;
        var completedFiles = 0;
        var downloadedBytes = 0L;
        var pending = new List<PreparedFile>(totalFiles);
        var firstError = default(Exception);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        void ReportDownload(string message)
        {
            if (!ThrottleUiReport()) return;
            var done = Interlocked.Read(ref downloadedBytes);
            var pct = plan.KnownBytes > 0
                ? 45 + Math.Min(39.5, done * 39.5 / plan.KnownBytes)
                : 45 + Math.Min(39.5, Volatile.Read(ref completedFiles) * 39.5 / Math.Max(1, totalFiles));
            progress.Report(new ModpackProgress(InstallStage.Download, Math.Min(84, pct), message,
                done, plan.KnownBytes));
        }

        async Task FetchAsync(PreparedFile item, CancellationToken token)
        {
            var lastReported = 0L;
            var reportGate = new object();
            // cdn.modrinth.com 单连接就能跑满，分段反而把连接数放大几十倍。
            var segmentCap = IsModrinthCdn(item.File.Url) ? 1 : 8;
            await api.DownloadFileAsync(item.File.Url, item.Part,
                new Progress<(long downloaded, long total)>(p =>
                {
                    long delta;
                    lock (reportGate)
                    {
                        delta = Math.Max(0, p.downloaded - lastReported);
                        lastReported = p.downloaded;
                    }
                    Interlocked.Add(ref downloadedBytes, delta);
                    ReportDownload($"并行下载整合包文件（已完成 {Volatile.Read(ref completedFiles)}/{totalFiles}）");
                }), token, item.File.Size > 0 ? item.File.Size : -1, segmentCap);

            await VerifyFileAsync(item.Part, item.File, token);
            File.Move(item.Part, item.Dest, overwrite: true);
            var done = Interlocked.Increment(ref completedFiles);
            if (ThrottleUiReport(60))
                progress.Report(new ModpackProgress(InstallStage.Verify,
                    45 + done * 40.0 / Math.Max(1, totalFiles),
                    $"已校验 {Path.GetFileName(item.Relative)}",
                    Interlocked.Read(ref downloadedBytes), plan.KnownBytes));
        }

        // 换版本时先复用本地已校验过的文件，避免把整包几百个 mod 全部重下。
        // 放在下载前串行做：反正只是本地哈希，几十个文件也就一两秒。
        foreach (var item in prepared)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(item.Dest)) { pending.Add(item); continue; }
            try
            {
                await VerifyFileAsync(item.Dest, item.File, ct);
                TryDelete(item.Part);
                var reused = Interlocked.Increment(ref completedFiles);
                Interlocked.Add(ref downloadedBytes,
                    item.File.Size > 0 ? item.File.Size : new FileInfo(item.Dest).Length);
                if (ThrottleUiReport())
                    progress.Report(new ModpackProgress(InstallStage.Verify,
                        45 + reused * 40.0 / Math.Max(1, totalFiles),
                        $"已复用 {Path.GetFileName(item.Relative)}（{reused}/{totalFiles}）",
                        Interlocked.Read(ref downloadedBytes), plan.KnownBytes));
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                TryDelete(item.Dest);
                pending.Add(item);
            }
        }

        // 整条线路彻底不通时，别让几十个文件各等满 20 秒超时。
        // 用最小的两个文件各拉 1KB，10 秒还没响应就直接报“线路不通”。
        if (pending.Count > 0 &&
            !await CanReachCdnAsync(api, pending.OrderBy(p => p.File.Size).Take(2).ToList(), ct))
        {
            var host = HostOf(pending[0].File.Url);
            Log($"probe failed host={host} elapsed={clock.ElapsedMilliseconds}ms");
            throw new IOException($"连不上 {host}。当前网络到下载源的线路不通，换个网络或开加速器后再点重试。");
        }

        // 一轮比一轮收着来：并发 8 → 2 → 1，前一轮没下来的文件留到下一轮。
        var rounds = new[]
        {
            new DownloadRound(prepared.Any(p => IsModrinthCdn(p.File.Url)) ? 8 : 32, 1),
            new DownloadRound(2, 2),
            new DownloadRound(1, 2)
        };

        foreach (var round in rounds)
        {
            if (pending.Count == 0) break;
            var roundInput = pending;
            var roundFailures = new System.Collections.Concurrent.ConcurrentBag<(PreparedFile File, Exception Error)>();
            var passSuccess = 0;
            using var roundCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var gate = new SemaphoreSlim(round.Concurrency, round.Concurrency);

            async Task WorkAsync(PreparedFile item)
            {
                var entered = false;
                try
                {
                    await gate.WaitAsync(roundCts.Token);
                    entered = true;
                    for (var attempt = 1; ; attempt++)
                    {
                        try
                        {
                            await FetchAsync(item, roundCts.Token);
                            Interlocked.Increment(ref passSuccess);
                            return;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception) when (attempt < round.Attempts)
                        {
                            TryDelete(item.Part);
                            await Task.Delay(TimeSpan.FromSeconds(1.5 * attempt), roundCts.Token);
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (OperationCanceledException)
                {
                    // 不是玩家取消，是这一轮被熔断：留到下一轮再试。
                    roundFailures.Add((item, null));
                }
                catch (Exception ex)
                {
                    roundFailures.Add((item, ex));
                    // 一整轮里一个都没成功、已经挂了 4 个，说明这条线路此刻整体不通，
                    // 别再让剩下几十个文件各等满 20 秒超时，直接降并发进下一轮。
                    if (Volatile.Read(ref passSuccess) == 0 && roundFailures.Count >= 4)
                        roundCts.Cancel();
                }
                finally
                {
                    if (entered) gate.Release();
                }
            }

            await Task.WhenAll(roundInput.Select(WorkAsync));
            pending = roundFailures.Select(f => f.File).Distinct().ToList();
            firstError ??= roundFailures.Select(f => f.Error).FirstOrDefault(e => e != null);

            if (pending.Count > 0)
            {
                Log($"round concurrency={round.Concurrency} failed={pending.Count}/{roundInput.Count} elapsed={clock.ElapsedMilliseconds}ms");
                ReportDownload($"还有 {pending.Count} 个文件没下完，降低并发重试…");
            }
        }

        if (pending.Count > 0)
        {
            var names = string.Join("、", pending.Take(3).Select(p => Path.GetFileName(p.Relative)));
            var host = HostOf(pending[0].File.Url);
            Log($"give-up host={host} failed={pending.Count} elapsed={clock.ElapsedMilliseconds}ms first={firstError?.Message}");
            throw new IOException(
                $"还有 {pending.Count} 个文件没下下来（{names} 等）。{host} 这会儿不稳，稍后点“重试”就行。",
                firstError);
        }

        await ExtractOverridesAsync(archive, root, progress, ct);

        return new MrpackResult
        {
            Name = plan.Name,
            Version = plan.Version,
            McVersion = plan.McVersion,
            Loader = "fabric",
            LoaderVersion = plan.LoaderVersion,
            FileCount = files.Count
        };
    }

    private static ZipArchiveEntry FindIndex(ZipArchive archive) =>
        archive.Entries.FirstOrDefault(e =>
            e.FullName.Replace('\\', '/').TrimStart('/').Equals("modrinth.index.json", StringComparison.OrdinalIgnoreCase));

    private static PackPlan ParsePlan(ZipArchiveEntry indexEntry)
    {
        using var reader = new StreamReader(indexEntry.Open());
        var node = JsonNode.Parse(reader.ReadToEnd()) as JsonObject
                   ?? throw new InvalidOperationException("mrpack 清单不是有效 JSON");
        var game = GetString(node["game"]);
        if (!string.Equals(game, "minecraft", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("mrpack 清单不是 Minecraft 整合包");

        var deps = node["dependencies"] as JsonObject;
        var mcVersion = GetString(deps?["minecraft"]);
        var fabricVersion = GetString(deps?["fabric-loader"]);
        if (string.IsNullOrWhiteSpace(fabricVersion))
        {
            if (deps?["quilt-loader"] != null)
                throw new InvalidOperationException("该 mrpack 使用 Quilt Loader，启动器目前只支持 Fabric");
            if (deps?["forge"] != null || deps?["neoforge"] != null)
                throw new InvalidOperationException("该 mrpack 使用 Forge/NeoForge，启动器目前只支持 Fabric");
            throw new InvalidOperationException("该 mrpack 没有声明 Fabric Loader，无法安装进服验证组件");
        }

        var plan = new PackPlan
        {
            Name = GetString(node["name"]),
            Version = GetString(node["versionId"]),
            McVersion = mcVersion,
            LoaderVersion = fabricVersion
        };

        if (node["files"] is JsonArray files)
        {
            foreach (var item in files.OfType<JsonObject>())
            {
                var clientEnv = GetString(item["env"]?["client"]);
                if (string.Equals(clientEnv, "unsupported", StringComparison.OrdinalIgnoreCase)) continue;

                var path = GetString(item["path"]);
                if (string.IsNullOrWhiteSpace(path))
                    throw new InvalidOperationException("mrpack 清单包含空文件路径");
                var url = (item["downloads"] as JsonArray)?
                    .Select(GetString)
                    .FirstOrDefault(IsHttps);
                if (string.IsNullOrWhiteSpace(url))
                    throw new InvalidOperationException($"mrpack 文件缺少 HTTPS 下载地址：{path}");

                var hashes = item["hashes"] as JsonObject;
                var size = GetLong(item["fileSize"]);
                plan.Files.Add(new PackFile
                {
                    Path = path,
                    Url = url,
                    Sha1 = GetString(hashes?["sha1"]),
                    Sha512 = GetString(hashes?["sha512"]),
                    Size = size
                });
                if (size > 0) plan.KnownBytes += size;
            }
        }

        if (plan.Files.Count == 0)
            throw new InvalidOperationException("mrpack 清单没有可安装的客户端文件");
        return plan;
    }

    private static async Task VerifyFileAsync(string path, PackFile file, CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length == 0)
            throw new InvalidOperationException($"下载失败：{file.Path}");
        if (file.Size > 0 && info.Length != file.Size)
            throw new InvalidOperationException($"文件大小不符：{file.Path}");

        if (string.IsNullOrWhiteSpace(file.Sha1) && string.IsNullOrWhiteSpace(file.Sha512))
            throw new InvalidOperationException($"mrpack 文件缺少哈希，已拒绝安装：{file.Path}");

        if (!string.IsNullOrWhiteSpace(file.Sha1))
        {
            var actual = await HashAsync(path, SHA1.Create(), ct);
            if (!actual.Equals(file.Sha1, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"SHA1 校验失败：{file.Path}");
        }
        if (!string.IsNullOrWhiteSpace(file.Sha512))
        {
            var actual = await HashAsync(path, SHA512.Create(), ct);
            if (!actual.Equals(file.Sha512, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"SHA512 校验失败：{file.Path}");
        }
    }

    private static async Task<string> HashAsync(string path, HashAlgorithm algorithm, CancellationToken ct)
    {
        using (algorithm)
        {
            await using var stream = File.OpenRead(path);
            var hash = await algorithm.ComputeHashAsync(stream, ct);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
    }

    private static async Task ExtractOverridesAsync(ZipArchive archive, string root,
        IProgress<ModpackProgress> progress, CancellationToken ct)
    {
        var entries = archive.Entries
            .Where(e => e.FullName.Replace('\\', '/').StartsWith("overrides/", StringComparison.OrdinalIgnoreCase)
                        || e.FullName.Replace('\\', '/').StartsWith("client-overrides/", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (entries.Count > 20000)
            throw new InvalidOperationException("mrpack overrides 文件数量异常，已拒绝解压");
        long unpackedBytes = 0;
        foreach (var entry in entries)
        {
            unpackedBytes += Math.Max(0, entry.Length);
            if (unpackedBytes > 8L * 1024 * 1024 * 1024)
                throw new InvalidOperationException("mrpack overrides 解压后体积异常，已拒绝解压");
        }
        var total = entries.Count;
        var done = 0;
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            var normalized = entry.FullName.Replace('\\', '/').TrimStart('/');
            var prefix = normalized.StartsWith("client-overrides/", StringComparison.OrdinalIgnoreCase)
                ? "client-overrides/"
                : "overrides/";
            // 目录条目会带结尾斜杠；先去掉再校验，否则 SafeRelative 会把它当成空路径段拒绝。
            var relative = normalized[prefix.Length..].TrimEnd('/');
            if (string.IsNullOrEmpty(relative)) continue;
            var dest = SafeCombine(root, SafeRelative(relative));
            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(dest);
            }
            else
            {
                EnsureParent(dest);
                entry.ExtractToFile(dest, overwrite: true);
            }
            done++;
            // 226 个配置文件逐个上报会把消息队列刷满，按时间节流；最后一条强制上报。
            if (done == total || ThrottleUiReport())
                progress.Report(new ModpackProgress(InstallStage.Extract,
                    85 + (total <= 0 ? 0 : done * 10.0 / total), $"合并整合包配置 {done}/{total}", 0, 0));
            await Task.Yield();
        }
    }

    private static string SafeRelative(string path)
    {
        var relative = path.Replace('\\', '/').Trim();
        while (relative.StartsWith("./", StringComparison.Ordinal)) relative = relative[2..];
        relative = relative.TrimStart('/');
        if (relative.Length == 0 || relative.Contains(':') ||
            relative.Split('/').Any(part => part is "" or "." or ".."))
            throw new InvalidOperationException($"mrpack 包含非法路径：{path}");
        return relative;
    }

    private static string SafeCombine(string root, string relative)
    {
        var fullRoot = Path.GetFullPath(root);
        var dest = Path.GetFullPath(Path.Combine(fullRoot, relative));
        if (dest != fullRoot && !dest.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"mrpack 包含越界路径：{relative}");
        return dest;
    }

    private static void EnsureParent(string path)
    {
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>一轮下载：同时下几个文件、每个文件最多试几次。</summary>
    private readonly record struct DownloadRound(int Concurrency, int Attempts);

    /// <summary>Modrinth 官方文件 CDN：并发连接一多就会被边缘节点拖死，走单连接。</summary>
    private static bool IsModrinthCdn(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Host.Equals("cdn.modrinth.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>批量下载前的连通性预检：任意一个样本能拉回 1KB 就算线路通。</summary>
    private static async Task<bool> CanReachCdnAsync(ApiClient api, List<PreparedFile> samples, CancellationToken ct)
    {
        foreach (var item in samples)
        {
            if (await api.ProbeAsync(item.File.Url, TimeSpan.FromSeconds(10), ct)) return true;
        }
        return false;
    }

    private static string HostOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "下载服务器";

    /// <summary>安装日志：只记线路和失败原因，玩家那边不用看到。</summary>
    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(DataPaths.Logs);
            File.AppendAllText(Path.Combine(DataPaths.Logs, "install.log"),
                $"{DateTime.Now:s} {message}{Environment.NewLine}");
        }
        catch { }
    }

    private static string GetString(JsonNode node) =>
        node == null ? "" : node.GetValueKind() == System.Text.Json.JsonValueKind.String ? node.GetValue<string>() : node.ToString();

    private static long GetLong(JsonNode node)
    {
        if (node == null) return 0;
        try { return node.GetValue<long>(); }
        catch { return 0; }
    }

    private static bool IsHttps(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
}


