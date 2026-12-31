package com.mio.minecraft

import android.content.Context
import com.mio.plugin.FFmpegPlugin
import com.tungsten.fcl.game.FCLGameRepository
import com.tungsten.fclcore.mod.LocalModFile
import java.nio.file.Path
import java.util.zip.ZipFile

/**
 * 手机端模组兼容处理：安装完整合包后（或每次启动前）扫描模组，
 * 把只支持电脑端、在安卓上必然报错的模组自动停用（文件重命名为 .jar.disabled），
 * 不再用弹窗拦住玩家启动。
 */
object MobileModCompat {
    /** 已知电脑端专用 / 安卓不可用模组（按 modid 匹配） */
    private val KNOWN_UNSUPPORTED = mapOf(
        "mcef" to "依赖电脑端 Chromium 运行时",
        "valkyrienskies" to "依赖电脑端物理引擎本地库",
        "physicsmod" to "物理引擎本地库不支持当前设备架构",
        "yes_steve_model" to "模型本地库缺少安卓版本",
        "imblocker" to "电脑端输入法拦截",
        "ingameime" to "电脑端输入法组件",
        "inputmethodblocker" to "电脑端输入法拦截",
        "borderlesswindow" to "电脑端窗口管理",
        "flashback" to "依赖电脑端录制环境",
        "ixeris" to "电脑端输入优化组件",
        "axiom" to "依赖电脑端 ImGui 本地库",
        "essential" to "电脑端专用客户端",
    )

    data class Disabled(val name: String, val reason: String, val path: Path)

    /**
     * 扫描并停用不兼容模组，返回本次新停用的清单（已停用的不会再重复处理）。
     */
    fun disableIncompatible(
        context: Context,
        repository: FCLGameRepository,
        versionId: String,
    ): List<Disabled> {
        val result = mutableListOf<Disabled>()
        val manager = try {
            repository.getModManager(versionId)
        } catch (_: Throwable) {
            return result
        }
        val mods = try {
            manager.refreshMods()
            manager.mods
        } catch (_: Throwable) {
            return result
        }

        for (mod in mods) {
            if (!mod.isActive) continue
            val id = mod.id.lowercase()
            var reason = KNOWN_UNSUPPORTED[id]
            if (reason == null && id == "replaymod" && !FFmpegPlugin.isAvailable) {
                reason = "缺少 FFmpeg 插件"
            }
            if (reason == null && runCatching { windowsOnlyNatives(mod.file.toFile()) }.getOrDefault(false)) {
                reason = "只包含电脑端本地库"
            }
            if (reason == null) continue
            try {
                mod.disable()
                mod.setActive(false)
            } catch (_: Throwable) {
                continue
            }
            result += Disabled(mod.name, reason, mod.file)
        }
        if (result.isNotEmpty()) {
            runCatching { manager.refreshMods() }
        }
        return result
    }

    /** 重新启用本次停用的模组 */
    fun enable(list: List<Disabled>) {
        list.forEach { item ->
            runCatching {
                java.nio.file.Files.move(
                    item.path,
                    item.path.resolveSibling(item.path.fileName.toString().removeSuffix(".disabled")),
                    java.nio.file.StandardCopyOption.REPLACE_EXISTING
                )
            }
        }
    }

    /** jar 内只有 Windows 本地库（.dll）而没有 linux/android 的 .so，判定为电脑端专用 */
    private fun windowsOnlyNatives(file: java.io.File): Boolean {
        if (!file.name.endsWith(".jar")) return false
        return ZipFile(file).use { zip ->
            var hasWindows = false
            var hasUnix = false
            for (entry in zip.entries()) {
                val name = entry.name.lowercase()
                if (name.endsWith(".dll")) hasWindows = true
                if (name.endsWith(".so") || name.endsWith(".dylib")) hasUnix = true
            }
            hasWindows && !hasUnix
        }
    }
}
