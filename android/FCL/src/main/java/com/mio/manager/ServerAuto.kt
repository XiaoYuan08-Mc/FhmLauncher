package com.mio.manager

import android.content.Context
import com.google.gson.Gson
import com.google.gson.JsonObject
import com.tungsten.fcl.setting.VersionSetting
import java.net.HttpURLConnection
import java.net.InetAddress
import java.net.Socket
import java.net.URL
import java.util.concurrent.CompletableFuture
import java.util.concurrent.TimeUnit

/**
 * 启动前自动选路并写入服务器地址，让游戏启动后直接进繁花梦。
 *
 * 服务端 /api/config 的 serverAddress 常是 "auto"：此时按 Win 版逻辑探测两条线路，
 * IPv6 直连 mc6.mcfhm.cn:25565 与樱花穿透 frp-day.com:18612，取握手更快的。
 * 地址写进 VersionSetting.serverIp，FCL 会拼 --quickPlayMultiplayer（1.20+）。
 */
object ServerAuto {

    private const val PREFS = "launcher"
    private const val KEY_ADDRESS = "fhm_server_address"
    private const val KEY_ADDRESS_AT = "fhm_server_address_at"
    private const val CONFIG_URL = "https://api.mcfhm.cn/api/config"
    /** 本地联调用：只允许改到本机回环，避免被改到任意第三方地址 */
    private const val KEY_CONFIG_URL = "fhm_config_url"

    private const val IPV6_ADDRESS = "mc6.mcfhm.cn:25565"
    private const val IPV4_ADDRESS = "frp-day.com:18612"

    private const val PROBE_TIMEOUT_MS = 2500
    private const val PROBE_ATTEMPTS = 2
    private const val CACHE_FRESH_MS = 5 * 60 * 1000L
    private const val CONFIG_TTL_MS = 10 * 60 * 1000L

    private val GSON = Gson()

    private val DEFAULT_ENDPOINTS = listOf(
        Endpoint("ipv6", IPV6_ADDRESS, "ipv6"),
        Endpoint("frp", IPV4_ADDRESS, "ipv4")
    )

    @Volatile
    private var cachedConfig: RemoteConfig? = null

    @Volatile
    private var cachedConfigAt = 0L

    /** 服务端下发的地址是否要自动选路（空 / auto / 旧的 mcfhm.cn） */
    private fun isAuto(address: String?): Boolean {
        val value = address?.trim().orEmpty()
        return value.isEmpty() ||
            value.equals("auto", true) ||
            value.equals("mcfhm.cn", true) ||
            value.equals("mcfhm.cn:25565", true)
    }

    @JvmStatic
    fun apply(context: Context, setting: VersionSetting) {
        val current = setting.serverIp
        val prefs = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
        val last = prefs.getString(KEY_ADDRESS, null)
        val lastAt = prefs.getLong(KEY_ADDRESS_AT, 0L)
        val fresh = !last.isNullOrBlank() && System.currentTimeMillis() - lastAt < CACHE_FRESH_MS

        // 快路径：刚测过的地址直接用，别在启动路径上等着请求配置（最坏原来要等 6s+8s）
        if (fresh) {
            if (last != current) setting.serverIp = last
            return
        }

        val cfg = config(context)
        // 服务端明确给了具体地址、且没有候选线路要挑：直接用，不必测速
        val direct = if (!isAuto(cfg.address)) cfg.address!!.trim() else null
        val address = when {
            // 服务端说的地址优先于本地缓存：换服后缓存还指着上一条会连不上
            direct != null && cfg.endpoints.isEmpty() -> direct
            else -> pick(context, cfg)
        }
        // 以前只要本地已有具体地址就直接 return，服务端换地址后永远不生效
        if (address.isNotBlank() && address != current) {
            setting.serverIp = address
        }
    }

    /** 把 host:port 拆开，支持 [IPv6]:port。 */
    private fun splitAddress(address: String): Pair<String, Int> {
        val text = address.trim()
        if (text.startsWith("[")) {
            val end = text.indexOf(']')
            if (end > 0) {
                val host = text.substring(1, end)
                val port = if (end + 1 < text.length && text[end + 1] == ':')
                    text.substring(end + 2).toIntOrNull() ?: 25565 else 25565
                return host to port
            }
        }
        val idx = text.lastIndexOf(':')
        if (idx > 0) {
            val port = text.substring(idx + 1).toIntOrNull()
            if (port != null) return text.substring(0, idx) to port
        }
        return text to 25565
    }

    private fun pick(context: Context, cfg: RemoteConfig): String {
        if (!isAuto(cfg.address)) return cfg.address!!.trim()

        val endpoints = cfg.endpoints.ifEmpty { DEFAULT_ENDPOINTS }
        val results = endpoints.map { ep ->
            val (host, port) = splitAddress(ep.address)
            val ipv6 = when (ep.family.lowercase()) {
                "ipv6" -> true
                "ipv4" -> false
                else -> null
            }
            ep to probeAsync(host, port, ipv6)
        }
        val alive = results.mapNotNull { (ep, future) ->
            val ms = try {
                future.get(PROBE_TIMEOUT_MS.toLong() + 1500, TimeUnit.MILLISECONDS)
            } catch (_: Exception) {
                null
            }
            if (ms == null) null else ep to ms
        }.sortedBy { it.second }

        val chosen = when {
            alive.isEmpty() -> null
            else -> {
                val v6 = alive.firstOrNull { it.first.family == "ipv6" }
                val v4 = alive.firstOrNull { it.first.family != "ipv6" }
                when {
                    v6 != null && v4 != null ->
                        if (v6.second <= v4.second * 1.2 + 15) v6.first else v4.first
                    else -> alive.first().first
                }
            }
        }

        val result = chosen?.address
            // 候选是服务端明确下发的时候，一条都不通就沿用上次地址（可能只是当前网络差），
            // 但不许悄悄换成内置的生产入口，否则自建服会被无声劫持到线上
            ?: context.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
                .getString(KEY_ADDRESS, null)
            ?: if (cfg.endpoints.isEmpty()) IPV4_ADDRESS else ""
        context.getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit()
            .putString(KEY_ADDRESS, result)
            .putLong(KEY_ADDRESS_AT, System.currentTimeMillis())
            .apply()
        return result
    }

    private fun probeAsync(host: String, port: Int, ipv6: Boolean?): CompletableFuture<Long?> {
        return CompletableFuture.supplyAsync {
            val addresses = try {
                InetAddress.getAllByName(host)
            } catch (_: Exception) {
                return@supplyAsync null
            }
            // 一个域名可能有多条记录，只测第一条时碰上一条坏的会误判整条线路不可用
            val targets = addresses.filter {
                when (ipv6) {
                    true -> it is java.net.Inet6Address
                    false -> it is java.net.Inet4Address
                    else -> true
                }
            }.take(3)
            if (targets.isEmpty()) return@supplyAsync null

            var best = Long.MAX_VALUE
            for (target in targets) {
                val ms = probeAddress(target, port) ?: continue
                if (ms < best) best = ms
            }
            if (best == Long.MAX_VALUE) null else best
        }
    }

    private fun probeAddress(target: InetAddress, port: Int): Long? {
        var best = Long.MAX_VALUE
        repeat(PROBE_ATTEMPTS) {
            val started = System.nanoTime()
            try {
                Socket().use { socket ->
                    socket.connect(java.net.InetSocketAddress(target, port), PROBE_TIMEOUT_MS)
                }
                val ms = (System.nanoTime() - started) / 1_000_000
                if (ms < best) best = ms
            } catch (_: Exception) {
                // 本次失败，继续下一次
            }
        }
        return if (best == Long.MAX_VALUE) null else best
    }

    private data class Endpoint(val name: String, val address: String, val family: String)

    private data class RemoteConfig(val address: String?, val endpoints: List<Endpoint>)

    private fun config(context: Context): RemoteConfig {
        val now = System.currentTimeMillis()
        cachedConfig?.let { if (now - cachedConfigAt < CONFIG_TTL_MS) return it }
        val fresh = fetchConfig(configUrl(context))
        cachedConfig = fresh
        cachedConfigAt = now
        return fresh
    }

    /** 默认走线上 API；本地联调可通过 launcher 偏好 fhm_config_url 指向本机回环。 */
    private fun configUrl(context: Context): String {
        val override = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
            .getString(KEY_CONFIG_URL, null)?.trim().orEmpty()
        val uri = runCatching { java.net.URI(override) }.getOrNull()
        val local = uri?.host?.trim('[', ']') in setOf("127.0.0.1", "localhost", "::1")
        return if (local && uri?.userInfo == null && uri?.scheme in setOf("http", "https")) override else CONFIG_URL
    }

    private fun fetchConfig(url: String): RemoteConfig {
        return try {
            val conn = URL(url).openConnection() as HttpURLConnection
            conn.instanceFollowRedirects = false
            conn.connectTimeout = 6000
            conn.readTimeout = 8000
            conn.setRequestProperty("User-Agent", "FanhuamengLauncher-Android")
            val body = try {
                conn.inputStream.bufferedReader(Charsets.UTF_8).use { it.readText() }
            } finally {
                conn.disconnect()
            }
            val root = GSON.fromJson(body, JsonObject::class.java)
            val address = root.get("serverAddress")?.takeIf { !it.isJsonNull }?.asString
            val endpoints = root.getAsJsonArray("endpoints")?.mapNotNull { node ->
                val obj = node.takeIf { it.isJsonObject }?.asJsonObject ?: return@mapNotNull null
                val addr = obj.get("address")?.takeIf { !it.isJsonNull }?.asString?.trim().orEmpty()
                if (addr.isEmpty() || !addr.contains(':')) return@mapNotNull null
                Endpoint(
                    obj.get("name")?.takeIf { !it.isJsonNull }?.asString.orEmpty(),
                    addr,
                    obj.get("family")?.takeIf { !it.isJsonNull }?.asString?.lowercase().orEmpty()
                )
            }.orEmpty()
            RemoteConfig(address, endpoints)
        } catch (_: Exception) {
            RemoteConfig(null, emptyList())
        }
    }
}
