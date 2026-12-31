package com.mio.core

import org.json.JSONArray
import org.json.JSONObject

/**
 * fhm-core 的 Kotlin 包装。
 *
 * 游戏进程仍然是 Java 起的（JVM），这里只做启动器外围：清单解析、下载、
 * 微软登录、Java 探测、参数拼装。和 Windows（P/Invoke）、iOS（静态库）
 * 共用同一套 JSON 契约。
 */
class FhmCoreException(message: String) : Exception(message)

object FhmCore {

    init {
        System.loadLibrary("fhm_core_jni")
    }

    private external fun nativeVersion(): String
    private external fun nativePlanBuild(versionJson: String, outDir: String, storeDir: String): String
    private external fun nativeDownloadRun(planJson: String, concurrency: Int): String
    private external fun nativeDownloadRunWithProgress(planJson: String, concurrency: Int, progress: Any): String
    private external fun nativeAuthBegin(clientId: String): String
    private external fun nativeAuthPoll(clientId: String, deviceCode: String): String
    private external fun nativeAuthLogin(microsoftToken: String): String
    private external fun nativeJavaScan(pathsJson: String): String
    private external fun nativeLaunchArgs(specJson: String): String
    private external fun nativeCheckBan(listJson: String, player: String, now: Long): String
    private external fun nativeFingerprint(announcementJson: String): String

    // ---- 数据类 ----

    data class PlanFile(
        val url: String,
        val path: String,
        val sha1: String,
        val size: Long,
        val label: String,
    )

    data class DownloadReport(
        val downloaded: Int,
        val skipped: Int,
        val bytes: Long,
        val failures: List<Failure>,
    ) {
        data class Failure(val target: String, val error: String)

        val isClean: Boolean get() = failures.isEmpty()
    }

    data class DeviceCode(
        val userCode: String,
        val verificationUri: String,
        val interval: Long,
        val expiresIn: Long,
        val deviceCode: String,
    )

    data class Poll(val status: String, val accessToken: String?)

    data class JavaRuntime(val path: String, val major: Int, val vendor: String)

    data class Ban(val name: String, val reason: String, val until: Long, val appealUrl: String)

    // ---- 对外方法 ----

    fun version(): String = data(nativeVersion()).getString("data")

    fun plan(versionJson: String, outDir: String, storeDir: String): List<PlanFile> =
        data(nativePlanBuild(versionJson, outDir, storeDir))
            .getJSONArray("files")
            .objectList()
            .map { file ->
                PlanFile(
                    url = file.getString("url"),
                    path = file.getString("path"),
                    sha1 = file.getString("sha1"),
                    size = file.getLong("size"),
                    label = file.getString("label"),
                )
            }

    /**
     * 批量下载。[sink] 非空时每个文件完成回调一次（done 为本轮已完成数，
     * total 为计划总数），回调在下载线程上触发，调用方自己切主线程。
     */
    @JvmOverloads
    fun download(
        plan: List<PlanFile>,
        concurrency: Int = 8,
        sink: ProgressSink? = null,
    ): DownloadReport {
        val files = JSONArray()
        plan.forEach { file ->
            files.put(
                JSONObject()
                    .put("url", file.url)
                    .put("path", file.path)
                    .put("sha1", file.sha1)
                    .put("size", file.size)
                    .put("label", file.label)
            )
        }
        val payload = JSONObject().put("files", files).toString()
        val report = if (sink == null) {
            data(nativeDownloadRun(payload, concurrency))
        } else {
            val total = plan.size
            var done = 0
            val raw = RawProgressSink { json ->
                done += 1
                val event = parseProgress(json)
                sink.onProgress(done, total, event?.bytes ?: 0L, event?.size ?: 0L)
            }
            data(nativeDownloadRunWithProgress(payload, concurrency, raw))
        }
        val failures = report.getJSONArray("failures").objectList().map { failure ->
            DownloadReport.Failure(
                target = failure.getString("target"),
                error = failure.getString("error"),
            )
        }
        return DownloadReport(
            downloaded = report.getInt("downloaded"),
            skipped = report.getInt("skipped"),
            bytes = report.getLong("bytes"),
            failures = failures,
        )
    }

    fun authBegin(clientId: String): DeviceCode {
        val code = data(nativeAuthBegin(clientId))
        return DeviceCode(
            userCode = code.getString("user_code"),
            verificationUri = code.getString("verification_uri"),
            interval = code.getLong("interval"),
            expiresIn = code.getLong("expires_in"),
            deviceCode = code.getString("device_code"),
        )
    }

    fun authPoll(clientId: String, deviceCode: String): Poll {
        val poll = data(nativeAuthPoll(clientId, deviceCode))
        return Poll(
            status = poll.getString("status"),
            accessToken = if (poll.has("access_token")) poll.getString("access_token") else null,
        )
    }

    fun authLogin(microsoftToken: String): String =
        data(nativeAuthLogin(microsoftToken)).getString("access_token")

    fun scanJava(candidates: List<String>): List<JavaRuntime> {
        val paths = JSONArray().apply { candidates.forEach { put(it) } }
        return data(nativeJavaScan(paths.toString())).getJSONArray("data").objectList().map { runtime ->
            JavaRuntime(
                path = runtime.getString("path"),
                major = runtime.getInt("major"),
                vendor = runtime.getString("vendor"),
            )
        }
    }

    fun launchArgs(specJson: String): List<String> =
        data(nativeLaunchArgs(specJson)).getJSONArray("args").stringList()

    fun checkBan(listJson: String, player: String, now: Long): Ban? {
        val root = JSONObject(nativeCheckBan(listJson, player, now))
        if (!root.optBoolean("ok")) {
            throw FhmCoreException(root.optString("message", "fhm-core 调用失败"))
        }
        if (root.isNull("data")) return null
        val ban = root.getJSONObject("data")
        return Ban(
            name = ban.getString("name"),
            reason = ban.getString("reason"),
            until = ban.getLong("until"),
            appealUrl = ban.getString("appealUrl"),
        )
    }

    fun fingerprint(announcementJson: String): String =
        data(nativeFingerprint(announcementJson)).getString("data")

    // ---- 进度 ----

    fun interface ProgressSink {
        fun onProgress(done: Int, total: Int, bytes: Long, size: Long)
    }

    data class ProgressEvent(val label: String, val path: String, val bytes: Long, val size: Long)

    private fun parseProgress(json: String): ProgressEvent? = try {
        val node = JSONObject(json)
        ProgressEvent(
            label = node.optString("label"),
            path = node.optString("path"),
            bytes = node.optLong("bytes"),
            size = node.optLong("size"),
        )
    } catch (_: Exception) {
        null
    }

    /** JNI 回调载体：native 侧按名字找 `onProgress(String)`。 */
    private class RawProgressSink(private val handler: (String) -> Unit) {
        @Suppress("unused")
        fun onProgress(json: String) = handler(json)
    }

    // ---- JSON 契约 ----

    private fun JSONArray.objectList(): List<JSONObject> =
        List(length()) { getJSONObject(it) }

    private fun JSONArray.stringList(): List<String> =
        List(length()) { getString(it) }

    private fun data(raw: String): JSONObject {
        val root = JSONObject(raw)
        if (!root.optBoolean("ok")) {
            throw FhmCoreException(root.optString("message", "fhm-core 调用失败"))
        }
        return root.getJSONObject("data")
    }
}

/**
 * 安全探测：`FhmCore` 的 init 里 loadLibrary 失败会抛 UnsatisfiedLinkError，
 * 直接访问会变成 NoClassDefFoundError。调用方先问这里，再决定要不要用。
 */
object FhmCoreAvailability {
    val available: Boolean by lazy {
        try {
            FhmCore.version().isNotEmpty()
        } catch (_: Throwable) {
            false
        }
    }
}
