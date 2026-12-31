package com.mio.manager

import android.content.Context
import android.content.res.ColorStateList
import android.graphics.Color
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.text.InputFilter
import android.text.InputType
import android.view.View
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.TextView
import com.tungsten.fcl.setting.Accounts
import com.tungsten.fclcore.auth.microsoft.MicrosoftAccount
import kotlinx.coroutines.*

object FhmAppeal {
    @JvmStatic fun show(context: Context) { com.tungsten.fcl.ui.UIManager.instance.let { it.switchUI(it.appealUI) } }
    @JvmStatic fun createContent(context: Context): View {
        fun dp(value: Int) = (value * context.resources.displayMetrics.density).toInt()
        var scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
        var generation = 0
        var busy = false
        var pending = false
        fun identity(): String = runCatching { Accounts.getSelectedAccount()?.uuid?.toString().orEmpty() }.getOrDefault("")
        var owner = identity()
        val panel = LinearLayout(context).apply { orientation = LinearLayout.VERTICAL; setPadding(dp(24), dp(24), dp(24), dp(32)); setBackgroundColor(Color.WHITE) }
        fun label(text: String, size: Float = 14f) = TextView(context).apply { this.text = text; textSize = size; setTextColor(0xFF1A1A1A.toInt()); setPadding(0, dp(5), 0, dp(8)); panel.addView(this) }
        label("作弊封禁申诉", 25f).setTypeface(null, Typeface.BOLD)
        label("使用当前 Microsoft 正版账户提交并查看处理进度。可填写证据链接，请勿填写密码或令牌。")
        val accountText = label("")
        fun field(hintText: String, max: Int) = EditText(context).apply {
            hint = hintText; filters = arrayOf(InputFilter.LengthFilter(max)); setTextColor(0xFF1A1A1A.toInt()); setHintTextColor(0xFF656C78.toInt()); textSize = 15f
            setPadding(dp(12), dp(10), dp(12), dp(10))
            background = GradientDrawable().apply { setColor(0xFFF5F7FA.toInt()); cornerRadius = dp(8).toFloat(); setStroke(dp(1),0xFFE0E4EB.toInt()) }
            panel.addView(this, LinearLayout.LayoutParams(-1,-2).apply { bottomMargin = dp(12) })
        }
        val contact = field("联系方式（邮箱或 QQ，2–120 字）",120).apply { setSingleLine(true) }
        val message = field("申诉说明（10–2000 字）",2000).apply { inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_MULTI_LINE; minLines = 4; gravity = android.view.Gravity.TOP }
        val submit = Button(context).apply { text = "提交申诉"; setTextColor(Color.WHITE); backgroundTintList = ColorStateList.valueOf(0xFF5E6AD2.toInt()); minHeight = dp(48) }
        val refresh = Button(context).apply { text = "刷新处理进度"; setTextColor(0xFF4B56BA.toInt()); backgroundTintList = ColorStateList.valueOf(0xFFEEF0FB.toInt()); minHeight = dp(48) }
        panel.addView(submit); panel.addView(refresh)
        val status = label("").apply { accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE }
        label("我的申诉",18f).setTypeface(null,Typeface.BOLD)
        val history = label("登录后可查询自己的申诉记录。").apply { setTextIsSelectable(true) }
        fun available() {
            val signedIn = runCatching { Accounts.getSelectedAccount() is MicrosoftAccount }.getOrDefault(false)
            submit.isEnabled = signedIn && !busy && !pending; refresh.isEnabled = signedIn && !busy
            contact.isEnabled = signedIn && !busy && !pending; message.isEnabled = signedIn && !busy && !pending
            submit.text = if (pending) "已有待处理申诉" else if (busy) "正在处理…" else "提交申诉"
            accountText.text = if (signedIn) "当前账户 · ${Accounts.getSelectedAccount()?.character.orEmpty()}" else "请先到个人主页登录 Microsoft 正版账户。"
        }
        fun syncOwner() {
            val next = identity()
            if (next != owner) {
                generation++; scope.cancel(); scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
                owner = next; busy = false; pending = false; contact.setText(""); message.setText(""); history.text = ""; status.text = ""
            }
            available()
        }
        panel.tag = Runnable { syncOwner() }
        panel.addOnAttachStateChangeListener(object : View.OnAttachStateChangeListener {
            override fun onViewAttachedToWindow(view: View) { if (scope.coroutineContext[Job]?.isActive != true) scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate); syncOwner() }
            override fun onViewDetachedFromWindow(view: View) { generation++; scope.cancel(); busy = false }
        })
        fun request(send: Boolean) {
            syncOwner(); if (busy || owner.isEmpty() || (send && pending)) return
            val contactValue = contact.text.toString().trim(); val messageValue = message.text.toString().trim()
            if (send && (contactValue.length < 2 || messageValue.length < 10)) { status.text = "请填写联系方式和至少 10 字的申诉说明。"; return }
            val version = generation; val expected = owner
            busy = true; available(); status.text = if (send) "正在提交…" else "正在查询…"
            scope.launch {
                try {
                    val result = withTimeout(45000) {
                        val auth = withContext(Dispatchers.IO) { val account = Accounts.getSelectedAccount(); if (account !is MicrosoftAccount) throw IllegalStateException("请先登录 Microsoft 正版账户"); account.logIn() }
                        FhmGate.appeal(auth,if (send) "submit" else "list",contactValue,messageValue)
                    }
                    if (generation != version || identity() != expected) { syncOwner(); return@launch }
                    if (send) {
                        pending = true; status.text = "提交成功，编号：${result.get("id").asString}。请刷新进度查看回复。"; history.text = "待审核 · ${result.get("id").asString}\n$messageValue\n等待管理员回复"; message.setText("")
                    } else {
                        val rows = result.getAsJsonArray("appeals"); pending = rows?.any { it.asJsonObject.get("status")?.asString in setOf("open","reviewing") } == true
                        history.text = if (rows == null || rows.size() == 0) "暂无申诉记录。" else rows.joinToString("\n\n") {
                            val item = it.asJsonObject
                            val state = when (item.get("status")?.asString) { "open" -> "待审核"; "reviewing" -> "审核中"; "accepted" -> "申诉通过，处罚处理以服务器实际状态为准"; "rejected" -> "申诉驳回"; else -> "处理中" }
                            "$state · ${item.get("id").asString}\n${item.get("at")?.asString.orEmpty()}\n${item.get("message").asString}\n管理员回复：${item.get("reply")?.asString.orEmpty().ifBlank { "等待回复" }}"
                        }; status.text = "处理进度已更新。"
                    }
                } catch (error: CancellationException) { if (generation == version) status.text = "请求取消或超时，内容已保留。结果不确定时请先刷新进度。" }
                catch (error: Exception) { if (generation == version && identity() == expected) status.text = error.message ?: "操作失败，请稍后重试。" }
                finally { if (generation == version) { busy = false; available() } }
            }
        }
        submit.setOnClickListener { request(true) }; refresh.setOnClickListener { request(false) }; available()
        return panel
    }
}
