package com.mio.manager

import com.google.gson.Gson
import com.google.gson.JsonObject
import com.tungsten.fclcore.auth.AuthInfo
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.io.OutputStream
import java.net.HttpURLConnection
import java.net.URI
import java.net.URL
import java.net.URLEncoder
import java.util.Locale

/**
 * 繁花梦进服准入（对应 Win 版 LauncherHandshake）：
 * 1. 把微软正版 access token 交给 API，校验 Minecraft 档案；
 * 2. API 签发 180 秒票据；
 * 3. 票据交给服务端插件验签，客户端不再持有任何密钥。
 *
 * 服务端只放行完成过这一步的玩家，直接连会被“仅允许使用繁花梦启动器进入”踢掉。
 */
object FhmGate {

    private const val DEFAULT_BASE = "https://api.mcfhm.cn"

    /**
     * 本地联调：fhm_api_base 只允许指向本机回环，与 [ServerAuto] 的 fhm_config_url 同口径。
     * 生产环境不设置该系统属性时行为与原来完全一致。
     */
    private val BASE: String = resolveBase()

    private fun resolveBase(): String {
        val override = runCatching { System.getProperty("fhm_api_base") }.getOrNull()?.trim().orEmpty()
        if (override.isEmpty()) return DEFAULT_BASE
        val trimmed = override.trimEnd('/')
        val uri = runCatching { URI(trimmed) }.getOrNull()
        val local = uri?.host in setOf("127.0.0.1", "localhost", "::1", "[::1]")
        return if (local && uri?.userInfo == null && isAllowedEndpoint(trimmed)) {
            trimmed
        } else {
            DEFAULT_BASE
        }
    }
    private const val CONFIG_PATH = "/api/config"
    private const val SESSION_PATH = "/api/launcher/session"
    private const val HANDSHAKE_PATH = "/api/launcher/handshake"
    private const val BAN_PATH = "/api/ban"
    private val GSON = Gson()

    private data class Endpoints(val sessionUrl: String, val handshakeUrl: String)

    @Volatile
    private var cachedEndpoints: Endpoints? = null

    @Volatile
    private var cachedEndpointsAt = 0L

    private const val ENDPOINTS_TTL_MS = 10 * 60 * 1000L

    class GateException(message: String) : Exception(message)

    /** 启动前封禁预查结果，字段与 Win 版 Models/BanEntryInfo + BanNoticeInfo 对齐。 */
    class BanRecord(
        val name: String,
        val reason: String,
        val created: String,
        val expires: String,
        val permanent: Boolean,
        val appealUrl: String,
        val appealText: String,
        val title: String,
        val intro: String,
    ) {
        /** 与 Win 版 BanNoticeWindow 同口径的详情正文。 */
        fun detailText(): String = buildString {
            if (intro.isNotBlank()) {
                append(intro.trim()).append("\n\n")
            }
            append("玩家：").append(name)
            if (reason.isNotBlank()) append("\n原因：").append(reason.trim())
            if (created.isNotBlank()) append("\n封禁时间：").append(created.trim())
            append("\n期限：").append(if (permanent) "永久" else expires.ifBlank { "—" })
        }
    }

    /**
     * 启动前封禁预查（对齐 Win 版 GetBanStatusAsync）：
     * banned=true 但 ban 为空、或记录里没有玩家名，一律按未封禁放行，避免脏数据把玩家拦在门外。
     */
    @JvmStatic
    suspend fun banOf(username: String?, uuid: String?): BanRecord? = withContext(Dispatchers.IO) {
        val name = username?.trim().orEmpty()
        if (name.isEmpty()) return@withContext null
        try {
            val query = StringBuilder(BAN_PATH).append("?name=")
                .append(URLEncoder.encode(name, "UTF-8"))
            val id = uuid?.replace("-", "")?.trim().orEmpty()
            if (id.isNotEmpty()) query.append("&uuid=").append(URLEncoder.encode(id, "UTF-8"))
            val json = getJson(query.toString())
            val banned = json.get("banned")?.takeIf { !it.isJsonNull }?.asBoolean == true
            val ban = json.get("ban")?.takeIf { it.isJsonObject }?.asJsonObject
            if (!banned || ban == null) return@withContext null
            val banName = ban.get("name")?.takeIf { !it.isJsonNull }?.asString.orEmpty()
            if (banName.isBlank()) return@withContext null
            val notice = json.get("notice")?.takeIf { it.isJsonObject }?.asJsonObject
            val expires = ban.get("expires")?.takeIf { !it.isJsonNull }?.asString.orEmpty()
            val permanent = ban.get("permanent")?.takeIf { !it.isJsonNull }?.asBoolean ?: expires.isBlank()
            BanRecord(
                name = banName,
                reason = ban.get("reason")?.takeIf { !it.isJsonNull }?.asString.orEmpty(),
                created = ban.get("created")?.takeIf { !it.isJsonNull }?.asString.orEmpty(),
                expires = expires,
                permanent = permanent,
                appealUrl = notice?.get("appealUrl")?.takeIf { !it.isJsonNull }?.asString
                    ?: "https://ss.mcfhm.cn",
                appealText = notice?.get("appealText")?.takeIf { !it.isJsonNull }?.asString
                    ?: "前往申诉",
                title = notice?.get("title")?.takeIf { !it.isJsonNull }?.asString ?: "封禁通知",
                intro = notice?.get("intro")?.takeIf { !it.isJsonNull }?.asString.orEmpty(),
            )
        } catch (_: Exception) {
            // 接口不可用不能阻断启动，与 Win 版一致：查不到就当没封禁。
            null
        }
    }

    private fun getJson(path: String): JsonObject = getJsonUrl(BASE + path)

    private fun getJsonUrl(url: String): JsonObject {
        if (!isAllowedEndpoint(url)) throw GateException("接口地址不是 HTTPS，已拒绝发送请求")
        val conn = URL(url).openConnection() as HttpURLConnection
        conn.requestMethod = "GET"
        conn.connectTimeout = 8000
        conn.readTimeout = 10000
        conn.instanceFollowRedirects = false
        conn.setRequestProperty("User-Agent", "FanhuamengLauncher-Android")
        try {
            val text = conn.inputStream.bufferedReader(Charsets.UTF_8).use { it.readText() }
            return GSON.fromJson(text, JsonObject::class.java)
                ?: throw GateException("封禁接口返回了无法识别的内容")
        } finally {
            conn.disconnect()
        }
    }

    /** 只允许繁花梦域名；HTTP 仅限本机回环，避免正版令牌被配置里的地址带走。 */
    private fun isAllowedEndpoint(url: String): Boolean {
        val uri = runCatching { URI(url) }.getOrNull() ?: return false
        val scheme = uri.scheme?.lowercase(Locale.ROOT) ?: return false
        val host = uri.host?.trim()?.trim('[', ']')?.trimEnd('.')?.lowercase(Locale.ROOT) ?: return false
        if (scheme == "https") return isAllowedHost(host)
        if (scheme != "http") return false
        return host == "localhost" || host == "127.0.0.1" || host == "::1" || host == "0:0:0:0:0:0:0:1"
    }

    private fun isAllowedHost(host: String): Boolean {
        if (host == "localhost" || host == "127.0.0.1" || host == "::1" ||
            host == "0:0:0:0:0:0:0:1"
        ) return true
        return host == "mcfhm.cn" || host.endsWith(".mcfhm.cn")
    }

    /**
     * 与 Win/macOS 一致，session / handshake 地址优先读 /api/config 下发值。
     * 配置拉取失败时回退到内置地址，不能因为配置接口挂了就进不了服。
     */
    private fun resolveEndpoints(): Endpoints {
        // 缓存十分钟即可：服务端换地址后不能让 App 整个进程生命周期都指着旧地址
        cachedEndpoints?.let {
            if (System.currentTimeMillis() - cachedEndpointsAt < ENDPOINTS_TTL_MS) return it
        }
        var sessionUrl = BASE + SESSION_PATH
        var handshakeUrl = BASE + HANDSHAKE_PATH
        try {
            val cfg = getJson(CONFIG_PATH)
            cfg.get("launcherSessionUrl")?.takeIf { !it.isJsonNull }?.asString
                ?.trim()?.takeIf { isAllowedEndpoint(it) }
                ?.let { sessionUrl = it }
            cfg.get("launcherHandshakeUrl")?.takeIf { !it.isJsonNull }?.asString
                ?.trim()?.takeIf { isAllowedEndpoint(it) }
                ?.let { handshakeUrl = it }
        } catch (_: Exception) {
            // 保持内置地址
        }
        return Endpoints(sessionUrl, handshakeUrl).also {
            cachedEndpoints = it
            cachedEndpointsAt = System.currentTimeMillis()
        }
    }

    /** 返回 null 表示放行，否则是给玩家看的原因。 */
    @JvmStatic
    suspend fun admit(authInfo: AuthInfo): String? = withContext(Dispatchers.IO) {
        if (authInfo.userType != AuthInfo.USER_TYPE_MSA || authInfo.accessToken.isBlank()) {
            return@withContext "需要微软正版登录后才能进入服务器"
        }
        try {
            val endpoints = resolveEndpoints()
            val sessionBody = JsonObject().apply { addProperty("accessToken", authInfo.accessToken) }
            val session = postJson(endpoints.sessionUrl, sessionBody, 15000)
            if (session.get("ok")?.takeIf { !it.isJsonNull }?.asBoolean != true) {
                return@withContext errorText(session, "正版校验没有通过")
            }
            val ticket = session.get("token")?.takeIf { !it.isJsonNull }?.asString.orEmpty()
            if (ticket.isBlank()) return@withContext "正版校验服务没有返回票据"
            val currentName = session.get("name")?.takeIf { it.isJsonPrimitive }?.asString.orEmpty()
            val currentUuid = session.get("uuid")?.takeIf { it.isJsonPrimitive }?.asString.orEmpty().replace("-", "")
            if (!currentName.matches(Regex("[A-Za-z0-9_]{3,16}")) || !currentUuid.matches(Regex("[a-fA-F0-9]{32}"))) {
                return@withContext "正版服务没有返回有效的玩家身份"
            }
            if (currentName != authInfo.username || !currentUuid.equals(authInfo.uuid.toString().replace("-", ""), ignoreCase = true)) {
                return@withContext "正版玩家身份已更新，请退出当前账户后重新登录，再启动游戏"
            }

            val handshakeBody = JsonObject().apply {
                addProperty("v", 2)
                addProperty("token", ticket)
            }
            val result = postJson(endpoints.handshakeUrl, handshakeBody, 20000)
            if (result.get("ok")?.takeIf { !it.isJsonNull }?.asBoolean != true) {
                return@withContext errorText(result, "服务器校验未通过")
            }
            null
        } catch (e: GateException) {
            e.message
        } catch (e: Exception) {
            "进服校验失败：" + (e.message ?: e.javaClass.simpleName)
        }
    }

    @JvmStatic
    suspend fun appeal(auth: AuthInfo, operation: String, contact: String, message: String): JsonObject = withContext(Dispatchers.IO) {
        if (auth.userType != AuthInfo.USER_TYPE_MSA || auth.accessToken.isBlank()) throw GateException("请先登录 Microsoft 正版账户")
        val session = postJson(resolveEndpoints().sessionUrl, JsonObject().apply { addProperty("accessToken", auth.accessToken) }, 15000)
        val ticket = session.get("token")?.takeIf { it.isJsonPrimitive }?.asString.orEmpty()
        if (ticket.isBlank()) throw GateException(errorText(session, "正版服务没有返回身份票据"))
        val result = postJson(BASE + "/api/launcher/appeals", JsonObject().apply {
            addProperty("token", ticket)
            addProperty("operation", operation)
            // 查询只发送票据和操作类型，不发送未提交的表单。
            if (operation == "submit") {
                addProperty("contact", contact)
                addProperty("message", message)
            }
        }, 15000)
        if (result.get("ok")?.asBoolean != true) throw GateException(errorText(result, "申诉服务暂不可用"))
        result
    }

    private fun errorText(json: JsonObject, fallback: String): String {
        if (json.has("ban") && !json.get("ban").isJsonNull) return "你已被繁花梦服务器封禁"
        val error = json.get("error")?.takeIf { !it.isJsonNull }?.asString
        return error?.takeIf { it.isNotBlank() } ?: fallback
    }

    private fun postJson(url: String, body: JsonObject, readTimeout: Int): JsonObject {
        if (!isAllowedEndpoint(url)) throw GateException("校验地址不是 HTTPS，已拒绝发送正版令牌")
        val conn = URL(url).openConnection() as HttpURLConnection
        conn.requestMethod = "POST"
        conn.connectTimeout = 10000
        conn.readTimeout = readTimeout
        conn.instanceFollowRedirects = false
        conn.doOutput = true
        conn.setRequestProperty("Content-Type", "application/json; charset=utf-8")
        conn.setRequestProperty("User-Agent", "FanhuamengLauncher-Android")
        try {
            val bytes = body.toString().toByteArray(Charsets.UTF_8)
            conn.outputStream.use { out: OutputStream -> out.write(bytes) }
            val text = try {
                conn.inputStream.bufferedReader(Charsets.UTF_8).use { it.readText() }
            } catch (_: Exception) {
                conn.errorStream?.bufferedReader(Charsets.UTF_8)?.use { it.readText() }.orEmpty()
            }
            val json = try {
                GSON.fromJson(text, JsonObject::class.java)
            } catch (_: Exception) {
                null
            }
            if (conn.responseCode !in 200..299) {
                throw GateException(
                    json?.let { errorText(it, "校验被拒绝（HTTP ${conn.responseCode}）") }
                        ?: "校验被拒绝（HTTP ${conn.responseCode}）"
                )
            }
            return json ?: throw GateException("校验服务返回了无法识别的内容")
        } finally {
            conn.disconnect()
        }
    }
}
