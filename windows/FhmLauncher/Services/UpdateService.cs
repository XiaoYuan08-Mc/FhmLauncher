using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace FhmLauncher.Services;

public sealed record UpdateProgress(string Stage, long Downloaded, long Total);

/// <summary>
/// 启动器自更新：从下发地址下载 exe，校验 SHA256 与服务端 RSA 签名，退出当前进程后由 PowerShell
/// 助手把新文件改名覆盖到原路径并重新启动。
/// </summary>
public static class UpdateService
{
    private const long MinExeBytes = 1024 * 1024;

    /// <summary>
    /// 更新清单签名公钥；私钥只在 API 服务器上，不随启动器分发。
    /// 数组里任意一把验过即通过：第一把是历史钥匙（私钥已丢失，只用于兼容旧清单），
    /// 第二把是 2026-12 重新生成的钥匙（3072 位，同一套 RSASSA-PKCS1-v1_5 + SHA-256）。
    /// </summary>
    private static readonly string[] UpdatePublicKeys =
    [
        """
-----BEGIN PUBLIC KEY-----
MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEAnXX0aM8zXf0kfNu/S+7r
l/Ct048BC7ETAUE1hbYVxP4h8Zqg9nC/25N4c+NIxII/u5E8MMgZZkpNy+ekqgDC
tO8Cgs5ZOyUKSu1DbrfWEQEI/DRALwFcHUkt8kKIQT7RwK2hMyvzJpTVWZ9Bnnur
qubwWBM4lDhnq/JmQrkQYn+GKAGbdkBK71KEkxJ1U7ede7K1KpbnX9yxXlmbfvU4
G6UYD2dmZkdICkCwJoX9ha3P+ByMQ3kiU//8jKVvf2hibWp2m7dN0jv5vm/b6a8Y
9W4iuPnW6VWlYDTaj3vo9/2pdIylta08gOlPLGlaRnsGYCxJ0UhQxLIWVt/zQW0I
rweNW+KsRaAOXk0/V9ndn1ybC8RM8ysIT7AX4dDjpT4lssRqxpFo9mddco9ECMGd
7otA7Hor1ds+aqg+l7YdDszOZ79vLrKA2QfKrE+35I/Q7JUtRjFK4eobRD+LS5WJ
hqHmTSIrs4DXTXqByYUF8lmjLuZWGe+2VRV/vw3u0Fc5AgMBAAE=
-----END PUBLIC KEY-----
""",
        """
-----BEGIN PUBLIC KEY-----
MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEAx9xwM3D0Zl/xYc6RL+xz
tIccxbJsAHPOydaKwlstxoWwzrifKqrcbtUpQW5qW5YGcxB+9ljuimoGpTXvDc5U
SfehAGrX+T67RGqCdGBj+jGIf9O4BZqko+STmqtsPJ0T74d7fXy/vEqHSsv9lXdn
VF2gBBwMvhkpAPT/L7ssKluUa7seiCrxPcx2xLkn7Yy5y7E/5FJVHjEFoZ1zaNcO
pYYHi4u5I6Vk5F6TrL+qiKg7PYImLzQARSI866n7BZXkL9jISWmAclx9OjFD9mfR
0A8yAQDqG+712ygZaRfo6ZMR0EzX7ZZlFljgMaMlm5A/12ObiB+eOCYgoG6VgPPn
NIVfefofOO8TXxb02OX0Ypn7+gLQ4igJjvfjpHi9JOvd3B1fzcAiqQ9arodJ0lwf
CVsvX7o9l5OJdZh4wAAm6TSvz6Dt40711jWuxuL2YnltCeT0PPa8WHUpiHPe2Gg2
LQXdJ7qFN18/iEfFvAv96LVYAtqVXeRkV4TlAWKhkRUxAgMBAAE=
-----END PUBLIC KEY-----
""",
    ];

    /// <summary>当前正在运行的 exe；dotnet run / 自检宿主下可能不是启动器本身。</summary>
    public static string CurrentExePath
    {
        get
        {
            // 测试宿主/开发宿主不能拿自己覆盖更新，只有真正的启动器 exe 才允许。
            // 仅检查入口程序集名不够：dotnet FhmLauncher.dll 的入口程序集仍是
            // FhmLauncher，但 ProcessPath 是 dotnet.exe，必须按宿主进程名再挡一次。
            var entry = Assembly.GetEntryAssembly()?.GetName().Name;
            if (!string.Equals(entry, "FhmLauncher", StringComparison.OrdinalIgnoreCase)) return "";

            var path = Environment.ProcessPath ?? "";
            if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return "";

            var processName = Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrWhiteSpace(processName) ||
                HostProcessNames.Contains(processName))
                return "";

            return Path.GetFullPath(path);
        }
    }

    private static readonly HashSet<string> HostProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "dotnet", "testhost", "testhostnet", "vstest.console", "devenv", "pwsh", "powershell"
    };

    public static bool CanSelfUpdate =>
        !string.IsNullOrWhiteSpace(CurrentExePath) && File.Exists(CurrentExePath);

    private static bool AllowInsecureUpdate
    {
        get
        {
#if DEBUG
            return Environment.GetEnvironmentVariable("FHM_ALLOW_INSECURE_UPDATE") == "1";
#else
            return false;
#endif
        }
    }

    private static bool AllowUnsignedUpdate
    {
        get
        {
#if DEBUG
            return Environment.GetEnvironmentVariable("FHM_ALLOW_UNSIGNED_UPDATE") == "1";
#else
            return false;
#endif
        }
    }

    /// <summary>下载并校验新 exe，返回缓存路径。调用方负责随后 ApplyAndRestart。</summary>
    public static async Task<string> DownloadAsync(string url, string version, string sha256, string signature,
        IProgress<UpdateProgress> progress, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException("更新地址不是有效的 HTTP/HTTPS 链接");
        if (uri.Scheme != Uri.UriSchemeHttps && !AllowInsecureUpdate)
            throw new InvalidOperationException("更新地址不是 HTTPS，已拒绝下载");

        var expectedHash = (sha256 ?? "").Trim().ToLowerInvariant();
        var expectedSignature = (signature ?? "").Trim();
        if (!Regex.IsMatch(expectedHash, "^[a-f0-9]{64}$") || expectedSignature.Length == 0)
        {
            if (!AllowUnsignedUpdate)
                throw new InvalidOperationException("服务端更新清单缺少 SHA256 或签名，已拒绝更新");
        }

        var dir = Path.Combine(DataPaths.LauncherRoot, "cache", "updates");
        Directory.CreateDirectory(dir);
        var tag = Regex.Replace(version ?? "", "[^A-Za-z0-9._-]", "_");
        if (string.IsNullOrWhiteSpace(tag)) tag = "latest";
        var dest = Path.Combine(dir, $"FhmLauncher-{tag}.exe");
        var part = dest + ".part";

        progress.Report(new UpdateProgress("正在连接更新服务器…", 0, -1));

        var api = new ApiClient(ApiClient.DefaultBaseUrl);
        var downloadProgress = new Progress<(long downloaded, long total)>(p =>
            progress.Report(new UpdateProgress("正在下载新版本…", p.downloaded, p.total)));
        await api.DownloadFileAsync(uri.ToString(), part, downloadProgress, ct);

        var downloaded = new FileInfo(part).Length;
        if (downloaded < MinExeBytes)
        {
            TryDelete(part);
            throw new InvalidOperationException("下载内容为空或过小");
        }

        byte[] hash;
        await using (var stream = File.OpenRead(part))
            hash = await SHA256.HashDataAsync(stream, ct);
        var actualHash = Convert.ToHexString(hash).ToLowerInvariant();
        if (expectedHash.Length == 64 && !CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(actualHash), Convert.FromHexString(expectedHash)))
        {
            TryDelete(part);
            throw new InvalidOperationException("更新包 SHA256 与清单不一致，已拒绝安装");
        }

        try
        {
            File.Move(part, dest, true);
        }
        catch
        {
            TryDelete(part);
            throw;
        }

        if (!LooksLikeExe(dest))
        {
            TryDelete(dest);
            throw new InvalidOperationException("下载地址返回的不是 Windows exe，请检查更新链接");
        }

        if (expectedHash.Length == 64 && !VerifySignature(version, url, expectedHash, expectedSignature))
        {
            TryDelete(dest);
            throw new InvalidOperationException("更新包签名校验失败，已拒绝安装");
        }

        var expected = (version ?? "").Trim();
        if (expected.Length > 0)
        {
            var info = FileVersionInfo.GetVersionInfo(dest);
            var actual = (info.FileVersion ?? info.ProductVersion ?? "").Trim();
            if (actual.Length > 0 && VersionCompare.IsLower(actual, expected))
            {
                TryDelete(dest);
                throw new InvalidOperationException($"下载的启动器版本是 {actual}，低于服务端要求的 {expected}");
            }
        }

        progress.Report(new UpdateProgress("下载完成，签名校验通过", downloaded, downloaded));
        return dest;
    }

    private static bool VerifySignature(string version, string url, string sha256, string signature)
    {
        byte[] sig;
        try
        {
            sig = Convert.FromBase64String(signature);
        }
        catch
        {
            return false;
        }

        var manifest = $"{version.Trim()}\n{url.Trim()}\n{sha256.Trim().ToLowerInvariant()}";
        var data = Encoding.UTF8.GetBytes(manifest);
        // 任意一把内置公钥验过即可，方便换钥匙时过渡。
        foreach (var pem in UpdatePublicKeys)
        {
            try
            {
                using var rsa = RSA.Create();
                rsa.ImportFromPem(pem);
                if (rsa.VerifyData(data, sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                    return true;
            }
            catch
            {
                // 某一把公钥格式异常不影响其他钥匙
            }
        }
        return false;
    }

    /// <summary>
    /// 把下载好的 exe 暂存到当前 exe 同目录，启动等待当前进程退出的替换助手。
    /// 返回后调用方应立即关闭应用；助手会覆盖原文件并重新启动。
    /// </summary>
    public static void ApplyAndRestart(string downloadedExe)
    {
        var target = CurrentExePath;
        if (string.IsNullOrWhiteSpace(target) || !File.Exists(target))
            throw new InvalidOperationException("当前不是以 exe 方式运行，无法自动覆盖安装");

        if (!LooksLikeExe(downloadedExe))
            throw new InvalidOperationException("更新包不是有效的 exe");

        var targetDir = Path.GetDirectoryName(target)!;
        var baseName = Path.GetFileNameWithoutExtension(target);
        var staged = Path.Combine(targetDir, baseName + ".update.exe");
        try
        {
            File.Copy(downloadedExe, staged, true);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("无法写入启动器目录，请把启动器放到有写入权限的文件夹后再更新：" + ex.Message);
        }

        var log = Path.Combine(DataPaths.Logs, "update.log");
        Directory.CreateDirectory(DataPaths.Logs);

        var powershell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershell)) powershell = "powershell.exe";

        // 脚本内容用 -EncodedCommand 直接传，不落临时文件：既没有
        // “执行前被替换”的窗口，也不会被清理软件删掉。
        // 路径仍通过环境变量传，用户名或目录里带 $、引号时不会被 PowerShell 展开。
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(HelperScript));
        var psi = new ProcessStartInfo
        {
            FileName = powershell,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = targetDir
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-WindowStyle");
        psi.ArgumentList.Add("Hidden");
        psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(encoded);
        psi.Environment["FHM_UPDATE_TARGET"] = target;
        psi.Environment["FHM_UPDATE_STAGED"] = staged;
        psi.Environment["FHM_UPDATE_OLD_PID"] = Environment.ProcessId.ToString();
        psi.Environment["FHM_UPDATE_LOG"] = log;

        try
        {
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            TryDelete(staged);
            throw new InvalidOperationException("无法启动更新助手：" + ex.Message);
        }
    }

    /// <summary>启动时清理上次更新残留；若目标 exe 丢失而备份还在，则恢复备份。</summary>
    public static void CleanupLeftovers()
    {
        var target = CurrentExePath;
        if (string.IsNullOrWhiteSpace(target)) return;
        var backup = target + ".old";
        try
        {
            if (File.Exists(backup))
            {
                if (!File.Exists(target)) File.Move(backup, target);
                else if (File.GetLastWriteTimeUtc(backup) < DateTime.UtcNow.AddDays(-7)) TryDelete(backup);
            }
        }
        catch { /* 清理失败不影响启动 */ }

        try
        {
            var dir = Path.GetDirectoryName(target);
            if (dir == null) return;
            var baseName = Path.GetFileNameWithoutExtension(target);
            var staged = Path.Combine(dir, baseName + ".update.exe");
            if (File.Exists(staged)) TryDelete(staged);
        }
        catch { /* ignore */ }
    }

    private static bool LooksLikeExe(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length < MinExeBytes) return false;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            if (reader.ReadByte() != (byte)'M' || reader.ReadByte() != (byte)'Z') return false;
            stream.Position = 0x3C;
            var peOffset = reader.ReadInt32();
            if (peOffset < 0x40 || peOffset > info.Length - 4) return false;
            stream.Position = peOffset;
            return reader.ReadUInt32() == 0x00004550; // "PE\0\0"
        }
        catch { return false; }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
    }

    private const string HelperScript = """
$ErrorActionPreference = 'Stop'
$Target = $env:FHM_UPDATE_TARGET
$Staged = $env:FHM_UPDATE_STAGED
$OldPid = 0
$parsedPid = 0
if (-not [int]::TryParse($env:FHM_UPDATE_OLD_PID, [ref]$parsedPid)) { exit 2 }
$OldPid = $parsedPid
$Log = $env:FHM_UPDATE_LOG
if ([string]::IsNullOrWhiteSpace($Target) -or [string]::IsNullOrWhiteSpace($Staged) -or
    [string]::IsNullOrWhiteSpace($Log) -or $OldPid -le 0) {
    exit 2
}
function WriteLog([string]$Message) {
    try { Add-Content -LiteralPath $Log -Value ((Get-Date -Format 's') + ' ' + $Message) -Encoding UTF8 } catch { }
}
try {
    WriteLog "helper start pid=$OldPid target=$Target"
    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-Process -Id $OldPid -ErrorAction SilentlyContinue) -and ((Get-Date) -lt $deadline)) {
        Start-Sleep -Milliseconds 400
    }
    Start-Sleep -Milliseconds 400

    $backup = "$Target.old"
    Remove-Item -LiteralPath $backup -Force -ErrorAction SilentlyContinue
    $moved = $false
    for ($i = 0; $i -lt 20; $i++) {
        try { Move-Item -LiteralPath $Target -Destination $backup -Force; $moved = $true; break }
        catch { Start-Sleep -Milliseconds 500 }
    }
    if (-not $moved) { throw '无法重命名当前启动器文件' }

    try {
        $placed = $false
        for ($i = 0; $i -lt 20; $i++) {
            try { Move-Item -LiteralPath $Staged -Destination $Target -Force; $placed = $true; break }
            catch { if ($i -ge 19) { throw }; Start-Sleep -Milliseconds 500 }
        }
        if (-not $placed) { throw '无法写入新启动器文件' }
        WriteLog 'replace ok, starting new launcher'
        $newProc = Start-Process -FilePath $Target -WorkingDirectory (Split-Path -Parent $Target) -PassThru
    } catch {
        WriteLog ('replace failed: ' + $_)
        if (-not (Test-Path -LiteralPath $Target)) {
            Move-Item -LiteralPath $backup -Destination $Target -Force -ErrorAction SilentlyContinue
        }
        throw
    }

    Start-Sleep -Seconds 3
    if (-not $newProc.HasExited) {
        Remove-Item -LiteralPath $backup -Force -ErrorAction SilentlyContinue
        WriteLog 'done'
    } else {
        WriteLog 'new launcher exited early, backup kept'
    }
} catch {
    WriteLog ('FAILED: ' + $_)
} finally {
    Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
}
""";
}
