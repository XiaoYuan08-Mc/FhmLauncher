using FhmMac.Models;
using FhmMac.ViewModels;

namespace FhmMac.Services;

/// <summary>
/// macOS 自更新：启动器在 /Applications 内受签名与 Gatekeeper 约束，
/// 不做原地替换。检测到新版本后下载安装包到 Downloads 并交给系统打开，
/// 或直接打开发布页。强制更新时由启动闸门拦截启动。
/// </summary>
public sealed class UpdateService
{
    public const string ReleasesPage = "https://github.com/XiaoYuan08-Mc/FhmLauncher/releases";

    public sealed class CheckResult
    {
        public bool HasUpdate { get; init; }
        public bool Forced { get; init; }
        public string Latest { get; init; } = "";
        public string Notes { get; init; } = "";
        public string Url { get; init; } = "";
        public string Sha256 { get; init; } = "";
        public string Signature { get; init; } = "";
        public long SizeBytes { get; init; }
        public UpdateInfo? Info { get; init; }
    }

    public sealed class VersionGate
    {
        public bool Blocked { get; init; }
        public string Required { get; init; } = "";
        public string DownloadUrl { get; init; } = "";
    }

    public VersionGate EvaluateGate(LauncherConfig cfg)
    {
        var channel = cfg.Mac;
        var required = !string.IsNullOrWhiteSpace(channel?.MinVersion)
            ? channel!.MinVersion
            : cfg.MinLauncherVersion;
        if (string.IsNullOrWhiteSpace(required)) return new VersionGate();
        var blocked = VersionCompare.IsLower(PlatformInfo.AppVersion, required);
        return new VersionGate
        {
            Blocked = blocked,
            Required = required,
            DownloadUrl = ResolveMacUrl(cfg, channel)
        };
    }

    public CheckResult Check(LauncherConfig cfg)
    {
        var channel = cfg.Mac;
        // 没有 mac 频道时不要回退到全局 update，那里是 Windows 的 .exe。
        // 版本不够由 EvaluateGate 拦，并给发布页；这里只处理真正的 macOS 更新。
        if (channel is not { Enabled: true } || string.IsNullOrWhiteSpace(channel.LatestVersion))
            return new CheckResult { Info = channel };
        var info = channel;
        var package = ResolveMacPackage(cfg, channel);
        var has = VersionCompare.Compare(info.LatestVersion, PlatformInfo.AppVersion) > 0;
        return new CheckResult
        {
            HasUpdate = has,
            Forced = info.ForceUpdate && has,
            Latest = info.LatestVersion,
            Notes = info.ReleaseNotes,
            Url = ResolveMacUrl(cfg, channel),
            Sha256 = package?.Sha256 ?? "",
            Signature = package?.Signature ?? info.Signature ?? "",
            SizeBytes = package?.SizeBytes > 0 ? package.SizeBytes : info.SizeBytes,
            Info = info
        };
    }

    /// <summary>
    /// config.downloadUrls 按架构下发时优先取当前架构的包：
    /// mac-arm64 / mac-aarch64，或 mac-x64 / mac-x86_64；缺失才回退 mac 频道地址与发布页。
    /// macPackages 里的同架构条目优先，便于给 arm64 / x64 各自带 SHA256。
    /// </summary>
    private static string ResolveMacUrl(LauncherConfig cfg, UpdateInfo? channel)
    {
        var package = ResolveMacPackage(cfg, channel);
        if (!string.IsNullOrWhiteSpace(package?.DownloadUrl)) return package!.DownloadUrl;

        var keys = PlatformInfo.ArchLabel == "arm64"
            ? new[] { "mac-arm64", "mac-aarch64", "mac" }
            : new[] { "mac-x64", "mac-x86_64", "mac" };
        foreach (var key in keys)
        {
            if (cfg.DownloadUrls.TryGetValue(key, out var url) && !string.IsNullOrWhiteSpace(url))
                return url;
        }
        return string.IsNullOrWhiteSpace(channel?.DownloadUrl) ? ReleasesPage : channel!.DownloadUrl;
    }

    private static UpdateInfo? ResolveMacPackage(LauncherConfig cfg, UpdateInfo? channel)
    {
        var key = PlatformInfo.ArchLabel == "arm64" ? "arm64" : "x64";
        if (cfg.MacPackages.TryGetValue(key, out var package) && package != null)
            return package;
        return channel;
    }

    public async Task<bool> DownloadAndOpenAsync(CheckResult result, IProgress<LaunchProgressInfo>? progress, CancellationToken ct)
    {
        var url = result.Url;
        // 有些下载地址带签名查询串（?token=…），只看整串会误判成网页而直接开浏览器。
        var urlPath = Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed.AbsolutePath : url;
        var isPackage = urlPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                        urlPath.EndsWith(".dmg", StringComparison.OrdinalIgnoreCase) ||
                        urlPath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase);
        if (!isPackage)
        {
            PlatformInfo.OpenUrl(url);
            return true;
        }

        var fileName = Path.GetFileName(urlPath);
        if (string.IsNullOrWhiteSpace(fileName)) fileName = "FhmLauncher-macOS.zip";
        var dest = Path.Combine(DataPaths.Downloads, fileName);
        var api = new ApiClient();
        await api.DownloadFileAsync(url, dest, progress == null ? null : new Progress<(long d, long t)>(p =>
            progress.Report(new LaunchProgressInfo("download",
                p.t > 0 ? p.d * 100.0 / p.t : 0, $"下载更新 {JavaService.FormatSize(p.d)} / {JavaService.FormatSize(p.t)}"))),
            ct, result.SizeBytes, segmentCap: 8);

        // macOS 包没有代码签名兜底，下载后必须核对清单里的 SHA256，不能只信 HTTPS。
        var expected = (result.Sha256 is { Length: 64 } ? result.Sha256 : result.Info?.Sha256 ?? "")
            .Trim().ToLowerInvariant();
        if (expected.Length != 64)
        {
            TryDelete(dest);
            throw new InvalidOperationException("更新清单缺少有效的 SHA256，已拒绝打开安装包");
        }
        if (!string.IsNullOrWhiteSpace(result.Signature) &&
            !UpdateSignature.Verify(result.Latest, url, expected, result.Signature))
        {
            TryDelete(dest);
            throw new InvalidOperationException("更新清单签名无效，已拒绝打开安装包");
        }
        string actual;
        await using (var stream = File.OpenRead(dest))
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            actual = Convert.ToHexString(await sha.ComputeHashAsync(stream, ct)).ToLowerInvariant();
        }
        if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(actual), Convert.FromHexString(expected)))
        {
            TryDelete(dest);
            throw new InvalidOperationException("更新包 SHA256 校验失败，文件已删除，请重新下载");
        }

        PlatformInfo.OpenPath(DataPaths.Downloads);
        Ui.Toast("安装包已下载到「下载」文件夹");
        return true;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public async Task ShowManualUpdateAsync(CheckResult result)
    {
        var body = $"当前版本 {PlatformInfo.AppVersion}，最新版本 {result.Latest}。\n\n" +
                   (string.IsNullOrWhiteSpace(result.Notes) ? "前往发布页下载新版安装包。" : result.Notes);
        var dialog = new MessageDialogViewModel
        {
            Title = result.Forced ? "需要更新后才能继续" : "发现新版本",
            Subtitle = result.Forced ? "当前版本低于服务器要求的最低版本。" : "繁花梦启动器有新的 macOS 版本。",
            Body = body,
            Badge = "v" + result.Latest,
            Glyph = "↑",
            PrimaryText = "前往下载",
            SecondaryText = result.Forced ? "退出" : "稍后",
            LinkText = "打开发布页",
            LinkUrl = ReleasesPage
        };
        var choice = await Ui.ShowAsync(dialog);
        if (choice == 1) PlatformInfo.OpenUrl(result.Url);
        else if (result.Forced && choice == 0) Ui.Shutdown();
    }
}
