using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using FhmLinux.Models;

namespace FhmLinux.Services;

/// <summary>
/// 自动选路：读服务端下发的候选线路，并发探测取最快一条，失败项直接跳过。
/// 内置兜底两条：IPv6 直连 mc6.mcfhm.cn、樱花穿透 frp-day.com:18612。
/// </summary>
public static class EndpointSelector
{
    public const string Ipv6Address = "mc6.mcfhm.cn:25565";
    public const string Ipv4Address = "frp-day.com:18612";
    private const int TimeoutMs = 2500;
    /// <summary>DNS 解析单独限时：解析卡住时不能把整条线路判死，也不能拖住启动。</summary>
    private const int DnsTimeoutMs = 1500;
    /// <summary>同一个域名有多条 A/AAAA 记录时，最多并发测几个，避免只测到一条坏的就放弃。</summary>
    private const int MaxProbeAddresses = 3;
    private const int Attempts = 1;
    private static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(90);

    private static readonly string CacheFile = Path.Combine(DataPaths.Config, "endpoint-cache.json");
    private static readonly object Gate = new();
    /// <summary>服务端只给了 serverAddress、没给候选线路时的直连地址；为空表示没这个兜底。</summary>
    private static string? _fallbackAddress;
    private static Candidate[] _candidates = new[]
    {
        new Candidate { Name = "ipv6", Address = Ipv6Address, Family = "ipv6" },
        new Candidate { Name = "frp", Address = Ipv4Address, Family = "ipv4" }
    };
    private static Choice? _cached;
    private static DateTime _cachedAt;
    private static Task<Choice>? _inflight;

    public sealed class Candidate
    {
        public string Name { get; init; } = "";
        public string Address { get; init; } = "";
        public string Family { get; init; } = "";
    }

    /// <summary>
    /// 服务端下发了线路就用下发的；下发了空列表但给了 serverAddress 就直连该地址；
    /// 两样都没给才退回内置两条。
    /// </summary>
    public static void Configure(IEnumerable<LauncherEndpoint>? endpoints, string? fallbackAddress = null)
    {
        var list = new List<Candidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in endpoints ?? Enumerable.Empty<LauncherEndpoint>())
        {
            var address = (item.Address ?? "").Trim();
            if (address.Length == 0 || !seen.Add(address)) continue;
            list.Add(new Candidate
            {
                Name = string.IsNullOrWhiteSpace(item.Name) ? address : item.Name,
                Address = address,
                Family = (item.Family ?? "").Trim().ToLowerInvariant()
            });
        }
        var fallback = (fallbackAddress ?? "").Trim();
        if (fallback.Length > 0 &&
            (fallback.Equals("auto", StringComparison.OrdinalIgnoreCase) || !fallback.Contains(':')))
            fallback = "";
        lock (Gate)
        {
            if (list.Count > 0)
            {
                _candidates = list.ToArray();
                _fallbackAddress = null;
            }
            else if (fallback.Length > 0)
            {
                // 服务端只说「进这个地址」：直连，不要再去探内置的线上入口
                _candidates = Array.Empty<Candidate>();
                _fallbackAddress = fallback;
            }
            else
            {
                _candidates = new[]
                {
                    new Candidate { Name = "ipv6", Address = Ipv6Address, Family = "ipv6" },
                    new Candidate { Name = "frp", Address = Ipv4Address, Family = "ipv4" }
                };
                _fallbackAddress = null;
            }
            // 候选变了，旧的选择结果一律作废：否则换线路后还会拿着上一条（可能是别的服务器）的地址
            _cached = null;
            _cachedAt = default;
        }
        Warm();
    }

    public sealed class Choice
    {
        public string Address { get; init; } = "";
        /// <summary>ipv6 / ipv4 / direct（服务端只给了直连地址）/ none（一条都不通）</summary>
        public string Kind { get; init; } = "ipv4";
        public int? Ipv6Ms { get; init; }
        public int? Ipv4Ms { get; init; }
        public DateTime At { get; init; } = DateTime.Now;

        public bool Available => Kind switch
        {
            "direct" => Address.Length > 0,
            "none" => false,
            "ipv6" => Ipv6Ms.HasValue,
            _ => Ipv4Ms.HasValue
        };

        public string Detail
        {
            get
            {
                if (Kind == "direct") return "直连 " + Address;
                if (!Available) return "下发的线路都连不上";
                return Kind == "ipv6"
                    ? $"IPv6 直连 {Ipv6Ms}ms"
                    : $"中转 {Address} {Ipv4Ms}ms" + (Ipv6Ms.HasValue ? $"（IPv6 {Ipv6Ms}ms）" : "（无 IPv6）");
            }
        }
    }

    static EndpointSelector()
    {
        try
        {
            if (File.Exists(CacheFile))
            {
                var cached = System.Text.Json.JsonSerializer.Deserialize<Choice>(File.ReadAllText(CacheFile));
                if (cached != null && DateTime.Now - cached.At < TimeSpan.FromMinutes(10))
                {
                    _cached = cached;
                    _cachedAt = cached.At;
                }
            }
        }
        catch { }
    }

    public static bool IsAuto(string? address)
    {
        var value = (address ?? "").Trim().ToLowerInvariant();
        return value.Length == 0 || value is "auto" or "mcfhm.cn" or "mcfhm.cn:25565";
    }

    public static async Task<Choice> GetAsync(bool force = false)
    {
        Task<Choice> pending;
        lock (Gate)
        {
            if (!force && _cached is { } hit && DateTime.Now - _cachedAt < FreshFor) return hit;
            _inflight ??= Task.Run(ProbeAsync);
            pending = _inflight;
        }
        var result = await pending;
        // 探测失败（Kind=none）也要清掉在跑的探测，否则这次失败会被反复复用、选路再也不重试
        lock (Gate)
        {
            if (ReferenceEquals(_inflight, pending)) _inflight = null;
        }
        return result;
    }

    public static async Task<Choice> RefreshAsync()
    {
        var choice = await GetAsync(true);
        _cached = choice;
        _cachedAt = choice.At;
        try
        {
            Directory.CreateDirectory(DataPaths.Config);
            File.WriteAllText(CacheFile, System.Text.Json.JsonSerializer.Serialize(choice, JsonOptions.Indented));
        }
        catch { }
        return choice;
    }

    public static void Warm() => _ = Task.Run(async () =>
    {
        try { await RefreshAsync(); } catch { }
    });

    private static async Task<Choice> ProbeAsync()
    {
        Candidate[] list;
        string? fallback;
        lock (Gate) { list = _candidates; fallback = _fallbackAddress; }
        if (list.Length == 0)
            return fallback != null
                ? new Choice { Address = fallback, Kind = "direct", At = DateTime.Now }
                : new Choice { Address = "", Kind = "none", At = DateTime.Now };

        var results = await Task.WhenAll(list.Select(ProbeCandidateAsync));
        var alive = results.Where(r => r.ms.HasValue).OrderBy(r => r.ms!.Value).ToList();
        if (alive.Count == 0)
            // 一条都不通时绝不能悄悄连回内置的线上入口，否则本地/自建服会被无声劫持到生产
            return fallback != null
                ? new Choice { Address = fallback, Kind = "direct", At = DateTime.Now }
                : new Choice { Address = "", Kind = "none", At = DateTime.Now };

        var v6 = alive.FirstOrDefault(r => r.candidate.Family == "ipv6");
        var v4 = alive.FirstOrDefault(r => r.candidate.Family != "ipv6");
        if (v6.candidate != null && v4.candidate != null)
        {
            // 延迟接近时优先 IPv6：留 20% + 15ms 容差，避免两边来回抖
            return v6.ms!.Value <= v4.ms!.Value * 1.2 + 15
                ? new Choice { Address = v6.candidate.Address, Kind = "ipv6", Ipv6Ms = v6.ms, Ipv4Ms = v4.ms, At = DateTime.Now }
                : new Choice { Address = v4.candidate.Address, Kind = "ipv4", Ipv6Ms = v6.ms, Ipv4Ms = v4.ms, At = DateTime.Now };
        }

        var best = alive[0];
        var isV6 = best.candidate.Family == "ipv6";
        return new Choice
        {
            Address = best.candidate.Address,
            Kind = isV6 ? "ipv6" : "ipv4",
            Ipv6Ms = isV6 ? best.ms : null,
            Ipv4Ms = isV6 ? null : best.ms,
            At = DateTime.Now
        };
    }

    private static async Task<(Candidate candidate, int? ms)> ProbeCandidateAsync(Candidate candidate)
    {
        var (host, port) = SplitAddress(candidate.Address);
        var family = candidate.Family switch
        {
            "ipv6" => AddressFamily.InterNetworkV6,
            "ipv4" => AddressFamily.InterNetwork,
            _ => AddressFamily.Unspecified
        };
        return (candidate, await ProbeAsync(host, port, family));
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
                if (end + 1 < text.Length && text[end + 1] == ':' && int.TryParse(text[(end + 2)..], out var bracketPort))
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
            // DNS 本身没有内置超时：解析卡住时整个选路会一直等下去，这里单独限时
            addresses = await Dns.GetHostAddressesAsync(host).WaitAsync(TimeSpan.FromMilliseconds(DnsTimeoutMs));
        }
        catch { return null; }
        if (addresses.Length == 0) return null;

        // 同一域名可能有多条记录，只测第一条时碰上一条坏的就误判整条线路不可用
        var targets = addresses
            .Where(a => family == AddressFamily.Unspecified || a.AddressFamily == family)
            .Take(MaxProbeAddresses)
            .ToArray();
        if (targets.Length == 0) return null;

        var best = await Task.WhenAll(targets.Select(a => ProbeAddressAsync(a, port, TimeoutMs)));
        var alive = best.Where(ms => ms.HasValue).Select(ms => ms!.Value).ToList();
        return alive.Count == 0 ? null : alive.Min();
    }

    private static async Task<int?> ProbeAddressAsync(IPAddress target, int port, int timeoutMs)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var client = new TcpClient(target.AddressFamily);
                using var cts = new CancellationTokenSource(timeoutMs);
                await client.ConnectAsync(target, port, cts.Token);
                sw.Stop();
                if (client.Connected) return (int)sw.ElapsedMilliseconds;
            }
            catch { }
        }
        return null;
    }
}

public static class AnnouncementGate
{
    private static readonly string StatePath = Path.Combine(DataPaths.Config, "announcement-state.json");

    public sealed class State
    {
        public string LastKey { get; set; } = "";
        public string LastTitle { get; set; } = "";
        public string ConfirmedAt { get; set; } = "";
    }

    public static string BuildKey(Models.AnnouncementInfo? ann)
    {
        var raw = string.Join("\n", new[]
        {
            (ann?.Title ?? "").Trim(),
            (ann?.Level ?? "").Trim().ToLowerInvariant(),
            ann?.Body ?? "",
            (ann?.LinkText ?? "").Trim(),
            (ann?.LinkUrl ?? "").Trim(),
            (ann?.UpdatedAt ?? "").Trim()
        });
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool IsConfirmed(string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        var state = Load();
        return string.Equals(state.LastKey, key, StringComparison.OrdinalIgnoreCase);
    }

    public static void MarkConfirmed(string key, Models.AnnouncementInfo? ann)
    {
        if (string.IsNullOrEmpty(key)) return;
        try
        {
            Directory.CreateDirectory(DataPaths.Config);
            var state = new State
            {
                LastKey = key,
                LastTitle = (ann?.Title ?? "").Trim(),
                ConfirmedAt = DateTime.Now.ToString("o")
            };
            var tmp = StatePath + ".tmp";
            File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(state, JsonOptions.Indented));
            File.Move(tmp, StatePath, overwrite: true);
        }
        catch { }
    }

    private static State Load()
    {
        try
        {
            if (File.Exists(StatePath))
            {
                var state = System.Text.Json.JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath));
                if (state != null) return state;
            }
        }
        catch { }
        return new State();
    }
}
