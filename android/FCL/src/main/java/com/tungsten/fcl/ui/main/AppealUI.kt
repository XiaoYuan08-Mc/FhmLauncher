package com.tungsten.fcl.ui.main
import android.content.Context
import android.widget.LinearLayout
import com.mio.manager.FhmAppeal
import com.tungsten.fcl.R
import com.tungsten.fcllibrary.component.ui.FCLCommonUI
class AppealUI(context: Context, id: Int) : FCLCommonUI(context, id) {
    override fun onCreate() { super.onCreate(); findViewById<LinearLayout>(R.id.appeal_content).addView(FhmAppeal.createContent(context)) }
    override fun onResume() { super.onResume(); (findViewById<LinearLayout>(R.id.appeal_content).getChildAt(0)?.tag as? Runnable)?.run() }
}
