package com.tungsten.fcl.ui.main;

import com.google.gson.Gson;
import com.google.gson.annotations.SerializedName;

import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;
import java.util.Collections;
import java.util.List;

/**
 * 繁花梦服务器 API 客户端（api.mcfhm.cn）。
 * 只读状态接口，用于首页服务器卡片，失败时静默返回 null。
 */
public final class FhmApi {

    private static final String DEFAULT_BASE = "https://api.mcfhm.cn";

    /**
     * 本地联调入口：-Dfhm_api_base=http://127.0.0.1:3100（或写入 app_process 启动参数）。
     * 只接受本机回环地址，避免这个开关把请求带到第三方域名。
     */
    public static final String BASE = resolveBase();

    private static String resolveBase() {
        try {
            String override = System.getProperty("fhm_api_base");
            if (override == null) return DEFAULT_BASE;
            override = override.trim();
            while (override.endsWith("/")) {
                override = override.substring(0, override.length() - 1);
            }
            if (override.startsWith("http://127.0.0.1") || override.startsWith("http://localhost")) {
                return override;
            }
        } catch (Exception ignored) {
        }
        return DEFAULT_BASE;
    }
    private static final Gson GSON = new Gson();

    public static final class Players {
        public int online;
        public int max;
    }

    public static final class Playtime {
        public long totalSeconds;
        public int trackedPlayers;
        public int onlinePlayers;
    }

    public static final class Tps {
        public double oneMinute = 20;
        public double fiveMinute = 20;
        public double fifteenMinute = 20;
    }

    public static final class World {
        public String name;
        public String environment;
        public String time;
        public String weather;
        public String difficulty;
        public Integer players;
        public Integer day;
    }

    public static final class Announcement {
        public boolean enabled;
        public String title;
        public String level;
        public String body;
        public String linkText;
        public String linkUrl;
        public String updatedAt;
    }

    public static final class Status {
        public boolean online;
        public String version;
        public Players players;
        public Double latencyMs;
        public Tps tps;
        public Playtime playtime;
        public List<World> worlds = Collections.emptyList();
        /** 旧字段：/api/status 的 announcement 是纯文本，不是对象。 */
        public String announcement;
        public Announcement announcementInfo;
    }

    /** 服务器更新日志：/api/downloads 的 changelog 数组 */
    public static final class ChangelogItem {
        public String type;
        public String text;
    }

    public static final class ChangelogRelease {
        public String version;
        public String date;
        public String label;
        public boolean current;
        public List<ChangelogItem> items = Collections.emptyList();
    }

    public static final class Downloads {
        public List<ChangelogRelease> changelog = Collections.emptyList();
    }

    /** 服务器整合包清单（/api/modpacks） */
    public static final class Modpack {
        public String id;
        public String name;
        public String mcVersion;
        public String loader;
        public String loaderVersion;
        public String version;
        public String downloadUrl;
        public long sizeBytes;
        public String releaseNotes;
        public boolean recommended;
    }

    public static final class Modpacks {
        @SerializedName("default")
        public String defaultId;
        public List<Modpack> list = Collections.emptyList();
    }

    public static Modpacks modpacks() {
        try {
            return GSON.fromJson(get("/api/modpacks"), Modpacks.class);
        } catch (Exception e) {
            return null;
        }
    }

    public static final class Player {
        /** 接口顶层 ok 字段，等价于 found */
        @SerializedName("ok")
        public boolean ok;
        public boolean found;
        public String name;
        public boolean online;
        public long playtimeSeconds;
        public long todaySeconds;
        public long weekSeconds;
        public String firstPlayed;
        public String lastSeen;
    }

    public static final class Config {
        public String serverName;
        public String serverAddress;
        public String address;
        public Announcement announcement;
        public AndroidUpdate android;
    }

    /** 安卓下发：api.mcfhm.cn 控制台「启动器下发」里维护的安卓包信息 */
    public static final class AndroidUpdate {
        public String platform;
        public boolean enabled;
        public String currentVersion;
        public String latestVersion;
        public String minVersion;
        public boolean hasUpdate;
        public boolean belowMinimum;
        public boolean forceUpdate;
        public String downloadUrl;
        public String sha256;
        public long sizeBytes;
        public String releaseNotes;
        public String publishedAt;
        public String packageName;
        public int minSdk;
        public String abi;
        public boolean available;
        public String checkedAt;
    }

    private FhmApi() {
    }

    private static String get(String path) throws Exception {
        HttpURLConnection connection = (HttpURLConnection) new URL(BASE + path).openConnection();
        connection.setConnectTimeout(6000);
        connection.setReadTimeout(8000);
        connection.setRequestProperty("User-Agent", "FanhuamengLauncher-Android");
        try (InputStream in = connection.getInputStream()) {
            ByteArrayOutputStream out = new ByteArrayOutputStream();
            byte[] buffer = new byte[4096];
            int read;
            while ((read = in.read(buffer)) > 0) {
                out.write(buffer, 0, read);
            }
            return new String(out.toByteArray(), StandardCharsets.UTF_8);
        } finally {
            connection.disconnect();
        }
    }

    public static Status status() {
        try {
            return GSON.fromJson(get("/api/status"), Status.class);
        } catch (Exception e) {
            return null;
        }
    }

    public static Config config() {
        try {
            return GSON.fromJson(get("/api/config"), Config.class);
        } catch (Exception e) {
            return null;
        }
    }

    public static Downloads downloads() {
        try {
            return GSON.fromJson(get("/api/downloads"), Downloads.class);
        } catch (Exception e) {
            return null;
        }
    }

    public static Player player(String name) {
        if (name == null || name.isEmpty()) {
            return null;
        }
        try {
            return GSON.fromJson(get("/api/player?name=" + URLEncoder.encode(name, "UTF-8")), Player.class);
        } catch (Exception e) {
            return null;
        }
    }

    /** 安卓版本检查：currentVersion 传本地 versionName */
    public static AndroidUpdate androidUpdate(String currentVersion) {
        try {
            String version = currentVersion == null ? "" : currentVersion;
            return GSON.fromJson(
                get("/api/launcher/android/update?version=" + URLEncoder.encode(version, "UTF-8")),
                AndroidUpdate.class
            );
        } catch (Exception e) {
            return null;
        }
    }
}
