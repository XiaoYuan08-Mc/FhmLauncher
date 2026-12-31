using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FhmLauncher.Models;

namespace FhmLauncher.Services;

/// <summary>
/// 进服线路的全自动选路：服务端下发候选（/api/config 的 endpoints），
/// 客户端并发 TCP 探一遍，取最快的一条；探测失败的直接跳过。
///
/// 候选默认两条：
///   IPv6 直连 mc6.mcfhm.cn:25565（家里主机公网 IPv6，DDNS 跟着走）
///   樱花中转 frp-day.com:18612（没有 IPv6 时的兜底）
///
/// 启动器打开后每 60 秒重测一次，点启动时直接拿缓存。
/// </summary>
public static class EndpointSelector
{
    public const string Ipv6Address = "mc6.mcfhm.cn:25565";
    public const string Ipv4Address = "frp-day.com:18612";

    private const int TimeoutMs = 2500;
    /// <summary>DNS 解析单独限时：解析卡住时不能把一条线路判死，也不能拖住启动。</summary>
    private const int DnsTimeoutMs = 1500;
    /// <summary>一个域名有多条 A/AAAA 记录时，最多并发测几个，避免只测到一条坏的。</summary>
    private const int MaxProbeAddresses = 3;
    private const int Attempts = 1;
    private static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(60);

    private static readonly object CacheSync = new();
    private static Candidate[] _candidates = DefaultCandidates;
    /// <summary>服务端只给了 serverAddress、没下发候选线路时的直连地址；null 表示没这个兜底。</summary>
    private static string _fallbackAddress;
    private static Choice _cached;
    private static DateTime _cachedAtUtc = DateTime.MinValue;
    private static Task<Choice> _inflight;
    private static bool _periodicStarted;
    private static readonly string CacheFile = Path.Combine(DataPaths.Config, "endpoint-cache.json");

    public sealed class Candidate
    {
        public string Name { get; init; } = "";
        public string Address { get; init; } = "";
        /// <summary>ipv6 / ipv4；空表示不限。</summary>
        public string Family { get; init; } = "";
    }

    public sealed class Choice
    {
        public string Address { get; init; }
        public string Kind { get; init; }
        public int Ms { get; init; }
        public int? Ipv6Ms { get; init; }
        public int? Ipv4Ms { get; init; }
        public DateTime AtUtc { get; set; } = DateTime.UtcNow;
    }

    private static readonly Candidate[] DefaultCandidates =
    {
        new() { Name = "ipv6", Address = Ipv6Address, Family = "ipv6" },
        new() { Name = "frp", Address = Ipv4Address, Family = "ipv4" }
    };

    static EndpointSelector()
    {
        // 上次选好的线路先顶着：开机后第一次点启动也不用等 TCP 探测
        try
        {
            if (File.Exists(CacheFile))
            {
                var cached = JsonSerializer.Deserialize<Choice>(File.ReadAllText(CacheFile));
                if (cached != null && !string.IsNullOrWhiteSpace(cached.Address))
                {
                    _cached = cached;
                    // 按写盘时间算新鲜度：以前直接把「现在」当测试时间，等于磁盘缓存永远算刚测过
                    _cachedAtUtc = cached.AtUtc == default ? DateTime.MinValue : cached.AtUtc;
                }
            }
        }
        catch { _cached = null; }
    }

    /// <summary>服务端下发的地址是否属于「自动选路」（空 / auto / 老的 mcfhm.cn）。</summary>
    public static bool IsAuto(string address)
    {
        var value = (address ?? "").Trim();
        if (value.Length == 0) return true;
        if (value.Equals("auto", StringComparison.OrdinalIgnoreCase)) return true;
        if (value.Equals("mcfhm.cn", StringComparison.OrdinalIgnoreCase)) return true;
        if (value.Equals("mcfhm.cn:25565", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// 服务端下发了线路就用下发的；下发了空列表但给了 serverAddress 就直连该地址；
    /// 两样都没给才退回内置两条。
    /// </summary>
    public static void Configure(IEnumerable<LauncherEndpoint> endpoints, string fallbackAddress = null)
    {
        var list = new List<Candidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in endpoints ?? Enumerable.Empty<LauncherEndpoint>())
        {
            if (item == null) continue;
            var address = (item.Address ?? "").Trim();
            if (address.Length == 0 || !seen.Add(address)) continue;
            list.Add(new Candidate
            {
                Name = string.IsNullOrWhiteSpace(item.Name) ? address : item.Name.Trim(),
                Address = address,
                Family = (item.Family ?? "").Trim().ToLowerInvariant()
            });
        }
        var fallback = (fallbackAddress ?? "").Trim();
        if (fallback.Length > 0 && (IsAuto(fallback) || !fallback.Contains(':'))) fallback = null;

        lock (CacheSync)
        {
            if (list.Count > 0)
            {
                _candidates = list.ToArray();
                _fallbackAddress = null;
            }
            else if (!string.IsNullOrEmpty(fallback))
            {
                // 服务端只说「进这个地址」：直连，不要去探内置的线上入口
                _candidates = Array.Empty<Candidate>();
                _fallbackAddress = fallback;
            }
            else
            {
                _candidates = DefaultCandidates;
                _fallbackAddress = null;
            }
            // 候选变了，旧的选择结果一律作废：否则换线路后第一次启动还会连着上一条（可能是别的服务器）
            _cached = null;
            _cachedAtUtc = DateTime.MinValue;
        }
        _ = RefreshAsync();
    }

    /// <summary>取选路结果：有缓存立刻返回（过期就在后台刷新），没缓存才现场测。</summary>
    public static async Task<Choice> GetAsync()
    {
        Task<Choice> pending;
        lock (CacheSync)
        {
            if (_cached != null)
            {
                if (DateTime.UtcNow - _cachedAtUtc > FreshFor) _ = RefreshAsync();
                return _cached;
            }
            pending = _inflight ??= RefreshAsync();
        }
        var result = await pending;
        // 探测一条都没通时结果为空，必须把 _inflight 清掉，否则这次失败会被一直复用、选路再也不重试
        lock (CacheSync)
        {
            if (ReferenceEquals(_inflight, pending)) _inflight = null;
        }
        return result;
    }

    /// <summary>启动器打开时调一次：后台每 60 秒重测所有候选，点启动时永远有新鲜结果。</summary>
    public static void WarmPeriodic()
    {
        lock (CacheSync)
        {
            if (_periodicStarted) return;
            _periodicStarted = true;
        }
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try { await RefreshAsync(); } catch { }
                await Task.Delay(RefreshEvery);
            }
        });
    }

    private static async Task<Choice> RefreshAsync()
    {
        try
        {
            var choice = await PickAsync();
            string previous = null;
            if (choice != null)
            {
                lock (CacheSync)
                {
                    previous = _cached?.Address;
                    _cached = choice;
                    _cachedAtUtc = DateTime.UtcNow;
                    choice.AtUtc = _cachedAtUtc;
                }
                if (!string.Equals(previous, choice.Address, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        Directory.CreateDirectory(DataPaths.Config);
                        File.WriteAllText(CacheFile, JsonSerializer.Serialize(choice));
                    }
                    catch { }
                }
            }
            return choice ?? _cached;
        }
        finally
        {
            lock (CacheSync) _inflight = null;
        }
    }

    /// <summary>并发探测全部候选；一条都不通时返回直连兜底（没有就返回 null）。</summary>
    public static async Task<Choice> PickAsync()
    {
        Candidate[] list;
        string fallback;
        lock (CacheSync)
        {
            list = _candidates;
            fallback = _fallbackAddress;
        }
        if (list.Length == 0) return string.IsNullOrEmpty(fallback) ? null : DirectChoice(fallback);

        var results = await Task.WhenAll(list.Select(ProbeCandidateAsync));
        var alive = results
            .Where(r => r.ms.HasValue)
            .OrderBy(r => r.ms!.Value)
            .ToList();
        if (alive.Count == 0)
            // 一条都不通时绝不能悄悄连回内置的线上入口，否则本地/自建服会被无声劫持到生产
            return string.IsNullOrEmpty(fallback) ? null : DirectChoice(fallback);

        var bestV6 = alive.FirstOrDefault(r => r.candidate.Family == "ipv6");
        var bestV4 = alive.FirstOrDefault(r => r.candidate.Family != "ipv6");

        if (bestV6.candidate != null && bestV4.candidate != null)
        {
            // 延迟接近时优先 IPv6：允许 20% + 15ms 的容差，避免两边来回抖
            var preferV6 = bestV6.ms!.Value <= bestV4.ms!.Value * 1.2 + 15;
            return preferV6
                ? ToChoice(bestV6, bestV6.ms, bestV4.ms)
                : ToChoice(bestV4, bestV4.ms, bestV6.ms);
        }

        var best = alive[0];
        return ToChoice(best, best.ms, null);
    }

    private static Choice DirectChoice(string address) => new Choice
    {
        Address = address,
        Kind = "direct",
        Ms = 0,
        AtUtc = DateTime.UtcNow
    };

    private static Choice ToChoice((Candidate candidate, int? ms) item, int? ms, int? otherMs)
    {
        var isV6 = item.candidate.Family == "ipv6";
        return new Choice
        {
            Address = item.candidate.Address,
            Kind = string.IsNullOrWhiteSpace(item.candidate.Family) ? item.candidate.Name : item.candidate.Family,
            Ms = ms ?? 0,
            Ipv6Ms = isV6 ? ms : otherMs,
            Ipv4Ms = isV6 ? otherMs : ms
        };
    }

    private static async Task<(Candidate candidate, int? ms)> ProbeCandidateAsync(Candidate candidate)
    {
        try
        {
            var (host, port) = SplitAddress(candidate.Address);
            var family = candidate.Family switch
            {
                "ipv6" => AddressFamily.InterNetworkV6,
                "ipv4" => AddressFamily.InterNetwork,
                _ => AddressFamily.Unspecified
            };
            var ms = await ProbeAsync(host, port, family);
            return (candidate, ms);
        }
        catch
        {
            return (candidate, null);
        }
    }

    private static (string host, int port) SplitAddress(string address)
    {
        var text = (address ?? "").Trim();
        if (text.StartsWith("[", StringComparison.Ordinal))
        {
            var end = text.IndexOf(']');
            if (end > 0)
            {
                var host = text.Substring(1, end - 1);
                if (end + 1 < text.Length && text[end + 1] == ':'
                    && int.TryParse(text[(end + 2)..], out var bracketPort))
                    return (host, bracketPort);
                return (host, 25565);
            }
        }
        var idx = text.LastIndexOf(':');
        if (idx > 0 && int.TryParse(text[(idx + 1)..], out var port)) return (text[..idx], port);
        return (text, 25565);
    }

    private static async Task<int?> ProbeAsync(string host, int port, AddressFamily family)
    {
        IPAddress[] addresses;
        try
        {
            // DNS 没有内置超时：解析卡住时整条线路会一直等下去，这里单独限时
            addresses = await Dns.GetHostAddressesAsync(host).WaitAsync(TimeSpan.FromMilliseconds(DnsTimeoutMs));
        }
        catch
        {
            return null;
        }
        if (addresses.Length == 0) return null;

        // 同一域名可能解析出多条记录，只测第一条时碰上一条坏的就误判整条线路不可用
        var targets = addresses
            .Where(a => family == AddressFamily.Unspecified || a.AddressFamily == family)
            .Take(MaxProbeAddresses)
            .ToArray();
        if (targets.Length == 0) return null;

        var measured = await Task.WhenAll(targets.Select(a => ProbeAddressAsync(a, port)));
        var alive = measured.Where(ms => ms.HasValue).Select(ms => ms!.Value).ToList();
        return alive.Count == 0 ? (int?)null : alive.Min();
    }

    private static async Task<int?> ProbeAddressAsync(IPAddress target, int port)
    {
        var best = int.MaxValue;
        for (var i = 0; i < Attempts; i++)
        {
            var started = Stopwatch.StartNew();
            try
            {
                using var client = new TcpClient(target.AddressFamily);
                using var cts = new CancellationTokenSource(TimeoutMs);
                await client.ConnectAsync(target, port, cts.Token);
                started.Stop();
                var ms = (int)started.ElapsedMilliseconds;
                if (ms < best) best = ms;
            }
            catch
            {
                // 这一次超时/拒绝，继续下一次
            }
        }

        return best == int.MaxValue ? null : best;
    }
}
