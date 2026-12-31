package com.tungsten.fcl.ui.main;

import android.app.Activity;
import android.app.Dialog;
import android.content.Context;
import android.content.Intent;
import android.graphics.Color;
import android.graphics.drawable.ColorDrawable;
import android.graphics.drawable.GradientDrawable;
import android.net.Uri;
import android.text.TextUtils;
import android.view.LayoutInflater;
import android.view.View;
import android.view.ViewGroup;
import android.view.Window;
import android.widget.ScrollView;
import android.widget.TextView;

import com.tungsten.fcl.R;

import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.Locale;
import java.util.TimeZone;

/**
 * 服务端下发的公告弹窗，按 Win AnnouncementWindow.xaml 1:1 复刻：
 * 级别徽章 + 标题 + 元信息 + 正文卡片 + 链接面板 + 底部提示与确认。
 *
 * <p>去重不在本类处理，{@link MainUI} 按与 Win 相同的 SHA256 指纹判断是否已经确认过。</p>
 */
final class AnnouncementDialog {

    private static final int COLOR_TEXT = 0xFF1A1A1A;
    private static final int COLOR_TEXT2 = 0xFF4B5563;
    private static final int COLOR_TEXT3 = 0xFF6F7580;
    private static final int COLOR_PRIMARY = 0xFF5E6AD2;
    private static final int COLOR_PRIMARY_SOFT = 0xFFEEF0FB;
    private static final int COLOR_URGENT = 0xFFD93B3B;
    private static final int COLOR_URGENT_SOFT = 0xFFFDEDEC;
    private static final int COLOR_ORANGE = 0xFF9A5A12;
    private static final int COLOR_ORANGE_SOFT = 0xFFFDF3E6;

    private AnnouncementDialog() {
    }

    static void show(Activity activity, FhmApi.Announcement announcement, Runnable onDismiss) {
        if (activity == null || activity.isFinishing() || announcement == null) {
            return;
        }
        View content = LayoutInflater.from(activity).inflate(R.layout.dialog_fhm_announcement, null);

        TextView badge = content.findViewById(R.id.fhm_dialog_badge);
        TextView title = content.findViewById(R.id.fhm_dialog_title);
        TextView close = content.findViewById(R.id.fhm_dialog_close);
        TextView meta = content.findViewById(R.id.fhm_dialog_meta);
        ScrollView bodyScroll = content.findViewById(R.id.fhm_dialog_body_scroll);
        TextView body = content.findViewById(R.id.fhm_dialog_body);
        View linkPanel = content.findViewById(R.id.fhm_dialog_link_panel);
        TextView linkUrlView = content.findViewById(R.id.fhm_dialog_link_url);
        TextView linkButton = content.findViewById(R.id.fhm_dialog_link);
        TextView footer = content.findViewById(R.id.fhm_dialog_footer);
        TextView ok = content.findViewById(R.id.fhm_dialog_ok);

        String level = announcement.level == null ? "" : announcement.level.trim().toLowerCase(Locale.ROOT);
        boolean urgent = "urgent".equals(level);
        boolean warning = "warning".equals(level);

        // 级别徽章：紧急 / 重要 / 公告，与 Win 的 LevelBadge 同色同文案
        String badgeText = urgent ? "紧急" : (warning ? "重要" : "公告");
        int badgeFg = urgent ? COLOR_URGENT : (warning ? COLOR_ORANGE : COLOR_PRIMARY);
        int badgeBg = urgent ? COLOR_URGENT_SOFT : (warning ? COLOR_ORANGE_SOFT : COLOR_PRIMARY_SOFT);
        badge.setText(badgeText);
        badge.setTextColor(badgeFg);
        GradientDrawable badgeShape = new GradientDrawable();
        badgeShape.setShape(GradientDrawable.RECTANGLE);
        badgeShape.setCornerRadius(dp(activity, 8));
        badgeShape.setColor(badgeBg);
        badge.setBackground(badgeShape);

        String titleText = announcement.title == null ? "" : announcement.title.trim();
        title.setText(titleText.isEmpty() ? "服务器公告" : titleText);
        title.setTextColor(COLOR_TEXT);

        meta.setText(formatMeta(announcement.updatedAt));

        String bodyText = announcement.body == null ? "" : announcement.body;
        body.setText(bodyText.trim().isEmpty() ? "（公告内容为空）" : bodyText);
        body.setTextColor(COLOR_TEXT2);

        footer.setText(urgent ? "请阅读后点击「我知道了」继续" : "关闭后可在主页公告栏再次查看");
        footer.setTextColor(COLOR_TEXT3);

        String url = announcement.linkUrl == null ? "" : announcement.linkUrl.trim();
        if (url.isEmpty()) {
            linkPanel.setVisibility(View.GONE);
        } else {
            linkPanel.setVisibility(View.VISIBLE);
            linkUrlView.setText(url);
            String label = announcement.linkText == null ? "" : announcement.linkText.trim();
            linkButton.setText(label.isEmpty() ? "查看详情" : label);
        }

        Dialog dialog = new Dialog(activity);
        dialog.requestWindowFeature(Window.FEATURE_NO_TITLE);
        dialog.setContentView(content);
        Window window = dialog.getWindow();
        if (window != null) {
            window.setBackgroundDrawable(new ColorDrawable(Color.TRANSPARENT));
            window.addFlags(android.view.WindowManager.LayoutParams.FLAG_DIM_BEHIND);
            android.view.WindowManager.LayoutParams params = window.getAttributes();
            params.dimAmount = 0.45f;
            window.setAttributes(params);
        }

        if (!url.isEmpty()) {
            linkButton.setOnClickListener(v -> {
                try {
                    activity.startActivity(new Intent(Intent.ACTION_VIEW, Uri.parse(url)));
                } catch (Exception ignored) {
                }
            });
        }

        Runnable closeDialog = () -> {
            if (dialog.isShowing()) {
                dialog.dismiss();
            }
        };
        ok.setOnClickListener(v -> closeDialog.run());
        close.setOnClickListener(v -> closeDialog.run());
        dialog.setOnDismissListener(d -> {
            if (onDismiss != null) {
                onDismiss.run();
            }
        });
        dialog.show();

        if (window != null) {
            int screenWidth = activity.getResources().getDisplayMetrics().widthPixels;
            int width = Math.min(screenWidth - dp(activity, 32), dp(activity, 430));
            window.setLayout(width, ViewGroup.LayoutParams.WRAP_CONTENT);

            // 正文超过屏幕四成高度时改为内部滚动，避免长公告把按钮顶出屏幕。
            int screenHeight = activity.getResources().getDisplayMetrics().heightPixels;
            int maxBody = Math.round(screenHeight * 0.42f);
            bodyScroll.post(() -> {
                if (body.getHeight() + dp(activity, 32) > maxBody) {
                    ViewGroup.LayoutParams lp = bodyScroll.getLayoutParams();
                    lp.height = maxBody;
                    bodyScroll.setLayoutParams(lp);
                }
            });
        }
    }

    /** 与 Win 的 FormatMeta 一致：发布于 2026-12-01 00:42；解析不出来退回通用文案。 */
    private static String formatMeta(String iso) {
        if (TextUtils.isEmpty(iso)) {
            return "来自繁花梦服务器";
        }
        String value = iso.trim();
        String[] patterns = {
                "yyyy-MM-dd'T'HH:mm:ss.SSSXXX",
                "yyyy-MM-dd'T'HH:mm:ssXXX",
                "yyyy-MM-dd'T'HH:mm:ss.SSS'Z'",
                "yyyy-MM-dd'T'HH:mm:ss'Z'",
                "yyyy-MM-dd'T'HH:mm:ss",
                "yyyy-MM-dd HH:mm:ss",
                "yyyy-MM-dd"
        };
        for (String pattern : patterns) {
            try {
                SimpleDateFormat parser = new SimpleDateFormat(pattern, Locale.US);
                if (pattern.endsWith("'Z'")) {
                    parser.setTimeZone(TimeZone.getTimeZone("UTC"));
                }
                parser.setLenient(false);
                Date date = parser.parse(value);
                if (date != null) {
                    return "发布于 " + new SimpleDateFormat("yyyy-MM-dd HH:mm", Locale.CHINA).format(date);
                }
            } catch (Exception ignored) {
            }
        }
        return "来自繁花梦服务器";
    }

    private static int dp(Context context, int value) {
        return Math.round(value * context.getResources().getDisplayMetrics().density);
    }
}
