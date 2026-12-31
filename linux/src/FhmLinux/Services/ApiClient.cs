using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FhmLinux.Models;

namespace FhmLinux.Services;

/// <summary>
/// 繁花梦 API（api.mcfhm.cn）。所有接口都做容错：读不到、字段缺失、服务端换写法，
/// 都回退到内置默认值，不让启动器卡死在网络问题上。
/// </summary>
public sealed class ApiClient
{
    public static string DefaultBaseUrl
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("FHM_API_BASE")?.Trim();
            if (string.IsNullOrWhiteSpace(env)) return "https://api.mcfhm.cn";
            var candidate = env.TrimEnd('/');
            return EndpointPolicy.IsAllowedBase(candidate) ? candidate : "https://api.mcfhm.cn";
        }
    }

    public string BaseUrl { get; }

    private readonly HttpClient _http;
    private readonly HttpClient _downloadHttp;

    public ApiClient(string? baseUrl = null)
    {
        BaseUrl = (baseUrl ?? DefaultBaseUrl).TrimEnd('/');
        _http = new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5
        })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"FhmLauncher/{PlatformInfo.AppVersion} (Linux)");

        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            MaxConnectionsPerServer = 64
        };
        _downloadHttp = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _downloadHttp.DefaultRequestHeaders.UserAgent.ParseAdd($"FhmLauncher/{PlatformInfo.AppVersion} (Linux)");
    }

    // ---------------- JSON ----------------

    public async Task<JsonNode?> GetJsonAsync(string path, CancellationToken ct = default)
    {
        using var res = await _http.GetAsync(BaseUrl + path, ct);
        res.EnsureSuccessStatusCode();
        var text = await res.Content.ReadAsStringAsync(ct);
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }

    public async Task<LauncherConfig> GetConfigAsync(CancellationToken ct = default)
    {
        var cfg = new LauncherConfig();
        JsonNode? root;
        try { root = await GetJsonAsync("/api/config", ct); }
        catch { return cfg; }
        if (root is null) return cfg;

        cfg.ServerName = J.Str(J.Node(root, "serverName"));
        cfg.ServerAddress = J.Str(J.Node(root, "serverAddress"));
        cfg.Address = J.Str(J.Node(root, "address"));
        cfg.MinLauncherVersion = J.Str(J.Node(root, "minLauncherVersion"));
        cfg.News = J.Str(J.Node(root, "news"));
        cfg.LauncherSessionUrl = J.Str(J.Node(root, "launcherSessionUrl"));
        cfg.LauncherHandshakeUrl = J.Str(J.Node(root, "launcherHandshakeUrl"));
        if (string.IsNullOrWhiteSpace(cfg.LauncherHandshakeUrl))
            cfg.LauncherHandshakeUrl = J.Str(J.Node(root, "handshakeUrl"));

        foreach (var item in J.Array(J.Node(root, "endpoints")))
        {
            var address = J.Str(J.Node(item, "address")).Trim();
            if (address.Length == 0 || !address.Contains(':')) continue;
            cfg.Endpoints.Add(new LauncherEndpoint
            {
                Name = J.Str(J.Node(item, "name")),
                Address = address,
                Family = J.Str(J.Node(item, "family")).Trim().ToLowerInvariant(),
                Note = J.Str(J.Node(item, "note"))
            });
        }

        if (J.Node(root, "announcement") is JsonObject ann)
        {
            cfg.Announcement = new AnnouncementInfo
            {
                Enabled = J.Bool(J.Node(ann, "enabled")),
                Title = J.Str(J.Node(ann, "title")),
                Level = J.Str(J.Node(ann, "level"), "info"),
                Body = J.Str(J.Node(ann, "body")),
                LinkText = J.Str(J.Node(ann, "linkText")),
                LinkUrl = J.Str(J.Node(ann, "linkUrl")),
                UpdatedAt = J.Str(J.Node(ann, "updatedAt"))
            };
        }

        if (J.Node(root, "banNotice") is JsonObject bn) cfg.BanNotice = ParseBanNotice(bn);
        if (J.Node(root, "update") is JsonObject up) cfg.Update = ParseUpdate(up);
        if (J.Node(root, "linux") is JsonObject linux)
        {
            cfg.Linux = ParseUpdate(linux);
            cfg.Linux.Enabled = J.Bool(J.Node(linux, "enabled"), true);
            cfg.Linux.MinVersion = J.Str(J.Node(linux, "minVersion"), J.Str(J.Node(linux, "minLauncherVersion")));
            cfg.Linux.LatestVersion = J.Str(J.Node(linux, "latestVersion"), cfg.Linux.LatestVersion);
            if (string.IsNullOrWhiteSpace(cfg.Linux.DownloadUrl))
                cfg.Linux.DownloadUrl = J.Str(J.Node(linux, "downloadUrl"));
            cfg.Linux.SizeBytes = J.Long(J.Node(linux, "sizeBytes"));
        }

        // 服务端按 CPU 架构分别下发 Linux 包；不解析的话 arm64 机器会拿到 x64 包。
        if (J.Node(root, "linuxPackages") is JsonObject linuxPackages)
        {
            foreach (var entry in linuxPackages)
            {
                if (entry.Value is not JsonObject package) continue;
                var info = ParseUpdate(package);
                info.DownloadUrl = J.Str(J.Node(package, "downloadUrl"), info.DownloadUrl);
                info.Sha256 = J.Str(J.Node(package, "sha256"), info.Sha256);
                info.SizeBytes = J.Long(J.Node(package, "sizeBytes"));
                if (!string.IsNullOrWhiteSpace(info.DownloadUrl)) cfg.LinuxPackages[entry.Key] = info;
            }
        }
        var packRoot = J.Node(root, "modpacks");
        cfg.Modpacks = new ModpackManifest
        {
            Default = J.Str(J.Node(packRoot, "default")),
            List = J.Array(J.Node(packRoot, "list")).Select(ParseModpack).Where(p => p.Id.Length > 0).ToList()
        };

        foreach (var release in J.Array(J.Node(root, "changelog")))
        {
            var r = new ChangelogRelease
            {
                Version = J.Str(J.Node(release, "version")),
                Date = J.Str(J.Node(release, "date")),
                Label = J.Str(J.Node(release, "label")),
                Current = J.Bool(J.Node(release, "current"))
            };
            foreach (var item in J.Array(J.Node(release, "items")))
            {
                r.Items.Add(new ChangelogItem
                {
                    Type = J.Str(J.Node(item, "type")),
                    Text = J.Str(J.Node(item, "text"))
                });
            }
            cfg.Changelog.Add(r);
        }

        if (J.Node(root, "downloadUrls") is JsonObject urls)
        {
            foreach (var kv in urls)
            {
                var v = J.Str(kv.Value);
                if (!string.IsNullOrWhiteSpace(v)) cfg.DownloadUrls[kv.Key] = v;
            }
        }
        return cfg;
    }

    private static UpdateInfo ParseUpdate(JsonNode node) => new()
    {
        Enabled = J.Bool(J.Node(node, "enabled"), true),
        LatestVersion = J.Str(J.Node(node, "latestVersion")),
        MinVersion = J.Str(J.Node(node, "minVersion")),
        ForceUpdate = J.Bool(J.Node(node, "forceUpdate")),
        DownloadUrl = J.Str(J.Node(node, "downloadUrl")),
        Sha256 = J.Str(J.Node(node, "sha256")),
        Signature = J.Str(J.Node(node, "signature")),
        ReleaseNotes = J.Str(J.Node(node, "releaseNotes")),
        PublishedAt = J.Str(J.Node(node, "publishedAt"))
    };

    private static ModpackInfo ParseModpack(JsonNode node) => new()
    {
        Id = J.Str(J.Node(node, "id")),
        Name = J.Str(J.Node(node, "name")),
        McVersion = J.Str(J.Node(node, "mcVersion")),
        Loader = J.Str(J.Node(node, "loader"), "vanilla"),
        LoaderVersion = J.Str(J.Node(node, "loaderVersion")),
        Version = J.Str(J.Node(node, "version")),
        Sha1 = J.Str(J.Node(node, "sha1")),
        SizeBytes = J.Long(J.Node(node, "sizeBytes")),
        DownloadUrl = J.Str(J.Node(node, "downloadUrl")),
        ReleaseNotes = J.Str(J.Node(node, "releaseNotes")),
        Recommended = J.Bool(J.Node(node, "recommended")),
        UpdatedAt = J.Str(J.Node(node, "updatedAt"))
    };

    public async Task<ServerStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var status = new ServerStatus();
        var sw = Stopwatch.StartNew();
        JsonNode? root;
        try { root = await GetJsonAsync("/api/status", ct); }
        catch { return status; }
        sw.Stop();
        if (root is null) return status;

        status.Online = J.Bool(J.Node(root, "online"));
        status.Host = J.Str(J.Node(root, "host"));
        if (string.IsNullOrWhiteSpace(status.Host)) status.Host = J.Str(J.Node(root, "address"));
        status.Port = J.Int(J.Node(root, "port"), 25565);
        status.Version = J.Str(J.Node(root, "version"));
        status.Source = J.Str(J.Node(root, "source"));
        status.LatencyMs = J.NullableNum(J.Node(root, "latencyMs")) ?? sw.ElapsedMilliseconds;
        status.Announcement = J.Str(J.Node(root, "announcement"));

        var players = J.Node(root, "players");
        if (players != null)
        {
            status.PlayersOnline = J.Int(J.Node(players, "online"));
            status.PlayersMax = J.Int(J.Node(players, "max"));
        }
        status.TpsOneMinute = J.NullableNum(J.Node(J.Node(root, "tps"), "oneMinute"));
        status.PlaytimeTotalSeconds = J.Long(J.Node(J.Node(root, "playtime"), "totalSeconds"));
        status.Worlds = ParseWorlds(J.Node(root, "worlds"));

        if (status.Worlds.Count == 0)
        {
            try
            {
                var worlds = await GetJsonAsync("/api/worlds", ct);
                status.Worlds = ParseWorlds(worlds is JsonArray arr ? arr : J.Node(worlds, "list"));
            }
            catch { }
        }

        var info = J.Node(root, "announcementInfo");
        if (info is JsonObject obj)
        {
            status.AnnouncementInfo = new AnnouncementInfo
            {
                Enabled = true,
                Title = J.Str(J.Node(obj, "title")),
                Level = J.Str(J.Node(obj, "level"), "info"),
                Body = J.Str(J.Node(obj, "body")),
                LinkText = J.Str(J.Node(obj, "linkText")),
                LinkUrl = J.Str(J.Node(obj, "linkUrl")),
                UpdatedAt = J.Str(J.Node(obj, "updatedAt"))
            };
        }
        return status;
    }

    private static List<WorldStatus> ParseWorlds(JsonNode? node)
    {
        var list = new List<WorldStatus>();
        foreach (var item in J.Array(node))
        {
            var w = new WorldStatus
            {
                Name = J.Str(J.Node(item, "name")),
                Environment = J.Str(J.Node(item, "environment")),
                EnvironmentKey = J.Str(J.Node(item, "environmentKey")),
                Time = J.Str(J.Node(item, "time")),
                Weather = J.Str(J.Node(item, "weather")),
                Difficulty = J.Str(J.Node(item, "difficulty"))
            };
            if (J.Node(item, "players") is { } p && p.GetValueKind() == JsonValueKind.Number) w.Players = J.Int(p);
            if (J.Node(item, "day") is { } d && d.GetValueKind() == JsonValueKind.Number) w.Day = J.Int(d);
            if (w.Name.Length > 0 || w.Environment.Length > 0) list.Add(w);
        }
        return list;
    }

    public async Task<PlayerStats> GetPlayerStatsAsync(string name, CancellationToken ct = default)
    {
        var stats = new PlayerStats();
        if (string.IsNullOrWhiteSpace(name)) return stats;
        try
        {
            var root = await GetJsonAsync("/api/player?name=" + Uri.EscapeDataString(name), ct);
            if (root is null || (!J.Bool(J.Node(root, "ok")) && J.Node(root, "name") is null)) return stats;
            stats.Found = true;
            stats.Name = J.Str(J.Node(root, "name"), name);
            stats.Online = J.Bool(J.Node(root, "online"));
            stats.PlaytimeSeconds = J.Long(J.Node(root, "playtimeSeconds"));
            stats.TodaySeconds = J.Long(J.Node(root, "todaySeconds"));
            stats.WeekSeconds = J.Long(J.Node(root, "weekSeconds"));
            var first = J.Str(J.Node(root, "firstPlayed"));
            if (DateTime.TryParse(first, out var parsed)) stats.FirstPlayed = parsed.ToLocalTime();
        }
        catch { }
        return stats;
    }

    public async Task<BanStatus?> GetBanStatusAsync(string name, string uuid, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(uuid)) return null;
        try
        {
            var path = "/api/ban?name=" + Uri.EscapeDataString(name ?? "") + "&uuid=" + Uri.EscapeDataString(uuid ?? "");
            var root = await GetJsonAsync(path, ct);
            if (root is null) return null;
            var status = new BanStatus
            {
                Fresh = J.Bool(J.Node(root, "fresh")),
                LastSyncAt = J.Str(J.Node(root, "lastSyncAt")),
                Name = J.Str(J.Node(root, "name"), name ?? ""),
                Banned = J.Bool(J.Node(root, "banned"))
            };
            status.Ban = ParseBan(J.Node(root, "ban"));
            status.Notice = ParseBanNotice(J.Node(root, "notice"));
            if (status.Banned && status.Ban == null) status.Banned = false;
            return status;
        }
        catch { return null; }
    }

    public static BanEntryInfo? ParseBan(JsonNode? node)
    {
        if (node is not JsonObject obj) return null;
        var name = J.Str(J.Node(obj, "name"));
        if (string.IsNullOrWhiteSpace(name)) return null;
        var permanentNode = J.Node(obj, "permanent");
        return new BanEntryInfo
        {
            Name = name,
            Uuid = J.Str(J.Node(obj, "uuid")),
            Reason = J.Str(J.Node(obj, "reason")),
            Source = J.Str(J.Node(obj, "source")),
            Created = J.Str(J.Node(obj, "created")),
            Expires = J.Str(J.Node(obj, "expires")),
            Permanent = permanentNode is null || permanentNode.GetValueKind() == JsonValueKind.Null ? null : J.Bool(permanentNode)
        };
    }

    public static BanNoticeInfo ParseBanNotice(JsonNode? node)
    {
        var notice = new BanNoticeInfo();
        if (node is not JsonObject obj) return notice;
        notice.Enabled = J.Node(obj, "enabled") is null || J.Bool(J.Node(obj, "enabled"));
        notice.Title = J.Str(J.Node(obj, "title"), notice.Title);
        notice.Intro = J.Str(J.Node(obj, "intro"));
        notice.AppealUrl = J.Str(J.Node(obj, "appealUrl"), notice.AppealUrl);
        notice.AppealText = J.Str(J.Node(obj, "appealText"), notice.AppealText);
        notice.UpdatedAt = J.Str(J.Node(obj, "updatedAt"));
        if (string.IsNullOrWhiteSpace(notice.AppealUrl)) notice.AppealUrl = "https://ss.mcfhm.cn";
        return notice;
    }

    // ---------------- POST ----------------

    public async Task<(JsonNode? Json, int Status, string Text, string Error)> PostJsonAsync(
        string url, object body, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions.Compact), Encoding.UTF8, "application/json")
            };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(20));
            using var res = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var text = await res.Content.ReadAsStringAsync(cts.Token);
            JsonNode? json = null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                try { json = JsonNode.Parse(text); } catch { }
            }
            return (json, (int)res.StatusCode, text, "");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, 0, "", "请求超时");
        }
        catch (Exception ex)
        {
            return (null, 0, "", ex.Message);
        }
    }

    // ---------------- 下载 ----------------

    /// <summary>
    /// 下载文件。大于 3MB 且服务端支持 Range 时按段并发，失败自动退回单连接。
    /// destPath 由调用方负责 .part 命名与最终落位。
    /// </summary>
    public async Task DownloadFileAsync(string url, string destPath, IProgress<(long Downloaded, long Total)>? progress,
        CancellationToken ct, long knownSize = -1, int segmentCap = 8)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

        var (total, ranges) = await ProbeAsync(url, ct);
        if (total <= 0) total = knownSize;

        if (ranges && total >= 3 * 1024 * 1024 && segmentCap >= 2)
        {
            try
            {
                await DownloadSegmentedAsync(url, destPath, total, progress, ct, segmentCap);
                VerifySize(destPath, total);
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                TryDelete(destPath);
                // 分段被代理破坏时退回单连接，别把可用的网络直接判死
            }
        }

        await DownloadSingleAsync(url, destPath, total, progress, ct);
        VerifySize(destPath, total);
    }

    private void VerifySize(string path, long total)
    {
        if (total <= 0) return;
        var length = new FileInfo(path).Length;
        if (length != total) throw new IOException($"下载不完整（{length} / {total} 字节）");
    }

    private async Task<(long Total, bool Ranges)> ProbeAsync(string url, CancellationToken ct)
    {
        try
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, url);
            using var res = await _downloadHttp.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, ct);
            if (res.IsSuccessStatusCode)
            {
                var total = res.Content.Headers.ContentLength ?? -1;
                var ranges = res.Headers.AcceptRanges.Contains("bytes") || res.Content.Headers.ContentRange != null;
                if (total > 0) return (total, ranges);
            }
        }
        catch { }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(0, 0);
            using var res = await _downloadHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            var range = res.Content.Headers.ContentRange;
            if (range?.Length is { } length && length > 0) return (length, true);
            var total = res.Content.Headers.ContentLength ?? -1;
            return (total > 1 ? total : total, total > 0 && res.StatusCode == HttpStatusCode.PartialContent);
        }
        catch { }
        return (-1, false);
    }

    private async Task DownloadSingleAsync(string url, string destPath, long total,
        IProgress<(long, long)>? progress, CancellationToken ct)
    {
        var existing = File.Exists(destPath) ? new FileInfo(destPath).Length : 0;
        if (total > 0 && existing == total) { progress?.Report((existing, total)); return; }

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0 && total > existing)
            req.Headers.Range = new RangeHeaderValue(existing, null);

        using var res = await _downloadHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (existing > 0 && res.StatusCode != HttpStatusCode.PartialContent)
        {
            existing = 0; // 服务端不认断点，重下
        }
        res.EnsureSuccessStatusCode();

        var mode = existing > 0 && res.StatusCode == HttpStatusCode.PartialContent ? FileMode.Append : FileMode.Create;
        await using var input = await res.Content.ReadAsStreamAsync(ct);
        await using var output = new FileStream(destPath, mode, FileAccess.Write, FileShare.None, 81920, true);
        var buffer = new byte[81920];
        long done = mode == FileMode.Append ? existing : 0;
        var last = -1000L;
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var read = await input.ReadAsync(buffer, ct);
            if (read <= 0) break;
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;
            var ms = clock.ElapsedMilliseconds;
            if (ms - last >= 150)
            {
                last = ms;
                progress?.Report((done, total > 0 ? total : done));
            }
        }
        progress?.Report((done, total > 0 ? total : done));
    }

    private async Task DownloadSegmentedAsync(string url, string destPath, long total,
        IProgress<(long, long)>? progress, CancellationToken ct, int segmentCap)
    {
        var count = Math.Min(Math.Max(2, segmentCap), (int)Math.Max(2, total / (2 * 1024 * 1024)));
        count = Math.Min(count, 16);
        var partSize = total / count;
        var segments = new List<(long Start, long End, string Path)>();
        for (var i = 0; i < count; i++)
        {
            var start = i * partSize;
            var end = i == count - 1 ? total - 1 : start + partSize - 1;
            segments.Add((start, end, destPath + $".seg{i}"));
        }

        long done = 0;
        var last = -1000L;
        var clock = Stopwatch.StartNew();
        void Report(long delta)
        {
            var value = Interlocked.Add(ref done, delta);
            var ms = clock.ElapsedMilliseconds;
            if (ms - last < 150) return;
            last = ms;
            progress?.Report((value, total));
        }

        using var gate = new SemaphoreSlim(segments.Count, segments.Count);
        var tasks = segments.Select(async seg =>
        {
            await gate.WaitAsync(ct);
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        TryDelete(seg.Path);
                        using var req = new HttpRequestMessage(HttpMethod.Get, url);
                        req.Headers.Range = new RangeHeaderValue(seg.Start, seg.End);
                        using var res = await _downloadHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                        if (res.StatusCode != HttpStatusCode.PartialContent)
                            throw new IOException("服务端未返回分段内容");
                        await using var input = await res.Content.ReadAsStreamAsync(ct);
                        await using var output = new FileStream(seg.Path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                        var buffer = new byte[81920];
                        while (true)
                        {
                            var read = await input.ReadAsync(buffer, ct);
                            if (read <= 0) break;
                            await output.WriteAsync(buffer.AsMemory(0, read), ct);
                            Report(read);
                        }
                        var expected = seg.End - seg.Start + 1;
                        if (new FileInfo(seg.Path).Length != expected)
                            throw new IOException("分段长度不符");
                        return;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch when (attempt < 2)
                    {
                        await Task.Delay(400, ct);
                    }
                }
            }
            finally { gate.Release(); }
        }).ToList();

        await Task.WhenAll(tasks);

        await using (var output = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true))
        {
            foreach (var seg in segments)
            {
                await using var input = File.OpenRead(seg.Path);
                await input.CopyToAsync(output, ct);
            }
        }
        foreach (var seg in segments) TryDelete(seg.Path);
        progress?.Report((total, total));
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
