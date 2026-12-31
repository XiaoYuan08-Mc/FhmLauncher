namespace FhmLauncher.Models;

/// <summary>结构化公告（来自 /api/config 的 announcement，或 /api/status 的 announcementInfo）。</summary>
public class AnnouncementInfo
{
    public bool Enabled { get; set; }
    public string Title { get; set; } = "";
    public string Level { get; set; } = "info";
    public string Body { get; set; } = "";
    public string LinkText { get; set; } = "";
    public string LinkUrl { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}

/// <summary>服务端下发的启动器版本更新信息。</summary>
public class UpdateInfo
{
    public string LatestVersion { get; set; } = "";
    public bool ForceUpdate { get; set; }
    public string DownloadUrl { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string Signature { get; set; } = "";
    public string ReleaseNotes { get; set; } = "";
    public string PublishedAt { get; set; } = "";
}

/// <summary>单个整合包条目（服务端 /api/modpacks 或 /api/config.modpacks.list）。</summary>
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

/// <summary>整合包清单（服务端下发）。</summary>
public class ModpackManifest
{
    public string Default { get; set; } = "";
    public List<ModpackInfo> List { get; set; } = new();
}

/// <summary>更新日志中的单条改动（服务端 /api/config.changelog.items）。</summary>
public class ChangelogItem
{
    public string Type { get; set; } = "";
    public string Text { get; set; } = "";
}

/// <summary>更新日志中的一个版本（服务端 /api/config.changelog）。</summary>
public class ChangelogRelease
{
    public string Version { get; set; } = "";
    public string Date { get; set; } = "";
    public string Label { get; set; } = "";
    public bool Current { get; set; }
    public List<ChangelogItem> Items { get; set; } = new();
}

/// <summary>封禁公告配置（/api/config 的 banNotice）。</summary>
public class BanNoticeInfo
{
    public bool Enabled { get; set; } = true;
    public string Title { get; set; } = "封禁通知";
    public string Intro { get; set; } = "";
    public string AppealUrl { get; set; } = "https://ss.mcfhm.cn";
    public string AppealText { get; set; } = "前往申诉";
    public string UpdatedAt { get; set; } = "";
}

/// <summary>单条封禁记录（/api/ban 的 ban，或握手 403 的 ban）。</summary>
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

/// <summary>封禁查询结果（GET /api/ban）。</summary>
public class BanStatus
{
    public bool Fresh { get; set; }
    public string LastSyncAt { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Banned { get; set; }
    public BanEntryInfo Ban { get; set; }
    public BanNoticeInfo Notice { get; set; } = new();
}

/// <summary>启动器配置下发（GET /api/config）。</summary>
public class LauncherConfig
{
    public string ServerName { get; set; } = "";
    public string ServerAddress { get; set; } = "";
    public string Address { get; set; } = "";
    public string MinLauncherVersion { get; set; } = "";
    public string News { get; set; } = "";
    /// <summary>API 正版校验地址，用于换取短期票据；服务端不下发时由 handshake 地址推导。</summary>
    public string LauncherSessionUrl { get; set; } = "";
    /// <summary>API 握手排队地址；服务端下发 HTTPS 地址，缺失时仅允许 localhost 调试。</summary>
    public string LauncherHandshakeUrl { get; set; } = "";
    public AnnouncementInfo Announcement { get; set; } = new();
    public BanNoticeInfo BanNotice { get; set; } = new();
    public UpdateInfo Update { get; set; } = new();
    public ModpackManifest Modpacks { get; set; } = new();
    public List<ChangelogRelease> Changelog { get; set; } = new();
    public Dictionary<string, string> DownloadUrls { get; set; } = new();
    /// <summary>可选进服线路，客户端并发测速后自动选最快的一条。</summary>
    public List<LauncherEndpoint> Endpoints { get; set; } = new();
}

/// <summary>服务端下发的一条进服线路。</summary>
public class LauncherEndpoint
{
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    /// <summary>ipv6 / ipv4；空表示不限地址族。</summary>
    public string Family { get; set; } = "";
    public string Note { get; set; } = "";
}

/// <summary>服务器实时状态（GET /api/status）。</summary>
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
    public AnnouncementInfo AnnouncementInfo { get; set; }
    /// <summary>各维度世界状态；服务端没上报时为空，界面按基础三维度兜底显示。</summary>
    public List<WorldStatus> Worlds { get; set; } = new();
}

/// <summary>单个玩家的游玩统计（GET /api/player?name=）。</summary>
public class PlayerStats
{
    public bool Found { get; set; }
    public string Name { get; set; } = "";
    public bool Online { get; set; }
    public long PlaytimeSeconds { get; set; }
    public long TodaySeconds { get; set; }
    public long WeekSeconds { get; set; }
    /// <summary>首次进服时间（ISO 8601，本地时区格式化后展示）。</summary>
    public DateTime? FirstPlayed { get; set; }
}

/// <summary>单个维度的世界状态（来自 /api/status.worlds 或 /api/worlds）。</summary>
public class WorldStatus
{
    public string Name { get; set; } = "";
    public string Environment { get; set; } = "";
    public int? Players { get; set; }
    /// <summary>世界已经历的天数（MC 天）。</summary>
    public int? Day { get; set; }
    public string Time { get; set; } = "";
    public string Weather { get; set; } = "";
    public string Difficulty { get; set; } = "";
}

/// <summary>本地已安装实例登记（instances/&lt;id&gt;/instance.json）。</summary>
public class InstalledInstance
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string McVersion { get; set; } = "";
    public string Loader { get; set; } = "";
    public string LoaderVersion { get; set; } = "";
    public string Version { get; set; } = "";
    /// <summary>本地承载格式：zip / mrpack。</summary>
    public string Format { get; set; } = "";
    /// <summary>装配完成的游戏版本目录 id（如 fabric-loader-xxx-1.21.11）。</summary>
    public string VersionId { get; set; } = "";
    public string InstalledAt { get; set; } = "";
}
