using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FhmLauncher.Services;

/// <summary>
/// Microsoft 正版登录：设备代码 OAuth → Xbox Live → XSTS → Minecraft Services。
/// 只使用 .NET 自带 HttpClient；令牌保存在 FhmLauncher\Auth.json，并用 Windows DPAPI 加密。
/// </summary>
public static class MicrosoftAuthService
{
    // 公开的 Minecraft Launcher OAuth 客户端（Prism Launcher 等第三方启动器使用）。
    // 如以后有自己注册的 Azure 应用，可通过 FHM_MS_CLIENT_ID 环境变量覆盖。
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
    private const string EntitlementsUrl = "https://api.minecraftservices.com/entitlements/mcstore";

    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly string AuthFile = Path.Combine(DataPaths.LauncherRoot, "auth.json");
    private static readonly object SessionStoreSync = new();

    public sealed class AuthSession
    {
        public string Name { get; set; } = "";
        public string Uuid { get; set; } = "";
        public string Xuid { get; set; } = "0";
        public string McAccessToken { get; set; } = "";
        public string RefreshToken { get; set; } = "";
        public long McTokenExpiresAtUtc { get; set; }
        public string SkinUrl { get; set; } = "";
        public List<CapeInfo> Capes { get; set; } = new();
        public string SavedAtUtc { get; set; } = "";
        // 每次显式登录都使用新代次，防止同一账号重新登录后被旧任务回写。
        public Guid LoginId { get; set; }
        public Guid AppearanceRevision { get; set; }
    }

    public sealed class CapeInfo
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Url { get; set; } = "";
        public bool Active { get; set; }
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

    public sealed class AuthException : Exception
    {
        public AuthException(string message) : base(message) { }
    }

    private sealed class TokenError : Exception
    {
        public string Code { get; }
        public TokenError(string code, string description) : base(description)
        {
            Code = code;
        }
    }

    private static HttpClient CreateHttpClient()
    {
        // 设备代码轮询在部分代理/网络下会被拖慢，25 秒会误判成“连接失败”，这里放宽到 90 秒。
        var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(3)
        })
        {
            Timeout = TimeSpan.FromSeconds(90)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FhmLauncher/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    /// <summary>认证诊断日志，只记录步骤/状态/异常类型，不写入任何令牌。</summary>
    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(DataPaths.Logs);
            File.AppendAllText(Path.Combine(DataPaths.Logs, "auth.log"),
                $"{DateTime.Now:HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch { }
    }

    // ---------- 设备代码登录 ----------

    public static async Task<DeviceCodePrompt> RequestDeviceCodeAsync(CancellationToken ct = default)
    {
        if (RustCore.Enabled)
        {
            try
            {
                var data = await Task.Run(() => RustCore.AuthBegin(ClientId), ct);
                var deviceCode = data["device_code"]?.ToString() ?? "";
                if (!string.IsNullOrWhiteSpace(deviceCode))
                {
                    var uri = data["verification_uri"]?.ToString();
                    return new DeviceCodePrompt
                    {
                        UserCode = data["user_code"]?.ToString() ?? "",
                        DeviceCode = deviceCode,
                        VerificationUri = string.IsNullOrWhiteSpace(uri) ? "https://www.microsoft.com/link" : uri,
                        ExpiresIn = (int)(data["expires_in"]?.GetValue<long>() ?? 900),
                        Interval = Math.Max(3, (int)(data["interval"]?.GetValue<long>() ?? 5)),
                        Message = ""
                    };
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log($"rust device code failed, falling back: {ex.Message}");
            }
        }

        var root = await PostFormAsync(DeviceCodeUrl, new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["scope"] = Scope
        }, ct);

        ThrowIfError(root, "获取微软登录代码失败");
        var code = Str(root["device_code"]);
        if (string.IsNullOrWhiteSpace(code))
            throw new AuthException("微软返回的设备代码为空，请稍后重试");

        return new DeviceCodePrompt
        {
            UserCode = Str(root["user_code"]),
            DeviceCode = code,
            VerificationUri = Str(root["verification_uri"], "https://www.microsoft.com/link"),
            ExpiresIn = (int)Num(root["expires_in"], 900),
            Interval = Math.Max(3, (int)Num(root["interval"], 5)),
            Message = Str(root["message"])
        };
    }

    /// <summary>轮询设备代码授权；成功返回正版会话，失败抛出可读异常。</summary>
    public static async Task<AuthSession> WaitForLoginAsync(
        DeviceCodePrompt prompt, Action<string> status = null, CancellationToken ct = default)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(3, prompt.Interval));
        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, prompt.ExpiresIn));
        var retries = 0;
        status?.Invoke("等待你在浏览器中完成授权…");
        Log($"device poll start expires={prompt.ExpiresIn}s interval={prompt.Interval}s");

        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            JsonNode token;
            try
            {
                token = await RequestTokenAsync(new Dictionary<string, string>
                {
                    ["client_id"] = ClientId,
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                    ["device_code"] = prompt.DeviceCode
                }, ct);
            }
            catch (TokenError ex) when (ex.Code == "authorization_pending")
            {
                // 用户还没完成网页授权，继续轮询
                await Task.Delay(interval, ct);
                continue;
            }
            catch (TokenError ex) when (ex.Code == "slow_down")
            {
                interval += TimeSpan.FromSeconds(5);
                await Task.Delay(interval, ct);
                continue;
            }
            catch (TokenError ex) when (ex.Code is "expired_token" or "bad_verification_code")
            {
                throw new AuthException("验证码已失效，请重新获取正版登录代码");
            }
            catch (TokenError ex) when (ex.Code == "authorization_declined")
            {
                throw new AuthException("你取消了微软账户授权");
            }
            catch (TokenError ex) when (ex.Code is "invalid_grant" or "invalid_client")
            {
                Log($"token error {ex.Code}");
                throw new AuthException("微软登录被拒绝，请稍后重试或更换网络");
            }
            catch (TokenError ex)
            {
                Log($"token error {ex.Code}: {ex.Message}");
                throw new AuthException($"微软登录失败（{ex.Code}），请重新获取代码");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (IsTransient(ex))
            {
                // 首次授权时微软接口偶尔会挂住，超时不应直接判定登录失败。
                retries++;
                Log($"token poll transient {ex.GetType().Name}: {ex.Message}");
                if (retries >= 4)
                    throw new AuthException("连接微软登录服务超时，请检查网络或代理后重试");
                status?.Invoke("网络较慢，正在重试…");
                await Task.Delay(interval, ct);
                continue;
            }
            catch (AuthException) { throw; }
            catch (Exception ex)
            {
                Log($"token poll failed {ex.GetType().Name}: {ex.Message}");
                throw new AuthException("微软登录失败，请稍后重试");
            }

            var msAccess = Str(token["access_token"]);
            var refresh = Str(token["refresh_token"]);
            if (string.IsNullOrWhiteSpace(msAccess))
                throw new AuthException("微软没有返回访问令牌，请重新登录");

            Log("oauth token ok, start xbox auth");
            status?.Invoke("已授权，正在获取 Minecraft 档案…");
            return await CompleteMsaWithRetryAsync(msAccess, refresh, status, ct);
        }

        Log("device poll timeout");
        throw new AuthException("登录等待超时，请重新点击“正版登录”");
    }

    /// <summary>Xbox / Minecraft 链路可能因代理抖动失败，做少量重试，避免一次网络波动就中断登录。</summary>
    private static async Task<AuthSession> CompleteMsaWithRetryAsync(
        string msAccess, string refresh, Action<string> status, CancellationToken ct)
    {
        Exception last = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return await CompleteMsaAsync(msAccess, refresh, ct);
            }
            catch (AuthException) { throw; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (TokenError ex)
            {
                Log($"minecraft auth token error {ex.Code}: {ex.Message}");
                throw new AuthException("Minecraft 登录被拒绝，请确认账户已拥有 Java 版");
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                last = ex;
                Log($"minecraft auth transient {ex.GetType().Name}: {ex.Message}");
                if (attempt < 2)
                {
                    status?.Invoke("Xbox 服务连接失败，正在重试…");
                    await Task.Delay(1500 * (attempt + 1), ct);
                }
            }
            catch (Exception ex)
            {
                Log($"minecraft auth failed {ex.GetType().Name}: {ex.Message}");
                throw new AuthException("正版登录失败，请稍后重试");
            }
        }

        Log($"minecraft auth exhausted {last?.GetType().Name}: {last?.Message}");
        throw new AuthException("无法连接 Xbox 服务，请检查网络或代理后重试");
    }

    private static bool IsTransient(Exception ex) =>
        ex is HttpRequestException || ex is TaskCanceledException || ex is IOException;


    // ---------- 刷新与启动 ----------

    /// <summary>读取本地已保存的正版会话；没有或无法解密时返回 null。</summary>
    public static AuthSession LoadSaved()
    {
        lock (SessionStoreSync) return LoadSavedCore();
    }

    private static AuthSession LoadSavedCore()
    {
        try
        {
            if (!File.Exists(AuthFile)) return null;
            var raw = File.ReadAllText(AuthFile);
            var json = Decode(raw);
            var session = JsonSerializer.Deserialize<AuthSession>(json);
            if (session == null) return null;
            // 兼容旧版/手改坏的 auth.json：字段可能是 null，后续 UI 不能因此空引用。
            session.Name ??= "";
            session.Uuid ??= "";
            session.Xuid ??= "0";
            session.McAccessToken ??= "";
            session.RefreshToken ??= "";
            session.SkinUrl ??= "";
            session.Capes ??= new List<CapeInfo>();
            if (string.IsNullOrWhiteSpace(session.Xuid))
                session.Xuid = ReadXuidFromJwt(session.McAccessToken);
            return session;
        }
        catch
        {
            return null;
        }
    }

    public static void SaveLogin(AuthSession session)
    {
        lock (SessionStoreSync)
        {
            session.LoginId = Guid.NewGuid();
            session.AppearanceRevision = Guid.Empty;
            WriteSavedCore(session);
        }
    }

    private static void WriteSavedCore(AuthSession session)
    {
        var tmp = AuthFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            session.SavedAtUtc = DateTime.UtcNow.ToString("s");
            var json = JsonSerializer.Serialize(session, new JsonSerializerOptions { WriteIndented = true });
            var encoded = Encode(json);
            Directory.CreateDirectory(DataPaths.LauncherRoot);
            File.WriteAllText(tmp, encoded);
            File.Move(tmp, AuthFile, overwrite: true);
        }
        catch (Exception ex)
        {
            Log("auth save failed: " + ex.GetType().Name);
            throw new AuthException("无法安全保存登录状态，请检查系统加密和启动器目录是否可写");
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public static void Clear()
    {
        lock (SessionStoreSync)
        {
            try { if (File.Exists(AuthFile)) File.Delete(AuthFile); } catch { }
        }
    }

    private static bool SamePlayer(string a, string b) =>
        !string.IsNullOrWhiteSpace(a) &&
        string.Equals(a.Replace("-", ""), (b ?? "").Replace("-", ""), StringComparison.OrdinalIgnoreCase);

    private static bool SameLogin(AuthSession current, AuthSession expected) =>
        current != null && expected != null && current.LoginId == expected.LoginId &&
        SamePlayer(current.Uuid, expected.Uuid);

    internal static string AccountKey(AuthSession session) =>
        session == null || string.IsNullOrWhiteSpace(session.Uuid) ? "" :
            $"{session.LoginId:N}:{session.Uuid.Replace("-", "").ToLowerInvariant()}";

    private static AuthException LoginChanged() => new("登录账户已变化，请使用当前账户重试");

    internal static AuthSession RequireCurrentLogin(AuthSession expected)
    {
        lock (SessionStoreSync)
        {
            var current = LoadSavedCore();
            if (!SameLogin(current, expected)) throw LoginChanged();
            return current;
        }
    }

    internal static AuthSession CommitRefreshedSession(AuthSession expected, AuthSession refreshed)
    {
        lock (SessionStoreSync)
        {
            var current = RequireCurrentLogin(expected);
            if (!SamePlayer(current.Uuid, refreshed.Uuid))
                throw new AuthException("刷新后的正版档案与当前账户不一致，已停止续期");
            if (current.McAccessToken != expected.McAccessToken || current.RefreshToken != expected.RefreshToken)
                throw LoginChanged();

            refreshed.LoginId = current.LoginId;
            // 续期等待期间如果有更新的披风/皮肤，不让旧档案覆盖它。
            if (current.AppearanceRevision != expected.AppearanceRevision)
            {
                refreshed.SkinUrl = current.SkinUrl;
                refreshed.Capes = current.Capes;
                refreshed.AppearanceRevision = current.AppearanceRevision;
            }
            else
            {
                refreshed.AppearanceRevision = Guid.NewGuid();
            }
            WriteSavedCore(refreshed);
            return refreshed;
        }
    }

    internal static AuthSession CommitAppearance(AuthSession appearance, bool changedByUser)
    {
        lock (SessionStoreSync)
        {
            var current = LoadSavedCore();
            if (!SameLogin(current, appearance)) return null;
            if (!changedByUser && current.AppearanceRevision != appearance.AppearanceRevision)
                return current;

            current.SkinUrl = appearance.SkinUrl;
            current.Capes = appearance.Capes;
            current.AppearanceRevision = Guid.NewGuid();
            WriteSavedCore(current);
            return current;
        }
    }

    internal static AuthSession CommitVerifiedProfile(AuthSession expected, string name, string uuid)
    {
        lock (SessionStoreSync)
        {
            var current = RequireCurrentLogin(expected);
            if (!SamePlayer(current.Uuid, uuid))
                throw new AuthException("正版校验返回不同账户，已停止本次启动");
            if (current.Name != name || current.Uuid != uuid)
            {
                current.Name = name;
                current.Uuid = uuid;
                WriteSavedCore(current);
            }
            return current;
        }
    }

    /// <summary>续期串行化：微软会轮换 refresh_token，两个界面同时续期会让后一个拿到 invalid_grant 被踢回登录页。</summary>
    private static readonly SemaphoreSlim RefreshGate = new(1, 1);

    /// <summary>确保本地正版令牌有效期足够；过期则用 refresh_token 重新走 Xbox/Minecraft 链路。</summary>
    public static async Task<AuthSession> EnsureValidAsync(CancellationToken ct = default)
    {
        await RefreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await EnsureValidCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            RefreshGate.Release();
        }
    }

    private static async Task<AuthSession> EnsureValidCoreAsync(CancellationToken ct)
    {
        var session = LoadSaved();
        if (session == null || string.IsNullOrWhiteSpace(session.McAccessToken))
            throw new AuthException("正版登录状态已失效，请到个人主页重新登录");

        var expires = DateTimeOffset.FromUnixTimeSeconds(session.McTokenExpiresAtUtc);
        if (expires > DateTimeOffset.UtcNow.AddMinutes(5)) return session;

        if (string.IsNullOrWhiteSpace(session.RefreshToken))
            throw new AuthException("正版登录令牌已过期，请重新登录");

        try
        {
            var refreshed = await RefreshAsync(session.RefreshToken, ct);
            return CommitRefreshedSession(session, refreshed);
        }
        catch (OperationCanceledException) { throw; }
        catch (AuthException) { throw; }
        catch (TokenError)
        {
            throw new AuthException("正版登录已过期，请到个人主页重新登录");
        }
        catch (Exception)
        {
            throw new AuthException("无法连接 Xbox 服务，请检查网络后重试");
        }
    }

    private static async Task<AuthSession> RefreshAsync(string refreshToken, CancellationToken ct)
    {
        var token = await RequestTokenAsync(new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["scope"] = Scope
        }, ct);

        var access = Str(token["access_token"]);
        var nextRefresh = Str(token["refresh_token"]);
        if (string.IsNullOrWhiteSpace(access))
            throw new AuthException("正版登录已过期，请重新登录");

        return await CompleteMsaAsync(access, nextRefresh.Length > 0 ? nextRefresh : refreshToken, ct);
    }

    private static string Decode(string raw)
    {
        if (raw.StartsWith("FHM0:", StringComparison.Ordinal))
            return Encoding.UTF8.GetString(Convert.FromBase64String(raw[5..]));
        if (raw.StartsWith("FHM1:", StringComparison.Ordinal))
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(raw[5..]), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        return raw;
    }

    private static string Encode(string json)
    {
        try
        {
            var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(json), null, DataProtectionScope.CurrentUser);
            return "FHM1:" + Convert.ToBase64String(bytes);
        }
        catch
        {
            // 不再回退到可逆的明文 base64；DPAPI 不可用时宁可不落盘令牌。
            throw new InvalidOperationException("系统加密不可用，已拒绝明文保存登录凭据");
        }
    }

    // ---------- 微软 → Xbox → Minecraft ----------

    private static async Task<AuthSession> CompleteMsaAsync(string msAccessToken, string refreshToken, CancellationToken ct)
    {
        string mcAccess;
        double expiresIn;

        if (RustCore.Enabled)
        {
            try
            {
                mcAccess = await Task.Run(() => RustCore.AuthLogin(msAccessToken), ct);
                if (string.IsNullOrWhiteSpace(mcAccess))
                    throw new AuthException("Minecraft 服务没有返回访问令牌，请重新登录");
                expiresIn = 86400;
            }
            catch (RustCoreException ex)
            {
                Log($"rust minecraft login failed: {ex.Message}");
                throw new AuthException("Minecraft 登录被拒绝，请确认账户已拥有 Java 版");
            }
        }
        else
        {
            var xbl = await XboxUserAuthAsync(msAccessToken, ct);
            var xsts = await XstsAsync(xbl.Token, ct);

            var mcRoot = await PostJsonAsync(MinecraftLoginUrl, new JsonObject
            {
                ["identityToken"] = $"XBL3.0 x={xsts.Uhs};{xsts.Token}"
            }, ct);
            ThrowIfError(mcRoot, "登录 Minecraft 服务失败");

            mcAccess = Str(mcRoot["access_token"]);
            if (string.IsNullOrWhiteSpace(mcAccess))
                throw new AuthException("Minecraft 服务没有返回访问令牌，请重新登录");
            expiresIn = Num(mcRoot["expires_in"], 86400);
        }

        var profile = await GetMinecraftProfileAsync(mcAccess, ct);
        await EnsureOwnsJavaAsync(mcAccess, ct);
        var xuid = ReadXuidFromJwt(mcAccess);

        return new AuthSession
        {
            Name = Str(profile["name"]),
            Uuid = Str(profile["id"]).Replace("-", ""),
            Xuid = xuid.Length > 0 ? xuid : "0",
            McAccessToken = mcAccess,
            RefreshToken = refreshToken,
            McTokenExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(expiresIn).ToUnixTimeSeconds(),
            SkinUrl = ReadSkinUrl(profile),
            Capes = ReadCapes(profile)
        };
    }

    /// <summary>从 Minecraft 服务返回的 JWT 里取 xuid；XSTS 的 DisplayClaims 不一定含 xid。</summary>
    private static string ReadXuidFromJwt(string token)
    {
        try
        {
            var parts = (token ?? "").Split('.');
            if (parts.Length < 2) return "";
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            while (payload.Length % 4 != 0) payload += "=";
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            return doc.RootElement.TryGetProperty("xuid", out var xuid) ? xuid.GetString() ?? "" : "";
        }
        catch { return ""; }
    }

    private static async Task<(string Token, string Uhs, string Xid)> XboxUserAuthAsync(string msa, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, XboxUserUrl);
        req.Headers.TryAddWithoutValidation("x-xbl-contract-version", "1");
        req.Content = JsonContent(new JsonObject
        {
            ["Properties"] = new JsonObject
            {
                ["AuthMethod"] = "RPS",
                ["SiteName"] = "user.auth.xboxlive.com",
                ["RpsTicket"] = "d=" + msa
            },
            ["RelyingParty"] = "http://auth.xboxlive.com",
            ["TokenType"] = "JWT"
        });

        var root = await SendJsonAsync(req, ct);
        var token = Str(root["Token"]);
        if (string.IsNullOrWhiteSpace(token))
            throw new AuthException("Xbox Live 未返回令牌，请确认该微软账户已创建 Xbox 档案");
        return (token, Xui(root, "uhs"), Xui(root, "xid"));
    }

    private static async Task<(string Token, string Uhs, string Xid)> XstsAsync(string xblToken, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, XstsUrl);
        req.Headers.TryAddWithoutValidation("x-xbl-contract-version", "1");
        req.Content = JsonContent(new JsonObject
        {
            ["Properties"] = new JsonObject
            {
                ["UserTokens"] = new JsonArray(xblToken),
                ["SandboxId"] = "RETAIL"
            },
            ["RelyingParty"] = "rp://api.minecraftservices.com/",
            ["TokenType"] = "JWT"
        });

        var root = await SendJsonAsync(req, ct);
        var token = Str(root["Token"]);
        if (string.IsNullOrWhiteSpace(token))
        {
            var xerr = (long)Num(root["XErr"], 0);
            throw new AuthException(XstsMessage(xerr));
        }
        return (token, Xui(root, "uhs"), Xui(root, "xid"));
    }

    private static async Task<JsonNode> GetMinecraftProfileAsync(string accessToken, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, MinecraftProfileUrl);
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        var root = await SendJsonAsync(req, ct);
        if (string.IsNullOrWhiteSpace(Str(root["id"])) || string.IsNullOrWhiteSpace(Str(root["name"])))
            throw new AuthException("该微软账户没有可用的 Minecraft: Java Edition 档案");
        return root;
    }

    /// <summary>重新拉取档案，补全皮肤和披风列表；适用于升级前保存的 auth.json。</summary>
    public static async Task<AuthSession> RefreshProfileAsync(AuthSession session, CancellationToken ct = default)
    {
        session = RequireCurrentLogin(session);
        var profile = await GetMinecraftProfileAsync(session.McAccessToken, ct);
        if (!SamePlayer(session.Uuid, Str(profile["id"])))
            throw new AuthException("正版档案与当前账户不一致");
        session.SkinUrl = ReadSkinUrl(profile);
        session.Capes = ReadCapes(profile);
        return CommitAppearance(session, changedByUser: false);
    }

    /// <summary>设置当前披风；capeId 为空表示隐藏披风。接口成功后会返回最新档案。</summary>
    public static async Task<AuthSession> SetCapeAsync(AuthSession session, string capeId, CancellationToken ct = default)
    {
        session = RequireCurrentLogin(session);
        using var req = new HttpRequestMessage(
            string.IsNullOrWhiteSpace(capeId) ? HttpMethod.Delete : HttpMethod.Put, CapeActiveUrl);
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", session.McAccessToken);
        if (!string.IsNullOrWhiteSpace(capeId))
            req.Content = JsonContent(new JsonObject { ["capeId"] = capeId });

        var root = await SendJsonAsync(req, ct);
        if (root["capes"] is JsonArray)
        {
            session.SkinUrl = ReadSkinUrl(root);
            session.Capes = ReadCapes(root);
        }
        else
        {
            foreach (var cape in session.Capes) cape.Active = cape.Id == capeId;
        }
        return CommitAppearance(session, changedByUser: true);
    }

    private static async Task EnsureOwnsJavaAsync(string accessToken, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, EntitlementsUrl);
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            var root = await SendJsonAsync(req, ct);
            if (root["items"] is not JsonArray items) return;
            if (items.Count == 0) return;
            var owns = items.Any(i =>
            {
                var name = Str(i?["name"]);
                return name.Contains("product_minecraft", StringComparison.OrdinalIgnoreCase) ||
                       name.Contains("game_minecraft", StringComparison.OrdinalIgnoreCase);
            });
            if (!owns)
                throw new AuthException("该微软账户未拥有 Minecraft: Java Edition，无法使用正版启动");
        }
        catch (AuthException) { throw; }
        catch
        {
            // 权益接口偶发失败时不阻断；后续 profile 已证明账号可用
        }
    }

    private static string ReadSkinUrl(JsonNode profile)
    {
        if (profile["skins"] is not JsonArray skins) return "";
        var active = skins.FirstOrDefault(s => Str(s?["state"]).Equals("ACTIVE", StringComparison.OrdinalIgnoreCase))
                     ?? skins.FirstOrDefault();
        return Str(active?["url"]);
    }

    private static List<CapeInfo> ReadCapes(JsonNode profile)
    {
        var result = new List<CapeInfo>();
        if (profile["capes"] is not JsonArray capes) return result;
        foreach (var item in capes)
        {
            var id = Str(item?["id"]);
            if (string.IsNullOrWhiteSpace(id)) continue;
            var alias = Str(item?["alias"]);
            result.Add(new CapeInfo
            {
                Id = id,
                Name = string.IsNullOrWhiteSpace(alias) ? "Minecraft 披风" : alias,
                Url = Str(item?["url"]),
                Active = Str(item?["state"]).Equals("ACTIVE", StringComparison.OrdinalIgnoreCase)
            });
        }
        return result;
    }

    private static async Task<JsonNode> RequestTokenAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        if (RustCore.Enabled
            && form.TryGetValue("grant_type", out var grant)
            && grant == "urn:ietf:params:oauth:grant-type:device_code"
            && form.TryGetValue("device_code", out var deviceCode))
        {
            try
            {
                var data = await Task.Run(() => RustCore.AuthPoll(ClientId, deviceCode), ct);
                switch (data["status"]?.ToString())
                {
                    case "token":
                        return new JsonObject
                        {
                            ["access_token"] = data["access_token"]?.ToString(),
                            ["refresh_token"] = data["refresh_token"]?.ToString()
                        };
                    case "slow_down":
                        throw new TokenError("slow_down", "");
                    default:
                        throw new TokenError("authorization_pending", "");
                }
            }
            catch (RustCoreException ex)
            {
                throw MapRustTokenError(ex.Message);
            }
        }

        var root = await PostFormAsync(TokenUrl, form, ct);
        var error = Str(root["error"]);
        if (error.Length > 0)
            throw new TokenError(error, Str(root["error_description"]));
        return root;
    }

    /// <summary>fhm-core 的错误是「token: expired_token (AADSTS...)」，还原成 TokenError 让上层分类复用。</summary>
    private static TokenError MapRustTokenError(string message)
    {
        var text = message ?? "";
        var code = "unknown";
        var at = text.IndexOf("token: ", StringComparison.Ordinal);
        if (at >= 0)
        {
            var rest = text[(at + "token: ".Length)..];
            var cut = rest.IndexOfAny(new[] { ' ', '(' });
            code = (cut > 0 ? rest[..cut] : rest).Trim();
        }
        return new TokenError(string.IsNullOrWhiteSpace(code) ? "unknown" : code, text);
    }

    private static async Task<JsonNode> PostFormAsync(string url, Dictionary<string, string> form, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(form)
        };
        return await SendJsonAsync(req, ct);
    }

    private static async Task<JsonNode> PostJsonAsync(string url, JsonObject body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent(body) };
        return await SendJsonAsync(req, ct);
    }

    private static HttpContent JsonContent(JsonObject body) =>
        new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

    private static async Task<JsonNode> SendJsonAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var path = req.RequestUri?.AbsolutePath ?? "";
        try
        {
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            Log($"{req.Method} {path} -> {(int)resp.StatusCode}");
            JsonNode root = null;
            try { root = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text); } catch { }

            if (!resp.IsSuccessStatusCode)
            {
                if (root != null)
                {
                    var err = Str(root["error"]);
                    var desc = Str(root["error_description"]);
                    var message = Str(root["message"]);
                    var errorMessage = Str(root["errorMessage"]);
                    if (err.Length > 0)
                        throw new TokenError(err, desc.Length > 0 ? desc : message);
                    if (errorMessage.Length > 0)
                        throw new AuthException(errorMessage);
                    if (message.Length > 0)
                        throw new AuthException(message);
                    var xerr = (long)Num(root["XErr"], 0);
                    if (xerr > 0) throw new AuthException(XstsMessage(xerr));
                }
                throw new AuthException($"认证服务返回 HTTP {(int)resp.StatusCode}，请稍后重试");
            }

            return root ?? new JsonObject();
        }
        catch (Exception ex)
        {
            Log($"{req.Method} {path} failed {ex.GetType().Name}: {ex.Message}");
            throw;
        }
    }

    private static string Xui(JsonNode root, string key)
    {
        try
        {
            return Str(root["DisplayClaims"]?["xui"]?[0]?[key]);
        }
        catch { return ""; }
    }

    private static string XstsMessage(long xerr) => xerr switch
    {
        2148916233L => "该微软账户没有 Xbox 档案，请先在 Xbox 官网创建一个档案",
        2148916235L => "Xbox 服务在你的地区不可用，请更换网络后重试",
        2148916236L or 2148916237L => "该账户所在地区需要完成年龄验证，请先在 Xbox 官网处理",
        2148916238L => "这是未成年账户，需要家长同意后才能登录 Minecraft",
        _ => "Xbox 授权失败，请确认账户状态后重试"
    };

    private static void ThrowIfError(JsonNode root, string fallback)
    {
        var error = Str(root["error"]);
        if (error.Length == 0) return;
        var desc = Str(root["error_description"]);
        throw new AuthException(desc.Length > 0 ? desc : fallback);
    }

    private static string Str(JsonNode node, string fallback = "") =>
        node == null || node.GetValueKind() == JsonValueKind.Null ? fallback : node.ToString();

    private static double Num(JsonNode node, double fallback = 0)
    {
        try
        {
            return node == null || node.GetValueKind() == JsonValueKind.Null ? fallback : (double)node;
        }
        catch { return fallback; }
    }

    private static bool Bool(JsonNode node)
    {
        try
        {
            return node != null && node.GetValueKind() != JsonValueKind.Null && (bool)node;
        }
        catch { return false; }
    }
}
