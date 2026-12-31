using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading;
using FhmLauncher.Models;

namespace FhmLauncher.Services;

/// <summary>安装阶段与进度（百分比 0~100，Message 给界面直接显示）。</summary>
public readonly record struct GameInstallProgress(string Stage, double Percent, string Message, long Done, long Total);

/// <summary>
/// 原版与 Fabric 版本装配：从 BMCLAPI 拉版本清单与版本 JSON，下载客户端、
/// 依赖库、natives、资源索引，全部落到集中数据目录的 versions / libraries / assets。
/// 失败时优先回退官方地址，网络错误不污染已下载文件（先写 .part 再改名）。
/// </summary>
public class GameInstaller
{
    private const string Mirrors = "https://bmclapi2.bangbang93.com";
    private const string FabricMeta = "https://meta.fabricmc.net";

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly ApiClient _download = new(ApiClient.DefaultBaseUrl);

    /// <summary>已安装的版本 id 列表（versions/&lt;id&gt;/&lt;id&gt;.json 存在即视为已安装）。</summary>
    public static List<string> InstalledVersions()
    {
        var list = new List<string>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(DataPaths.Versions))
            {
                var id = Path.GetFileName(dir);
                if (!DataPaths.IsSafeId(id)) continue;
                if (IsInstalled(id)) list.Add(id);
            }
        }
        catch { /* 目录读取失败忽略 */ }
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

    public static bool IsInstalled(string id)
    {
        if (!DataPaths.IsSafeId(id)) return false;
        var dir = Path.Combine(DataPaths.Versions, id);
        var json = Path.Combine(dir, id + ".json");
        if (!File.Exists(json)) return false;
        return HasClientJar(dir, id, json);
    }

    /// <summary>原版看自己的 jar；Fabric 等继承版本看 inheritsFrom 的父版本 jar。</summary>
    private static bool HasClientJar(string dir, string id, string jsonPath)
    {
        var jar = Path.Combine(dir, id + ".jar");
        if (File.Exists(jar) && new FileInfo(jar).Length > 0) return true;

        try
        {
            var parent = JsonNode.Parse(File.ReadAllText(jsonPath))?["inheritsFrom"]?.ToString();
            if (string.IsNullOrWhiteSpace(parent) || !DataPaths.IsSafeId(parent)) return false;
            var parentJar = Path.Combine(DataPaths.Versions, parent, parent + ".jar");
            return File.Exists(parentJar) && new FileInfo(parentJar).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static string RequireSafeId(string id)
    {
        var text = (id ?? "").Trim();
        if (!DataPaths.IsSafeId(text))
            throw new InvalidOperationException("版本标识包含非法字符，已拒绝安装。");
        return text;
    }

    /// <summary>取版本清单里的 release 列表（失败返回空）。</summary>
    public async Task<List<string>> GetReleaseVersionsAsync()
    {
        var manifest = await GetJsonAsync(new[]
        {
            $"{Mirrors}/mc/game/version_manifest_v2.json",
            "https://launchermeta.mojang.com/mc/game/version_manifest_v2.json"
        });
        var list = new List<string>();
        if (manifest?["versions"] is JsonArray arr)
        {
            foreach (var node in arr)
            {
                if (node?["type"]?.ToString() == "release" && node["id"] != null)
                {
                    var id = node["id"]!.ToString();
                    if (DataPaths.IsSafeId(id)) list.Add(id);
                }
            }
        }
        return list;
    }

    /// <summary>取该 MC 版本可用的 Fabric 加载器最新稳定版。</summary>
    public async Task<string> GetLatestFabricLoaderAsync(string mcVersion)
    {
        mcVersion = RequireSafeId(mcVersion);
        var list = await GetJsonAsync(new[] { $"{FabricMeta}/v2/versions/loader/{Uri.EscapeDataString(mcVersion)}" });
        if (list is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item?["loader"]?["stable"]?.GetValue<bool>() == true)
                    return item["loader"]?["version"]?.ToString() ?? "";
            }
            if (arr.Count > 0) return arr[0]?["loader"]?["version"]?.ToString() ?? "";
        }
        return "";
    }

    /// <summary>确保某版本可用；vanilla 为原版，fabric 走 Fabric 装配。返回最终版本目录 id。</summary>
    public async Task<string> EnsureVersionAsync(string mcVersion, string loader, string loaderVersion,
        IProgress<GameInstallProgress> progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(mcVersion)) throw new InvalidOperationException("版本号为空");
        mcVersion = RequireSafeId(mcVersion);

        var vanillaId = mcVersion;
        // 已安装也走一遍：跳过已有客户端与依赖库，只补齐缺失资源
        await InstallVanillaAsync(vanillaId, progress, ct);

        if (string.IsNullOrWhiteSpace(loader) || loader.Equals("vanilla", StringComparison.OrdinalIgnoreCase))
            return vanillaId;

        if (!loader.Equals("fabric", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"暂不支持 {loader} 加载器，请在整合包内自带或改用 Fabric");

        if (string.IsNullOrWhiteSpace(loaderVersion))
        {
            progress.Report(new GameInstallProgress("fabric", 55, "解析 Fabric 加载器版本…", 0, 0));
            loaderVersion = await GetLatestFabricLoaderAsync(mcVersion);
            if (string.IsNullOrWhiteSpace(loaderVersion))
                throw new InvalidOperationException($"{mcVersion} 暂无可用 Fabric 加载器");
        }

        var fabricId = await InstallFabricAsync(mcVersion, loaderVersion, progress, ct);
        return fabricId;
    }

    /// <summary>安装原版：版本 JSON、客户端 jar、依赖库、natives、资源索引。</summary>
    public async Task InstallVanillaAsync(string id, IProgress<GameInstallProgress> progress, CancellationToken ct)
    {
        id = RequireSafeId(id);
        var dir = Path.Combine(DataPaths.Versions, id);
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "natives"));

        progress.Report(new GameInstallProgress("meta", 2, $"读取 {id} 版本信息…", 0, 0));
        var versionJson = await GetVersionJsonAsync(id);
        if (versionJson == null) throw new InvalidOperationException($"无法获取 {id} 的版本信息（网络或版本号不存在）");
        await File.WriteAllTextAsync(Path.Combine(dir, id + ".json"), versionJson.ToJsonString(), ct);

        // 客户端 jar
        var clientJar = Path.Combine(dir, id + ".jar");
        var clientInfo = versionJson["downloads"]?["client"];
        var clientSha1 = clientInfo?["sha1"]?.ToString();
        var clientSize = clientInfo?["size"]?.GetValue<long>() ?? -1;
        if (!await IsExistingFileValidAsync(clientJar, clientSha1, clientSize, ct))
        {
            TryDeleteFile(clientJar);
            progress.Report(new GameInstallProgress("client", 8, $"下载客户端 {id}.jar…", 0, 0));
            await DownloadAsync(new[]
            {
                $"{Mirrors}/version/{id}/client",
                Url(clientInfo?["url"])
            }, clientJar, ct, p =>
            {
                var pct = 8 + (p.total > 0 ? p.downloaded * 22.0 / p.total : 0);
                progress.Report(new GameInstallProgress("client", Math.Min(30, pct),
                    $"下载客户端 {FormatSize(p.downloaded)} / {FormatSize(p.total)}", p.downloaded, p.total));
            }, clientSha1, clientSize);
        }
        else
        {
            progress.Report(new GameInstallProgress("client", 30, "客户端已校验，检查依赖库…", 0, 0));
        }

        // 依赖库与 natives
        await InstallLibrariesAsync(versionJson, progress, 30, 55, ct, id);

        // 资源索引（只取 index json，游戏缺声音时仍可运行）
        var assetFailures = 0;
        var assets = versionJson["assetIndex"];
        if (assets != null)
        {
            try
            {
                var assetId = assets["id"]?.ToString();
                if (!string.IsNullOrWhiteSpace(assetId) && DataPaths.IsSafeId(assetId))
                {
                    var indexPath = Path.Combine(DataPaths.Assets, "indexes", assetId + ".json");
                    var indexSha1 = assets["sha1"]?.ToString();
                    var indexSize = assets["size"]?.GetValue<long>() ?? -1;
                    if (!await IsExistingFileValidAsync(indexPath, indexSha1, indexSize, ct))
                    {
                        TryDeleteFile(indexPath);
                        progress.Report(new GameInstallProgress("assets", 88, "下载资源索引…", 0, 0));
                        await DownloadAsync(new[]
                        {
                            $"{Mirrors}/assets/{assetId}",
                            Url(assets["url"])
                        }, indexPath, ct, null, indexSha1, indexSize);
                    }
                    var legacyIndex = Path.Combine(DataPaths.Assets, "indexes", "legacy.json");
                    _ = legacyIndex;

                    // 资源对象（声音、语言、字体）：按索引批量下载，已存在按大小跳过。
                    // 资源缺失只影响声音/语言，不阻断客户端和依赖库安装。
                    assetFailures = await DownloadAssetsAsync(indexPath, progress, 90, 99, ct);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 索引本身下不下来也只是缺声音/语言，不要把这台机器卡在 99%。
                assetFailures = Math.Max(assetFailures, 1);
                progress.Report(new GameInstallProgress("assets", 99,
                    "资源索引下载失败，已跳过资源文件", 0, 0));
                try
                {
                    Directory.CreateDirectory(DataPaths.Logs);
                    File.AppendAllText(Path.Combine(DataPaths.Logs, "assets-error.log"),
                        $"{DateTime.Now:s} index={ex.Message}{Environment.NewLine}");
                }
                catch { }
            }
        }

        progress.Report(new GameInstallProgress("done", 100,
            assetFailures > 0
                ? $"{id} 安装完成，{assetFailures} 个资源文件缺失（可重新安装补齐）"
                : $"{id} 安装完成", 0, 0));
    }

    /// <summary>按资源索引下载 objects（并发 24，命中已存在文件直接计入进度）。失败不抛出，返回失败数量。</summary>
    private async Task<int> DownloadAssetsAsync(string indexPath, IProgress<GameInstallProgress> progress,
        double from, double to, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("FHM_SKIP_ASSETS") == "1") return 0;
        if (!File.Exists(indexPath)) return 0;

        var index = JsonNode.Parse(await File.ReadAllTextAsync(indexPath, ct));
        var objects = index?["objects"] as JsonObject;
        if (objects == null) return 0;

        var tasks = new List<(string Hash, long Size)>();
        long totalBytes = 0;
        foreach (var kv in objects)
        {
            if (kv.Value is not JsonObject obj) continue;
            var hash = obj["hash"]?.ToString();
            var size = obj["size"]?.GetValue<long>() ?? 0;
            if (!IsSha1Hex(hash)) continue;
            tasks.Add((hash, Math.Max(0, size)));
            totalBytes += Math.Max(0, size);
        }
        if (tasks.Count == 0) return 0;

        // 已存在文件先计入，剩余部分再报进度
        long done = 0;
        var existing = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var file in Directory.EnumerateFiles(
                         Path.Combine(DataPaths.Assets, "objects"), "*", SearchOption.AllDirectories))
            {
                try { existing[Path.GetFileName(file)] = new FileInfo(file).Length; } catch { }
            }
        }
        catch { }
        var pending = new List<(string Hash, long Size)>();
        foreach (var item in tasks)
        {
            if (existing.TryGetValue(item.Hash, out var length)
                && length > 0
                && (item.Size <= 0 || length == item.Size))
            {
                done += item.Size;
                continue;
            }
            pending.Add(item);
        }

        if (pending.Count == 0)
        {
            progress.Report(new GameInstallProgress("assets", to, $"资源已齐（{tasks.Count} 个文件）", done, totalBytes));
            return 0;
        }

        // 开关打开时走 Rust 的并发下载器；失败项仍由下面的 C# 逻辑用官方地址补。
        if (RustCore.Enabled)
            return await DownloadAssetsWithRustAsync(pending, done, totalBytes, tasks.Count,
                progress, from, to, ct);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var lastReport = -1000L;
        var gate = new SemaphoreSlim(64);
        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var completed = 0;

        void Report(bool force = false)
        {
            var ms = clock.ElapsedMilliseconds;
            if (!force && ms - lastReport < 400) return;
            lastReport = ms;
            var pct = totalBytes > 0 ? from + (to - from) * Math.Min(1.0, done / (double)totalBytes) : to;
            progress.Report(new GameInstallProgress("assets", pct,
                $"下载资源 {completed}/{pending.Count} · {FormatSize(done)} / {FormatSize(totalBytes)}", done, totalBytes));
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
                        await DownloadAsync(new[]
                        {
                            $"{Mirrors}/assets/{item.Hash}",
                            $"https://resources.download.minecraft.net/{item.Hash[..2]}/{item.Hash}"
                        }, path, ct, null, item.Hash, item.Size);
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

        try { await Task.WhenAll(workers); }
        catch (OperationCanceledException) { throw; }
        finally { gate.Dispose(); }

        Report(true);
        if (!failures.IsEmpty)
        {
            var count = failures.Count;
            var sample = string.Join("；", failures.Take(5));
            var more = count > 5 ? $"；另有 {count - 5} 个未列出" : "";
            var pct = totalBytes > 0 ? from + (to - from) * Math.Min(1.0, done / (double)totalBytes) : to;
            progress.Report(new GameInstallProgress("assets", pct,
                $"资源下载失败 {count} 个，已跳过并继续安装", done, totalBytes));
            try
            {
                Directory.CreateDirectory(DataPaths.Logs);
                File.AppendAllText(Path.Combine(DataPaths.Logs, "assets-error.log"),
                    $"{DateTime.Now:s} failed={count} {sample}{more}{Environment.NewLine}");
            }
            catch { }
        }
        return failures.Count;
    }

    private static string AssetObjectPath(string hash) =>
        Path.Combine(DataPaths.Assets, "objects", hash[..2], hash);

    /// <summary>
    /// 用 fhm-core 的 Rust 下载器拉资源对象（64 并发、连接池复用）。
    /// 镜像下不动的少数文件回落到官方地址串行补一次；失败计数和原实现口径一致。
    /// </summary>
    private async Task<int> DownloadAssetsWithRustAsync(
        List<(string Hash, long Size)> pending, long doneBase, long totalBytes, int totalCount,
        IProgress<GameInstallProgress> progress, double from, double to, CancellationToken ct)
    {
        var files = pending
            .Select(item => new RustPlanFile(
                // 官方源放第一位：bmclapi2 的 /assets/<hash> 路径实测 404，镜像只在重试时兜底。
                $"https://resources.download.minecraft.net/{item.Hash[..2]}/{item.Hash}",
                AssetObjectPath(item.Hash),
                item.Hash,
                item.Size,
                item.Hash))
            .ToList();

        var done = new long[] { doneBase };
        var completed = new int[] { 0 };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var lastReport = -1000L;

        void Report(bool force = false)
        {
            var ms = clock.ElapsedMilliseconds;
            if (!force && ms - lastReport < 400) return;
            lastReport = ms;
            var pct = totalBytes > 0
                ? from + (to - from) * Math.Min(1.0, done[0] / (double)totalBytes)
                : to;
            progress.Report(new GameInstallProgress("assets", pct,
                $"下载资源 {completed[0]}/{pending.Count} · {FormatSize(done[0])} / {FormatSize(totalBytes)}",
                done[0], totalBytes));
        }

        RustDownloadReport report;
        try
        {
            report = await Task.Run(() => RustCore.Download(files, 64, item =>
            {
                Interlocked.Add(ref done[0], item.Bytes);
                Interlocked.Increment(ref completed[0]);
                Report();
            }, ct), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Rust 侧整批失败（dll 异常、计划非法）就退回原来的实现，不让安装卡死。
            try
            {
                Directory.CreateDirectory(DataPaths.Logs);
                File.AppendAllText(Path.Combine(DataPaths.Logs, "assets-error.log"),
                    $"{DateTime.Now:s} rust-download fallback={ex.Message}{Environment.NewLine}");
            }
            catch { }
            return await DownloadAssetsAsyncFallback(pending, done[0], totalBytes, progress, from, to, ct);
        }

        Report(true);

        var failures = report.Failures.Count;
        if (failures > 0)
        {
            progress.Report(new GameInstallProgress("assets", to,
                $"{failures} 个文件镜像失败，用官方地址补下…", done[0], totalBytes));

            foreach (var item in pending)
            {
                if (!report.Failures.Any(f => f.StartsWith(item.Hash, StringComparison.OrdinalIgnoreCase)))
                    continue;
                try
                {
                    var path = AssetObjectPath(item.Hash);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await DownloadAsync(new[]
                    {
                        $"{Mirrors}/assets/{item.Hash}",
                        $"https://resources.download.minecraft.net/{item.Hash[..2]}/{item.Hash}"
                    }, path, ct, null, item.Hash, item.Size);
                    failures--;
                    done[0] += item.Size;
                }
                catch (OperationCanceledException) { throw; }
                catch { /* 官方也失败，保留在失败计数里 */ }
            }
            Report(true);
        }

        if (failures > 0)
        {
            try
            {
                Directory.CreateDirectory(DataPaths.Logs);
                File.AppendAllText(Path.Combine(DataPaths.Logs, "assets-error.log"),
                    $"{DateTime.Now:s} failed={failures} （rust 下载，官方补下后仍缺）{Environment.NewLine}");
            }
            catch { }
        }
        return failures;
    }

    /// <summary>Rust 整批失败时的兜底：回到原并发实现。</summary>
    private async Task<int> DownloadAssetsAsyncFallback(
        List<(string Hash, long Size)> pending, long doneBase, long totalBytes,
        IProgress<GameInstallProgress> progress, double from, double to, CancellationToken ct)
    {
        var done = doneBase;
        var gate = new SemaphoreSlim(64);
        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var completed = 0;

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
                        await DownloadAsync(new[]
                        {
                            $"{Mirrors}/assets/{item.Hash}",
                            $"https://resources.download.minecraft.net/{item.Hash[..2]}/{item.Hash}"
                        }, path, ct, null, item.Hash, item.Size);
                        break;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch when (attempt < 2) { await Task.Delay(500, ct); }
                }
                Interlocked.Add(ref done, item.Size);
                var current = Interlocked.Increment(ref completed);
                var pct = totalBytes > 0
                    ? from + (to - from) * Math.Min(1.0, done / (double)totalBytes)
                    : to;
                progress.Report(new GameInstallProgress("assets", pct,
                    $"下载资源 {current}/{pending.Count} · {FormatSize(done)} / {FormatSize(totalBytes)}",
                    done, totalBytes));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { failures.Enqueue(item.Hash + "：" + ex.Message); }
            finally { gate.Release(); }
        }).ToList();

        try { await Task.WhenAll(workers); }
        catch (OperationCanceledException) { throw; }
        finally { gate.Dispose(); }
        return failures.Count;
    }

    /// <summary>装配 Fabric：profile JSON + 加载器依赖库。</summary>
    public async Task<string> InstallFabricAsync(string mcVersion, string loaderVersion,
        IProgress<GameInstallProgress> progress, CancellationToken ct)
    {
        mcVersion = RequireSafeId(mcVersion);
        if (string.IsNullOrWhiteSpace(loaderVersion)) throw new InvalidOperationException("Fabric 加载器版本为空");

        progress.Report(new GameInstallProgress("fabric", 60, "获取 Fabric 装配信息…", 0, 0));
        var profile = await GetJsonAsync(new[]
        {
            $"{FabricMeta}/v2/versions/loader/{Uri.EscapeDataString(mcVersion)}/{Uri.EscapeDataString(loaderVersion)}/profile/json"
        });
        if (profile == null) throw new InvalidOperationException("无法获取 Fabric 装配信息");

        var id = profile["id"]?.ToString();
        if (string.IsNullOrWhiteSpace(id)) id = $"fabric-loader-{loaderVersion}-{mcVersion}";
        id = RequireSafeId(id);

        var dir = Path.Combine(DataPaths.Versions, id);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, id + ".json"), profile.ToJsonString(), ct);

        await InstallLibrariesAsync(profile, progress, 65, 95, ct, id);
        progress.Report(new GameInstallProgress("done", 100, $"{id} 装配完成", 0, 0));
        return id;
    }

    /// <summary>按规则下载依赖库（含 natives 解压），进度区间由调用方给定。</summary>
    private async Task InstallLibrariesAsync(JsonNode versionJson, IProgress<GameInstallProgress> progress,
        double from, double to, CancellationToken ct, string nativesOwner = null)
    {
        var libs = versionJson?["libraries"] as JsonArray;
        if (libs == null) return;

        var targets = new List<(string Path, string Url, string Base, string Sha1, long Size)>();
        var natives = new List<(string Path, string Url, string DestDir, string Sha1, long Size)>();

        foreach (var lib in libs)
        {
            if (!RulesAllow(lib["rules"])) continue;

            var artifact = lib["downloads"]?["artifact"];
            var libPath = artifact?["path"]?.ToString() ?? PathFromName(lib["name"]?.ToString());
            var libUrl = artifact?["url"]?.ToString();
            var artifactSha1 = artifact?["sha1"]?.ToString();
            var artifactSize = artifact?["size"]?.GetValue<long>() ?? -1;
            var baseUrl = lib["url"]?.ToString();
            // 26.3 的 natives-windows-arm64 没有 os.arch 规则，x64 上也会被 rules 放行。
            // 这里按当前进程架构提前排除，避免多下载约 7 MB 异构库并混进 classpath。
            if (IsForeignArchNatives(libPath)) continue;
            if (!string.IsNullOrWhiteSpace(libPath))
            {
                var targetPath = SafeLibraryPath(libPath);
                if (targetPath == null) continue;
                targets.Add((targetPath, libUrl, baseUrl, artifactSha1, artifactSize));
                // 新版版本 JSON 不再写 natives 映射，直接用带 classifiers 的 natives-windows 包
                if (IsWindowsNatives(libPath))
                {
                    var destDir = Path.Combine(DataPaths.Versions, nativesOwner ?? "", "natives");
                    natives.Add((targetPath, libUrl, destDir, artifactSha1, artifactSize));
                }
            }

            var nativeKey = lib["natives"]?["windows"]?.ToString();
            if (!string.IsNullOrWhiteSpace(nativeKey))
            {
                nativeKey = nativeKey.Replace("${arch}", Environment.Is64BitProcess ? "64" : "32");
                var classifier = lib["downloads"]?["classifiers"]?[nativeKey];
                var nPath = classifier?["path"]?.ToString();
                var nUrl = classifier?["url"]?.ToString();
                var nSha1 = classifier?["sha1"]?.ToString();
                var nSize = classifier?["size"]?.GetValue<long>() ?? -1;
                if (!string.IsNullOrWhiteSpace(nPath) && !IsForeignArchNatives(nPath) &&
                    !string.IsNullOrWhiteSpace(nUrl))
                {
                    var targetPath = SafeLibraryPath(nPath);
                    if (targetPath == null) continue;
                    var destDir = Path.Combine(DataPaths.Versions, nativesOwner ?? "", "natives");
                    natives.Add((targetPath, nUrl, destDir, nSha1, nSize));
                }
            }
        }

        // 先下载，再解压 natives（解压需要 jar 已存在）
        var done = 0;
        var total = targets.Count + natives.Count;
        var failures = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var libraryGate = new SemaphoreSlim(48);
        var libraryTasks = targets.Select(async target =>
        {
            var (path, url, baseUrl, sha1, size) = target;
            await libraryGate.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                var n = Interlocked.Increment(ref done);
                var pct = from + (to - from) * n / Math.Max(1, total);
                progress.Report(new GameInstallProgress("libs", pct,
                    $"依赖库 {n}/{total} · {Path.GetFileName(path)}", n, total));

                if (await IsExistingFileValidAsync(path, sha1, size, ct)) return;
                TryDeleteFile(path);

                var rel = path.Replace(DataPaths.Libraries, "").TrimStart(Path.DirectorySeparatorChar, '/').Replace('\\', '/');
                var baseFull = string.IsNullOrWhiteSpace(baseUrl) ? "" : baseUrl.TrimEnd('/') + "/" + rel;
                try
                {
                    await DownloadAsync(new[] { Url(url), MirrorMaven(path), baseFull }, path, ct, null, sha1, size);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failures[path] = $"{Path.GetFileName(path)}：{ex.Message}";
                }
            }
            finally
            {
                libraryGate.Release();
            }
        }).ToList();
        try { await Task.WhenAll(libraryTasks); }
        finally { libraryGate.Dispose(); }

        foreach (var (path, url, destDir, sha1, size) in natives)
        {
            ct.ThrowIfCancellationRequested();
            done++;
            var pct = from + (to - from) * done / Math.Max(1, total);
            progress.Report(new GameInstallProgress("natives", pct, "解压 natives…", done, total));
            try
            {
                if (!await IsExistingFileValidAsync(path, sha1, size, ct))
                {
                    TryDeleteFile(path);
                    await DownloadAsync(new[] { MirrorMaven(path), Url(url) }, path, ct, null, sha1, size);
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
            var count = failures.Count;
            var sample = string.Join("；", failures.Values.Take(5));
            var more = count > 5 ? $"；另有 {count - 5} 个未列出" : "";
            throw new IOException($"依赖库未安装完整，{count} 个文件失败：{sample}{more}。请重试安装或检查网络。");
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

    /// <summary>解压 jar 内的 .dll/.so 到 natives 目录（同时放一份到分类子目录，兼容 26.x 的多路径加载）。</summary>
    public static List<string> ExtractNatives(string jarPath, string destDir, string subDir = "")
    {
        if (!File.Exists(jarPath))
            throw new IOException($"依赖库缺失：{Path.GetFileName(jarPath)}");

        Directory.CreateDirectory(destDir);
        if (!string.IsNullOrWhiteSpace(subDir)) Directory.CreateDirectory(Path.Combine(destDir, subDir));

        var extracted = new List<string>();
        var failures = new List<string>();
        using var archive = ZipFile.OpenRead(jarPath);
        foreach (var entry in archive.Entries)
        {
            var name = Path.GetFileName(entry.Name);
            if (string.IsNullOrEmpty(name)) continue;
            if (!(name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                  name.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ||
                  name.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase))) continue;

            var rootTarget = Path.Combine(destDir, name);
            try
            {
                entry.ExtractToFile(rootTarget, overwrite: true);
                extracted.Add(rootTarget);
            }
            catch (Exception ex)
            {
                failures.Add($"{name}：{ex.Message}");
            }

            if (!string.IsNullOrWhiteSpace(subDir))
            {
                var subTarget = Path.Combine(destDir, subDir, name);
                try
                {
                    entry.ExtractToFile(subTarget, overwrite: true);
                    extracted.Add(subTarget);
                }
                catch (Exception ex)
                {
                    failures.Add($"{Path.Combine(subDir, name)}：{ex.Message}");
                }
            }
        }

        if (failures.Count > 0)
        {
            var sample = string.Join("；", failures.Take(5));
            var more = failures.Count > 5 ? $"；另有 {failures.Count - 5} 个未列出" : "";
            throw new IOException($"natives 解压失败 {failures.Count} 个文件：{sample}{more}");
        }

        return extracted;
    }

    // ---------- 下载与 JSON ----------

    private async Task<JsonNode> GetVersionJsonAsync(string id)
    {
        id = RequireSafeId(id);
        // BMCLAPI 直连优先，失败回退官方清单里的地址
        try
        {
            var direct = await GetJsonAsync(new[] { $"{Mirrors}/version/{id}/json" });
            if (direct != null) return direct;
        }
        catch { }

        var manifest = await GetJsonAsync(new[]
        {
            $"{Mirrors}/mc/game/version_manifest_v2.json",
            "https://launchermeta.mojang.com/mc/game/version_manifest_v2.json"
        });
        if (manifest?["versions"] is JsonArray arr)
        {
            foreach (var node in arr)
            {
                if (node?["id"]?.ToString() != id) continue;
                var url = node["url"]?.ToString();
                return await GetJsonAsync(new[] { Url(url) });
            }
        }
        return null;
    }

    private async Task<JsonNode> GetJsonAsync(IEnumerable<string> urls)
    {
        foreach (var url in urls)
        {
            if (string.IsNullOrWhiteSpace(url)) continue;
            try
            {
                var text = await _http.GetStringAsync(url);
                if (!string.IsNullOrWhiteSpace(text)) return JsonNode.Parse(text);
            }
            catch { }
        }
        return null;
    }

    private async Task DownloadAsync(IEnumerable<string> urls, string dest, CancellationToken ct,
        Action<(long downloaded, long total)> onProgress, string expectedSha1 = null, long knownSize = -1)
    {
        var expected = IsSha1Hex(expectedSha1) ? expectedSha1.ToLowerInvariant() : null;
        var errors = new List<string>();
        foreach (var url in urls)
        {
            if (string.IsNullOrWhiteSpace(url)) continue;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                var part = dest + ".part";
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var last = -1000L;
                var throttle = new Progress<(long d, long t)>(p =>
                {
                    var ms = clock.ElapsedMilliseconds;
                    if (ms - last < 150) return;
                    last = ms;
                    onProgress?.Invoke(p);
                });
                await _download.DownloadFileAsync(url, part, throttle, ct, knownSize, segmentCap: 16);
                if (expected != null)
                {
                    var actual = await ComputeSha1Async(part, ct);
                    if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(part); } catch { }
                        throw new IOException("下载文件 SHA1 校验失败");
                    }
                }
                onProgress?.Invoke((new FileInfo(part).Length, new FileInfo(part).Length));
                if (File.Exists(dest)) File.Delete(dest);
                File.Move(part, dest);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add(url + " → " + ex.Message);
            }
        }
        throw new IOException("下载失败：" + string.Join("；", errors));
    }

    private static async Task<bool> IsExistingFileValidAsync(string path, string expectedSha1, long expectedSize,
        CancellationToken ct)
    {
        if (!File.Exists(path)) return false;
        var info = new FileInfo(path);
        if (info.Length <= 0) return false;
        if (expectedSize > 0 && info.Length != expectedSize) return false;
        if (!IsSha1Hex(expectedSha1)) return true;

        var actual = await ComputeSha1Async(path, ct);
        return string.Equals(actual, expectedSha1.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static async Task<string> ComputeSha1Async(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA1.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>是否当前平台的原生库包（natives-windows，排除 arm64 与 32 位 x86）。</summary>
    public static bool IsWindowsNatives(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var lower = path.ToLowerInvariant();
        if (!lower.Contains("natives-windows", StringComparison.Ordinal)) return false;
        if (lower.Contains("arm64", StringComparison.Ordinal)) return false;

        // 不能只写 Contains("-x86")：natives-windows-x86_64 也包含 "-x86"。
        if (lower.Contains("natives-windows-x86", StringComparison.Ordinal))
        {
            var is64 = lower.Contains("natives-windows-x86_64", StringComparison.Ordinal);
            if (Environment.Is64BitProcess != is64) return false;
        }
        return true;
    }

    /// <summary>名字里带异构架构的 Windows 原生库；x64 进程不应下载/加入 classpath。</summary>
    public static bool IsForeignArchNatives(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var lower = path.Replace('\\', '/').ToLowerInvariant();
        if (!lower.Contains("natives-windows", StringComparison.Ordinal)) return false;

        var arch = RuntimeInformation.ProcessArchitecture;
        if (lower.Contains("natives-windows-arm64", StringComparison.Ordinal))
            return arch != Architecture.Arm64;

        if (lower.Contains("natives-windows-x86_64", StringComparison.Ordinal))
            return arch == Architecture.X86;

        if (lower.Contains("natives-windows-x86", StringComparison.Ordinal))
            return arch != Architecture.X86;

        return false;
    }

    /// <summary>库路径转 BMCLAPI maven 镜像地址。</summary>
    private static string MirrorMaven(string localPath)
    {
        var rel = localPath.Replace(DataPaths.Libraries, "").TrimStart(Path.DirectorySeparatorChar, '/');
        return Mirrors + "/maven/" + rel.Replace('\\', '/');
    }

    /// <summary>校验依赖库相对路径，禁止绝对路径和 ../ 越界。</summary>
    internal static string SafeLibraryPath(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)) return null;
        var root = Path.GetFullPath(DataPaths.Libraries).TrimEnd(Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(root, relative));
        return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? full
            : null;
    }

    private static bool IsSha1Hex(string value) =>
        value is { Length: 40 } && value.All(Uri.IsHexDigit);

    private static string Url(JsonNode node) => node?.ToString() ?? "";

    /// <summary>依赖名字推路径：group:artifact:version[:classifier] → group/artifact/version/artifact-version[-classifier].jar。</summary>
    private static string PathFromName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var parts = name.Split(':');
        if (parts.Length < 3) return null;
        var group = parts[0].Replace('.', '/');
        var artifact = parts[1];
        var version = parts[2];
        var classifier = parts.Length > 3 ? "-" + parts[3] : "";
        return $"{group}/{artifact}/{version}/{artifact}-{version}{classifier}.jar";
    }

    /// <summary>按 rules 判断当前平台是否使用该库（windows x64）。</summary>
    public static bool RulesAllow(JsonNode rules)
    {
        if (rules is not JsonArray arr || arr.Count == 0) return true;
        var allowed = false;
        foreach (var rule in arr)
        {
            var action = rule["action"]?.ToString();
            var osName = rule["os"]?["name"]?.ToString();
            var osArch = rule["os"]?["arch"]?.ToString();
            var matches = (osName == null || osName == "windows") &&
                          (osArch == null || osArch == (Environment.Is64BitProcess ? "x86_64" : "x86"));
            var features = rule["features"];
            if (features != null) matches = false; // 需要特性（如 demo）的一律不启用
            if (matches)
                allowed = action != "disallow";
        }
        return allowed;
    }

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "未知";
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.0") + " KB";
        if (bytes < 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024.0).ToString("0.0") + " MB";
        return (bytes / 1024.0 / 1024.0 / 1024.0).ToString("0.00") + " GB";
    }
}
