package com.tungsten.fcl.ui.main;

import android.app.Activity;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Context;
import android.content.SharedPreferences;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.os.Handler;
import android.os.Looper;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.widget.TextView;
import android.widget.Toast;

import com.tungsten.fcl.R;
import com.tungsten.fcl.activity.MainActivity;
import com.tungsten.fcl.setting.Accounts;
import com.tungsten.fcl.setting.Profiles;
import com.tungsten.fcl.ui.UIManager;
import com.tungsten.fcl.ui.download.modpack.ModpackSelectionPage;
import com.tungsten.fclcore.auth.Account;
import com.tungsten.fcllibrary.component.ui.FCLCommonUI;
import com.tungsten.fcllibrary.component.ui.FCLPage;

import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.Arrays;
import java.util.List;
import java.util.Locale;

/**
 * 首页：按 FhmLauncher（Win 版）HomeView.xaml 一比一复刻。
 * 标题 / 公告条 / 服务器信息带 / 三列数据 / 世界数据表，数据来自 api.mcfhm.cn。
 */
public class MainUI extends FCLCommonUI {

    private static final long REFRESH_INTERVAL_MS = 60_000L;
    private static final String PREF_ANNOUNCEMENT_SEEN = "fhm_announcement_seen";
    /** 同一进程内已弹过的公告 key，避免 60 秒刷新重复弹 */
    private String shownAnnouncementKey;

    // 与 Win Themes/Light.xaml 一一对应：Text / Text2 / Text3 / Primary / Green / Orange / Border
    private static final int COLOR_TEXT = 0xFF1A1A1A;
    private static final int COLOR_TEXT2 = 0xFF4B5563;
    private static final int COLOR_TEXT3 = 0xFF6F7580;
    private static final int COLOR_PRIMARY = 0xFF5E6AD2;
    private static final int COLOR_GREEN = 0xFF1A7F4B;
    private static final int COLOR_ORANGE = 0xFF9A5A12;
    private static final int COLOR_HAIRLINE = 0xFFF3F4F6;

    private View serverCard;
    private TextView serverTitle;
    private TextView serverAddr;
    private TextView serverVersion;
    private View statusDot;
    private TextView statusText;
    private TextView quickLaunch;
    private TextView statOnline;
    private TextView statMax;
    private TextView statPlaytime;
    private TextView statLatency;
    private TextView statLatencyUnit;
    private View statsRow;
    private TextView footerHint;
    private TextView versionBadge;

    private final Handler handler = new Handler(Looper.getMainLooper());
    private volatile boolean loading = false;
    private long lastRefreshAt = 0L;

    private FhmApi.Status lastStatus;
    private FhmApi.Config lastConfig;
    /** 更新提示每次进首页只判一次，避免 60 秒刷新反复弹 */
    private boolean updateChecked;
    private String serverAddress = "mcfhm.cn";
    private boolean autoAddress = false;

    public MainUI(Context context, int id) {
        super(context, id);
    }

    @Override
    public void onCreate() {
        super.onCreate();
        serverCard = findViewById(R.id.fhm_server_card);
        serverTitle = findViewById(R.id.fhm_server_title);
        serverAddr = findViewById(R.id.fhm_server_addr);
        serverVersion = findViewById(R.id.fhm_server_version);
        statusDot = findViewById(R.id.fhm_status_dot);
        statusText = findViewById(R.id.fhm_status_text);
        quickLaunch = findViewById(R.id.fhm_quick_launch);
        statOnline = findViewById(R.id.fhm_stat_online);
        statMax = findViewById(R.id.fhm_stat_max);
        statPlaytime = findViewById(R.id.fhm_stat_playtime);
        statLatency = findViewById(R.id.fhm_stat_latency);
        statLatencyUnit = findViewById(R.id.fhm_stat_latency_unit);
        statsRow = findViewById(R.id.fhm_stats_row);
        footerHint = findViewById(R.id.fhm_footer_hint);
        versionBadge = findViewById(R.id.fhm_version_badge);
        versionBadge.setText("v" + getContext().getString(R.string.app_version));

        quickLaunch.setOnClickListener(v -> launchSelectedVersion());
        findViewById(R.id.fhm_install_pack).setOnClickListener(v -> openModpackInstaller());
        serverCard.setOnClickListener(v -> handleServerClick());
        refresh();
    }

    @Override
    public void onResume() {
        super.onResume();
        refreshIfStale();
    }

    /** 账户皮肤变化回调：首页已无 3D 皮肤预览，保留空实现供 AccountListItem 调用。 */
    public void refreshSkin(Account account) {
    }

    private int dp(int value) {
        return Math.round(value * getContext().getResources().getDisplayMetrics().density);
    }

    public void refreshIfStale() {
        if (System.currentTimeMillis() - lastRefreshAt < REFRESH_INTERVAL_MS) {
            return;
        }
        refresh();
    }

    public void refresh() {
        if (loading) {
            return;
        }
        loading = true;
        lastRefreshAt = System.currentTimeMillis();
        new Thread(() -> {
            FhmApi.Config config = FhmApi.config();
            FhmApi.Status status = FhmApi.status();
            handler.post(() -> {
                loading = false;
                bind(config, status);
            });
        }, "fhm-home").start();
    }

    // ------------------------------------------------------------------ 绑定

    private void bind(FhmApi.Config config, FhmApi.Status status) {
        lastConfig = config;
        lastStatus = status;
        checkLauncherUpdate();

        // 服务器名：去掉尾缀「服务器」避免「繁花梦服务器 · 生存主服」
        String rawName = config != null && config.serverName != null && !config.serverName.isEmpty()
                ? config.serverName : "繁花梦服务器";
        String shortName = rawName.endsWith("服务器") ? rawName.substring(0, rawName.length() - 3) : rawName;
        if (shortName.isEmpty()) {
            shortName = "繁花梦";
        }
        serverTitle.setText(shortName);

        // 地址
        serverAddress = config != null && config.serverAddress != null && !config.serverAddress.isEmpty()
                ? config.serverAddress : "mcfhm.cn";
        autoAddress = "auto".equalsIgnoreCase(serverAddress);
        serverAddr.setText(autoAddress ? "自动选路" : serverAddress);

        if (status == null) {
            statusDot.setBackgroundResource(R.drawable.bg_fhm_dot_offline);
            statusText.setText("离线");
            statusText.setTextColor(COLOR_ORANGE);
            setMetric(statOnline, null);
            statMax.setText("");
            setMetric(statPlaytime, null);
            setMetric(statLatency, null);
            statLatencyUnit.setText("");
            serverVersion.setText("FHM-Core");
            if (statsRow != null) statsRow.setVisibility(View.GONE);
            footerHint.setText("无法连接服务器，点击服务器带可重试");
            footerHint.setOnClickListener(v -> refresh());
            return;
        }

        footerHint.setText("");
        footerHint.setOnClickListener(null);
        if (statsRow != null) statsRow.setVisibility(View.VISIBLE);

        // 版本
        String ver = status.version == null ? "" : status.version.trim();
        serverVersion.setText(ver.isEmpty() ? "FHM-Core"
                : (ver.toUpperCase().startsWith("FHM") ? ver : "FHM-Core " + ver));

        // 在线状态
        statusText.setText(status.online ? "在线" : "离线");
        statusText.setTextColor(status.online ? COLOR_GREEN : COLOR_ORANGE);
        statusDot.setBackgroundResource(status.online
                ? R.drawable.bg_fhm_dot_online : R.drawable.bg_fhm_dot_offline);

        // 在线玩家
        int online = status.players != null ? status.players.online : 0;
        int max = status.players != null ? status.players.max : 0;
        setMetric(statOnline, status.online ? String.valueOf(online) : null);
        statMax.setText(status.online && max > 0 ? "/ " + max : "");

        // 全服累计游玩
        String pt = status.playtime != null ? formatShort(status.playtime.totalSeconds) : null;
        setMetric(statPlaytime, pt);

        // 延迟
        if (!status.online) {
            setMetric(statLatency, null);
            statLatencyUnit.setText("");
        } else if (status.latencyMs != null && status.latencyMs <= 2000) {
            statLatency.setText(String.valueOf(Math.round(status.latencyMs)));
            statLatency.setTextSize(TypedValue.COMPLEX_UNIT_SP, 30);
            statLatency.setTextColor(status.latencyMs <= 800 ? COLOR_GREEN : COLOR_ORANGE);
            statLatencyUnit.setText("ms");
        } else {
            setMetric(statLatency, null);
            statLatencyUnit.setText("");
        }

        bindAnnouncement(config, status);
    }

    /** 版本闸门：与 Win UpdateService、iOS NCLRUpdateGate 一样在首页判一次。 */
    private void checkLauncherUpdate() {
        if (updateChecked) {
            return;
        }
        updateChecked = true;
        if (!(getContext() instanceof Activity)) {
            return;
        }
        final Activity activity = (Activity) getContext();
        final String current = activity.getString(R.string.app_version);
        new Thread(() -> {
            FhmApi.AndroidUpdate update = FhmApi.androidUpdate(current);
            if (update == null || (!update.hasUpdate && !update.belowMinimum)) {
                return;
            }
            handler.post(() -> {
                if (!activity.isFinishing()) {
                    UpdateDialog.show(activity, update, current);
                }
            });
        }, "fhm-update-check").start();
    }

    /** 服务端下发公告：首页公告条常驻，首次见到同一条时再弹一次窗（指纹同 Win）。 */
    private void bindAnnouncement(FhmApi.Config config, FhmApi.Status status) {
        FhmApi.Announcement ann = status != null && status.announcementInfo != null
                ? status.announcementInfo
                : (config != null && config.announcement != null ? config.announcement : null);
        bindAnnouncementBar(ann);
        if (ann == null || !ann.enabled || ann.body == null || ann.body.trim().isEmpty()) {
            return;
        }
        String key = announcementFingerprint(ann);
        if (key.equals(shownAnnouncementKey)) {
            return;
        }
        SharedPreferences prefs = getContext().getSharedPreferences("launcher", Context.MODE_PRIVATE);
        if (key.equals(prefs.getString(PREF_ANNOUNCEMENT_SEEN, null))) {
            return;
        }
        if (!(getContext() instanceof Activity)) {
            return;
        }
        shownAnnouncementKey = key;
        prefs.edit().putString(PREF_ANNOUNCEMENT_SEEN, key).apply();
        AnnouncementDialog.show((Activity) getContext(), ann, null);
    }

    /** 首页公告条：与 Win HomeView 的 AnnouncementBar 同版式，有公告就常驻。 */
    private void bindAnnouncementBar(FhmApi.Announcement ann) {
        View bar = findViewById(R.id.fhm_announcement_bar);
        if (bar == null) {
            return;
        }
        if (ann == null || !ann.enabled || ann.body == null || ann.body.trim().isEmpty()) {
            bar.setVisibility(View.GONE);
            return;
        }
        bar.setVisibility(View.VISIBLE);
        TextView title = findViewById(R.id.fhm_announcement_title);
        TextView body = findViewById(R.id.fhm_announcement_body);
        TextView link = findViewById(R.id.fhm_announcement_link);

        // 公告条按级别换底色与标题色，与 Win 的 ApplyAnnouncementLevel 一致
        String level = trimOrEmpty(ann.level);
        int levelBg = 0xFFF4F7FD;
        int levelFg = COLOR_PRIMARY;
        if ("urgent".equalsIgnoreCase(level)) {
            levelBg = 0xFFFDEDEC;
            levelFg = 0xFFD93B3B;
        } else if ("warning".equalsIgnoreCase(level)) {
            levelBg = 0xFFFDF3E6;
            levelFg = 0xFF9A5A12;
        }
        GradientDrawable barShape = new GradientDrawable();
        barShape.setShape(GradientDrawable.RECTANGLE);
        barShape.setColor(levelBg);
        barShape.setCornerRadius(TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, 10f,
                getContext().getResources().getDisplayMetrics()));
        bar.setBackground(barShape);

        String titleText = trimOrEmpty(ann.title);
        title.setText(titleText.isEmpty() ? "公告" : titleText);
        title.setTextColor(levelFg);
        title.setTypeface(null, Typeface.BOLD);
        body.setText(ann.body.trim());
        body.setTextColor(COLOR_TEXT2);

        String url = trimOrEmpty(ann.linkUrl);
        if (url.isEmpty()) {
            link.setVisibility(View.GONE);
            link.setOnClickListener(null);
        } else {
            link.setVisibility(View.VISIBLE);
            String label = trimOrEmpty(ann.linkText);
            link.setText(label.isEmpty() ? "查看详情 ›" : label + " ›");
            link.setTextColor(COLOR_PRIMARY);
            link.setOnClickListener(v -> openUrl(url));
        }
    }

    /**
     * 公告指纹，与 Win AnnouncementGate.BuildKey 完全一致：
     * SHA256(标题 \n 级别小写 \n 正文 \n 链接文字 \n 链接地址 \n updatedAt)，各段 trim。
     * 服务端改正文但没刷新 updatedAt 时同样会重弹，三端行为保持一致。
     */
    private static String announcementFingerprint(FhmApi.Announcement ann) {
        if (ann == null) {
            return "";
        }
        String raw = trimOrEmpty(ann.title) + "\n"
                + trimOrEmpty(ann.level).toLowerCase(Locale.ROOT) + "\n"
                + (ann.body == null ? "" : ann.body) + "\n"
                + trimOrEmpty(ann.linkText) + "\n"
                + trimOrEmpty(ann.linkUrl) + "\n"
                + trimOrEmpty(ann.updatedAt);
        try {
            MessageDigest digest = MessageDigest.getInstance("SHA-256");
            byte[] bytes = digest.digest(raw.getBytes(StandardCharsets.UTF_8));
            StringBuilder sb = new StringBuilder(bytes.length * 2);
            for (byte b : bytes) {
                sb.append(Character.forDigit((b >> 4) & 0xF, 16));
                sb.append(Character.forDigit(b & 0xF, 16));
            }
            return sb.toString();
        } catch (Exception e) {
            // 摘要不可用时退回原文，至少保证同一条公告不会反复弹
            return raw;
        }
    }

    private static String trimOrEmpty(String value) {
        return value == null ? "" : value.trim();
    }

    /** 有值走 30sp 大号数值，无值统一为浅灰短横线占位。 */
    private void setMetric(TextView view, String value) {
        if (value == null || value.isEmpty()) {
            view.setText("—");
            view.setTextSize(TypedValue.COMPLEX_UNIT_SP, 30);
            view.setTextColor(COLOR_TEXT3);
        } else {
            view.setText(value);
            view.setTextSize(TypedValue.COMPLEX_UNIT_SP, 30);
            view.setTextColor(COLOR_TEXT);
        }
    }

    /** Win 版 FormatShort：47分 / 3时12分 */
    private static String formatShort(long seconds) {
        if (seconds <= 0) {
            return null;
        }
        long hours = seconds / 3600;
        long minutes = (seconds % 3600) / 60;
        if (hours <= 0) {
            return minutes + "分";
        }
        return minutes == 0 ? hours + "时" : hours + "时" + minutes + "分";
    }

    // ------------------------------------------------------------------ 世界表
    // Win 版首页没有世界数据表，仅保留三列指标；世界明细交由服务器页面展示。

    // ------------------------------------------------------------------ 交互

    /** 整条服务器带可点击：自动选路时给提示，否则复制地址。 */
    private void handleServerClick() {
        if (autoAddress) {
            Toast.makeText(getContext(), "启动器会自动选择延迟较低的线路，不需要手动填写地址",
                    Toast.LENGTH_SHORT).show();
            return;
        }
        try {
            ClipboardManager manager = (ClipboardManager) getContext().getSystemService(Context.CLIPBOARD_SERVICE);
            if (manager != null) {
                manager.setPrimaryClip(ClipData.newPlainText("server", serverAddress));
                Toast.makeText(getContext(), "已复制服务器地址 " + serverAddress, Toast.LENGTH_SHORT).show();
            }
        } catch (Exception e) {
            Toast.makeText(getContext(), "复制失败，请手动填写 " + serverAddress, Toast.LENGTH_SHORT).show();
        }
    }

    private void openUrl(String url) {
        try {
            android.content.Intent intent = new android.content.Intent(
                    android.content.Intent.ACTION_VIEW, android.net.Uri.parse(url));
            getContext().startActivity(intent);
        } catch (Exception ignored) {
        }
    }

    /** 首页「安装服务器整合包」：切到整合包安装页，并直接打开选择页（含服务器清单卡片） */
    private void openModpackInstaller() {
        UIManager uiManager = UIManager.getInstance();
        uiManager.switchUI(uiManager.getDownloadUI());
        uiManager.getDownloadUI().showTempPage(new ModpackSelectionPage(
                getContext(), FCLPage.PAGE_ID_TEMP, Profiles.getSelectedProfile(), null));
    }

    private void launchSelectedVersion() {
        Context context = getContext();
        if (context instanceof Activity) {
            Activity activity = (Activity) context;
            if (activity instanceof MainActivity) {
                ((MainActivity) activity).quickLaunch();
                return;
            }
        }
        Toast.makeText(getContext(), "无法获取启动器 Activity", Toast.LENGTH_SHORT).show();
    }
}
