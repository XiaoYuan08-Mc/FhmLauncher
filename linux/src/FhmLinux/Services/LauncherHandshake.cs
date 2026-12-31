using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using FhmLinux.Models;

namespace FhmLinux.Services;

/// <summary>
/// 进服准入：accessToken → API 校验 → 180 秒 RSA 票据 → API 队列交给服务端插件。
/// 客户端不内置任何对称密钥；票据必须由 API 私钥签发。
/// </summary>
public static class LauncherHandshake
{
    public sealed class BanRejectedException : Exception
    {
        public BanEntryInfo Ban { get; }
        public BanRejectedException(BanEntryInfo ban, string message) : base(message) => Ban = ban;
    }

    public static string ResolveUrl(LauncherConfig? cfg)
    {
        var explicitUrl = (cfg?.LauncherHandshakeUrl ?? "").Trim();
        if (explicitUrl.Length > 0)
        {
            explicitUrl = explicitUrl.TrimEnd('/');
            return explicitUrl.EndsWith("/handshake", StringComparison.OrdinalIgnoreCase)
                ? explicitUrl
                : explicitUrl + "/handshake";
        }

        var address = (cfg?.ServerAddress ?? "").Trim();
        if (address.Length == 0) address = "mcfhm.cn";
        if (address.Contains("://", StringComparison.Ordinal))
            address = new Uri(address).Host;
        else if (address.StartsWith("[", StringComparison.Ordinal))
        {
            // [IPv6]:port 直接按冒号切会切出 "["，裸 IPv6 则会切空
            var close = address.IndexOf(']');
            address = close > 1 ? address[1..close] : address.Trim('[', ']');
        }
        else if (address.Count(c => c == ':') == 1)
            address = address[..address.IndexOf(':')];

        if (!IsLoopback(address))
            throw new InvalidOperationException("服务端没有配置 HTTPS 进服校验地址，无法启动");
        var host = address.Contains(':') ? "[" + address.Trim('[', ']') + "]" : address;
        return $"http://{host}:38212/handshake";
    }

    private static string ResolveSessionUrl(LauncherConfig? cfg)
    {
        var explicitUrl = (cfg?.LauncherSessionUrl ?? "").Trim();
        if (explicitUrl.Length > 0) return explicitUrl.TrimEnd('/');
        var handshake = ResolveUrl(cfg);
        if (handshake.EndsWith("/handshake", StringComparison.OrdinalIgnoreCase))
            return handshake[..^"/handshake".Length] + "/session";
        throw new InvalidOperationException("服务端没有配置正版校验地址，无法启动");
    }

    private static bool IsLoopback(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var ip) && System.Net.IPAddress.IsLoopback(ip);
    }

    public sealed record VerifiedProfile(string Name, string Uuid);

    public static async Task<VerifiedProfile> SendAsync(LauncherConfig? cfg, AuthSession auth, CancellationToken ct)
    {
        if (auth == null || string.IsNullOrWhiteSpace(auth.McAccessToken))
            throw new InvalidOperationException("没有可用的正版登录令牌，请重新登录");

        var sessionUrl = ResolveSessionUrl(cfg);
        var handshakeUrl = ResolveUrl(cfg);
        RequireSecure(sessionUrl, "正版校验");
        RequireSecure(handshakeUrl, "进服校验");

        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };

        var session = await PostAsync(client, sessionUrl, new JsonObject { ["accessToken"] = auth.McAccessToken }, "正版校验", ct);
        var token = session["token"]?.GetValue<string>() ?? "";
        var name = session["name"]?.GetValue<string>() ?? "";
        var uuid = session["uuid"]?.GetValue<string>() ?? "";
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z0-9_]{1,16}$") ||
            !Guid.TryParseExact(uuid.Replace("-", ""), "N", out var verifiedUuid))
            throw new InvalidOperationException("正版校验服务没有返回有效的玩家身份");
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("正版校验服务没有返回票据");

        await PostAsync(client, handshakeUrl, new JsonObject { ["v"] = 2, ["token"] = token }, "进服校验", ct);
        return new VerifiedProfile(name, verifiedUuid.ToString("N"));
    }

    private static void RequireSecure(string url, string stage)
    {
        EndpointPolicy.RequireSecure(url, stage);
    }

    private static async Task<JsonObject> PostAsync(HttpClient client, string url, JsonObject body, string stage, CancellationToken ct)
    {
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage response;
        try { response = await client.PostAsync(url, content, ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"{stage}服务连接超时：{url}");
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"{stage}服务连接失败：{url}（{ex.Message}）");
        }

        var status = response.StatusCode;
        string text;
        try { text = await response.Content.ReadAsStringAsync(ct); }
        finally { response.Dispose(); }

        if ((int)status < 200 || (int)status >= 300)
        {
            var ban = TryParseBan(text);
            if (ban != null) throw new BanRejectedException(ban, "你已被繁花梦服务器封禁");
            throw new InvalidOperationException($"{stage}被拒绝（HTTP {(int)status}）{(string.IsNullOrWhiteSpace(text) ? "" : "：" + Trim(text))}");
        }

        JsonObject json;
        try
        {
            json = JsonNode.Parse(text) as JsonObject
                   ?? throw new InvalidOperationException($"{stage}服务返回了无法识别的内容");
        }
        catch (System.Text.Json.JsonException)
        {
            throw new InvalidOperationException($"{stage}服务返回了无法识别的内容");
        }

        if (json["ok"]?.GetValueKind() != System.Text.Json.JsonValueKind.True)
            throw new InvalidOperationException($"{stage}服务没有确认结果");
        return json;
    }

    private static string Trim(string text) => text.Length <= 120 ? text : text[..120] + "…";

    private static BanEntryInfo? TryParseBan(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            if (JsonNode.Parse(text) is not JsonObject json) return null;
            return ApiClient.ParseBan(json["ban"]);
        }
        catch { return null; }
    }
}
