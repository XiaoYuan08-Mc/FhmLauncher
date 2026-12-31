namespace FhmLauncher.Services;

/// <summary>
/// 所有会携带正版令牌的地址都只允许繁花梦域名或本机回环。
/// 配置由服务端下发，但配置被篡改时不能让 token 被带到任意 HTTPS 主机。
/// </summary>
public static class EndpointPolicy
{
    private const string RootDomain = "mcfhm.cn";

    public static bool IsLoopback(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var value = host.Trim().Trim('[', ']').TrimEnd('.');
        if (value.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return System.Net.IPAddress.TryParse(value, out var ip) && System.Net.IPAddress.IsLoopback(ip);
    }

    public static bool IsAllowedHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var value = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (IsLoopback(value)) return true;
        return value == RootDomain || value.EndsWith("." + RootDomain, StringComparison.Ordinal);
    }

    /// <summary>握手/会话地址：必须 HTTPS 且域名在允许列表；仅本机回环允许 HTTP。</summary>
    public static void RequireSecure(string url, string stage)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
            throw new InvalidOperationException($"{stage}地址无效");
        if (uri.Scheme == Uri.UriSchemeHttps && IsAllowedHost(uri.Host)) return;
        if (uri.Scheme == Uri.UriSchemeHttp && IsLoopback(uri.Host)) return;
        throw new InvalidOperationException($"{stage}地址不是繁花梦的 HTTPS 地址，已拒绝发送正版令牌");
    }

    /// <summary>API 基址：正式环境强制 HTTPS；仅本机调试允许 HTTP。</summary>
    public static bool IsAllowedBase(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
            return false;
        if ((uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && IsLoopback(uri.Host)) return true;
        return uri.Scheme == Uri.UriSchemeHttps && IsAllowedHost(uri.Host);
    }
}
