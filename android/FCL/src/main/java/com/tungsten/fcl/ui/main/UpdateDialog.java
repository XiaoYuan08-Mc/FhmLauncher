package com.tungsten.fcl.ui.main;

import android.app.Activity;
import android.app.AlertDialog;
import android.app.Dialog;
import android.content.Context;
import android.content.Intent;
import android.graphics.Color;
import android.graphics.drawable.ColorDrawable;
import android.net.Uri;
import android.text.TextUtils;
import android.view.LayoutInflater;
import android.view.View;
import android.view.ViewGroup;
import android.view.Window;
import android.widget.ScrollView;
import android.widget.TextView;

import androidx.appcompat.app.AppCompatDialog;
import androidx.core.content.FileProvider;

import com.tungsten.fcl.R;
import com.tungsten.fcl.ui.TaskDialog;
import com.tungsten.fcl.util.TaskCancellationAction;
import com.tungsten.fclauncher.utils.FCLPath;
import com.tungsten.fclcore.task.FileDownloadTask;
import com.tungsten.fclcore.task.Schedulers;
import com.tungsten.fclcore.task.Task;
import com.tungsten.fclcore.task.TaskExecutor;
import com.tungsten.fclcore.util.io.NetworkUtils;

import java.io.File;
import java.io.FileInputStream;
import java.security.MessageDigest;
import java.util.Locale;
import java.util.concurrent.CancellationException;

/**
 * 启动器更新提示，与 Win UpdateWindow、iOS NCLRUpdateGate 同语义：
 * 有新版本就提示，低于 minVersion 时不允许「稍后」。
 */
final class UpdateDialog {

    private UpdateDialog() {
    }

    static void show(Activity activity, FhmApi.AndroidUpdate update, String currentVersion) {
        if (activity == null || activity.isFinishing() || update == null) {
            return;
        }
        String latest = update.latestVersion == null ? "" : update.latestVersion.trim();
        String download = update.downloadUrl == null ? "" : update.downloadUrl.trim();
        boolean forced = update.belowMinimum || update.forceUpdate;
        if (latest.isEmpty() || download.isEmpty()) {
            if (forced) {
                blocked(activity, "更新配置不完整", "服务器要求更新，但没有下发可用的下载地址。请稍后重试或联系服主。", true);
            }
            return;
        }
        if (!download.startsWith("https://")) {
            blocked(activity, "更新地址不安全", "更新包地址不是 HTTPS，已拒绝下载。", true);
            return;
        }

        View content = LayoutInflater.from(activity).inflate(R.layout.dialog_fhm_update, null);
        TextView title = content.findViewById(R.id.fhm_update_title);
        TextView meta = content.findViewById(R.id.fhm_update_meta);
        ScrollView scroll = content.findViewById(R.id.fhm_update_scroll);
        TextView notes = content.findViewById(R.id.fhm_update_notes);
        TextView later = content.findViewById(R.id.fhm_update_later);
        TextView now = content.findViewById(R.id.fhm_update_now);

        title.setText("发现新版本 v" + latest);
        String current = TextUtils.isEmpty(currentVersion) ? "未知" : currentVersion;
        meta.setText(forced
                ? "当前 v" + current + " 低于最低支持版本，需要更新后才能继续使用"
                : "当前 v" + current + "，建议更新到最新版");

        String releaseNotes = update.releaseNotes == null ? "" : update.releaseNotes.trim();
        notes.setText(releaseNotes.isEmpty() ? "本次更新包含体验优化与问题修复。" : releaseNotes);
        notes.setTextColor(0xFF4B5563);

        Dialog dialog = new Dialog(activity, android.R.style.Theme_Translucent_NoTitleBar);
        dialog.requestWindowFeature(Window.FEATURE_NO_TITLE);
        dialog.setContentView(content);
        dialog.setCanceledOnTouchOutside(!forced);
        dialog.setCancelable(!forced);

        Window window = dialog.getWindow();
        if (window != null) {
            window.setBackgroundDrawable(new ColorDrawable(Color.TRANSPARENT));
            window.addFlags(android.view.WindowManager.LayoutParams.FLAG_DIM_BEHIND);
            android.view.WindowManager.LayoutParams params = window.getAttributes();
            params.dimAmount = 0.45f;
            window.setAttributes(params);
        }

        now.setOnClickListener(v -> beginDownload(activity, dialog, update, download));
        if (forced) {
            later.setVisibility(View.GONE);
        } else {
            later.setOnClickListener(v -> {
                if (dialog.isShowing()) {
                    dialog.dismiss();
                }
            });
        }

        dialog.show();
        if (window != null) {
            int screenWidth = activity.getResources().getDisplayMetrics().widthPixels;
            window.setLayout(Math.min(screenWidth - dp(activity, 32), dp(activity, 430)),
                    ViewGroup.LayoutParams.WRAP_CONTENT);

            int maxBody = Math.round(activity.getResources().getDisplayMetrics().heightPixels * 0.42f);
            scroll.post(() -> {
                if (notes.getHeight() + dp(activity, 32) > maxBody) {
                    ViewGroup.LayoutParams lp = scroll.getLayoutParams();
                    lp.height = maxBody;
                    scroll.setLayoutParams(lp);
                }
            });
        }
    }

    private static void beginDownload(Activity activity, Dialog updateDialog, FhmApi.AndroidUpdate update, String url) {
        if (updateDialog.isShowing()) updateDialog.dismiss();
        File apk = new File(FCLPath.CACHE_DIR, "fhm-launcher-update.apk");
        TaskDialog dialog = new TaskDialog(activity, new TaskCancellationAction(AppCompatDialog::dismiss));
        dialog.setTitle("下载启动器更新");
        TaskExecutor executor = Task.composeAsync(() -> {
            FileDownloadTask task = new FileDownloadTask(NetworkUtils.toURL(url), apk);
            task.setName("繁花梦启动器");
            return task;
        }).whenComplete(Schedulers.androidUIThread(), exception -> {
            if (exception != null) {
                if (!(exception instanceof CancellationException)) {
                    blocked(activity, "更新下载失败", String.valueOf(exception.getMessage()), update.belowMinimum || update.forceUpdate);
                }
                return;
            }
            new Thread(() -> {
                String error = verifyAndInstall(activity, apk, update);
                if (error != null) {
                    activity.runOnUiThread(() -> blocked(activity, "更新包校验失败", error, update.belowMinimum || update.forceUpdate));
                }
            }, "fhm-update-verify").start();
        }).executor();
        dialog.setExecutor(executor);
        dialog.show();
        executor.start();
    }

    /** 返回 null 表示已拉起安装器，否则是给玩家看的错误。 */
    private static String verifyAndInstall(Activity activity, File apk, FhmApi.AndroidUpdate update) {
        try {
            if (!apk.isFile() || apk.length() == 0) return "下载文件为空";
            if (update.sizeBytes > 0 && apk.length() != update.sizeBytes)
                return "文件大小不一致：" + apk.length() + " / " + update.sizeBytes;
            String expected = update.sha256 == null ? "" : update.sha256.trim().toLowerCase(Locale.ROOT);
            if (expected.length() != 64) return "服务器没有下发有效的 SHA256";
            String actual = sha256(apk);
            if (!constantTimeEquals(actual, expected)) {
                //noinspection ResultOfMethodCallIgnored
                apk.delete();
                return "SHA256 不一致，安装包已删除，请重新下载";
            }
            Uri uri = FileProvider.getUriForFile(activity, activity.getPackageName() + ".provider", apk);
            Intent intent = new Intent(Intent.ACTION_VIEW);
            intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_GRANT_READ_URI_PERMISSION);
            intent.setDataAndType(uri, "application/vnd.android.package-archive");
            activity.startActivity(intent);
            return null;
        } catch (Exception e) {
            return e.getMessage() == null ? e.getClass().getSimpleName() : e.getMessage();
        }
    }

    private static String sha256(File file) throws Exception {
        MessageDigest digest = MessageDigest.getInstance("SHA-256");
        try (FileInputStream in = new FileInputStream(file)) {
            byte[] buffer = new byte[8192];
            int read;
            while ((read = in.read(buffer)) > 0) digest.update(buffer, 0, read);
        }
        StringBuilder out = new StringBuilder(64);
        for (byte b : digest.digest()) out.append(String.format(Locale.ROOT, "%02x", b));
        return out.toString();
    }

    private static boolean constantTimeEquals(String a, String b) {
        if (a == null || b == null || a.length() != b.length()) return false;
        int diff = 0;
        for (int i = 0; i < a.length(); i++) diff |= a.charAt(i) ^ b.charAt(i);
        return diff == 0;
    }

    private static void blocked(Activity activity, String title, String message, boolean exitOnly) {
        if (activity == null || activity.isFinishing()) return;
        AlertDialog.Builder builder = new AlertDialog.Builder(activity)
                .setTitle(title)
                .setMessage(message)
                .setCancelable(false);
        if (exitOnly) {
            builder.setPositiveButton("退出", (d, w) -> activity.finishAffinity());
        } else {
            builder.setPositiveButton("知道了", null);
        }
        builder.show();
    }

    private static int dp(Context context, int value) {
        return Math.round(value * context.getResources().getDisplayMetrics().density);
    }
}
