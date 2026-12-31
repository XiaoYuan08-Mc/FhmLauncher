using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Threading;
using FhmLauncher.Models;

namespace FhmLauncher.Services;

/// <summary>
/// api.mcfhm.cn 中转 API 客户端。零第三方依赖，仅用 HttpClient + System.Text.Json.Nodes。
/// </summary>
public class ApiClient
{
    private readonly HttpClient _http;
    private readonly HttpClient _downloadHttp;
    private readonly HttpClient _probeHttp;

    public string BaseUrl { get; }

    /// <summary>默认 API 地址；FHM_API_BASE 仅用于测试/私有部署覆盖。</summary>
    public static string DefaultBaseUrl
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("FHM_API_BASE")?.Trim();
            if (string.IsNullOrWhiteSpace(env)) return "https://api.mcfhm.cn";
            var candidate = env.TrimEnd('/');
            // 环境变量只用于测试/私有部署；指向陌生域名或明文 HTTP 时直接忽略，
            // 避免有人用一次环境变量把登录令牌带去别的服务器。
            return EndpointPolicy.IsAllowedBase(candidate) ? candidate : "https://api.mcfhm.cn";
        }
    }

    public ApiClient(string baseUrl)
    {
        BaseUrl = baseUrl.TrimEnd('/');
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        // 下载流不设总超时：大文件可能下载很久；读数据时由 ReadWithIdleTimeout 兜底。
        // 显式放开连接池上限，分段并发不再被底层连接数卡住。
        _downloadHttp = new HttpClient(new SocketsHttpHandler
        {
            MaxConnectionsPerServer = MaxConcurrentSegments,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            ConnectTimeout = TimeSpan.FromSeconds(15)
        })
        { Timeout = Timeout.InfiniteTimeSpan };
        // HEAD / 1 字节 Range 探测是纯控制请求，可以整段限时。
        _probeHttp = new HttpClient { Timeout = MetadataTimeout };
    }

    private async Task<JsonNode> GetJsonAsync(string path)
    {
        using var response = await _http.GetAsync(BaseUrl + path);
        response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(text)) return null;
        return JsonNode.Parse(text);
    }

    /// <summary>启动器配置下发：名称、地址、公告、最低版本、更新信息、下载地址。</summary>
    public async Task<LauncherConfig> GetConfigAsync()
    {
        var root = await GetJsonAsync("/api/config");
        var cfg = new LauncherConfig();
        if (root == null) return cfg;

        cfg.ServerName = Str(root["serverName"]);
        cfg.ServerAddress = Str(root["serverAddress"]);
        cfg.Address = Str(root["address"]);
        cfg.MinLauncherVersion = Str(root["minLauncherVersion"]);
        cfg.News = Str(root["news"]);
        cfg.LauncherSessionUrl = Str(root["launcherSessionUrl"]);
        cfg.LauncherHandshakeUrl = Str(root["launcherHandshakeUrl"]);
        if (string.IsNullOrWhiteSpace(cfg.LauncherHandshakeUrl))
            cfg.LauncherHandshakeUrl = Str(root["handshakeUrl"]);
        cfg.DownloadUrls = new Dictionary<string, string>();

        var ann = root["announcement"];
        if (ann != null)
        {
            cfg.Announcement = new AnnouncementInfo
            {
                Enabled = Bool(ann["enabled"]),
                Title = Str(ann["title"]),
                Level = Str(ann["level"], "info"),
                Body = Str(ann["body"]),
                LinkText = Str(ann["linkText"]),
                LinkUrl = Str(ann["linkUrl"]),
                UpdatedAt = Str(ann["updatedAt"])
            };
        }
        cfg.Changelog = ParseChangelog(root["changelog"]);
        cfg.Endpoints = ParseEndpoints(root["endpoints"]);
        var bn = root["banNotice"];
        if (bn != null) cfg.BanNotice = ParseBanNotice(bn);

        cfg.Modpacks = ParseModpacks(root["modpacks"]);
        if (cfg.Modpacks.List.Count == 0)
        {
            // 兼容只维护 /api/modpacks 的服务端：配置里没有清单时再拉一次精简清单
            try
            {
                var manifest = await GetJsonAsync("/api/modpacks");
                cfg.Modpacks = ParseModpacks(manifest);
            }
            catch { /* 清单接口不可用不阻断配置加载 */ }
        }

        var upd = root["update"];
        if (upd != null)
        {
            cfg.Update = new UpdateInfo
            {
                LatestVersion = Str(upd["latestVersion"]),
                ForceUpdate = Bool(upd["forceUpdate"]),
                DownloadUrl = Str(upd["downloadUrl"]),
                Sha256 = Str(upd["sha256"]),
                Signature = Str(upd["signature"]),
                ReleaseNotes = Str(upd["releaseNotes"]),
                PublishedAt = Str(upd["publishedAt"])
            };
        }

        var urls = root["downloadUrls"];
        if (urls is JsonObject obj)
        {
            foreach (var kv in obj)
            {
                cfg.DownloadUrls[kv.Key] = Str(kv.Value);
            }
        }
        return cfg;
    }

    /// <summary>MC 服务器状态：在线、人数、版本、延迟/TPS、累计游玩、公告。</summary>
    public async Task<ServerStatus> GetStatusAsync()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var root = await GetJsonAsync("/api/status");
        sw.Stop();
        var status = new ServerStatus();
        if (root == null) return status;

        status.Online = Bool(root["online"]);
        // 线上中转服务用 address 表示服务器地址，老接口用 host；两个都认。
        status.Host = Str(root["host"]);
        if (string.IsNullOrWhiteSpace(status.Host)) status.Host = Str(root["address"]);
        status.Port = (int)Num(root["port"]);
        if (status.Port <= 0) status.Port = 25565;
        status.Version = Str(root["version"]);
        status.Source = Str(root["source"]);
        // 服务端未上报延迟时，用本次 API 往返时延兜底（等同于到中转服务器的 RTT）。
        status.LatencyMs = NullableNum(root["latencyMs"]) ?? sw.ElapsedMilliseconds;
        status.Announcement = Str(root["announcement"]);

        var players = root["players"];
        if (players != null)
        {
            status.PlayersOnline = (int)Num(players["online"]);
            status.PlayersMax = (int)Num(players["max"]);
        }

        var tps = root["tps"];
        if (tps != null) status.TpsOneMinute = NullableNum(tps["oneMinute"]);

        var playtime = root["playtime"];
        if (playtime != null) status.PlaytimeTotalSeconds = (long)Num(playtime["totalSeconds"]);

        status.Worlds = ParseWorlds(root["worlds"]);
        if (status.Worlds.Count == 0)
        {
            // 服务端把世界数据单独挂在 /api/worlds 时也能拿到；接口不存在就当没数据
            try
            {
                var worlds = await GetJsonAsync("/api/worlds");
                status.Worlds = ParseWorlds(worlds is JsonArray arr ? arr : worlds?["list"]);
            }
            catch { /* 没有这个接口按空处理 */ }
        }

        var annInfo = root["announcementInfo"];
        if (annInfo != null)
        {
            status.AnnouncementInfo = new AnnouncementInfo
            {
                Enabled = true,
                Title = Str(annInfo["title"]),
                Level = Str(annInfo["level"], "info"),
                Body = Str(annInfo["body"]),
                LinkText = Str(annInfo["linkText"]),
                LinkUrl = Str(annInfo["linkUrl"]),
                UpdatedAt = Str(annInfo["updatedAt"])
            };
        }
        return status;
    }

    /// <summary>按玩家名取服务器侧的游玩统计（总计/今日/本周/首次进服）。</summary>
    public async Task<PlayerStats> GetPlayerStatsAsync(string name)
    {
        var stats = new PlayerStats();
        if (string.IsNullOrWhiteSpace(name)) return stats;
        JsonNode root;
        try
        {
            root = await GetJsonAsync("/api/player?name=" + Uri.EscapeDataString(name));
        }
        catch
        {
            return stats;   // 接口还没部署时按“暂无”处理，不影响其他信息
        }
        if (root == null || !(Bool(root["ok"]) || root["name"] != null)) return stats;

        stats.Found = true;
        stats.Name = Str(root["name"], name);
        stats.Online = Bool(root["online"]);
        stats.PlaytimeSeconds = (long)Num(root["playtimeSeconds"]);
        stats.TodaySeconds = (long)Num(root["todaySeconds"]);
        stats.WeekSeconds = (long)Num(root["weekSeconds"]);
        var first = Str(root["firstPlayed"]);
        if (DateTime.TryParse(first, out var parsed)) stats.FirstPlayed = parsed.ToLocalTime();
        return stats;
    }

    /// <summary>查封禁名单。网络失败返回 null（视为查不到，不阻断启动）；命中返回带公告的结果。</summary>
    public async Task<BanStatus> GetBanStatusAsync(string name, string uuid)
    {
        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(uuid)) return null;
        var path = "/api/ban?name=" + Uri.EscapeDataString(name ?? "")
            + "&uuid=" + Uri.EscapeDataString(uuid ?? "");
        JsonNode root;
        try
        {
            root = await GetJsonAsync(path);
        }
        catch
        {
            return null;
        }
        if (root == null) return null;

        var status = new BanStatus
        {
            Fresh = Bool(root["fresh"]),
            LastSyncAt = Str(root["lastSyncAt"]),
            Name = Str(root["name"], name ?? ""),
            Banned = Bool(root["banned"])
        };
        status.Ban = ParseBan(root["ban"]);
        status.Notice = ParseBanNotice(root["notice"]);
        if (status.Banned && status.Ban == null) status.Banned = false;
        return status;
    }

    /// <summary>解析封禁记录；空对象返回 null。</summary>
    public static BanEntryInfo ParseBan(JsonNode node)
    {
        if (node is not JsonObject obj) return null;
        var name = Str(obj["name"]);
        if (string.IsNullOrWhiteSpace(name)) return null;
        var permanentNode = obj["permanent"];
        return new BanEntryInfo
        {
            Name = name,
            Uuid = Str(obj["uuid"]),
            Reason = Str(obj["reason"]),
            Source = Str(obj["source"]),
            Created = Str(obj["created"]),
            Expires = Str(obj["expires"]),
            Permanent = permanentNode == null || permanentNode.GetValueKind() == System.Text.Json.JsonValueKind.Null
                ? null : Bool(permanentNode)
        };
    }

    /// <summary>解析封禁公告配置；缺字段时用默认值。</summary>
    public static BanNoticeInfo ParseBanNotice(JsonNode node)
    {
        var notice = new BanNoticeInfo();
        if (node is not JsonObject obj) return notice;
        notice.Enabled = obj["enabled"] == null || Bool(obj["enabled"]);
        notice.Title = Str(obj["title"], notice.Title);
        notice.Intro = Str(obj["intro"]);
        notice.AppealUrl = Str(obj["appealUrl"], notice.AppealUrl);
        notice.AppealText = Str(obj["appealText"], notice.AppealText);
        notice.UpdatedAt = Str(obj["updatedAt"]);
        if (string.IsNullOrWhiteSpace(notice.AppealUrl)) notice.AppealUrl = "https://ss.mcfhm.cn";
        return notice;
    }

    // 强制最大并发：单文件最多切 128 段、全局 192 条连接同时跑；512KB 以上就分段，
    // 每段最少 256KB，避免小文件被切得比请求开销还碎。
    // 多文件并发下载时由调用方传 segmentCap 限制单文件段数，否则一个大文件就能吃满全局连接。
    private const int MaxParallelSegments = 128;
    private const int MaxConcurrentSegments = 192;
    private const long ParallelDownloadThreshold = 512L * 1024;
    private const long ParallelSegmentUnit = 512L * 1024;
    private const long MinSegmentSize = 256L * 1024;
    private const int DownloadBufferSize = 256 * 1024;
    private static readonly TimeSpan ReadIdleTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(15);
    private static readonly SemaphoreSlim SegmentGate = new(MaxConcurrentSegments, MaxConcurrentSegments);

    /// <summary>
    /// 流式下载文件到本地。大文件按 Range 分段并发写入同一个文件；
    /// 服务器不支持 Range、连接中断或分段校验失败时自动回退单连接。
    /// <paramref name="segmentCap"/> 限制单文件占用的分段数，批量下小文件时压低，避免互相饿死。
    /// </summary>
    public async Task DownloadFileAsync(string url, string destPath,
        IProgress<(long downloaded, long total)> progress, CancellationToken ct, long knownSize = -1,
        int segmentCap = MaxParallelSegments)
    {
        try
        {
            // segmentCap <= 1 表示这个源禁用分段：cdn.modrinth.com 这类边缘节点
            // 对同 IP 的并发连接很敏感，单连接反而最快。
            if (segmentCap <= 1)
            {
                await DownloadSingleAsync(url, destPath, progress, ct);
                return;
            }
            // 清单已经给出小文件大小时跳过 HEAD/Range 探测，直接单连接写盘。
            if (knownSize >= 0 && knownSize < ParallelDownloadThreshold)
            {
                await DownloadSingleAsync(url, destPath, progress, ct);
                return;
            }
            if (await TryDownloadParallelAsync(url, destPath, progress, ct, knownSize, segmentCap))
                return;
            await DownloadSingleAsync(url, destPath, progress, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw DescribeDownloadFailure(url, ex);
        }
    }

    /// <summary>
    /// 把 HTTP 失败翻译成玩家看得懂的中文。原始异常保留为 InnerException，方便看日志定位。
    /// GitHub 过期直链会返回 618 (jwt:expired)，不在标准枚举里，只能从消息文本识别。
    /// </summary>
    private static IOException DescribeDownloadFailure(string url, Exception ex)
    {
        var status = ex is HttpRequestException { StatusCode: { } code } ? (int)code : 0;
        var text = ex.Message ?? "";
        if (status == 0)
        {
            if (text.Contains(" 618 ") || text.Contains("(618)")) status = 618;
            else if (text.Contains("(451)")) status = 451;
        }
        var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "下载服务器";
        var friendly = status switch
        {
            401 or 403 => $"{host} 拒绝访问（HTTP {status}），链接可能已失效，请重启启动器刷新清单",
            404 => $"{host} 上找不到这个文件（HTTP 404），整合包可能已被删除或改名",
            410 or 451 => $"下载链接已失效（HTTP {status}），请重启启动器刷新清单后再试",
            618 => "下载链接已过期（HTTP 618），请重启启动器刷新清单后再试",
            429 => $"{host} 请求太频繁（HTTP 429），等一两分钟再试",
            500 or 502 or 503 or 504 => $"{host} 暂时不可用（HTTP {status}），请稍后重试",
            0 => $"连接 {host} 失败，请检查网络、代理或防火墙设置",
            _ => $"下载失败（HTTP {status}）"
        };
        return new IOException(friendly, ex);
    }

    /// <summary>
    /// 用 1 字节 Range 探一下地址通不通，专给批量下载前的连通性预检用。
    /// 超时/连不上返回 false，不抛异常（玩家取消除外）。
    /// </summary>
    public async Task<bool> ProbeAsync(string url, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(0, 0);
            using var response = await _probeHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            return response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.PartialContent;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private async Task DownloadSingleAsync(string url, string destPath,
        IProgress<(long downloaded, long total)> progress, CancellationToken ct)
    {
        try
        {
            // 这里不能用短超时 token：ResponseHeadersRead 返回后还要继续读流，
            // 某些实现会把 token 关联到整个响应，15 秒会把大文件下载中途掐断。
            using var response = await _downloadHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? -1;
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            await using var target = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true);
            var buffer = new byte[DownloadBufferSize];
            long downloaded = 0;
            int read;
            while ((read = await ReadWithIdleTimeoutAsync(source, buffer, ct)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                downloaded += read;
                progress?.Report((downloaded, total));
            }
        }
        catch
        {
            TryDelete(destPath);
            throw;
        }
    }

    private async Task<bool> TryDownloadParallelAsync(string url, string destPath,
        IProgress<(long downloaded, long total)> progress, CancellationToken ct, long knownSize = -1,
        int segmentCap = MaxParallelSegments)
    {
        long total;
        if (knownSize >= ParallelDownloadThreshold)
        {
            // 清单已经给出总大小：跳过 HEAD 往返，直接按已知大小分段。
            // 服务器不支持 Range 时，分段任务会失败并回退单连接。
            total = knownSize;
        }
        else
        {
            total = -1;
            var rangeAdvertised = false;
            try
            {
                using var head = await _probeHttp.SendAsync(new HttpRequestMessage(HttpMethod.Head, url), ct);
                total = head.IsSuccessStatusCode ? head.Content.Headers.ContentLength ?? -1 : -1;
                var acceptRanges = head.Headers.AcceptRanges;
                rangeAdvertised = acceptRanges != null && acceptRanges.Any(value =>
                    value.Contains("bytes", StringComparison.OrdinalIgnoreCase));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                total = -1;
            }

            // 小文件直接走单连接，避免为每个模组多打一次 Range 探测请求。
            if (total >= 0 && total < ParallelDownloadThreshold) return false;

            // 有些 CDN 的 HEAD 不返回 Accept-Ranges；用 1 字节 Range 探测确认后再分段。
            if (!rangeAdvertised)
                total = await ProbeRangeAsync(url, ct);
        }

        if (total < ParallelDownloadThreshold) return false;

        var cap = Math.Max(2, Math.Min(MaxParallelSegments, segmentCap));
        var segmentCount = Math.Min(cap,
            Math.Min((int)Math.Max(2, total / MinSegmentSize),
                     Math.Max(2, (int)Math.Ceiling(total / (double)ParallelSegmentUnit))));
        var segmentSize = (total + segmentCount - 1) / segmentCount;
        var downloaded = 0L;
        var nextReportAt = 0L;

        void OnBytes(long delta)
        {
            var now = Interlocked.Add(ref downloaded, delta);
            if (progress == null) return;
            if (Environment.TickCount64 >= Interlocked.Read(ref nextReportAt))
            {
                Interlocked.Exchange(ref nextReportAt, Environment.TickCount64 + 100);
                progress.Report((now, total));
            }
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            TryDelete(destPath);

            // 预分配目标文件，所有分段直接写到各自偏移；不再落 16/32 个临时文件再串行合并。
            await using (var output = new FileStream(destPath, FileMode.Create, FileAccess.Write,
                FileShare.ReadWrite, 8192, true))
            {
                output.SetLength(total);
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                var tasks = new Task[segmentCount];
                for (var index = 0; index < segmentCount; index++)
                {
                    var start = index * segmentSize;
                    var end = Math.Min(total - 1, start + segmentSize - 1);
                    tasks[index] = DownloadRangeAsync(url, destPath, start, end, total, OnBytes, cts.Token);
                }
                await Task.WhenAll(tasks);

                if (new FileInfo(destPath).Length != total)
                    throw new IOException("多线程分段后的文件大小不一致");

                progress?.Report((total, total));
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                TryDelete(destPath);
                throw;
            }
            catch
            {
                // Range 不被支持、连接中断或分段长度不完整时回退单连接
                cts.Cancel();
                TryDelete(destPath);
                return false;
            }
        }
        catch
        {
            TryDelete(destPath);
            throw;
        }
    }

    private async Task<long> ProbeRangeAsync(string url, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(0, 0);
            using var response = await _probeHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode != HttpStatusCode.PartialContent) return -1;
            return response.Content.Headers.ContentRange?.Length ?? -1;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return -1;
        }
    }

    private async Task DownloadRangeAsync(string url, string path, long start, long end, long total,
        Action<long> onBytes, CancellationToken ct)
    {
        await SegmentGate.WaitAsync(ct);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(start, end);
            // 同上：分段响应头之后还要继续读，不把短超时 token 带进下载流。
            using var response = await _downloadHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode != HttpStatusCode.PartialContent)
                throw new IOException("服务器未返回分段响应");
            var contentRange = response.Content.Headers.ContentRange;
            if (contentRange == null || contentRange.From != start || contentRange.To != end ||
                (contentRange.Length.HasValue && contentRange.Length.Value != total))
                throw new IOException("服务器分段响应范围不匹配");

            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var target = new FileStream(path, FileMode.Open, FileAccess.Write,
                FileShare.ReadWrite, 8192, true);
            target.Seek(start, SeekOrigin.Begin);

            var buffer = new byte[DownloadBufferSize];
            var segmentDownloaded = 0L;
            int read;
            while ((read = await ReadWithIdleTimeoutAsync(source, buffer, ct)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                segmentDownloaded += read;
                onBytes(read);
            }
            if (segmentDownloaded != end - start + 1)
                throw new IOException("分段下载长度不完整");
        }
        finally
        {
            SegmentGate.Release();
        }
    }

    private static async Task<int> ReadWithIdleTimeoutAsync(Stream source, byte[] buffer, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ReadIdleTimeout);
        try
        {
            return await source.ReadAsync(buffer, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("下载超时：长时间没有收到数据");
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static List<ChangelogRelease> ParseChangelog(JsonNode node)
    {
        var releases = new List<ChangelogRelease>();
        if (node is not JsonArray arr) return releases;
        foreach (var releaseNode in arr)
        {
            if (releaseNode is not JsonObject release) continue;
            var items = new List<ChangelogItem>();
            if (release["items"] is JsonArray itemArray)
            {
                foreach (var itemNode in itemArray)
                {
                    if (itemNode is not JsonObject item) continue;
                    items.Add(new ChangelogItem
                    {
                        Type = Str(item["type"]),
                        Text = Str(item["text"])
                    });
                }
            }
            releases.Add(new ChangelogRelease
            {
                Version = Str(release["version"]),
                Date = Str(release["date"]),
                Label = Str(release["label"]),
                Current = Bool(release["current"]),
                Items = items
            });
        }
        return releases;
    }

    /// <summary>线路列表：只收形如 host:port 的地址，其余丢掉，避免脏配置把选路带偏。</summary>
    private static List<LauncherEndpoint> ParseEndpoints(JsonNode node)
    {
        var list = new List<LauncherEndpoint>();
        if (node is not JsonArray arr) return list;
        foreach (var itemNode in arr)
        {
            if (itemNode is not JsonObject item) continue;
            var address = Str(item["address"]).Trim();
            if (address.Length == 0 || !address.Contains(':')) continue;
            list.Add(new LauncherEndpoint
            {
                Name = Str(item["name"]),
                Address = address,
                Family = Str(item["family"]).ToLowerInvariant(),
                Note = Str(item["note"])
            });
        }
        return list;
    }

    private ModpackManifest ParseModpacks(JsonNode node)
    {
        var manifest = new ModpackManifest();
        if (node == null) return manifest;
        manifest.Default = Str(node["default"]);
        if (node["list"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                var pack = ParseModpack(item);
                pack.DownloadUrl = ResolveUrl(pack.DownloadUrl);
                manifest.List.Add(pack);
            }
        }
        return manifest;
    }

    private string ResolveUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        if (Uri.TryCreate(url, UriKind.Absolute, out var absolute)) return absolute.ToString();
        return new Uri(new Uri(BaseUrl + "/"), url.TrimStart('/')).ToString();
    }

    private static ModpackInfo ParseModpack(JsonNode node)
    {
        return new ModpackInfo
        {
            Id = Str(node["id"]),
            Name = Str(node["name"]),
            McVersion = Str(node["mcVersion"]),
            Loader = Str(node["loader"], "vanilla"),
            LoaderVersion = Str(node["loaderVersion"]),
            Version = Str(node["version"]),
            Sha1 = Str(node["sha1"]),
            SizeBytes = Math.Max(0, (long)Num(node["sizeBytes"])),
            DownloadUrl = Str(node["downloadUrl"]),
            ReleaseNotes = Str(node["releaseNotes"]),
            Recommended = Bool(node["recommended"]),
            UpdatedAt = Str(node["updatedAt"])
        };
    }

    private static List<WorldStatus> ParseWorlds(JsonNode node)
    {
        var list = new List<WorldStatus>();
        if (node is not JsonArray arr) return list;
        foreach (var item in arr)
        {
            if (item == null) continue;
            var name = Str(item["name"]);
            if (string.IsNullOrWhiteSpace(name)) name = Str(item["world"]);
            if (string.IsNullOrWhiteSpace(name)) continue;

            list.Add(new WorldStatus
            {
                Name = name,
                Environment = Str(item["environment"]),
                Players = (int?)NullableNum(item["players"]),
                Day = (int?)NullableNum(item["day"]),
                Time = FormatClock(item["time"]),
                Weather = Str(item["weather"]),
                Difficulty = Str(item["difficulty"])
            });
        }
        return list;
    }

    /// <summary>服务端可能给 "06:00"，也可能给当天的 tick（0–24000），统一成 24 小时制。</summary>
    private static string FormatClock(JsonNode node)
    {
        if (node == null || node.GetValueKind() == System.Text.Json.JsonValueKind.Null) return "";
        var raw = node.ToString();
        if (double.TryParse(raw, out var ticks))
        {
            var minuteOfDay = (int)Math.Floor(ticks / 24000.0 * 1440.0) % 1440;
            if (minuteOfDay < 0) minuteOfDay += 1440;
            return $"{minuteOfDay / 60:00}:{minuteOfDay % 60:00}";
        }
        return raw;
    }

    private static List<WorldStatus> ParseWorlds(JsonArray array) => ParseWorlds((JsonNode)array);

    private static string Str(JsonNode node, string fallback = "") =>
        node == null || node.GetValueKind() == System.Text.Json.JsonValueKind.Null ? fallback : node.ToString();

    private static bool Bool(JsonNode node) =>
        node != null && node.GetValueKind() != System.Text.Json.JsonValueKind.Null && (bool)node;

    private static double Num(JsonNode node)
    {
        if (node == null || node.GetValueKind() == System.Text.Json.JsonValueKind.Null) return 0;
        return (double)node;
    }

    private static double? NullableNum(JsonNode node) =>
        node == null || node.GetValueKind() == System.Text.Json.JsonValueKind.Null ? null : (double?)Num(node);
}









