using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FhmLinux.Models;

namespace FhmLinux.Services;

/// <summary>
/// Microsoft 正版登录：设备代码 OAuth → Xbox Live → XSTS → Minecraft Services。
/// 令牌优先存系统密钥环（libsecret），不可用时回退 0600 文件；不写任何日志。
/// </summary>
public sealed class AuthService
{
    public static AuthService Shared { get; } = new();

    // Prism Launcher 等第三方启动器公开使用的 Minecraft OAuth 客户端
    private static readonly string ClientId =
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FHM_MS_CLIENT_ID"))
            ? "c36a9fb6-4f2a-41ff-90bd-ae7cc92031eb"
            : Environment.GetEnvironmentVariable("FHM_MS_CLIENT_ID")!.Trim();

    private const string Scope = "XboxLive.signin offline_access";
    private const string DeviceCodeUrl = "https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode";
    private const string TokenUrl = "https://login.microsoftonline.com/consumers/oauth2/v2.0/token";
    private const string XboxUserUrl = "https://user.auth.xboxlive.com/user/authenticate";
    private const string XstsUrl = "https://xsts.auth.xboxlive.com/xsts/authorize";
    private const string MinecraftLoginUrl = "https://api.minecraftservices.com/authentication/login_with_xbox";
    private const string MinecraftProfileUrl = "https://api.minecraftservices.com/minecraft/profile";
    private const string CapeActiveUrl = "https://api.minecraftservices.com/minecraft/profile/capes/active";

    private static readonly string AuthFile = Path.Combine(DataPaths.LauncherRoot, "auth.json");
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(25) };

    public sealed class AuthException : Exception
    {
        public AuthException(string message) : base(message) { }
    }

    public sealed class DeviceCodePrompt
    {
        public string UserCode { get; set; } = "";
        public string DeviceCode { get; set; } = "";
        public string VerificationUri { get; set; } = "https://www.microsoft.com/link";
        public int ExpiresIn { get; set; } = 900;
        public int Interval { get; set; } = 5;
        public string Message { get; set; } = "";
    }

    private sealed class TokenError : Exception
    {
        public string Code { get; }
        public TokenError(string code, string description) : base(description) { Code = code; }
    }

    // ---------------- 本地保存 ----------------

    public AuthSession? LoadSaved()
    {
        try
        {
            var keyring = Parse(SecretStore.Read("auth"));
            var file = File.Exists(AuthFile) ? Parse(File.ReadAllText(AuthFile)) : null;
            // 钥匙串写失败时会回退到 0600 文件；下次启动不能拿钥匙串里的旧 token
            // 覆盖更新的文件，按 SavedAtUtc 取较新的那一份。
            if (keyring == null) return file;
            if (file == null) return keyring;
            return SavedAt(file) >= SavedAt(keyring) ? file : keyring;
        }
        catch { return null; }
    }

    private static AuthSession? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonSerializer.Deserialize<AuthSession>(text); }
        catch { return null; }
    }

    private static DateTime SavedAt(AuthSession session) =>
        DateTime.TryParse(session.SavedAtUtc, null,
            System.Globalization.DateTimeStyles.RoundtripKind, out var value)
            ? value.ToUniversalTime()
            : DateTime.MinValue;

    public void Save(AuthSession session)
    {
        session.SavedAtUtc = DateTime.UtcNow.ToString("o");
        var json = JsonSerializer.Serialize(session, JsonOptions.Compact);
        if (SecretStore.Write("auth", json))
        {
            try { if (File.Exists(AuthFile)) File.Delete(AuthFile); } catch { }
            return;
        }
        SecretStore.WriteOwnerOnly(AuthFile, json);
    }

    public void Logout()
    {
        SecretStore.Write("auth", "");
        try { if (File.Exists(AuthFile)) File.Delete(AuthFile); } catch { }
    }

    // ---------------- 登录 ----------------

    public async Task<AuthSession> DeviceLoginAsync(Action<DeviceCodePrompt> onPrompt, CancellationToken ct)
    {
        var prompt = await StartDeviceCodeAsync(ct);
        onPrompt(prompt);
        return await PollDeviceCodeAsync(prompt, ct);
    }

    private async Task<DeviceCodePrompt> StartDeviceCodeAsync(CancellationToken ct)
    {
        var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["scope"] = Scope
        });
        using var res = await _http.PostAsync(DeviceCodeUrl, content, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new AuthException("无法获取 Microsoft 登录代码，请检查网络后重试");
        var root = JsonNode.Parse(text);
        return new DeviceCodePrompt
        {
            UserCode = J.Str(J.Node(root, "user_code")),
            DeviceCode = J.Str(J.Node(root, "device_code")),
            VerificationUri = J.Str(J.Node(root, "verification_uri"), "https://www.microsoft.com/link"),
            ExpiresIn = J.Int(J.Node(root, "expires_in"), 900),
            Interval = Math.Max(2, J.Int(J.Node(root, "interval"), 5)),
            Message = J.Str(J.Node(root, "message"))
        };
    }

    private async Task<AuthSession> PollDeviceCodeAsync(DeviceCodePrompt prompt, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, prompt.ExpiresIn));
        var interval = prompt.Interval;
        string? msaToken = null;
        string? refreshToken = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(TimeSpan.FromSeconds(interval), ct);
            var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                ["client_id"] = ClientId,
                ["device_code"] = prompt.DeviceCode
            });
            using var res = await _http.PostAsync(TokenUrl, content, ct);
            var text = await res.Content.ReadAsStringAsync(ct);
            JsonNode? root = null;
            try { root = JsonNode.Parse(text); } catch { }
            if (res.IsSuccessStatusCode)
            {
                msaToken = J.Str(J.Node(root, "access_token"));
                refreshToken = J.Str(J.Node(root, "refresh_token"));
                break;
            }

            var code = J.Str(J.Node(root, "error"));
            switch (code)
            {
                case "authorization_pending":
                    continue;
                case "slow_down":
                    interval += 5;
                    continue;
                case "expired_token":
                    throw new AuthException("登录代码已过期，请重新开始登录");
                case "authorization_declined":
                    throw new AuthException("登录已被取消");
                case "bad_verification_code":
                    throw new AuthException("登录代码无效，请重新开始登录");
                default:
                    var desc = J.Str(J.Node(root, "error_description"));
                    throw new AuthException("Microsoft 登录失败：" + (desc.Length > 0 ? desc : code));
            }
        }

        if (string.IsNullOrWhiteSpace(msaToken))
            throw new AuthException("登录超时，请重新开始登录");
        return await CompleteLoginAsync(msaToken, refreshToken ?? "", ct);
    }

    private async Task<AuthSession> CompleteLoginAsync(string msaToken, string refreshToken, CancellationToken ct)
    {
        var (xblToken, uhs) = await XboxUserAuthAsync(msaToken, ct);
        var (xstsToken, xuid) = await XstsAuthAsync(xblToken, ct);
        var (mcToken, expiresIn) = await MinecraftLoginAsync(xstsToken, uhs, ct);

        var session = new AuthSession
        {
            McAccessToken = mcToken,
            RefreshToken = refreshToken,
            Xuid = string.IsNullOrWhiteSpace(xuid) ? "0" : xuid,
            McTokenExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expiresIn)).ToUnixTimeSeconds()
        };
        await FillProfileAsync(session, ct);
        Save(session);
        return session;
    }

    /// <summary>续期串行化：微软会轮换 refresh_token，启动与个人主页同时续期会让后一次拿到 invalid_grant。</summary>
    private static readonly SemaphoreSlim RefreshGate = new(1, 1);

    /// <summary>令牌快过期时用 refresh_token 续期；失败抛 AuthException 让界面重新登录。</summary>
    public async Task<AuthSession> EnsureValidAsync(AuthSession? session, CancellationToken ct = default)
    {
        await RefreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await EnsureValidCoreAsync(session, ct).ConfigureAwait(false);
        }
        finally
        {
            RefreshGate.Release();
        }
    }

    private async Task<AuthSession> EnsureValidCoreAsync(AuthSession? session, CancellationToken ct)
    {
        if (session == null || string.IsNullOrWhiteSpace(session.McAccessToken))
            throw new AuthException("尚未登录 Microsoft 账户");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (session.McTokenExpiresAtUtc - now > 600) return session;
        if (string.IsNullOrWhiteSpace(session.RefreshToken))
            throw new AuthException("登录已过期，请重新登录");

        var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = ClientId,
            ["scope"] = Scope,
            ["refresh_token"] = session.RefreshToken
        });
        HttpResponseMessage res;
        string text;
        try
        {
            res = await _http.PostAsync(TokenUrl, content, ct);
            text = await res.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new AuthException("无法连接 Microsoft 登录服务，请检查网络后重试");
        }

        using (res)
        {
            JsonNode? root = null;
            try { root = JsonNode.Parse(text); } catch { }
            if (!res.IsSuccessStatusCode)
            {
                var code = J.Str(J.Node(root, "error"));
                if (code is "invalid_grant" or "interaction_required")
                    throw new AuthException("登录已过期，请重新登录");
                throw new AuthException("续期登录失败：" + (J.Str(J.Node(root, "error_description")).Length > 0
                    ? J.Str(J.Node(root, "error_description")) : code));
            }
            var msa = J.Str(J.Node(root, "access_token"));
            var refresh = J.Str(J.Node(root, "refresh_token"), session.RefreshToken);
            if (string.IsNullOrWhiteSpace(msa)) throw new AuthException("登录续期没有返回令牌，请重新登录");

            var (xbl, uhs) = await XboxUserAuthAsync(msa, ct);
            var (xsts, xuid) = await XstsAuthAsync(xbl, ct);
            var (mc, expires) = await MinecraftLoginAsync(xsts, uhs, ct);
            session.McAccessToken = mc;
            session.RefreshToken = refresh;
            if (!string.IsNullOrWhiteSpace(xuid)) session.Xuid = xuid;
            session.McTokenExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expires)).ToUnixTimeSeconds();
            try { await FillProfileAsync(session, ct); }
            catch { /* 资料拉取失败不影响启动，沿用旧昵称与皮肤 */ }
            Save(session);
            return session;
        }
    }

    private async Task<(string Token, string Uhs)> XboxUserAuthAsync(string msaToken, CancellationToken ct)
    {
        var body = new
        {
            Properties = new
            {
                AuthMethod = "RPS",
                SiteName = "user.auth.xboxlive.com",
                RpsTicket = "d=" + msaToken
            },
            RelyingParty = "http://auth.xboxlive.com",
            TokenType = "JWT"
        };
        var json = await PostJsonAsync(XboxUserUrl, body, ct, "Xbox Live");
        var token = J.Str(J.Node(json, "Token"));
        var xui = J.Array(J.Node(J.Node(json, "DisplayClaims"), "xui")).FirstOrDefault();
        var uhs = J.Str(J.Node(xui, "uhs"));
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(uhs))
            throw new AuthException("Xbox Live 未返回令牌，请确认该微软账户已创建 Xbox 档案");
        return (token, uhs);
    }

    private async Task<(string Token, string Xuid)> XstsAuthAsync(string xblToken, CancellationToken ct)
    {
        var body = new
        {
            Properties = new
            {
                SandboxId = "RETAIL",
                UserTokens = new[] { xblToken }
            },
            RelyingParty = "rp://api.minecraftservices.com/",
            TokenType = "JWT"
        };
        JsonNode? json;
        try
        {
            json = await PostJsonAsync(XstsUrl, body, ct, "Xbox 安全令牌", allowError: true);
        }
        catch (AuthException ex) when (ex.Message.Contains("401") || ex.Message.Contains("403"))
        {
            throw new AuthException("该账户无法登录 Minecraft，请先在 Xbox 官网完善账户资料");
        }
        var token = J.Str(J.Node(json, "Token"));
        if (string.IsNullOrWhiteSpace(token))
        {
            var xerr = J.Long(J.Node(json, "XErr"));
            throw new AuthException(XboxErrorText(xerr));
        }
        var xui = J.Array(J.Node(J.Node(json, "DisplayClaims"), "xui")).FirstOrDefault();
        return (token, J.Str(J.Node(xui, "xid")));
    }

    private static string XboxErrorText(long xerr) => xerr switch
    {
        2148916233L => "该微软账户没有 Xbox 档案，请先在 Xbox 官网创建档案",
        2148916235L => "Xbox 服务在当前地区不可用，请更换网络后重试",
        2148916236L or 2148916237L => "该账户所在地区需要完成年龄验证，请先在 Xbox 官网处理",
        2148916238L => "该账户是未成年账户，需要加入家庭组后才能登录",
        _ => "Xbox 授权失败，请确认账户状态后重试"
    };

    private async Task<(string Token, int ExpiresIn)> MinecraftLoginAsync(string xstsToken, string uhs, CancellationToken ct)
    {
        var body = new { identityToken = $"XBL3.0 x={uhs};{xstsToken}" };
        var json = await PostJsonAsync(MinecraftLoginUrl, body, ct, "Minecraft 登录");
        var token = J.Str(J.Node(json, "access_token"));
        if (string.IsNullOrWhiteSpace(token))
            throw new AuthException("该账户没有 Minecraft: Java 版，或登录服务暂时不可用");
        return (token, J.Int(J.Node(json, "expires_in"), 86400));
    }

    private async Task<JsonNode?> PostJsonAsync(string url, object body, CancellationToken ct, string stage, bool allowError = false)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions.Compact), Encoding.UTF8, "application/json")
            };
            request.Headers.Accept.ParseAdd("application/json");
            using var res = await _http.SendAsync(request, ct);
            var text = await res.Content.ReadAsStringAsync(ct);
            JsonNode? json = null;
            try { json = JsonNode.Parse(text); } catch { }
            if (!res.IsSuccessStatusCode && !allowError)
                throw new AuthException($"{stage}失败（HTTP {(int)res.StatusCode}）");
            return json;
        }
        catch (AuthException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            throw new AuthException($"无法连接{stage}服务，请检查网络后重试");
        }
    }

    private async Task FillProfileAsync(AuthSession session, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, MinecraftProfileUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.McAccessToken);
        using var res = await _http.SendAsync(request, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new AuthException("该账户没有 Minecraft: Java 版档案");
        if (!res.IsSuccessStatusCode)
            throw new AuthException("读取 Minecraft 档案失败（HTTP " + (int)res.StatusCode + "）");

        var root = JsonNode.Parse(text);
        session.Name = J.Str(J.Node(root, "name"));
        session.Uuid = J.Str(J.Node(root, "id"));
        if (string.IsNullOrWhiteSpace(session.Name) || string.IsNullOrWhiteSpace(session.Uuid))
            throw new AuthException("Minecraft 档案缺少玩家名或 UUID");

        var skins = J.Array(J.Node(root, "skins"));
        var skin = skins.FirstOrDefault(x => string.Equals(J.Str(J.Node(x, "state")), "ACTIVE", StringComparison.OrdinalIgnoreCase))
                   ?? skins.FirstOrDefault();
        if (skin != null)
        {
            session.SkinUrl = J.Str(J.Node(skin, "url"));
            session.SkinVariant = J.Str(J.Node(skin, "variant"), "CLASSIC").ToLowerInvariant();
        }

        session.Capes = J.Array(J.Node(root, "capes")).Select(c => new CapeInfo
        {
            Id = J.Str(J.Node(c, "id")),
            Name = J.Str(J.Node(c, "alias"), "披风"),
            Url = J.Str(J.Node(c, "url")),
            Active = string.Equals(J.Str(J.Node(c, "state")), "ACTIVE", StringComparison.OrdinalIgnoreCase)
        }).Where(c => c.Id.Length > 0).ToList();

        await CacheSkinAsync(session, ct);
        foreach (var cape in session.Capes)
        {
            try { await CacheCapeAsync(cape, ct); } catch { }
        }
    }

    public async Task<AuthSession> RefreshProfileAsync(AuthSession session, CancellationToken ct = default)
    {
        await FillProfileAsync(session, ct);
        Save(session);
        return session;
    }

    private async Task CacheSkinAsync(AuthSession session, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(session.SkinUrl) || string.IsNullOrWhiteSpace(session.Uuid)) return;
        var dir = Path.Combine(DataPaths.Cache, "skins");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, session.Uuid + ".png");
        try
        {
            var bytes = await _http.GetByteArrayAsync(session.SkinUrl, ct);
            if (bytes.Length > 0) await File.WriteAllBytesAsync(path, bytes, ct);
        }
        catch { }
    }

    private async Task CacheCapeAsync(CapeInfo cape, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cape.Url) || string.IsNullOrWhiteSpace(cape.Id)) return;
        var dir = Path.Combine(DataPaths.Cache, "skins");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "cape-" + DataPaths.Sanitize(cape.Id) + ".png");
        if (File.Exists(path)) return;
        try
        {
            var bytes = await _http.GetByteArrayAsync(cape.Url, ct);
            if (bytes.Length > 0) await File.WriteAllBytesAsync(path, bytes, ct);
        }
        catch { }
    }

    public static string SkinCachePath(string uuid) =>
        Path.Combine(DataPaths.Cache, "skins", DataPaths.Sanitize(uuid) + ".png");

    public static string CapeCachePath(string capeId) =>
        Path.Combine(DataPaths.Cache, "skins", "cape-" + DataPaths.Sanitize(capeId) + ".png");

    public async Task SetCapeAsync(AuthSession session, string? capeId, CancellationToken ct = default)
    {
        using var request = string.IsNullOrWhiteSpace(capeId)
            ? new HttpRequestMessage(HttpMethod.Delete, CapeActiveUrl)
            : new HttpRequestMessage(HttpMethod.Put, CapeActiveUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { capeId }), Encoding.UTF8, "application/json")
            };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.McAccessToken);
        using var res = await _http.SendAsync(request, ct);
        if (!res.IsSuccessStatusCode)
            throw new AuthException("切换披风失败（HTTP " + (int)res.StatusCode + "）");
        foreach (var cape in session.Capes)
            cape.Active = !string.IsNullOrWhiteSpace(capeId) && cape.Id == capeId;
        Save(session);
    }

    public string Diagnostics(AuthSession? session) => session == null
        ? "未登录"
        : $"{session.Name} / {session.Uuid} / tokenExpires={DateTimeOffset.FromUnixTimeSeconds(session.McTokenExpiresAtUtc):s}";
}
