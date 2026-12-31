package com.tungsten.fcl.ui.main

import android.content.Context
import android.content.Intent
import android.graphics.Typeface
import android.net.Uri
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.widget.LinearLayout
import android.widget.TextView
import com.tungsten.fcl.R
import com.tungsten.fcl.util.LegalAgreement
import com.tungsten.fclcore.task.Schedulers
import com.tungsten.fclcore.util.Logging
import com.tungsten.fcllibrary.component.dialog.FCLAlertDialog
import com.tungsten.fcllibrary.component.ui.FCLCommonUI
import java.io.IOException
import java.util.logging.Level

/**
 * 关于页：按 Win 版 AboutView.xaml 1:1 复刻。
 * 左列应用图标 + 名称 + 版本 + 三个按钮，右列开源组件清单（行间发丝线）。
 */
class AboutUI(context: Context, id: Int) : FCLCommonUI(context, id) {

    override fun onCreate() {
        super.onCreate()
        findViewById<TextView>(R.id.about_version).text =
            "v" + getContext().getString(R.string.app_version)

        findViewById<TextView>(R.id.about_check_update).setOnClickListener {
            checkUpdate()
        }
        findViewById<TextView>(R.id.about_agreement).setOnClickListener {
            showLegalDocument()
        }

        val rows = findViewById<LinearLayout>(R.id.about_rows)
        rows.removeAllViews()
        COMPONENTS.forEach { (name, value) -> rows.addView(buildRow(name, value)) }
    }

    private fun dp(value: Int): Int =
        Math.round(value * getContext().resources.displayMetrics.density)

    private fun openUrl(url: String) {
        try {
            getContext().startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(url)))
        } catch (ignored: Exception) {
        }
    }

    /** 走 api.mcfhm.cn 的安卓下发接口做版本检查 */
    private fun checkUpdate() {
        val ctx = getContext()
        val current = ctx.getString(R.string.app_version)
        val hint = findViewById<TextView>(R.id.about_hint)
        hint.text = "正在检查更新…"
        Schedulers.io().execute {
            val info = FhmApi.androidUpdate(current)
            Schedulers.androidUIThread().execute {
                if (info == null) {
                    hint.text = ""
                    alert("检查更新", "无法连接更新服务器，请稍后再试")
                    return@execute
                }
                when {
                    !info.enabled -> {
                        hint.text = ""
                        alert("检查更新", "安卓端下发已关闭")
                    }

                    info.hasUpdate -> {
                        hint.text = "发现新版本 v" + info.latestVersion
                        val notes = info.releaseNotes.takeIf { !it.isNullOrBlank() }
                        val message = buildString {
                            append("新版本 v").append(info.latestVersion)
                            append("（当前 v").append(current).append("）")
                            if (!notes.isNullOrBlank()) append("\n\n").append(notes)
                            if (info.forceUpdate) append("\n\n此版本为强制更新。")
                            if (info.sizeBytes > 0) append("\n\n安装包 ").append(sizeText(info.sizeBytes))
                        }
                        FCLAlertDialog.Builder(ctx).apply {
                            setAlertLevel(FCLAlertDialog.AlertLevel.INFO)
                            setTitle("发现新版本")
                            setMessage(message)
                            setPositiveButton(if (info.available) "前往下载" else null) {
                                if (info.available) openUrl(info.downloadUrl)
                            }
                            create().show()
                        }
                    }

                    info.latestVersion.isNullOrBlank() || !info.available -> {
                        hint.text = "服务端暂未发布安卓版本"
                        alert("检查更新", "服务端还没有配置安卓安装包，请稍后再试")
                    }

                    else -> {
                        hint.text = "已是最新版本"
                        alert("检查更新", "当前已是最新版本 v$current")
                    }
                }
            }
        }
    }

    private fun sizeText(bytes: Long): String =
        if (bytes >= 1024L * 1024) String.format("%.1f MB", bytes / 1024.0 / 1024.0)
        else String.format("%.0f KB", bytes / 1024.0)

    private fun alert(title: String, message: String) {
        FCLAlertDialog.Builder(getContext()).apply {
            setAlertLevel(FCLAlertDialog.AlertLevel.INFO)
            setTitle(title)
            setMessage(message)
            setPositiveButton(null)
            create().show()
        }
    }

    /** 组件行：名称 12.5sp，右侧取值 11.5sp 灰，底部 1dp 发丝线 */
    private fun buildRow(name: String, value: String): LinearLayout {
        val ctx = getContext()
        val wrapper = LinearLayout(ctx)
        wrapper.orientation = LinearLayout.VERTICAL
        wrapper.layoutParams = LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT
        )

        val row = LinearLayout(ctx)
        row.orientation = LinearLayout.HORIZONTAL
        row.gravity = Gravity.CENTER_VERTICAL
        row.setPadding(0, dp(12), 0, dp(12))

        val label = TextView(ctx)
        label.text = name
        label.setTextSize(TypedValue.COMPLEX_UNIT_SP, 12.5f)
        label.setTextColor(0xFF1A1A1A.toInt())
        label.includeFontPadding = false
        row.addView(label)

        val spacer = View(ctx)
        row.addView(spacer, LinearLayout.LayoutParams(0, 1, 1f))

        val valueView = TextView(ctx)
        valueView.text = value
        valueView.setTextSize(TypedValue.COMPLEX_UNIT_SP, 11.5f)
        valueView.setTextColor(0xFF9CA3AF.toInt())
        valueView.includeFontPadding = false
        valueView.gravity = Gravity.END
        valueView.maxLines = 1
        valueView.ellipsize = android.text.TextUtils.TruncateAt.END
        val lp = LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT
        )
        lp.marginStart = dp(16)
        row.addView(valueView, lp)

        wrapper.addView(row)

        val line = View(ctx)
        line.setBackgroundColor(0xFFEEF0F4.toInt())
        wrapper.addView(line, LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.MATCH_PARENT, dp(1)
        ))
        return wrapper
    }

    private fun showLegalDocument() {
        val ctx = getContext()
        Schedulers.io().execute {
            val text = try {
                LegalAgreement.load(ctx, LegalAgreement.Document.EULA)
            } catch (e: IOException) {
                Logging.LOG.log(Level.WARNING, "Failed to load EULA", e)
                ctx.getString(R.string.legal_load_failed)
            }
            Schedulers.androidUIThread().execute {
                FCLAlertDialog.Builder(ctx).apply {
                    setAlertLevel(FCLAlertDialog.AlertLevel.INFO)
                    setTitle(ctx.getString(LegalAgreement.Document.EULA.titleRes))
                    setMessage(text)
                    useAutoLink()
                    setPositiveButton(null)
                    create().show()
                }
            }
        }
    }

    companion object {
        /** 对齐 Win 版 AboutView 的组件清单（首两行换成 Android 端实际依赖） */
        private val COMPONENTS = listOf(
            "Android / OpenJDK 17 运行时" to "Android 15 · arm64-v8a",
            "JSON 解析" to "Gson",
            "版本清单与下载" to "launchermeta.mojang.com · BMCLAPI 镜像",
            "Fabric 装配" to "meta.fabricmc.net",
            "更新日志" to "服务端下发 · 本地兜底",
            "文档中心" to "docx.mcfhm.cn"
        )
    }
}
