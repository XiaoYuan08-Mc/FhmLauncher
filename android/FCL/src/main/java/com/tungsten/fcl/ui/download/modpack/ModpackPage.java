package com.tungsten.fcl.ui.download.modpack;

import android.content.Context;
import android.content.res.ColorStateList;
import android.text.Html;
import android.view.View;
import android.widget.ScrollView;

import com.tungsten.fcl.R;
import com.tungsten.fcl.setting.Profile;
import com.tungsten.fclcore.task.Task;
import com.tungsten.fcllibrary.component.dialog.FCLAlertDialog;
import com.tungsten.fcllibrary.component.theme.ThemeEngine;
import com.tungsten.fcllibrary.component.ui.FCLPage;
import com.tungsten.fcllibrary.component.view.FCLButton;
import com.tungsten.fcllibrary.component.view.FCLEditText;
import com.tungsten.fcllibrary.component.view.FCLLinearLayout;
import com.tungsten.fcllibrary.component.view.FCLProgressBar;
import com.tungsten.fcllibrary.component.view.FCLTextView;

import java.util.regex.Pattern;

public abstract class ModpackPage extends FCLPage implements View.OnClickListener {

    protected final Profile profile;

    protected FCLProgressBar progressBar;
    protected FCLLinearLayout layout;
    protected ScrollView infoLayout;
    protected FCLLinearLayout infoCard;

    protected FCLEditText editText;
    protected FCLTextView name;
    protected FCLTextView version;
    protected FCLTextView author;

    protected FCLButton install;
    protected FCLButton describe;

    public ModpackPage(Context context, int id, int resId, Profile profile) {
        super(context, id, resId);
        this.profile = profile;
    }

    @Override
    public void onCreate() {
        super.onCreate();
        progressBar = findViewById(R.id.progress);
        layout = findViewById(R.id.layout);
        infoLayout = findViewById(R.id.info_layout);
        infoCard = findViewById(R.id.info_card);
        editText = findViewById(R.id.name);
        name = findViewById(R.id.modpack_name);
        version = findViewById(R.id.version);
        author = findViewById(R.id.author);
        install = findViewById(R.id.install);
        describe = findViewById(R.id.describe);
        install.setOnClickListener(this);
        describe.setOnClickListener(this);
        // 繁花梦定制：整合包信息区改白底深字，去掉跟随主题的蓝色 tint
        applyFhmStyle();
        infoLayout.post(this::applyFhmStyle);
        ThemeEngine.getInstance().registerEvent(infoLayout, () -> infoLayout.postDelayed(this::applyFhmStyle, 300));
    }

    /** 白底信息卡 + 深色文字 + 浅底次要按钮；页面重新布局或主题刷新后都会再套一次 */
    private void applyFhmStyle() {
        if (infoLayout == null) return;
        // 白卡只包住内容，信息少时不撑满整页
        if (infoCard != null) {
            infoCard.setBackgroundResource(R.drawable.bg_item_card_full);
            infoCard.setBackgroundTintList(null);
            deepenText(infoCard);
        } else {
            infoLayout.setBackgroundResource(R.drawable.bg_item_card_full);
            infoLayout.setBackgroundTintList(null);
            deepenText(infoLayout);
        }
        describe.setBackgroundResource(R.drawable.bg_button_soft);
        describe.setBackgroundTintList(null);
        describe.setTextColor(0xFF5E6AD2);
        // 作者为空时整行收起，不留空白行
        View authorRow = infoLayout.findViewById(R.id.author_row);
        if (authorRow != null) {
            boolean hasAuthor = author != null && author.getText() != null
                    && !author.getText().toString().trim().isEmpty();
            authorRow.setVisibility(hasAuthor ? View.VISIBLE : View.GONE);
        }
    }

    /** 信息区所有文字统一压成深色，避免 FCL 控件把文字 tint 成白色 */
    private void deepenText(View view) {
        if (view instanceof android.widget.TextView) {
            ((android.widget.TextView) view).setTextColor(0xFF17171A);
        }
        if (view instanceof android.view.ViewGroup) {
            android.view.ViewGroup group = (android.view.ViewGroup) view;
            for (int i = 0; i < group.getChildCount(); i++) {
                deepenText(group.getChildAt(i));
            }
        }
    }



    protected abstract void onInstall();

    protected abstract void onDescribe();

    private static final Pattern HTML_TAG = Pattern.compile("<\\/?[a-zA-Z][a-zA-Z0-9]*(\\s[^>]*)?\\/?>");

    /**
     * 将整合包描述转换为富文本：纯文本中的换行符转为换行标签，HTML 描述按原样解析。
     */
    protected CharSequence formatDescription(String description) {
        if (description == null) {
            return "";
        }
        String text = description.replace("\r\n", "\n").replace('\r', '\n');
        if (HTML_TAG.matcher(text).find()) {
            return Html.fromHtml(text, 0);
        }
        return Html.fromHtml(text.replace("\n", "<br>"), 0);
    }

    @Override
    public void onClick(View v) {
        if (v == install) {
            FCLAlertDialog dialog = new FCLAlertDialog(getContext());
            dialog.setTitle(R.string.modpack_download_warn_title);
            dialog.setMessage(getContext().getString(R.string.modpack_download_warn_msg));
            dialog.setCanceledOnTouchOutside(false);
            dialog.setPositiveButton(getContext().getString(com.tungsten.fcl.R.string.dialog_positive), this::onInstall);
            dialog.setNegativeButton(getContext().getString(com.tungsten.fcl.R.string.dialog_negative), null);
            dialog.show();
        }
        if (v == describe) {
            onDescribe();
        }
    }
}
