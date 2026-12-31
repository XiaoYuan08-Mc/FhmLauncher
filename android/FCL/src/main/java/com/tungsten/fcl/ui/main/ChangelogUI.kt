package com.tungsten.fcl.ui.main

import android.content.Context
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.os.Handler
import android.os.Looper
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.widget.LinearLayout
import android.widget.TextView
import com.tungsten.fcl.R
import com.tungsten.fcllibrary.component.ui.FCLCommonUI

/**
 * 服务器更新日志：拉 api.mcfhm.cn 的 /api/downloads changelog，
 * 按 Win 版 changelog 页时间线渲染（版本 + 日期 + 当前徽标 + 新增/修复/调整 条目）。
 */
class ChangelogUI(context: Context, id: Int) : FCLCommonUI(context, id) {

    private val handler = Handler(Looper.getMainLooper())
    private var loading = false

    override fun onCreate() {
        super.onCreate()
        findViewById<TextView>(R.id.changelog_refresh).setOnClickListener { refresh() }
        refresh()
    }

    override fun onResume() {
        super.onResume()
    }

    fun refresh() {
        if (loading) return
        loading = true
        Thread {
            val data = FhmApi.downloads()
            handler.post {
                loading = false
                render(data?.changelog ?: emptyList())
            }
        }.start()
    }

    private fun render(releases: List<FhmApi.ChangelogRelease>) {
        val list = findViewById<LinearLayout>(R.id.changelog_list)
        val empty = findViewById<TextView>(R.id.changelog_empty)
        list.removeAllViews()
        val valid = releases.filter { !it.version.isNullOrBlank() }
        if (valid.isEmpty()) {
            empty.visibility = View.VISIBLE
            return
        }
        empty.visibility = View.GONE
        valid.forEach { list.addView(buildRelease(it)) }
    }

    private fun dp(value: Int): Int =
        Math.round(value * getContext().resources.displayMetrics.density)

    private fun buildRelease(release: FhmApi.ChangelogRelease): LinearLayout {
        val ctx = getContext()
        val block = LinearLayout(ctx)
        block.orientation = LinearLayout.VERTICAL
        block.setPadding(0, 0, 0, dp(24))

        val head = LinearLayout(ctx)
        head.orientation = LinearLayout.HORIZONTAL
        head.gravity = Gravity.CENTER_VERTICAL
        head.setPadding(0, 0, 0, dp(8))

        val version = TextView(ctx)
        version.text = release.version
        version.setTextSize(TypedValue.COMPLEX_UNIT_SP, 15f)
        version.setTextColor(0xFF1A1A1A.toInt())
        version.typeface = Typeface.create(Typeface.DEFAULT, Typeface.BOLD)
        version.includeFontPadding = false
        head.addView(version)

        val date = TextView(ctx)
        date.text = if (release.date.isNullOrEmpty()) "初始部署" else release.date
        date.setTextSize(TypedValue.COMPLEX_UNIT_SP, 11.5f)
        date.setTextColor(0xFF6F7580.toInt())
        date.includeFontPadding = false
        date.setPadding(dp(10), dp(1), 0, 0)
        head.addView(date)

        if (release.current || (!release.label.isNullOrEmpty() && release.label.contains("当前"))) {
            val badge = TextView(ctx)
            badge.text = "当前"
            badge.setTextSize(TypedValue.COMPLEX_UNIT_SP, 10.5f)
            badge.setTextColor(0xFF1A7F4B.toInt())
            badge.typeface = Typeface.create(Typeface.DEFAULT, Typeface.BOLD)
            badge.includeFontPadding = false
            badge.gravity = Gravity.CENTER
            badge.setPadding(dp(7), dp(2), dp(7), dp(2))
            badge.background = roundedBg(0xFFEAF6EF.toInt(), dp(5))
            val lp = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.WRAP_CONTENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            )
            lp.marginStart = dp(10)
            badge.layoutParams = lp
            head.addView(badge)
        }
        block.addView(head)

        release.items?.forEach { entry ->
            if (!entry.text.isNullOrEmpty()) {
                block.addView(buildEntry(entry))
            }
        }
        return block
    }

    private fun buildEntry(entry: FhmApi.ChangelogItem): LinearLayout {
        val ctx = getContext()
        val row = LinearLayout(ctx)
        row.orientation = LinearLayout.HORIZONTAL
        row.gravity = Gravity.CENTER_VERTICAL
        row.setPadding(0, 0, 0, dp(8))

        val type = entry.type ?: ""
        val tagText: String
        val tagBg: Int
        val tagFg: Int
        when (type) {
            "add" -> {
                tagText = "新增"
                tagBg = 0xFFEAF6EF.toInt()
                tagFg = 0xFF1A7F4B.toInt()
            }
            "fix" -> {
                tagText = "修复"
                tagBg = 0xFFFDF3E6.toInt()
                tagFg = 0xFF9A5A12.toInt()
            }
            else -> {
                tagText = "调整"
                tagBg = 0xFFE9EBF0.toInt()
                tagFg = 0xFF4B5563.toInt()
            }
        }

        val tag = TextView(ctx)
        tag.text = tagText
        tag.setTextSize(TypedValue.COMPLEX_UNIT_SP, 10.5f)
        tag.setTextColor(tagFg)
        tag.typeface = Typeface.create(Typeface.DEFAULT, Typeface.BOLD)
        tag.includeFontPadding = false
        tag.gravity = Gravity.CENTER
        tag.background = roundedBg(tagBg, dp(4))
        tag.layoutParams = LinearLayout.LayoutParams(dp(34), dp(18))
        row.addView(tag)

        val text = TextView(ctx)
        text.text = entry.text
        text.setTextSize(TypedValue.COMPLEX_UNIT_SP, 12.5f)
        text.setTextColor(0xFF4B5563.toInt())
        text.includeFontPadding = false
        text.setLineSpacing(dp(3).toFloat(), 1f)
        val lp = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f)
        lp.marginStart = dp(12)
        text.layoutParams = lp
        row.addView(text)
        return row
    }

    private fun roundedBg(color: Int, radius: Int): GradientDrawable {
        val drawable = GradientDrawable()
        drawable.setColor(color)
        drawable.cornerRadius = radius.toFloat()
        return drawable
    }
}
