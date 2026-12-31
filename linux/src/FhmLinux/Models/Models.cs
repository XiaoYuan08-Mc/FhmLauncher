namespace FhmLinux.Models;

public class AnnouncementInfo
{
    public bool Enabled { get; set; }
    public string Title { get; set; } = "";
    public string Level { get; set; } = "info";
    public string Body { get; set; } = "";
    public string LinkText { get; set; } = "";
    public string LinkUrl { get; set; } = "";
    public string UpdatedAt { get; set; } = "";

    public bool HasBody => Enabled && !string.IsNullOrWhiteSpace(Body);
    public bool HasLink => !string.IsNullOrWhiteSpace(LinkUrl);
}

public class UpdateInfo
{
    public bool Enabled { get; set; } = true;
    public string LatestVersion { get; set; } = "";
    public string MinVersion { get; set; } = "";
    public bool ForceUpdate { get; set; }
    public string DownloadUrl { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string Signature { get; set; } = "";
    public string ReleaseNotes { get; set; } = "";
    public string PublishedAt { get; set; } = "";
    public long SizeBytes { get; set; }
}

public class ModpackInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string McVersion { get; set; } = "";
    public string Loader { get; set; } = "vanilla";
    public string LoaderVersion { get; set; } = "";
    public string Version { get; set; } = "";
    public string Sha1 { get; set; } = "";
    public long SizeBytes { get; set; }
    public string DownloadUrl { get; set; } = "";
    public string ReleaseNotes { get; set; } = "";
    public bool Recommended { get; set; }
    public string UpdatedAt { get; set; } = "";
}

public class ModpackManifest
{
    public string Default { get; set; } = "";
    public List<ModpackInfo> List { get; set; } = new();
}

public class ChangelogItem
{
    public string Type { get; set; } = "";
    public string Text { get; set; } = "";
}

public class ChangelogRelease
{
    public string Version { get; set; } = "";
    public string Date { get; set; } = "";
    public string Label { get; set; } = "";
    public bool Current { get; set; }
    public List<ChangelogItem> Items { get; set; } = new();
}

public class BanNoticeInfo
{
    public bool Enabled { get; set; } = true;
    public string Title { get; set; } = "封禁通知";
    public string Intro { get; set; } = "";
    public string AppealUrl { get; set; } = "https://ss.mcfhm.cn";
    public string AppealText { get; set; } = "前往申诉";
    public string UpdatedAt { get; set; } = "";
}

public class BanEntryInfo
{
    public string Name { get; set; } = "";
    public string Uuid { get; set; } = "";
    public string Reason { get; set; } = "";
    public string Source { get; set; } = "";
    public string Created { get; set; } = "";
    public string Expires { get; set; } = "";
    public bool? Permanent { get; set; }

    public bool IsPermanent => Permanent ?? string.IsNullOrWhiteSpace(Expires);
}

public class BanStatus
{
    public bool Fresh { get; set; }
    public string LastSyncAt { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Banned { get; set; }
    public BanEntryInfo? Ban { get; set; }
    public BanNoticeInfo Notice { get; set; } = new();
}

public class LauncherEndpoint
{
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    /// <summary>ipv6 / ipv4；空表示不限。</summary>
    public string Family { get; set; } = "";
    public string Note { get; set; } = "";
}

public class LauncherConfig
{
    public string ServerName { get; set; } = "";
    public string ServerAddress { get; set; } = "";
    /// <summary>服务端下发的进服线路候选；为空时用内置两条。</summary>
    public List<LauncherEndpoint> Endpoints { get; set; } = new();
    public string Address { get; set; } = "";
    public string MinLauncherVersion { get; set; } = "";
    public string News { get; set; } = "";
    public string LauncherSessionUrl { get; set; } = "";
    public string LauncherHandshakeUrl { get; set; } = "";
    public AnnouncementInfo Announcement { get; set; } = new();
    public BanNoticeInfo BanNotice { get; set; } = new();
    public UpdateInfo Update { get; set; } = new();
    public UpdateInfo? Linux { get; set; }
    /// <summary>按 CPU 架构拆分的 Linux 包；键为 arm64 / x64。缺省时回退 Linux 频道。</summary>
    public Dictionary<string, UpdateInfo> LinuxPackages { get; set; } = new();
    public ModpackManifest Modpacks { get; set; } = new();
    public List<ChangelogRelease> Changelog { get; set; } = new();
    public Dictionary<string, string> DownloadUrls { get; set; } = new();
}

public class ServerStatus
{
    public bool Online { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string Version { get; set; } = "";
    public int PlayersOnline { get; set; }
    public int PlayersMax { get; set; }
    public double? LatencyMs { get; set; }
    public double? TpsOneMinute { get; set; }
    public string Source { get; set; } = "";
    public long PlaytimeTotalSeconds { get; set; }
    public string Announcement { get; set; } = "";
    public AnnouncementInfo? AnnouncementInfo { get; set; }
    public List<WorldStatus> Worlds { get; set; } = new();
}

public class WorldStatus
{
    public string Name { get; set; } = "";
    public string Environment { get; set; } = "";
    public string EnvironmentKey { get; set; } = "";
    public int? Players { get; set; }
    public int? Day { get; set; }
    public string Time { get; set; } = "";
    public string Weather { get; set; } = "";
    public string Difficulty { get; set; } = "";
}

public class PlayerStats
{
    public bool Found { get; set; }
    public string Name { get; set; } = "";
    public bool Online { get; set; }
    public long PlaytimeSeconds { get; set; }
    public long TodaySeconds { get; set; }
    public long WeekSeconds { get; set; }
    public DateTime? FirstPlayed { get; set; }
}

public class InstalledInstance
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string McVersion { get; set; } = "";
    public string Loader { get; set; } = "";
    public string LoaderVersion { get; set; } = "";
    public string Version { get; set; } = "";
    public string Format { get; set; } = "";
    public string VersionId { get; set; } = "";
    public string InstalledAt { get; set; } = "";
}

public class LauncherSettings
{
    public string JavaPath { get; set; } = "";
    public int JavaMajor { get; set; }
    public int MemoryMb { get; set; } = 4096;
    public string Resolution { get; set; } = "1280 × 720";
    public bool Fullscreen { get; set; }
    public string JvmArgs { get; set; } = "";
    public bool AutoConnect { get; set; } = true;
    public bool OptimizeMemoryBeforeLaunch { get; set; }
    public string AccountName { get; set; } = "";
    public string AccountType { get; set; } = "msa";
    public string AccountUuid { get; set; } = "";
    public string AccountXuid { get; set; } = "0";
    public string GameVersion { get; set; } = "26.3";
    public string McVersion { get; set; } = "26.3";
    public string Loader { get; set; } = "vanilla";
    public string LoaderVersion { get; set; } = "";
    public string InstanceId { get; set; } = "default";
    public bool AgreementAccepted { get; set; }
    public string AgreementAcceptedAt { get; set; } = "";
    public string LastLaunchAt { get; set; } = "";
    public bool ReduceMotion { get; set; }
    public bool AlwaysOnTop { get; set; }
    public string Theme { get; set; } = "light";
    public string DownloadSource { get; set; } = "mirror";
}

public class AuthSession
{
    public string Name { get; set; } = "";
    public string Uuid { get; set; } = "";
    public string Xuid { get; set; } = "0";
    public string McAccessToken { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public long McTokenExpiresAtUtc { get; set; }
    public string SkinUrl { get; set; } = "";
    public string SkinVariant { get; set; } = "classic";
    public List<CapeInfo> Capes { get; set; } = new();
    public string SavedAtUtc { get; set; } = "";

    public bool IsLoggedIn => !string.IsNullOrWhiteSpace(McAccessToken) && !string.IsNullOrWhiteSpace(Name);
}

public class CapeInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public bool Active { get; set; }
}

public sealed record JavaRuntime(string Path, string Version, int Major, string Source)
{
    public string Display => $"Java {Major}" + (string.IsNullOrWhiteSpace(Version) ? "" : $"  ·  {Version}") + (Source.Length > 0 ? $"  ·  {Source}" : "");
    public override string ToString() => Display;
}

public sealed record LaunchProgressInfo(string Stage, double Percent, string Message);
