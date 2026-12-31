using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using FhmLauncher.Models;

namespace FhmLauncher.Services;

public enum InstallStage { Prepare, Download, Verify, Extract, Assembly, Done, Failed }

public readonly record struct ModpackProgress(InstallStage Stage, double Percent, string Message, long Downloaded, long Total);

/// <summary>
/// 整合包安装与本地实例登记。下载缓存到集中目录，SHA1 校验后解压到
/// instances/&lt;id&gt;，并写入 instance.json 记录已装版本。
/// </summary>
public class ModpackService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly ApiClient _api;
    private readonly GameInstaller _game = new();

    public ModpackService(ApiClient api) => _api = api;

    public InstalledInstance GetInstalled(string id)
    {
        var file = DataPaths.InstanceFile(id);
        if (!File.Exists(file)) return null;
        try
        {
            return JsonSerializer.Deserialize<InstalledInstance>(File.ReadAllText(file));
        }
        catch { return null; }
    }

    public bool IsInstalled(string id, out string installedVersion)
    {
        var inst = GetInstalled(id);
        installedVersion = inst?.Version ?? "";
        return inst != null;
    }

    /// <summary>整合包文件与游戏版本都到位，才算真正“已安装”。</summary>
    public bool IsReady(string id)
    {
        var inst = GetInstalled(id);
        return inst != null
               && !string.IsNullOrWhiteSpace(inst.VersionId)
               && GameInstaller.IsInstalled(inst.VersionId);
    }

    /// <summary>装配好游戏版本后回写实例登记，启动时可直接复用。</summary>
    public void SetVersionId(string id, string versionId)
    {
        var inst = GetInstalled(id);
        if (inst == null) return;
        inst.VersionId = versionId ?? "";
        try
        {
            File.WriteAllText(DataPaths.InstanceFile(id), JsonSerializer.Serialize(inst, JsonOptions));
        }
        catch { /* 登记写入失败不影响本次启动 */ }
    }

    /// <summary>移除旧版启动器补进实例的 mod 握手组件；新流程不再走 mod。</summary>
    public void RemoveLegacyHandshakeMods(string id)
    {
        var inst = GetInstalled(id);
        if (inst == null) return;
        var mods = Path.Combine(DataPaths.InstanceDir(id), "mods");
        if (!Directory.Exists(mods)) return;
        foreach (var file in Directory.EnumerateFiles(mods, "*.jar", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(file);
            if (name.Contains("fhm-client", StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(file); } catch { }
            }
        }
    }

    /// <summary>
    /// 一次装完：整合包文件 + 对应 Minecraft/Fabric 版本。
    /// 设置页点“安装”和启动时缺包都走这里，避免卡片显示已安装、启动又弹准备窗口。
    /// </summary>
    public async Task<InstalledInstance> InstallFullAsync(ModpackInfo pack,
        IProgress<ModpackProgress> progress, CancellationToken ct)
    {
        // 装配原版 26.3 和 Fabric 是两个独立阶段，各自从自己的百分比重新计数，
        // 直接透传会让进度条先到 99% 再跳回 80%。这里统一压成单调递增。
        var reportedPercent = 0.0;
        var reportGate = new object();
        void Report(ModpackProgress p)
        {
            lock (reportGate)
            {
                var percent = Math.Max(p.Percent, reportedPercent);
                reportedPercent = percent;
                progress.Report(p with { Percent = percent });
            }
        }

        var existing = GetInstalled(pack.Id);
        if (existing == null || !VersionCompare.Equivalent(existing.Version, pack.Version))
        {
            var packProgress = new Progress<ModpackProgress>(p =>
                Report(new ModpackProgress(p.Stage, Math.Min(55, p.Percent * 0.55),
                    p.Message, p.Downloaded, p.Total)));
            existing = await InstallAsync(pack, packProgress, ct);
        }
        else
        {
            Report(new ModpackProgress(InstallStage.Verify, 55,
                existing.VersionId is { Length: > 0 } && GameInstaller.IsInstalled(existing.VersionId)
                    ? "整合包与游戏版本已就绪"
                    : "整合包已安装，检查游戏版本…", 0, 0));
        }

        var mcVersion = !string.IsNullOrWhiteSpace(existing.McVersion) ? existing.McVersion : pack.McVersion;
        if (string.IsNullOrWhiteSpace(mcVersion))
            throw new InvalidOperationException("整合包没有提供 Minecraft 版本号");
        var loader = !string.IsNullOrWhiteSpace(existing.Loader) ? existing.Loader : pack.Loader;
        if (string.IsNullOrWhiteSpace(loader)) loader = "vanilla";
        var loaderVersion = !string.IsNullOrWhiteSpace(existing.LoaderVersion)
            ? existing.LoaderVersion
            : pack.LoaderVersion;
        if (!loader.Equals("vanilla", StringComparison.OrdinalIgnoreCase) &&
            !loader.Equals("fabric", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"该整合包使用 {loader} 加载器，启动器目前只能自动装配原版与 Fabric；请让服主提供 Fabric 版整合包");
        }

        Report(new ModpackProgress(InstallStage.Assembly, 55, "装配游戏版本与加载器…", 0, 0));
        var gameProgress = new Progress<GameInstallProgress>(p =>
            Report(new ModpackProgress(InstallStage.Assembly,
                55 + Math.Min(44.5, p.Percent * 0.445), p.Message, p.Done, p.Total)));
        var versionId = await _game.EnsureVersionAsync(mcVersion, loader, loaderVersion, gameProgress, ct);
        SetVersionId(pack.Id, versionId);

        Report(new ModpackProgress(InstallStage.Done, 100, "整合包与游戏版本已就绪", 0, 0));
        return GetInstalled(pack.Id);
    }

    /// <summary>安装或更新整合包。抛异常表示失败，调用方负责提示与回滚提示。</summary>
    public async Task<InstalledInstance> InstallAsync(ModpackInfo pack, IProgress<ModpackProgress> progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(pack.DownloadUrl))
            throw new InvalidOperationException("整合包未提供下载地址");
        if (!DataPaths.IsSafeId(pack.Id))
            throw new InvalidOperationException("整合包标识包含非法字符，已拒绝安装");

        var instanceId = pack.Id.Trim();
        var instanceDir = DataPaths.InstanceDir(instanceId);
        var safeInstanceName = Path.GetFileName(instanceDir);
        var zipPath = DataPaths.DownloadCache(instanceId, string.IsNullOrWhiteSpace(pack.Version) ? "latest" : pack.Version);
        var partPath = zipPath + ".part";

        progress.Report(new ModpackProgress(InstallStage.Download, 0, "开始下载整合包…", 0, pack.SizeBytes));

        // 上次已经下完的包（比如装游戏版本时失败/手动重试）直接复用，别把 44MB 再下一遍。
        var cached = await TryUseCachedPackAsync(zipPath, instanceId, pack, progress, ct);
        if (!cached)
        {
            // 网络抖动（尤其 gh-proxy 回源）很容易断一次，自动重试一次再报错。
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await _api.DownloadFileAsync(pack.DownloadUrl, partPath,
                        new Progress<(long downloaded, long total)>(p =>
                        {
                            var total = p.total > 0 ? p.total : pack.SizeBytes;
                            var pct = total > 0 ? Math.Min(99, p.downloaded * 100.0 / total) : 0;
                            progress.Report(new ModpackProgress(InstallStage.Download, pct,
                                $"下载中 {FormatSize(p.downloaded)}{(total > 0 ? " / " + FormatSize(total) : "")}", p.downloaded, total));
                        }), ct, pack.SizeBytes > 0 ? pack.SizeBytes : -1);
                    break;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception) when (attempt < 2)
                {
                    TryDelete(partPath);
                    progress.Report(new ModpackProgress(InstallStage.Download, 0, "下载中断，正在重试…", 0, pack.SizeBytes));
                    await Task.Delay(1200, ct);
                }
            }

            if (!MrpackInstaller.HasIndex(partPath) && string.IsNullOrWhiteSpace(pack.Sha1))
            {
                TryDelete(partPath);
                throw new InvalidOperationException("整合包缺少 SHA1，已拒绝安装；请联系服主补齐清单哈希");
            }

            if (!string.IsNullOrWhiteSpace(pack.Sha1))
            {
                progress.Report(new ModpackProgress(InstallStage.Verify, 50, "校验文件完整性…", 0, 0));
                var actual = await ComputeSha1Async(partPath, ct);
                if (!string.Equals(actual, pack.Sha1, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(partPath);
                    throw new InvalidOperationException("文件校验未通过（SHA1 不匹配），已取消安装");
                }
            }

            TryDelete(zipPath);
            File.Move(partPath, zipPath, overwrite: true);
        }

        var previous = GetInstalled(instanceId);
        var stagingDir = Path.Combine(DataPaths.Instances, "." + safeInstanceName + ".staging-" + Guid.NewGuid().ToString("N")[..8]);
        InstalledInstance installed;

        // 先装到独立 staging，成功后再整体替换实例；旧实例作为回滚备份。
        // 这样更新失败时不会留下“一半新 mod + 一半旧 mod”的坏实例。
        try
        {
            Directory.CreateDirectory(stagingDir);

            if (MrpackInstaller.HasIndex(zipPath))
            {
                progress.Report(new ModpackProgress(InstallStage.Verify, 44, "mrpack 清单校验通过…", 0, 0));
                var result = await MrpackInstaller.InstallAsync(zipPath, stagingDir, pack, _api, progress, ct);
                if (!string.IsNullOrWhiteSpace(result.McVersion)) pack.McVersion = result.McVersion;
                if (!string.IsNullOrWhiteSpace(result.Loader)) pack.Loader = result.Loader;
                if (!string.IsNullOrWhiteSpace(result.LoaderVersion)) pack.LoaderVersion = result.LoaderVersion;
                if (!string.IsNullOrWhiteSpace(result.Name)) pack.Name = result.Name;
                if (!string.IsNullOrWhiteSpace(result.Version)) pack.Version = result.Version;

                installed = new InstalledInstance
                {
                    Id = instanceId,
                    Name = pack.Name,
                    McVersion = pack.McVersion,
                    Loader = pack.Loader,
                    LoaderVersion = pack.LoaderVersion,
                    Version = pack.Version,
                    Format = "mrpack",
                    VersionId = previous != null && VersionCompare.Equivalent(previous.Version, pack.Version)
                        ? previous.VersionId
                        : "",
                    InstalledAt = DateTime.UtcNow.ToString("O")
                };
            }
            else
            {
                progress.Report(new ModpackProgress(InstallStage.Extract, 70, "解压整合包…", 0, 0));
                await ExtractZipAsync(zipPath, stagingDir, ct, progress);

                installed = new InstalledInstance
                {
                    Id = instanceId,
                    Name = pack.Name,
                    McVersion = pack.McVersion,
                    Loader = pack.Loader,
                    LoaderVersion = pack.LoaderVersion,
                    Version = pack.Version,
                    Format = "zip",
                    VersionId = previous != null && VersionCompare.Equivalent(previous.Version, pack.Version)
                        ? previous.VersionId
                        : "",
                    InstalledAt = DateTime.UtcNow.ToString("O")
                };
            }

            // 确保实例子目录存在
            foreach (var sub in new[] { "mods", "config", "saves", "resourcepacks", "shaderpacks" })
                Directory.CreateDirectory(Path.Combine(stagingDir, sub));

            File.WriteAllText(Path.Combine(stagingDir, "instance.json"), JsonSerializer.Serialize(installed, JsonOptions));
            CommitInstance(stagingDir, instanceDir);

            progress.Report(new ModpackProgress(InstallStage.Done, 100, "安装完成", 0, 0));
            return installed;
        }
        finally
        {
            if (Directory.Exists(stagingDir)) TryDeleteDirectory(stagingDir);
        }
    }

    /// <summary>把 staging 替换为目标实例；旧实例先改名备份，失败时整体回滚。</summary>
    private static void CommitInstance(string stagingDir, string instanceDir)
    {
        var backupDir = instanceDir + ".old-" + Guid.NewGuid().ToString("N")[..8];
        var preserved = new List<(string From, string To)>();
        var movedOld = false;
        var stagedMoved = false;

        try
        {
            if (Directory.Exists(instanceDir))
            {
                Directory.Move(instanceDir, backupDir);
                movedOld = true;
            }

            Directory.Move(stagingDir, instanceDir);
            stagedMoved = true;

            if (movedOld)
            {
                foreach (var name in PreservedUserEntries)
                {
                    var from = Path.Combine(backupDir, name);
                    var to = Path.Combine(instanceDir, name);
                    if (Directory.Exists(from))
                    {
                        if (Directory.Exists(to)) Directory.Delete(to, true);
                        else if (File.Exists(to)) File.Delete(to);
                        Directory.Move(from, to);
                        preserved.Add((from, to));
                    }
                    else if (File.Exists(from))
                    {
                        if (Directory.Exists(to)) Directory.Delete(to, true);
                        else if (File.Exists(to)) File.Delete(to);
                        File.Move(from, to);
                        preserved.Add((from, to));
                    }
                }
                TryDeleteDirectory(backupDir);
            }
        }
        catch (Exception installError)
        {
            // 把已经搬走的用户数据放回旧实例，再恢复旧实例。
            var preserveRestoreFailed = false;
            foreach (var (from, to) in preserved)
            {
                try
                {
                    if (Directory.Exists(to)) Directory.Move(to, from);
                    else if (File.Exists(to)) File.Move(to, from);
                }
                catch
                {
                    preserveRestoreFailed = true;
                }
            }

            Exception deleteError = null;
            Exception restoreError = null;

            // 只有 staging 已经真的落位，才能删掉新目录；否则删的可能是尚未搬走的旧实例。
            // 如果用户数据没能搬回 backup，也不删新目录，避免把唯一一份用户数据弄丢。
            if (stagedMoved && !preserveRestoreFailed && Directory.Exists(instanceDir))
            {
                try { Directory.Delete(instanceDir, true); }
                catch (Exception ex) { deleteError = ex; }
            }

            if (movedOld && Directory.Exists(backupDir) && !Directory.Exists(instanceDir))
            {
                try { Directory.Move(backupDir, instanceDir); }
                catch (Exception ex) { restoreError = ex; }
            }

            if (deleteError == null && restoreError == null && !preserveRestoreFailed)
                throw;

            var errors = new List<Exception> { installError };
            if (preserveRestoreFailed) errors.Add(new IOException("部分用户数据未能从新实例搬回旧实例，已保留新目录和 backup。"));
            if (deleteError != null) errors.Add(deleteError);
            if (restoreError != null) errors.Add(restoreError);
            throw new AggregateException("整合包更新失败，旧实例回滚未完整完成，请检查实例目录和 .old backup。", errors);
        }
    }

    private static readonly string[] PreservedUserEntries =
    {
        "saves", "screenshots", "resourcepacks", "shaderpacks",
        "options.txt", "optionsof.txt", "servers.dat"
    };

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }

    /// <summary>
    /// 本地已有完整缓存时跳过下载。要求 mrpack 结构可读，清单带 SHA1 时还要哈希一致；
    /// 任何异常都按“缓存不可用”处理，交给正常下载流程。
    /// 目标文件不存在时按 SHA1 在缓存目录里找同 id 的旧版本包（版本号从 1.0 改成 1.0.0 会换 key）。
    /// </summary>
    private static async Task<bool> TryUseCachedPackAsync(string zipPath, string instanceId, ModpackInfo pack,
        IProgress<ModpackProgress> progress, CancellationToken ct)
    {
        if (!File.Exists(zipPath))
        {
            foreach (var candidate in FindSiblingCaches(zipPath, instanceId))
            {
                try
                {
                    if (!MrpackInstaller.HasIndex(candidate)) continue;
                    if (!string.IsNullOrWhiteSpace(pack.Sha1))
                    {
                        progress.Report(new ModpackProgress(InstallStage.Verify, 5, "校验旧版缓存…", 0, 0));
                        var candidateHash = await ComputeSha1Async(candidate, ct);
                        if (!string.Equals(candidateHash, pack.Sha1, StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    File.Copy(candidate, zipPath, overwrite: true);
                    break;
                }
                catch (OperationCanceledException) { throw; }
                catch { /* 单个候选不可用就继续找 */ }
            }
        }

        if (!File.Exists(zipPath)) return false;
        try
        {
            if (!MrpackInstaller.HasIndex(zipPath)) return false;
            if (!string.IsNullOrWhiteSpace(pack.Sha1))
            {
                progress.Report(new ModpackProgress(InstallStage.Verify, 5, "校验本地整合包缓存…", 0, 0));
                var actual = await ComputeSha1Async(zipPath, ct);
                if (!string.Equals(actual, pack.Sha1, StringComparison.OrdinalIgnoreCase)) return false;
            }
            var size = new FileInfo(zipPath).Length;
            progress.Report(new ModpackProgress(InstallStage.Download, 50,
                "已找到下载好的整合包，跳过下载", size, size));
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    private static IEnumerable<string> FindSiblingCaches(string zipPath, string instanceId)
    {
        var dir = Path.GetDirectoryName(zipPath);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) yield break;
        foreach (var file in Directory.EnumerateFiles(dir, instanceId + "-*.zip"))
        {
            if (!string.Equals(file, zipPath, StringComparison.OrdinalIgnoreCase)) yield return file;
        }
    }

    private static async Task<string> ComputeSha1Async(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA1.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static async Task ExtractZipAsync(string zipPath, string targetDir, CancellationToken ct,
        IProgress<ModpackProgress> progress)
    {
        var fullTarget = Path.GetFullPath(targetDir);
        // 中文名 zip 可能是 GBK 编码，直接 ZipFile.OpenRead 会解出乱码文件名
        using var archive = ZipSupport.OpenRead(zipPath);
        var total = archive.Entries.Count;
        if (total > 20000) throw new InvalidOperationException("压缩包文件数量异常，已拒绝解压");
        long totalBytes = 0;
        foreach (var entry in archive.Entries)
        {
            totalBytes += Math.Max(0, entry.Length);
            if (totalBytes > 8L * 1024 * 1024 * 1024)
                throw new InvalidOperationException("压缩包解压后体积异常，已拒绝解压");
        }
        // 常见整合包会把所有文件套在一个顶层文件夹里，解压时去掉这一层
        var rootPrefix = FindRootPrefix(archive);
        var index = 0;
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var relative = entry.FullName.Replace('\\', '/');
            if (IsIgnoredEntry(relative)) continue;
            if (!string.IsNullOrEmpty(rootPrefix) && relative.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                relative = relative[rootPrefix.Length..];
            relative = relative.TrimStart('/');
            if (relative.Length == 0) continue;

            var dest = Path.GetFullPath(Path.Combine(fullTarget, relative));
            if (!dest.StartsWith(fullTarget + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && dest != fullTarget)
                throw new InvalidOperationException("压缩包包含越界路径条目，已拒绝解压");

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(dest);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            entry.ExtractToFile(dest, overwrite: true);
            index++;
            progress.Report(new ModpackProgress(InstallStage.Extract,
                70 + (total <= 0 ? 0 : index * 20.0 / total), $"解压中 {index}/{total}", 0, 0));
            await Task.Yield();
        }
    }

    private static bool IsIgnoredEntry(string path)
    {
        if (path.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase)) return true;
        var name = Path.GetFileName(path);
        return name is ".DS_Store" or "Thumbs.db";
    }

    /// <summary>压缩包内所有条目都位于同一个顶层文件夹时返回该前缀（含斜杠）。</summary>
    private static string FindRootPrefix(ZipArchive archive)
    {
        var knownRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "mods", "config", "saves", "resourcepacks", "shaderpacks",
            "versions", "libraries", "assets", ".minecraft", "logs", "screenshots"
        };
        var knownMarkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "mods", "config", "saves", "resourcepacks", "shaderpacks",
            "versions", "libraries", "assets", ".minecraft",
            "manifest.json", "mmc-pack.json", "instance.cfg", "options.txt", "optionsof.txt"
        };

        string first = null;
        var secondSegments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            var path = entry.FullName.Replace('\\', '/');
            if (IsIgnoredEntry(path)) continue;
            var slash = path.IndexOf('/');
            if (slash <= 0) return null; // 有根文件，说明不是整体套了一层
            var segment = path[..slash];
            if (first == null) first = segment;
            else if (!string.Equals(first, segment, StringComparison.OrdinalIgnoreCase)) return null;

            var rest = path[(slash + 1)..];
            var nextSlash = rest.IndexOf('/');
            secondSegments.Add(nextSlash > 0 ? rest[..nextSlash] : rest);
        }

        if (first == null || knownRoots.Contains(first)) return null;
        // 只有确认里面是整合包结构（mods/config 等）才去掉外层文件夹，
        // 避免把「mods/xxx.jar」这种只有一层目录的包误判成外层包装。
        return secondSegments.Overlaps(knownMarkers) ? first + "/" : null;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.0") + " KB";
        if (bytes < 1024 * 1024 * 1024) return (bytes / 1024.0 / 1024.0).ToString("0.0") + " MB";
        return (bytes / 1024.0 / 1024.0 / 1024.0).ToString("0.00") + " GB";
    }
}
