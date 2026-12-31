package com.mio.manager

import android.content.Context
import com.mio.data.Renderer
import com.tungsten.fcl.setting.VersionSetting
import com.tungsten.fclcore.util.versioning.GameVersionNumber

/**
 * 启动前自动匹配渲染器：
 * 按游戏版本与设备能力给出候选顺序，优先使用当前设备上验证可用的渲染器；
 * 记录启动失败的渲染器，下次启动自动跳过。
 */
object RendererAuto {
    private const val PREF = "launcher"
    private const val KEY_FAILURES = "fhm_renderer_failures"
    private const val KEY_CHOICE_PREFIX = "fhm_renderer_choice_"
    private const val KEY_LAST_VERSION = "fhm_last_version"
    private const val KEY_LAST_RENDERER = "fhm_last_renderer"
    private const val KEY_LAST_GAME_VERSION = "fhm_last_game_version"

    private val FATAL_GRAPHICS_MARKERS = arrayOf(
        "No supported graphics backend was found",
        "glGetError mismatch",
        "vkGetInstanceProcAddr mismatch",
        "Failed to create backend OpenGL",
        "Failed to create backend Vulkan",
    )

    fun isNewVersioning(gameVersion: String): Boolean =
        gameVersion.isNotEmpty() && GameVersionNumber.compare(gameVersion, "26") >= 0

    fun isModern(gameVersion: String): Boolean =
        gameVersion.isNotEmpty() && GameVersionNumber.compare(gameVersion, "1.17") >= 0

    /** 设备是否具备 Vulkan（Zink 依赖） */
    fun hasVulkan(context: Context): Boolean = try {
        context.packageManager.hasSystemFeature("android.hardware.vulkan.version")
    } catch (_: Throwable) {
        false
    }

    /** 候选渲染器顺序（已剔除本机不支持项） */
    fun candidates(context: Context, gameVersion: String): List<String> {
        val list = mutableListOf<String>()
        when {
            // 26.x 起 Minecraft 走新的图形后端，实测只有 MobileGlues 能正常初始化
            isNewVersioning(gameVersion) -> {
                list += Renderer.ID_MOBILEGLUES
                list += Renderer.ID_ZINK
                list += Renderer.ID_NGGL4ES
                list += Renderer.ID_GL4ES
            }

            isModern(gameVersion) -> {
                list += Renderer.ID_MOBILEGLUES
                list += Renderer.ID_ZINK
                list += Renderer.ID_NGGL4ES
                list += Renderer.ID_GL4ES
            }

            else -> {
                list += Renderer.ID_GL4ES
                list += Renderer.ID_MOBILEGLUES
                list += Renderer.ID_NGGL4ES
            }
        }
        if (!hasVulkan(context)) {
            list.remove(Renderer.ID_ZINK)
        }
        return list
    }

    private fun failureKey(versionId: String, rendererId: String) = "$versionId|$rendererId"

    private fun failures(context: Context): Set<String> =
        context.getSharedPreferences(PREF, Context.MODE_PRIVATE)
            .getString(KEY_FAILURES, "")
            ?.split('\n')
            ?.filter { it.isNotBlank() }
            ?.toSet()
            ?: emptySet()

    fun recordFailure(context: Context, versionId: String, rendererId: String) {
        val set = failures(context).toMutableSet()
        set += failureKey(versionId, rendererId)
        context.getSharedPreferences(PREF, Context.MODE_PRIVATE).edit()
            .putString(KEY_FAILURES, set.joinToString("\n"))
            .apply()
    }

    /** 日志里是否出现图形后端初始化失败 */
    @JvmStatic
    fun isFatalGraphicsLog(log: String): Boolean =
        FATAL_GRAPHICS_MARKERS.any { log.contains(it) }

    /**
     * 游戏内检测到图形初始化失败时调用：记下失败渲染器，
     * 返回下次启动会自动改用哪个渲染器（无可切换项时返回 null）。
     */
    @JvmStatic
    fun onGraphicsFailure(context: Context): String? {
        val prefs = context.getSharedPreferences(PREF, Context.MODE_PRIVATE)
        val versionId = prefs.getString(KEY_LAST_VERSION, null) ?: return null
        val rendererId = prefs.getString(KEY_LAST_RENDERER, null) ?: return null
        if (rendererId.isEmpty()) return null
        recordFailure(context, versionId, rendererId)
        val failed = failures(context)
        val gameVersion = prefs.getString(KEY_LAST_GAME_VERSION, "") ?: ""
        val nextId = candidates(context, gameVersion)
            .firstOrNull { !failed.contains(failureKey(versionId, it)) }
            ?: return null
        return RendererManager.getRenderer(nextId).name
    }

    /**
     * 解析并写入本次启动使用的渲染器。
     * 用户手动选过且未失败的渲染器保持不动；否则按候选顺序自动挑选。
     */
    @JvmStatic
    fun apply(context: Context, versionId: String, gameVersion: String, setting: VersionSetting): String {
        val prefs = context.getSharedPreferences(PREF, Context.MODE_PRIVATE)
        val current = setting.renderer
        val failed = failures(context)
        val failedCurrent = failed.contains(failureKey(versionId, current))
        val savedChoice = prefs.getString(KEY_CHOICE_PREFIX + versionId, null)
        val order = candidates(context, gameVersion).filter {
            !failed.contains(failureKey(versionId, it))
        }.ifEmpty { candidates(context, gameVersion) }

        val pick = when {
            // 用户手动选的非默认渲染器且没失败过：尊重用户选择
            current != Renderer.ID_NGGL4ES && !failedCurrent -> current
            failedCurrent || current == Renderer.ID_NGGL4ES ->
                order.firstOrNull()
                    ?: savedChoice?.takeIf { !failed.contains(failureKey(versionId, it)) }
                    ?: current

            else -> current
        }

        if (pick != current) {
            setting.renderer = pick
        }
        // 渲染器已由这里按设备能力决定，关掉启动前的 Vulkan 手动检测弹窗
        if (!setting.isNotCheckVulkan) {
            setting.isNotCheckVulkan = true
        }
        prefs.edit()
            .putString(KEY_CHOICE_PREFIX + versionId, pick)
            .putString(KEY_LAST_VERSION, versionId)
            .putString(KEY_LAST_RENDERER, pick)
            .putString(KEY_LAST_GAME_VERSION, gameVersion)
            .apply()
        return RendererManager.getRenderer(pick).name
    }
}
