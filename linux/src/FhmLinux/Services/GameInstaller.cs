using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using FhmLinux.Models;

namespace FhmLinux.Services;

public readonly record struct GameInstallProgress(string Stage, double Percent, string Message, long Done, long Total);

/// <summary>
/// 原版 + Fabric 装配。Linux 与 Windows 的差别集中在三处：
/// 1. rules 里 os.name=linux、os.arch=arm64/x86_64；
/// 2. natives 是 natives-linux / natives-linux-arm64，解压 .so；
/// 3. classpath 分隔符是冒号，启动参数模板不带任何 macOS 专用项。
/// </summary>
public sealed class GameInstaller
{
    private const string Bmcl = "https://bmclapi2.bangbang93.com";
    private const string FabricMeta = "https://meta.fabricmc.net";
    private const string OfficialManifest = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
    private const string OfficialAssets = "https://resources.download.minecraft.net";

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(25) };
    private readonly ApiClient _download = new();

    public bool UseMirror { get; set; } = true;

    public static List<string> InstalledVersions()
    {
        var list = new List<string>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(DataPaths.Versions))
            {
                var id = Path.GetFileName(dir);
                if (DataPaths.IsSafeId(id) && IsInstalled(id)) list.Add(id);
            }
        }
        catch { }
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

    public static bool IsInstalled(string id)
    {
        if (!DataPaths.IsSafeId(id)) return false;
        var dir = Path.Combine(DataPaths.Versions, id);
        var json = Path.Combine(dir, id + ".json");
        if (!File.Exists(json)) return false;
        var jar = Path.Combine(dir, id + ".jar");
        if (File.Exists(jar) && new FileInfo(jar).Length > 0) return true;
        try
        {
            var parent = JsonNode.Parse(File.ReadAllText(json))?["inheritsFrom"]?.ToString();
            if (string.IsNullOrWhiteSpace(parent) || !DataPaths.IsSafeId(parent)) return false;
            var parentJar = Path.Combine(DataPaths.Versions, parent, parent + ".jar");
            return File.Exists(parentJar) && new FileInfo(parentJar).Length > 0;
        }
        catch { return false; }
    }

    public async Task<List<string>> GetReleaseVersionsAsync(CancellationToken ct = default)
    {
        var manifest = await GetJsonAsync(new[]
        {
            $"{Bmcl}/mc/game/version_manifest_v2.json",
            OfficialManifest
        }, ct);
        var list = new List<string>();
        foreach (var node in J.Array(J.Node(manifest, "versions")))
        {
            if (J.Str(J.Node(node, "type")) == "release")
            {
                var id = J.Str(J.Node(node, "id"));
                if (DataPaths.IsSafeId(id)) list.Add(id);
            }
        }
        return list;
    }

    public async Task<string> GetLatestFabricLoaderAsync(string mcVersion, CancellationToken ct = default)
    {
        mcVersion = RequireSafeId(mcVersion);
        var list = await GetJsonAsync(new[] { $"{FabricMeta}/v2/versions/loader/{Uri.EscapeDataString(mcVersion)}" }, ct);
        foreach (var item in J.Array(list))
        {
            if (J.Bool(J.Node(J.Node(item, "loader"), "stable")))
                return J.Str(J.Node(J.Node(item, "loader"), "version"));
        }
        return J.Str(J.Node(J.Node(J.Array(list).FirstOrDefault(), "loader"), "version"));
    }

    public async Task<string> EnsureVersionAsync(string mcVersion, string loader, string loaderVersion,
        IProgress<GameInstallProgress>? progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(mcVersion)) throw new InvalidOperationException("版本号为空");
        mcVersion = RequireSafeId(mcVersion);
        await InstallVanillaAsync(mcVersion, progress, ct);

        if (string.IsNullOrWhiteSpace(loader) || loader.Equals("vanilla", StringComparison.OrdinalIgnoreCase))
            return mcVersion;
        if (!loader.Equals("fabric", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"暂不支持 {loader} 加载器；繁花梦客户端目前只装配原版与 Fabric");

        if (string.IsNullOrWhiteSpace(loaderVersion))
        {
            progress?.Report(new GameInstallProgress("fabric", 55, "解析 Fabric 加载器版本…", 0, 0));
            loaderVersion = await GetLatestFabricLoaderAsync(mcVersion, ct);
            if (string.IsNullOrWhiteSpace(loaderVersion))
                throw new InvalidOperationException($"{mcVersion} 暂无可用 Fabric 加载器");
        }
        return await InstallFabricAsync(mcVersion, loaderVersion, progress, ct);
    }

    public async Task InstallVanillaAsync(string id, IProgress<GameInstallProgress>? progress, CancellationToken ct)
    {
        id = RequireSafeId(id);
        var dir = Path.Combine(DataPaths.Versions, id);
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "natives"));

        progress?.Report(new GameInstallProgress("meta", 2, $"读取 {id} 版本信息…", 0, 0));
        var versionJson = await GetVersionJsonAsync(id, ct)
                          ?? throw new InvalidOperationException($"无法获取 {id} 的版本信息（网络或版本号不存在）");
        await File.WriteAllTextAsync(Path.Combine(dir, id + ".json"), versionJson.ToJsonString(), ct);

        var clientJar = Path.Combine(dir, id + ".jar");
        var clientInfo = J.Node(J.Node(versionJson, "downloads"), "client");
        var clientSha1 = J.Str(J.Node(clientInfo, "sha1"));
        var clientSize = J.Long(J.Node(clientInfo, "size"), -1);
        if (!await IsValidAsync(clientJar, clientSha1, clientSize, ct))
        {
            TryDelete(clientJar);
            progress?.Report(new GameInstallProgress("client", 8, $"下载客户端 {id}.jar…", 0, 0));
            var urls = new List<string>();
            if (UseMirror) urls.Add($"{Bmcl}/version/{id}/client");
            urls.Add(J.Str(J.Node(clientInfo, "url")));
            await DownloadAsync(urls, clientJar, ct,
                p => progress?.Report(new GameInstallProgress("client",
                    Math.Min(30, 8 + (p.Total > 0 ? p.Downloaded * 22.0 / p.Total : 0)),
                    $"下载客户端 {JavaService.FormatSize(p.Downloaded)} / {JavaService.FormatSize(p.Total)}",
                    p.Downloaded, p.Total)),
                clientSha1, clientSize);
        }
        else
        {
            progress?.Report(new GameInstallProgress("client", 30, "客户端已校验，检查依赖库…", 0, 0));
        }

        await InstallLibrariesAsync(versionJson, progress, 30, 55, ct, id);

        var assetFailures = 0;
        var assets = J.Node(versionJson, "assetIndex");
        if (assets != null)
        {
            try
            {
                var assetId = J.Str(J.Node(assets, "id"));
                if (!string.IsNullOrWhiteSpace(assetId) && DataPaths.IsSafeId(assetId))
                {
                    var indexPath = Path.Combine(DataPaths.Assets, "indexes", assetId + ".json");
                    var indexSha1 = J.Str(J.Node(assets, "sha1"));
                    var indexSize = J.Long(J.Node(assets, "size"), -1);
                    if (!await IsValidAsync(indexPath, indexSha1, indexSize, ct))
                    {
                        TryDelete(indexPath);
                        progress?.Report(new GameInstallProgress("assets", 88, "下载资源索引…", 0, 0));
                        var urls = new List<string>();
                        if (UseMirror) urls.Add($"{Bmcl}/assets/{assetId}");
                        urls.Add(J.Str(J.Node(assets, "url")));
                        await DownloadAsync(urls, indexPath, ct, null, indexSha1, indexSize);
                    }
                    assetFailures = await DownloadAssetsAsync(indexPath, progress, 90, 99, ct);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                assetFailures = 1;
                progress?.Report(new GameInstallProgress("assets", 99, "资源索引下载失败，已跳过资源文件", 0, 0));
                Log("assets-error.log", $"index={ex.Message}");
            }
        }

        progress?.Report(new GameInstallProgress("done", 100,
            assetFailures > 0 ? $"{id} 安装完成，{assetFailures} 个资源文件缺失（可重新安装补齐）" : $"{id} 安装完成", 0, 0));
    }

    private async Task<int> DownloadAssetsAsync(string indexPath, IProgress<GameInstallProgress>? progress,
        double from, double to, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("FHM_SKIP_ASSETS") == "1") return 0;
        if (!File.Exists(indexPath)) return 0;
        var index = JsonNode.Parse(await File.ReadAllTextAsync(indexPath, ct));
        var objects = J.Node(index, "objects") as JsonObject;
        if (objects == null) return 0;

        var tasks = new List<(string Hash, long Size)>();
        long totalBytes = 0;
        foreach (var kv in objects)
        {
            var hash = J.Str(J.Node(kv.Value, "hash"));
            var size = J.Long(J.Node(kv.Value, "size"));
            if (!IsSha1(hash)) continue;
            tasks.Add((hash, Math.Max(0, size)));
            totalBytes += Math.Max(0, size);
        }
        if (tasks.Count == 0) return 0;

        long done = 0;
        var pending = new List<(string Hash, long Size)>();
        foreach (var item in tasks)
        {
            var path = AssetObjectPath(item.Hash);
            if (File.Exists(path))
            {
                var length = new FileInfo(path).Length;
                if (length > 0 && (item.Size <= 0 || length == item.Size)) { done += item.Size; continue; }
            }
            pending.Add(item);
        }
        if (pending.Count == 0)
        {
            progress?.Report(new GameInstallProgress("assets", to, $"资源已齐（{tasks.Count} 个文件）", done, totalBytes));
            return 0;
        }

        var clock = Stopwatch.StartNew();
        var lastReport = -1000L;
        using var gate = new SemaphoreSlim(24, 24);
        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var completed = 0;

        void Report(bool force = false)
        {
            var ms = clock.ElapsedMilliseconds;
            if (!force && ms - lastReport < 400) return;
            lastReport = ms;
            var pct = totalBytes > 0 ? from + (to - from) * Math.Min(1.0, done / (double)totalBytes) : to;
            progress?.Report(new GameInstallProgress("assets", pct,
                $"下载资源 {completed}/{pending.Count} · {JavaService.FormatSize(done)} / {JavaService.FormatSize(totalBytes)}",
                done, totalBytes));
        }

        var workers = pending.Select(async item =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var path = AssetObjectPath(item.Hash);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        var urls = new List<string>();
                        if (UseMirror) urls.Add($"{Bmcl}/assets/{item.Hash}");
                        urls.Add($"{OfficialAssets}/{item.Hash[..2]}/{item.Hash}");
                        await DownloadAsync(urls, path, ct, null, item.Hash, item.Size);
                        break;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch when (attempt < 2) { await Task.Delay(500, ct); }
                }
                Interlocked.Add(ref done, item.Size);
                Interlocked.Increment(ref completed);
                Report();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { failures.Enqueue(item.Hash + "：" + ex.Message); }
            finally { gate.Release(); }
        }).ToList();

        await Task.WhenAll(workers);
        Report(true);
        if (!failures.IsEmpty)
        {
            var sample = string.Join("；", failures.Take(5));
            Log("assets-error.log", $"failed={failures.Count} {sample}");
        }
        return failures.Count;
    }

    private static string AssetObjectPath(string hash) => Path.Combine(DataPaths.Assets, "objects", hash[..2], hash);

    public async Task<string> InstallFabricAsync(string mcVersion, string loaderVersion,
        IProgress<GameInstallProgress>? progress, CancellationToken ct)
    {
        mcVersion = RequireSafeId(mcVersion);
        if (string.IsNullOrWhiteSpace(loaderVersion)) throw new InvalidOperationException("Fabric 加载器版本为空");
        progress?.Report(new GameInstallProgress("fabric", 60, "获取 Fabric 装配信息…", 0, 0));
        var profile = await GetJsonAsync(new[]
        {
            $"{FabricMeta}/v2/versions/loader/{Uri.EscapeDataString(mcVersion)}/{Uri.EscapeDataString(loaderVersion)}/profile/json"
        }, ct) ?? throw new InvalidOperationException("无法获取 Fabric 装配信息");

        var id = J.Str(J.Node(profile, "id"));
        if (string.IsNullOrWhiteSpace(id)) id = $"fabric-loader-{loaderVersion}-{mcVersion}";
        id = RequireSafeId(id);
        var dir = Path.Combine(DataPaths.Versions, id);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, id + ".json"), profile.ToJsonString(), ct);
        await InstallLibrariesAsync(profile, progress, 65, 95, ct, id);
        progress?.Report(new GameInstallProgress("done", 100, $"{id} 装配完成", 0, 0));
        return id;
    }

    private async Task InstallLibrariesAsync(JsonNode versionJson, IProgress<GameInstallProgress>? progress,
        double from, double to, CancellationToken ct, string? nativesOwner = null)
    {
        var targets = new List<(string Path, string Url, string Base, string Sha1, long Size)>();
        var natives = new List<(string Path, string Url, string DestDir, string Sha1, long Size)>();

        foreach (var lib in J.Array(J.Node(versionJson, "libraries")))
        {
            if (!RulesAllow(J.Node(lib, "rules"))) continue;
            var artifact = J.Node(J.Node(lib, "downloads"), "artifact");
            var libPath = J.Str(J.Node(artifact, "path"));
            if (string.IsNullOrWhiteSpace(libPath)) libPath = PathFromName(J.Str(J.Node(lib, "name")));
            if (string.IsNullOrWhiteSpace(libPath)) continue;
            if (IsForeignPlatformNatives(libPath) || IsForeignArchNatives(libPath)) continue;

            var targetPath = SafeLibraryPath(libPath);
            if (targetPath == null) continue;
            var libUrl = J.Str(J.Node(artifact, "url"));
            var baseUrl = J.Str(J.Node(lib, "url"));
            targets.Add((targetPath, libUrl, baseUrl, J.Str(J.Node(artifact, "sha1")), J.Long(J.Node(artifact, "size"), -1)));

            if (IsPlatformNatives(libPath))
            {
                var destDir = Path.Combine(DataPaths.Versions, nativesOwner ?? "", "natives");
                natives.Add((targetPath, libUrl, destDir, J.Str(J.Node(artifact, "sha1")), J.Long(J.Node(artifact, "size"), -1)));
            }

            var nativeKey = J.Str(J.Node(J.Node(lib, "natives"), PlatformInfo.OsName));
            if (!string.IsNullOrWhiteSpace(nativeKey))
            {
                nativeKey = nativeKey.Replace("${arch}", PlatformInfo.IsArm64 ? "arm64" : "64");
                var classifier = J.Node(J.Node(lib, "downloads"), "classifiers") is JsonObject cls
                    ? J.Node(cls, nativeKey) : null;
                var nPath = J.Str(J.Node(classifier, "path"));
                var nUrl = J.Str(J.Node(classifier, "url"));
                if (!string.IsNullOrWhiteSpace(nPath) && !string.IsNullOrWhiteSpace(nUrl)
                    && !IsForeignArchNatives(nPath) && !IsForeignPlatformNatives(nPath))
                {
                    var full = SafeLibraryPath(nPath);
                    if (full != null)
                    {
                        var destDir = Path.Combine(DataPaths.Versions, nativesOwner ?? "", "natives");
                        natives.Add((full, nUrl, destDir, J.Str(J.Node(classifier, "sha1")), J.Long(J.Node(classifier, "size"), -1)));
                    }
                }
            }
        }

        // 同一路径只下一次
        targets = targets.GroupBy(t => t.Path, StringComparer.Ordinal).Select(g => g.First()).ToList();
        natives = natives.GroupBy(t => (t.Path, t.DestDir)).Select(g => g.First()).ToList();

        var done = 0;
        var total = targets.Count + natives.Count;
        var failures = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var gate = new SemaphoreSlim(16, 16);
        var tasks = targets.Select(async target =>
        {
            var (path, url, baseUrl, sha1, size) = target;
            await gate.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                var n = Interlocked.Increment(ref done);
                var pct = from + (to - from) * n / Math.Max(1, total);
                progress?.Report(new GameInstallProgress("libs", pct,
                    $"依赖库 {n}/{total} · {Path.GetFileName(path)}", n, total));
                if (await IsValidAsync(path, sha1, size, ct)) return;
                TryDelete(path);

                var rel = path.Replace(DataPaths.Libraries, "").TrimStart(Path.DirectorySeparatorChar, '/').Replace('\\', '/');
                var baseFull = string.IsNullOrWhiteSpace(baseUrl) ? "" : baseUrl.TrimEnd('/') + "/" + rel;
                var urls = new List<string> { url };
                if (UseMirror) urls.Add(Bmcl + "/maven/" + rel);
                urls.Add(baseFull);
                try { await DownloadAsync(urls, path, ct, null, sha1, size); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failures[path] = $"{Path.GetFileName(path)}：{ex.Message}";
                }
            }
            finally { gate.Release(); }
        }).ToList();

        await Task.WhenAll(tasks);

        foreach (var (path, url, destDir, sha1, size) in natives)
        {
            ct.ThrowIfCancellationRequested();
            done++;
            var pct = from + (to - from) * done / Math.Max(1, total);
            progress?.Report(new GameInstallProgress("natives", pct, "解压 natives…", done, total));
            try
            {
                if (!await IsValidAsync(path, sha1, size, ct))
                {
                    TryDelete(path);
                    var rel = path.Replace(DataPaths.Libraries, "").TrimStart(Path.DirectorySeparatorChar, '/').Replace('\\', '/');
                    var urls = new List<string> { url };
                    if (UseMirror) urls.Add(Bmcl + "/maven/" + rel);
                    await DownloadAsync(urls, path, ct, null, sha1, size);
                }
                ExtractNatives(path, destDir, NativeSubdir(path));
                failures.TryRemove(path, out _);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures[path] = $"natives {Path.GetFileName(path)}：{ex.Message}";
            }
        }

        if (!failures.IsEmpty)
        {
            var sample = string.Join("；", failures.Values.Take(5));
            throw new IOException($"依赖库未安装完整，{failures.Count} 个文件失败：{sample}。请重试安装或检查网络。");
        }
    }

    /// <summary>26.x 起原生库分目录加载（java/lwjgl/jna/netty），按库名归类。</summary>
    public static string NativeSubdir(string path)
    {
        var p = (path ?? "").Replace('\\', '/').ToLowerInvariant();
        if (p.Contains("lwjgl")) return "lwjgl";
        if (p.Contains("jtracy")) return "java";
        if (p.Contains("jna")) return "jna";
        if (p.Contains("netty")) return "netty";
        return "java";
    }

    /// <summary>解压 jar 内的 .dylib/.so/.jnilib 到 natives 根目录与分类子目录。</summary>
    public static List<string> ExtractNatives(string jarPath, string destDir, string subDir = "")
    {
        if (!File.Exists(jarPath)) throw new IOException($"依赖库缺失：{Path.GetFileName(jarPath)}");
        Directory.CreateDirectory(destDir);
        if (!string.IsNullOrWhiteSpace(subDir)) Directory.CreateDirectory(Path.Combine(destDir, subDir));

        var extracted = new List<string>();
        var failures = new List<string>();
        using var archive = ZipFile.OpenRead(jarPath);
        foreach (var entry in archive.Entries)
        {
            var name = Path.GetFileName(entry.Name);
            if (string.IsNullOrEmpty(name)) continue;
            if (!(name.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase) ||
                  name.EndsWith(".jnilib", StringComparison.OrdinalIgnoreCase) ||
                  name.EndsWith(".so", StringComparison.OrdinalIgnoreCase))) continue;

            try
            {
                var rootTarget = Path.Combine(destDir, name);
                entry.ExtractToFile(rootTarget, overwrite: true);
                extracted.Add(rootTarget);
                if (!string.IsNullOrWhiteSpace(subDir))
                {
                    var subTarget = Path.Combine(destDir, subDir, name);
                    entry.ExtractToFile(subTarget, overwrite: true);
                    extracted.Add(subTarget);
                }
            }
            catch (Exception ex) { failures.Add($"{name}：{ex.Message}"); }
        }
        if (failures.Count > 0)
            throw new IOException($"natives 解压失败 {failures.Count} 个文件：{string.Join("；", failures.Take(5))}");
        return extracted;
    }

    // ---------------- 平台规则 ----------------

    public bool IsForeignArchNatives(string path) => IsForeignArchNatives(path, PlatformInfo.IsArm64);

    /// <summary>
    /// 判断某个 natives 包是不是「别的 CPU 架构」的，装的时候直接跳过。
    /// Linux 上 x86_64 包叫 natives-linux，arm64 包叫 natives-linux-arm64（老版本还有 arm32）。
    /// </summary>
    public static bool IsForeignArchNatives(string path, bool arm64)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var lower = path.Replace('\\', '/').ToLowerInvariant();

        if (lower.Contains("natives-macos", StringComparison.Ordinal))
        {
            if (lower.Contains("natives-macos-arm64", StringComparison.Ordinal)) return !arm64;
            return arm64;
        }

        if (lower.Contains("natives-linux", StringComparison.Ordinal))
        {
            if (lower.Contains("natives-linux-arm64", StringComparison.Ordinal) ||
                lower.Contains("natives-linux-aarch64", StringComparison.Ordinal)) return !arm64;
            // arm32 在 64 位 JVM 上跑不了，无论当前是 x64 还是 arm64 都跳过
            if (lower.Contains("natives-linux-arm32", StringComparison.Ordinal) ||
                lower.Contains("natives-linux-arm", StringComparison.Ordinal)) return true;
            // 未标架构的 natives-linux 是 x86_64 包
            return arm64;
        }

        return false;
    }

    public static bool IsForeignPlatformNatives(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var lower = path.Replace('\\', '/').ToLowerInvariant();
        return lower.Contains("natives-windows", StringComparison.Ordinal) ||
               lower.Contains("natives-macos", StringComparison.Ordinal) ||
               lower.Contains("natives-osx", StringComparison.Ordinal);
    }

    /// <summary>属于当前平台、当前架构的 natives 包（用于解压 .so）。</summary>
    public static bool IsPlatformNatives(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var lower = path.Replace('\\', '/').ToLowerInvariant();
        if (!lower.Contains("natives-linux", StringComparison.Ordinal)) return false;
        return !IsForeignArchNatives(path, PlatformInfo.IsArm64);
    }
    public static bool RulesAllow(JsonNode? rules)
    {
        if (rules is not JsonArray arr || arr.Count == 0) return true;
        var allowed = false;
        foreach (var rule in arr)
        {
            if (rule is not JsonObject obj) continue;
            var action = J.Str(J.Node(obj, "action"));
            var osName = J.Str(J.Node(J.Node(obj, "os"), "name"));
            var osArch = J.Str(J.Node(J.Node(obj, "os"), "arch"));
            var features = J.Node(obj, "features");
            var matches = (osName.Length == 0 || osName == PlatformInfo.OsName) &&
                          (osArch.Length == 0 || ArchMatches(osArch)) &&
                          features == null;
            if (matches) allowed = action != "disallow";
        }
        return allowed;
    }

    private static bool ArchMatches(string arch)
    {
        var value = arch.ToLowerInvariant();
        if (PlatformInfo.IsArm64) return value is "arm64" or "aarch64";
        return value is "x86_64" or "x64" or "amd64";
    }

    // ---------------- 下载 ----------------

    private async Task<JsonNode?> GetVersionJsonAsync(string id, CancellationToken ct)
    {
        id = RequireSafeId(id);
        try
        {
            if (UseMirror)
            {
                var direct = await GetJsonAsync(new[] { $"{Bmcl}/version/{id}/json" }, ct);
                if (direct != null) return direct;
            }
        }
        catch { }

        var manifest = await GetJsonAsync(new[] { $"{Bmcl}/mc/game/version_manifest_v2.json", OfficialManifest }, ct);
        foreach (var node in J.Array(J.Node(manifest, "versions")))
        {
            if (J.Str(J.Node(node, "id")) == id)
                return await GetJsonAsync(new[] { J.Str(J.Node(node, "url")) }, ct);
        }
        return null;
    }

    private async Task<JsonNode?> GetJsonAsync(IEnumerable<string> urls, CancellationToken ct)
    {
        foreach (var url in urls)
        {
            if (string.IsNullOrWhiteSpace(url)) continue;
            try
            {
                var text = await _http.GetStringAsync(url, ct);
                if (!string.IsNullOrWhiteSpace(text)) return JsonNode.Parse(text);
            }
            catch { }
        }
        return null;
    }

    private async Task DownloadAsync(IEnumerable<string> urls, string dest, CancellationToken ct,
        Action<(long Downloaded, long Total)>? onProgress, string sha1 = "", long knownSize = -1)
    {
        var expected = IsSha1(sha1) ? sha1.ToLowerInvariant() : null;
        var errors = new List<string>();
        foreach (var url in urls)
        {
            if (string.IsNullOrWhiteSpace(url)) continue;
            try
            {
                var part = dest + ".part";
                var progress = onProgress == null ? null : new Progress<(long d, long t)>(p => onProgress((p.d, p.t)));
                await _download.DownloadFileAsync(url, part, progress, ct, knownSize, segmentCap: 8);
                if (expected != null)
                {
                    var actual = await Sha1Async(part, ct);
                    if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDelete(part);
                        throw new IOException("下载文件 SHA1 校验失败");
                    }
                }
                onProgress?.Invoke((new FileInfo(part).Length, new FileInfo(part).Length));
                if (File.Exists(dest)) File.Delete(dest);
                File.Move(part, dest);
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { errors.Add(url + " → " + ex.Message); }
        }
        throw new IOException("下载失败：" + string.Join("；", errors));
    }

    private static async Task<bool> IsValidAsync(string path, string? sha1, long size, CancellationToken ct)
    {
        if (!File.Exists(path)) return false;
        var info = new FileInfo(path);
        if (info.Length <= 0) return false;
        if (size > 0 && info.Length != size) return false;
        if (!IsSha1(sha1)) return true;
        var actual = await Sha1Async(path, ct);
        return string.Equals(actual, sha1!.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> Sha1Async(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA1.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static bool IsSha1(string? value) => value is { Length: 40 } && value.All(Uri.IsHexDigit);

    private static string RequireSafeId(string id)
    {
        var text = (id ?? "").Trim();
        if (!DataPaths.IsSafeId(text)) throw new InvalidOperationException("版本标识包含非法字符，已拒绝安装");
        return text;
    }

    internal static string? SafeLibraryPath(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)) return null;
        var root = Path.GetFullPath(DataPaths.Libraries).TrimEnd(Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(root, relative));
        return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : null;
    }

    private static string PathFromName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var parts = name.Split(':');
        if (parts.Length < 3) return "";
        var group = parts[0].Replace('.', '/');
        var artifact = parts[1];
        var version = parts[2];
        var classifier = parts.Length > 3 ? "-" + parts[3] : "";
        return $"{group}/{artifact}/{version}/{artifact}-{version}{classifier}.jar";
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void Log(string file, string text)
    {
        try
        {
            Directory.CreateDirectory(DataPaths.Logs);
            File.AppendAllText(Path.Combine(DataPaths.Logs, file), $"{DateTime.Now:s} {text}{Environment.NewLine}");
        }
        catch { }
    }
}
