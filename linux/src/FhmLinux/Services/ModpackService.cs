using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using FhmLinux.Models;

namespace FhmLinux.Services;

public sealed class ModpackService
{
    private readonly ApiClient _api = new();
    private readonly GameInstaller _installer = new();
    private static readonly SemaphoreSlim InstallGate = new(1, 1);

    public static InstalledInstance? GetInstalled(string id)
    {
        if (!DataPaths.IsSafeId(id)) return null;
        try
        {
            var path = DataPaths.InstanceFile(id);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<InstalledInstance>(File.ReadAllText(path));
        }
        catch { return null; }
    }

    public static bool IsReady(string id, ModpackInfo pack)
    {
        var installed = GetInstalled(id);
        if (installed == null || !VersionCompare.Equivalent(installed.Version, pack.Version)) return false;
        if (!GameInstaller.IsInstalled(installed.VersionId)) return false;
        var gameDir = DataPaths.InstanceDir(id);
        return Directory.Exists(Path.Combine(gameDir, "mods"));
    }

    public async Task<string> InstallAsync(ModpackInfo pack, IProgress<GameInstallProgress>? progress, CancellationToken ct)
    {
        await InstallGate.WaitAsync(ct);
        try { return await InstallCoreAsync(pack, progress, ct); }
        finally { InstallGate.Release(); }
    }

    private async Task<string> InstallCoreAsync(ModpackInfo pack, IProgress<GameInstallProgress>? progress, CancellationToken ct)
    {
        if (!DataPaths.IsSafeId(pack.Id)) throw new InvalidOperationException("整合包标识非法");
        if (string.IsNullOrWhiteSpace(pack.DownloadUrl)) throw new InvalidOperationException("整合包下载地址为空");

        var instanceDir = DataPaths.InstanceDir(pack.Id);
        var staging = Path.Combine(DataPaths.Instances, $".staging-{pack.Id}-{Guid.NewGuid():N}");
        var backup = Path.Combine(DataPaths.Instances, $".backup-{pack.Id}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(DataPaths.Instances);

        try
        {
            var archive = DataPaths.DownloadCache(pack.Id, pack.Version);
            var size = pack.SizeBytes > 0 ? pack.SizeBytes : -1;
            var needDownload = !File.Exists(archive) || (size > 0 && new FileInfo(archive).Length != size);
            if (!needDownload && pack.Sha1.Length == 40)
            {
                var actual = await Sha1Async(archive, ct);
                if (!string.Equals(actual, pack.Sha1, StringComparison.OrdinalIgnoreCase)) needDownload = true;
            }
            if (needDownload)
            {
                TryDelete(archive);
                progress?.Report(new GameInstallProgress("pack", 2, "下载整合包…", 0, 0));
                var url = ResolveUrl(pack.DownloadUrl);
                var reporter = progress == null ? null : new Progress<(long d, long t)>(p =>
                    progress.Report(new GameInstallProgress("pack",
                        p.t > 0 ? Math.Min(40, p.d * 40.0 / p.t) : 0,
                        $"下载整合包 {JavaService.FormatSize(p.d)} / {JavaService.FormatSize(p.t)}",
                        p.d, p.t)));
                await _api.DownloadFileAsync(url, archive, reporter, ct, size, segmentCap: 8);
                if (pack.Sha1.Length == 40)
                {
                    var actual = await Sha1Async(archive, ct);
                    if (!string.Equals(actual, pack.Sha1, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDelete(archive);
                        throw new IOException("整合包 SHA1 校验失败，文件可能损坏，请重试");
                    }
                }
            }

            progress?.Report(new GameInstallProgress("pack", 42, "解包整合包…", 0, 0));
            var format = DetectFormat(archive);
            if (format == "mrpack")
            {
                var index = await ReadMrpackIndexAsync(archive, ct);
                // mrpack 的 loader 版本必须跟清单走；config 里的 loaderVersion 允许为空，
                // 不能因此回退到 Fabric 最新版，否则同一份包在不同时间会装出不同运行时。
                var indexedLoader = index?["dependencies"]?["fabric-loader"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(indexedLoader))
                {
                    pack.Loader = "fabric";
                    pack.LoaderVersion = indexedLoader.Trim();
                }
                await new MrpackInstaller(_api).InstallAsync(archive, index, staging, progress, 45, 92, ct);
                progress?.Report(new GameInstallProgress("pack", 93, "安装 Fabric 加载器…", 0, 0));
                var versionId = await _installer.EnsureVersionAsync(pack.McVersion, pack.Loader, pack.LoaderVersion, progress, ct);
                return await CommitAsync(pack, staging, backup, instanceDir, versionId, "mrpack", progress, ct);
            }

            ExtractClientZip(archive, staging, ct);
            progress?.Report(new GameInstallProgress("pack", 90, "装配游戏版本…", 0, 0));
            var vid = await _installer.EnsureVersionAsync(pack.McVersion, pack.Loader, pack.LoaderVersion, progress, ct);
            return await CommitAsync(pack, staging, backup, instanceDir, vid, format, progress, ct);
        }
        catch (OperationCanceledException)
        {
            TryDeleteDir(staging);
            throw;
        }
        catch
        {
            TryDeleteDir(staging);
            throw;
        }
    }

    private async Task<string> CommitAsync(ModpackInfo pack, string staging, string backup, string instanceDir,
        string versionId, string format, IProgress<GameInstallProgress>? progress, CancellationToken ct)
    {
        if (!GameInstaller.IsInstalled(versionId))
            throw new IOException("未找到已装配的游戏版本，原实例未替换");

        progress?.Report(new GameInstallProgress("pack", 95, "保留存档与设置…", 0, 0));
        await Task.Run(() =>
        {
            foreach (var name in new[] { "saves", "screenshots", "resourcepacks", "shaderpacks" })
            {
                ct.ThrowIfCancellationRequested();
                var source = Path.Combine(instanceDir, name);
                if (!Directory.Exists(source)) continue;
                // 同名时保留玩家原有文件；复制失败直接终止，不替换原实例。
                CopyDirectory(source, Path.Combine(staging, name), overwrite: true, ct: ct);
            }
            foreach (var name in new[] { "options.txt", "servers.dat" })
            {
                ct.ThrowIfCancellationRequested();
                var source = Path.Combine(instanceDir, name);
                if (File.Exists(source)) File.Copy(source, Path.Combine(staging, name), overwrite: true);
            }
        }, ct);

        var instance = new InstalledInstance
        {
            Id = pack.Id,
            Name = pack.Name,
            McVersion = pack.McVersion,
            Loader = pack.Loader,
            LoaderVersion = pack.LoaderVersion,
            Version = pack.Version,
            Format = format,
            VersionId = versionId,
            InstalledAt = DateTime.Now.ToString("o")
        };
        var metadata = JsonSerializer.Serialize(instance, JsonOptions.Indented);
        var stagedMetadata = Path.Combine(staging, Path.GetFileName(DataPaths.InstanceFile(pack.Id)));
        await File.WriteAllTextAsync(stagedMetadata, metadata, ct);
        if (!string.Equals(await File.ReadAllTextAsync(stagedMetadata, ct), metadata, StringComparison.Ordinal))
            throw new IOException("实例元数据写入校验失败，原实例未替换");

        // 切换阶段不再响应取消；两次重命名之间失败必须先恢复旧目录。
        ct.ThrowIfCancellationRequested();
        var movedOld = false;
        try
        {
            if (Directory.Exists(instanceDir))
            {
                Directory.Move(instanceDir, backup);
                movedOld = true;
            }
            Directory.Move(staging, instanceDir);
        }
        catch (Exception installError) when (movedOld)
        {
            try { Directory.Move(backup, instanceDir); }
            catch (Exception rollbackError)
            {
                throw new IOException($"无法恢复原实例；原实例未删除，保留在：{backup}",
                    new AggregateException(installError, rollbackError));
            }
            throw new IOException("整合包替换失败，已恢复原实例", installError);
        }

        // 保留旧实例作为恢复点；不能假定复制期间没有其他进程更新旧存档。
        progress?.Report(new GameInstallProgress("pack", 100, $"{pack.Name} 已安装", 0, 0));
        return versionId;
    }

    private string ResolveUrl(string url)
    {
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return url;
        return _api.BaseUrl + (url.StartsWith('/') ? url : "/" + url);
    }

    private static string DetectFormat(string archive)
    {
        using var zip = ZipSupport.OpenRead(archive);
        if (zip.Entries.Any(e => e.FullName.Replace('\\', '/').TrimStart('/') == "modrinth.index.json")) return "mrpack";
        var names = zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
        if (names.Any(n => n.StartsWith("minecraft/", StringComparison.OrdinalIgnoreCase) || n == "minecraft/")) return "client";
        if (names.Any(n => n.StartsWith("versions/", StringComparison.OrdinalIgnoreCase))) return "client";
        return "zip";
    }

    private static async Task<JsonNode> ReadMrpackIndexAsync(string archive, CancellationToken ct)
    {
        using var zip = ZipSupport.OpenRead(archive);
        var entry = zip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/').TrimStart('/') == "modrinth.index.json")
                    ?? throw new InvalidOperationException("整合包缺少 modrinth.index.json");
        await using var stream = entry.Open();
        using var reader = new StreamReader(stream);
        var text = await reader.ReadToEndAsync(ct);
        return JsonNode.Parse(text) ?? throw new InvalidOperationException("modrinth.index.json 解析失败");
    }

    private static void ExtractClientZip(string archive, string target, CancellationToken ct)
    {
        using var zip = ZipSupport.OpenRead(archive);
        var root = Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar);
        // 以前单个条目失败被 catch 吞掉，安装照样「成功」，玩家进游戏才发现少 mod
        var failed = new List<string>();
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = entry.FullName.Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (name.EndsWith('/')) continue;
            if (name.Contains("..")) continue;
            var full = Path.GetFullPath(Path.Combine(root, name));
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            try { entry.ExtractToFile(full, overwrite: true); }
            catch (Exception ex) { failed.Add($"{name}（{ex.Message}）"); }
        }
        if (failed.Count > 0)
            throw new IOException($"整合包解压失败 {failed.Count} 个文件：{string.Join("；", failed.Take(3))}");

        // 客户端包常见 minecraft/ 前缀，摊平一层
        var nested = Path.Combine(target, "minecraft");
        if (Directory.Exists(nested) && !File.Exists(Path.Combine(target, "versions", "index.json")))
        {
            foreach (var dir in Directory.EnumerateDirectories(nested))
            {
                var dst = Path.Combine(target, Path.GetFileName(dir));
                if (!Directory.Exists(dst)) Directory.Move(dir, dst);
                else CopyDirectory(dir, dst, overwrite: true, ct: ct);
            }
            foreach (var file in Directory.EnumerateFiles(nested))
            {
                var dst = Path.Combine(target, Path.GetFileName(file));
                if (!File.Exists(dst)) File.Move(file, dst);
            }
            TryDeleteDir(nested);
        }
    }

    private static void CopyDirectory(string source, string target, bool overwrite, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(target);
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(source, dir);
            Directory.CreateDirectory(Path.Combine(target, rel));
        }
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(source, file);
            var dst = Path.Combine(target, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(file, dst, overwrite);
        }
    }

    private static async Task<string> Sha1Async(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA1.HashDataAsync(stream, ct)).ToLowerInvariant();
    }

    public static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }

    public static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

/// <summary>Modrinth .mrpack：按 index 并行下载 files，校验 sha1/sha512，再铺 overrides。</summary>
public sealed class MrpackInstaller
{
    private readonly ApiClient _api;

    public MrpackInstaller(ApiClient api) => _api = api;

    public async Task InstallAsync(string archive, JsonNode index, string staging,
        IProgress<GameInstallProgress>? progress, double from, double to, CancellationToken ct)
    {
        var files = new List<(string Path, List<string> Urls, string Sha1, string Sha512, long Size, bool ClientUnsupported)>();
        foreach (var file in J.Array(J.Node(index, "files")))
        {
            var path = J.Str(J.Node(file, "path")).Replace('\\', '/').TrimStart('/');
            if (path.Length == 0 || path.Contains("..")) continue;
            var env = J.Node(file, "env");
            var client = J.Str(J.Node(env, "client"));
            var urls = J.Array(J.Node(file, "downloads")).Select(u => J.Str(u)).Where(u => u.Length > 0).ToList();
            var hashes = J.Node(file, "hashes");
            files.Add((path, urls, J.Str(J.Node(hashes, "sha1")), J.Str(J.Node(hashes, "sha512")),
                J.Long(J.Node(file, "fileSize")), client.Equals("unsupported", StringComparison.OrdinalIgnoreCase)));
        }

        var pending = files.Where(f => !f.ClientUnsupported).ToList();
        var total = pending.Count;
        var done = 0;
        var failed = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var gate = new SemaphoreSlim(16, 16);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long lastReport = -1000;

        progress?.Report(new GameInstallProgress("pack", from, $"下载模组文件 0/{total}…", 0, total));

        var tasks = pending.Select(async file =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var dest = Path.Combine(staging, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                var n = Interlocked.Increment(ref done);
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        await _api.DownloadFileAsync(file.Urls.First(), dest, null, ct, -1, segmentCap: 4);
                        if (!await VerifyAsync(dest, file.Sha512, file.Sha1, ct))
                            throw new IOException("哈希校验失败");
                        break;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        if (attempt >= 2)
                        {
                            failed.Enqueue(file.Path + "：" + ex.Message);
                            break;
                        }
                        await Task.Delay(500, ct);
                    }
                }
                var ms = clock.ElapsedMilliseconds;
                if (ms - lastReport >= 300)
                {
                    lastReport = ms;
                    var pct = from + (to - from) * Math.Min(1.0, n / (double)Math.Max(1, total));
                    progress?.Report(new GameInstallProgress("pack", pct, $"下载模组文件 {n}/{total}…", n, total));
                }
            }
            finally { gate.Release(); }
        }).ToList();
        await Task.WhenAll(tasks);

        if (!failed.IsEmpty)
            throw new IOException($"有 {failed.Count} 个模组文件下载失败（{string.Join("；", failed.Take(3))}）");

        progress?.Report(new GameInstallProgress("pack", to - 1, "铺 overrides…", total, total));
        using var zip = ZipSupport.OpenRead(archive);
        var root = Path.GetFullPath(staging).TrimEnd(Path.DirectorySeparatorChar);
        var overridesFailed = new List<string>();
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = entry.FullName.Replace('\\', '/');
            if (!name.StartsWith("overrides/", StringComparison.OrdinalIgnoreCase)) continue;
            var rel = name["overrides/".Length..];
            if (rel.Length == 0 || rel.EndsWith('/') || rel.Contains("..")) continue;
            var full = Path.GetFullPath(Path.Combine(root, rel));
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            try { entry.ExtractToFile(full, overwrite: true); }
            catch (Exception ex) { overridesFailed.Add($"{rel}（{ex.Message}）"); }
        }
        if (overridesFailed.Count > 0)
            throw new IOException($"overrides 解压失败 {overridesFailed.Count} 个文件：{string.Join("；", overridesFailed.Take(3))}");
        progress?.Report(new GameInstallProgress("pack", to, "整合包文件就绪", total, total));
    }

    private static async Task<bool> VerifyAsync(string path, string sha512, string sha1, CancellationToken ct)
    {
        if (!File.Exists(path)) return false;
        if (sha512.Length == 128)
        {
            await using var s = File.OpenRead(path);
            var hash = Convert.ToHexString(await SHA512.HashDataAsync(s, ct)).ToLowerInvariant();
            return string.Equals(hash, sha512, StringComparison.OrdinalIgnoreCase);
        }
        if (sha1.Length == 40)
        {
            await using var s = File.OpenRead(path);
            var hash = Convert.ToHexString(await SHA1.HashDataAsync(s, ct)).ToLowerInvariant();
            return string.Equals(hash, sha1, StringComparison.OrdinalIgnoreCase);
        }
        return true;
    }
}
