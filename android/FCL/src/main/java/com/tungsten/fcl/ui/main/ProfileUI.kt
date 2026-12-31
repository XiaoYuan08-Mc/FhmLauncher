package com.tungsten.fcl.ui.main

import android.content.Context
import android.graphics.Typeface
import android.os.Handler
import android.os.Looper
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import androidx.core.graphics.drawable.RoundedBitmapDrawableFactory
import com.tungsten.fcl.R
import com.tungsten.fcl.game.TexturesLoader
import com.tungsten.fcl.setting.Accounts
import com.tungsten.fclcore.auth.Account
import com.tungsten.fcllibrary.component.ui.FCLCommonUI

/**
 * 个人主页：按 Win 版 ProfileView.xaml 1:1 复刻。
 * 未登录显示「?」头像 + 未登录 + 登录 Microsoft；已登录显示皮肤头像、皮肤正/背面与服务器统计。
 */
class ProfileUI(context: Context, id: Int) : FCLCommonUI(context, id) {

    private val handler = Handler(Looper.getMainLooper())
    private var loading = false
    private var lastUser = ""
    private var lastSkinKey = ""

    override fun onCreate() {
        super.onCreate()
        findViewById<TextView>(R.id.profile_login).setOnClickListener {
            val manager = com.tungsten.fcl.ui.UIManager.instance
            manager.switchUI(manager.accountUI)
        }
        refresh()
    }

    override fun onResume() {
        super.onResume()
        refresh()
    }

    fun refresh() {
        val account: Account? = runCatching { Accounts.getSelectedAccount() }.getOrNull()
        val name = account?.character?.takeIf { it.isNotEmpty() } ?: "未登录"
        val signedIn = account != null && name != "未登录"

        findViewById<TextView>(R.id.profile_name).text = name
        val typeView = findViewById<TextView>(R.id.profile_type)
        if (signedIn) {
            typeView.visibility = View.VISIBLE
            typeView.text = when (account) {
                is com.tungsten.fclcore.auth.microsoft.MicrosoftAccount -> "Microsoft 正版"
                is com.tungsten.fclcore.auth.offline.OfflineAccount -> "离线账户"
                is com.tungsten.fclcore.auth.authlibinjector.AuthlibInjectorAccount -> "外置登录"
                is com.tungsten.fclcore.auth.yggdrasil.YggdrasilAccount -> "外置登录"
                else -> "本地账户"
            }
        } else {
            typeView.visibility = View.GONE
        }

        val login = findViewById<TextView>(R.id.profile_login)
        login.text = if (signedIn) "切换账号" else "登录 Microsoft"
        if (signedIn) {
            login.background = null
            login.setTextColor(0xFF9CA3AF.toInt())
        } else {
            login.setBackgroundResource(R.drawable.bg_fhm_btn_soft)
            login.setTextColor(0xFF5E6AD2.toInt())
        }

        val hint = findViewById<TextView>(R.id.profile_skin_hint)
        val preview = findViewById<LinearLayout>(R.id.profile_skin_preview)
        if (signedIn) {
            hint.visibility = View.GONE
            preview.visibility = View.VISIBLE
        } else {
            hint.visibility = View.VISIBLE
            hint.text = "登录 Microsoft 后可预览皮肤与披风"
            preview.visibility = View.GONE
        }

        loadSkin(if (signedIn) account else null, name)

        if (!signedIn) {
            showSignedOut()
            return
        }
        loadStats(name)
    }

    private fun showSignedOut() {
        val big = findViewById<TextView>(R.id.profile_playtime_big)
        big.text = "—"
        big.setTextSize(TypedValue.COMPLEX_UNIT_SP, 30f)
        big.setTextColor(0xFF9CA3AF.toInt())
        findViewById<TextView>(R.id.profile_playtime_unit).text = "未登录"
        findViewById<TextView>(R.id.profile_week).text = "—"
        findViewById<TextView>(R.id.profile_today).text = "—"
        findViewById<TextView>(R.id.profile_first).text = "—"
        findViewById<View>(R.id.profile_api_dot).setBackgroundResource(R.drawable.bg_fhm_dot_offline)
    }

    private fun loadStats(name: String) {
        if (loading && name == lastUser) return
        lastUser = name
        loading = true
        Thread {
            val player = FhmApi.player(name)
            handler.post {
                loading = false
                applyStats(player)
            }
        }.start()
    }

    private fun applyStats(player: FhmApi.Player?) {
        val big = findViewById<TextView>(R.id.profile_playtime_big)
        val unit = findViewById<TextView>(R.id.profile_playtime_unit)
        val week = findViewById<TextView>(R.id.profile_week)
        val today = findViewById<TextView>(R.id.profile_today)
        val first = findViewById<TextView>(R.id.profile_first)
        val dot = findViewById<View>(R.id.profile_api_dot)

        if (player == null || !(player.ok || player.found)) {
            big.text = "—"
            big.setTextSize(TypedValue.COMPLEX_UNIT_SP, 30f)
            big.setTextColor(0xFF9CA3AF.toInt())
            unit.text = "暂无数据"
            week.text = "暂无"
            today.text = "暂无"
            first.text = "暂无"
            dot.setBackgroundResource(R.drawable.bg_fhm_dot_offline)
            return
        }

        val total = player.playtimeSeconds
        val hours = total / 3600
        val minutes = (total % 3600) / 60
        if (hours > 0) {
            big.text = hours.toString()
            big.setTextSize(TypedValue.COMPLEX_UNIT_SP, 30f)
            big.setTextColor(0xFF1A1A1A.toInt())
            unit.text = " 小时 $minutes 分钟"
        } else {
            big.text = minutes.toString()
            big.setTextSize(TypedValue.COMPLEX_UNIT_SP, 30f)
            big.setTextColor(0xFF1A1A1A.toInt())
            unit.text = " 分钟"
        }
        week.text = shortDuration(player.weekSeconds)
        today.text = shortDuration(player.todaySeconds)
        first.text = firstPlayedText(player.firstPlayed)
        dot.setBackgroundResource(R.drawable.bg_fhm_dot_online)
    }

    private fun shortDuration(seconds: Long): String {
        if (seconds <= 0) return "0 分钟"
        if (seconds < 3600) return "${maxOf(1, seconds / 60)} 分钟"
        val h = seconds / 3600
        val m = (seconds % 3600) / 60
        return if (m > 0) "$h 小时 $m 分" else "$h 小时"
    }

    private fun firstPlayedText(value: String?): String {
        if (value.isNullOrBlank()) return "暂无"
        return runCatching {
            val date = java.time.Instant.parse(value)
                .atZone(java.time.ZoneId.systemDefault()).toLocalDate()
            String.format("%04d-%02d-%02d", date.year, date.monthValue, date.dayOfMonth)
        }.getOrDefault("暂无")
    }

    private fun dp(value: Int): Int =
        (value * getContext().resources.displayMetrics.density).toInt()

    private fun resetAvatar(name: String, signedIn: Boolean) {
        findViewById<ImageView>(R.id.profile_avatar).apply {
            setImageDrawable(null)
            visibility = View.GONE
        }
        findViewById<TextView>(R.id.profile_avatar_text).apply {
            text = if (signedIn && name.isNotEmpty()) name.substring(0, 1).uppercase() else "?"
            visibility = View.VISIBLE
        }
        findViewById<ImageView>(R.id.profile_skin_front).visibility = View.GONE
        findViewById<ImageView>(R.id.profile_skin_back).visibility = View.GONE
        findViewById<View>(R.id.profile_skin_front_placeholder).visibility = View.VISIBLE
        findViewById<View>(R.id.profile_skin_back_placeholder).visibility = View.VISIBLE
    }

    /** 拉取账户皮肤并渲染头像与正/背面；同一账户只加载一次。 */
    private fun loadSkin(account: Account?, name: String) {
        val signedIn = account != null
        val key = if (account == null) "" else account.uuid.toString() + "|" + name
        if (key == lastSkinKey) return
        lastSkinKey = key
        resetAvatar(name, signedIn)
        if (account == null) return

        Thread {
            val skinAndCape = runCatching { TexturesLoader.loadSkinAndCape(account) }.getOrNull()
            val skin = skinAndCape?.skin ?: return@Thread
            val head = SkinPreviewRenderer.renderHead(skin)
            val front = SkinPreviewRenderer.renderBody(skin, true)
            val back = SkinPreviewRenderer.renderBody(skin, false)
            handler.post {
                if (key != lastSkinKey) return@post
                val avatar = findViewById<ImageView>(R.id.profile_avatar)
                val rounded = RoundedBitmapDrawableFactory.create(getContext().resources, head)
                rounded.cornerRadius = dp(14).toFloat()
                rounded.setAntiAlias(false)
                rounded.setFilterBitmap(false)
                avatar.setImageDrawable(rounded)
                avatar.visibility = View.VISIBLE
                findViewById<TextView>(R.id.profile_avatar_text).visibility = View.GONE

                findViewById<ImageView>(R.id.profile_skin_front).apply {
                    setImageBitmap(front)
                    visibility = View.VISIBLE
                }
                findViewById<ImageView>(R.id.profile_skin_back).apply {
                    setImageBitmap(back)
                    visibility = View.VISIBLE
                }
                findViewById<View>(R.id.profile_skin_front_placeholder).visibility = View.GONE
                findViewById<View>(R.id.profile_skin_back_placeholder).visibility = View.GONE
            }
        }.start()
    }
}
