using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FhmLauncher.Models;

namespace FhmLauncher.Services;

/// <summary>
/// 启动器进服准入：
/// 1. 把本机保存的 Minecraft access token 交给 API，由 API 向 Mojang 校验档案；
/// 2. API 校验通过后签发 180 秒 RSA 票据；
/// 3. 票据经 API 队列交给服务端插件，插件验签并绑定 UUID/玩家名。
/// 客户端不再内置任何对称密钥，伪造票据必须拿到 API 私钥。
/// </summary>
public static class LauncherHandshake
{
    public sealed record VerifiedProfile(string Name, string Uuid);

    /// <summary>服务端在握手时直接识别为封禁玩家；携带封禁详情供弹窗展示。</summary>
    public class BanRejectedException : Exception
    {
        public BanEntryInfo Ban { get; }

        public BanRejectedException(BanEntryInfo ban, string message) : base(message)
        {
            Ban = ban;
        }
    }

    public static string ResolveUrl(LauncherConfig cfg)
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
        {
            var uri = new Uri(address);
            address = uri.Host;
        }
        else if (address.StartsWith("[", StringComparison.Ordinal))
        {
            // [IPv6]:port —— 直接按第一个冒号切会把 host 切成 "["
            var end = address.IndexOf(']');
            address = end > 1 ? address[1..end] : address;
        }
        else if (address.Count(c => c == ':') == 1)
        {
            // 只有一个冒号才是 host:port；多个冒号是裸 IPv6 字面量，不能切
            address = address[..address.IndexOf(':')];
        }

        // 只有本机调试才允许 HTTP；公网地址必须由服务端下发 HTTPS 校验地址，
        // 否则 RequireSecureEndpoint 会拒绝，提前给出清晰错误而不是误导性的兜底。
        if (!IsLoopbackHost(address))
            throw new InvalidOperationException("服务端没有配置 HTTPS 进服校验地址，无法启动");
        var host = address.Contains(':') ? "[" + address.Trim('[', ']') + "]" : address;
        return $"http://{host}:38212/handshake";
    }

    private static bool IsLoopbackHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var ip) && System.Net.IPAddress.IsLoopback(ip);
    }

    private static string ResolveSessionUrl(LauncherConfig cfg)
    {
        var explicitUrl = (cfg?.LauncherSessionUrl ?? "").Trim();
        if (explicitUrl.Length > 0) return explicitUrl.TrimEnd('/');

        var handshake = ResolveUrl(cfg);
        if (handshake.EndsWith("/handshake", StringComparison.OrdinalIgnoreCase))
            return handshake[..^"/handshake".Length] + "/session";
        throw new InvalidOperationException("服务端没有配置正版校验地址，无法启动");
    }

    /// <summary>提交一次进服票据。失败抛异常，调用方阻止游戏启动。</summary>
    public static async Task<VerifiedProfile> SendAsync(LauncherConfig cfg, MicrosoftAuthService.AuthSession auth, CancellationToken ct)
    {
        if (auth == null || string.IsNullOrWhiteSpace(auth.McAccessToken))
            throw new InvalidOperationException("没有可用的正版登录令牌，请重新登录");

        var sessionUrl = ResolveSessionUrl(cfg);
        var handshakeUrl = ResolveUrl(cfg);
        RequireSecureEndpoint(sessionUrl, "正版校验");
        RequireSecureEndpoint(handshakeUrl, "进服校验");
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };

        var sessionBody = new JsonObject { ["accessToken"] = auth.McAccessToken };
        var session = await PostJsonAsync(client, sessionUrl, sessionBody, "正版校验", ct);
        var token = session["token"] is JsonValue tokenValue && tokenValue.TryGetValue<string>(out var ticket)
            ? ticket
            : "";
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("正版校验服务没有返回票据");

        // API 从当前 access token 向 Minecraft Services 重新读取档案。
        // 缓存的 Microsoft 登录资料可能在玩家改名后变旧，票据和游戏启动参数必须使用同一身份。
        var name = session["name"] is JsonValue nameValue && nameValue.TryGetValue<string>(out var currentName)
            ? currentName.Trim()
            : "";
        var uuidText = session["uuid"] is JsonValue uuidValue && uuidValue.TryGetValue<string>(out var currentUuid)
            ? currentUuid.Replace("-", "", StringComparison.Ordinal).Trim().ToLowerInvariant()
            : "";
        if (!Regex.IsMatch(name, "^[A-Za-z0-9_]{3,16}$") || !Regex.IsMatch(uuidText, "^[a-f0-9]{32}$"))
            throw new InvalidOperationException("正版校验服务没有返回有效的玩家档案");

        var handshakeBody = new JsonObject
        {
            ["v"] = 2,
            ["token"] = token
        };
        await PostJsonAsync(client, handshakeUrl, handshakeBody, "进服校验", ct);
        return new VerifiedProfile(name, uuidText);
    }

    private static void RequireSecureEndpoint(string url, string stage)
    {
        EndpointPolicy.RequireSecure(url, stage);
    }

    private static async Task<JsonObject> PostJsonAsync(
        HttpClient client, string url, JsonObject body, string stage, CancellationToken ct)
    {
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage response;
        try
        {
            response = await client.PostAsync(url, content, ct);
        }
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
            if (ban != null)
                throw new BanRejectedException(ban, "你已被繁花梦服务器封禁");
            throw new InvalidOperationException(
                $"{stage}被拒绝（HTTP {(int)status}）{(string.IsNullOrWhiteSpace(text) ? "" : "：" + Trim(text))}");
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

        var okNode = json["ok"];
        if (okNode is not JsonValue okValue || !okValue.TryGetValue<bool>(out var ok) || !ok)
            throw new InvalidOperationException($"{stage}服务没有确认结果");

        return json;
    }

    private static string Trim(string text) =>
        text.Length <= 120 ? text : text[..120] + "…";

    private static BanEntryInfo TryParseBan(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            if (JsonNode.Parse(text) is not JsonObject json) return null;
            return ApiClient.ParseBan(json["ban"]);
        }
        catch
        {
            return null;
        }
    }
}
