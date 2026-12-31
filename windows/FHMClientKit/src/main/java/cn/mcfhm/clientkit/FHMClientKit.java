package cn.mcfhm.clientkit;

import com.sun.net.httpserver.HttpExchange;
import com.sun.net.httpserver.HttpServer;
import io.papermc.paper.dialog.Dialog;
import io.papermc.paper.registry.data.dialog.ActionButton;
import io.papermc.paper.registry.data.dialog.DialogBase;
import io.papermc.paper.registry.data.dialog.action.DialogAction;
import io.papermc.paper.registry.data.dialog.body.DialogBody;
import io.papermc.paper.registry.data.dialog.type.DialogType;
import net.kyori.adventure.text.Component;
import net.kyori.adventure.text.event.ClickEvent;
import net.kyori.adventure.text.event.HoverEvent;
import net.kyori.adventure.text.format.NamedTextColor;
import net.kyori.adventure.text.format.TextDecoration;
import net.kyori.adventure.title.Title;
import org.bukkit.Bukkit;
import org.bukkit.command.Command;
import org.bukkit.command.CommandExecutor;
import org.bukkit.command.CommandSender;
import org.bukkit.command.TabCompleter;
import org.bukkit.entity.Player;
import org.bukkit.event.EventHandler;
import org.bukkit.event.Listener;
import org.bukkit.event.player.PlayerJoinEvent;
import org.bukkit.event.player.PlayerQuitEvent;
import org.bukkit.plugin.java.JavaPlugin;
import org.bukkit.potion.PotionEffect;
import org.bukkit.potion.PotionEffectType;
import org.bukkit.scheduler.BukkitTask;

import javax.crypto.Cipher;
import javax.crypto.spec.GCMParameterSpec;
import javax.crypto.spec.SecretKeySpec;
import java.io.File;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.InetSocketAddress;
import java.net.URI;
import java.net.http.HttpClient;
import java.net.http.HttpRequest;
import java.net.http.HttpResponse;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.time.Duration;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Base64;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.UUID;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * 繁花梦客户端套件（Paper 端）
 *
 * 进服流程（启动器原生校验，不依赖客户端 mod）：
 *   1. 玩家在繁花梦启动器点“启动”，启动器先用 AES-256-GCM 加密一份
 *      {uuid,name,nonce,ts} 票据，POST 到本插件 /handshake；
 *   2. 插件用共享密钥解密，校验时间窗与 nonce 重放，把票据按 UUID 记下；
 *   3. 玩家进服时插件只认这张票据，票据有效且玩家名一致才放行；
 *      其他启动器没有密钥，生成不了合法密文，直接拒绝进服；
 *   4. 放行后仍弹「服务器协议」：拒绝 = 断连，同意 = 进入服务器。
 */
public final class FHMClientKit extends JavaPlugin implements Listener, CommandExecutor, TabCompleter {

    private static final String CH_OUT = "fhm:verify";
    private static final String CH_IN = "fhm:ack";
    private static final String ALPHABET = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private static final String HANDSHAKE_AAD = "FHM-Launcher-Handshake-v1";
    private static final String DEFAULT_LAUNCHER_KEY = "";
    private static final String DEFAULT_RELAY_KEY = "";
    private static final String DEFAULT_RELAY_URL = "https://api.mcfhm.cn";
    private static final long MAX_CLOCK_SKEW_MS = 120_000L;
    private static final int MAX_HANDSHAKE_BODY = 4096;

    private HttpServer http;
    private ExecutorService httpPool;
    private int boundPort;
    private volatile String baseUrl = "";
    private byte[] packHash;
    private UUID packId;
    private long packStamp = -1L;

    private HttpClient relayHttp;
    private BukkitTask relayTask;
    private final AtomicBoolean relayBusy = new AtomicBoolean(false);
    private volatile long lastRelayWarnAt = 0L;

    private final SecureRandom random = new SecureRandom();
    private final Map<UUID, Token> pending = new ConcurrentHashMap<>();
    private final Map<UUID, BukkitTask> ackTasks = new ConcurrentHashMap<>();
    private final Map<UUID, BukkitTask> protocolTasks = new ConcurrentHashMap<>();
    private final Set<UUID> verified = ConcurrentHashMap.newKeySet();
    private final Set<UUID> acked = ConcurrentHashMap.newKeySet();

    /** 启动器提交的一次性进服票据，进服时消费。 */
    private final Map<UUID, LauncherTicket> launcherTickets = new ConcurrentHashMap<>();
    /** 已经用过的 nonce，防重放；过期后清理。 */
    private final Map<String, Long> usedNonces = new ConcurrentHashMap<>();

    private record Token(String code, long expiresAt) {
    }

    private record LauncherTicket(String name, long expiresAt) {
    }

    private record DecryptedTicket(UUID uuid, String name) {
    }

    @Override
    public void onEnable() {
        saveDefaultConfig();
        ensureDirs();
        loadVerified();
        startHttp();
        getServer().getPluginManager().registerEvents(this, this);
        getCommand("fhm").setExecutor(this);
        getCommand("fhm").setTabCompleter(this);

        // 不再注册 fhm:verify / fhm:ack 通道。进服准入只认启动器票据。
        refreshPack(false);
        startRelayPolling();
        getLogger().info("繁花梦客户端套件已启用，入口：" + baseUrl + "，已验证玩家：" + verified.size());
    }

    @Override
    public void onDisable() {
        stopHttp();
        stopRelayPolling();
        saveVerified();
        for (BukkitTask task : ackTasks.values()) {
            task.cancel();
        }
        for (BukkitTask task : protocolTasks.values()) {
            task.cancel();
        }
        ackTasks.clear();
        protocolTasks.clear();
    }

    // ---------------------------------------------------------------- 目录 / 持久化

    private void ensureDirs() {
        File modDir = new File(getDataFolder(), "clientmods");
        if (!modDir.exists() && !modDir.mkdirs()) {
            getLogger().warning("无法创建目录：" + modDir.getAbsolutePath());
        }
    }

    private File dataFile(String name) {
        return new File(getDataFolder(), name);
    }

    private void loadVerified() {
        verified.clear();
        File f = dataFile("verified.txt");
        if (!f.isFile()) {
            return;
        }
        try {
            for (String line : Files.readAllLines(f.toPath(), StandardCharsets.UTF_8)) {
                String t = line.trim();
                if (t.isEmpty()) {
                    continue;
                }
                try {
                    verified.add(UUID.fromString(t));
                } catch (IllegalArgumentException ignored) {
                }
            }
        } catch (IOException e) {
            getLogger().warning("读取 verified.txt 失败：" + e.getMessage());
        }
    }

    private void saveVerified() {
        try {
            List<String> lines = new ArrayList<>();
            for (UUID id : verified) {
                lines.add(id.toString());
            }
            Files.write(dataFile("verified.txt").toPath(), lines, StandardCharsets.UTF_8);
        } catch (IOException e) {
            getLogger().warning("写入 verified.txt 失败：" + e.getMessage());
        }
    }

    private String serverAddress() {
        return getConfig().getString("server-address", "mcfhm.cn");
    }

    private void recomputeBaseUrl() {
        String override = getConfig().getString("http.public-url", "");
        if (override != null && !override.isBlank()) {
            baseUrl = override.replaceAll("/+$", "");
        } else {
            baseUrl = "http://" + serverAddress() + ":" + boundPort;
        }
    }

    // ---------------------------------------------------------------- HTTP 分发

    private void startHttp() {
        if (!getConfig().getBoolean("http.enabled", true)) {
            boundPort = getConfig().getInt("http.port", 38212);
            recomputeBaseUrl();
            getLogger().info("HTTP 分发已关闭，链接仍指向 " + baseUrl);
            return;
        }
        int port = getConfig().getInt("http.port", 38212);
        try {
            http = HttpServer.create(new InetSocketAddress("0.0.0.0", port), 0);
            httpPool = Executors.newFixedThreadPool(4);
            http.setExecutor(httpPool);
            http.createContext("/", this::handle);
            http.start();
            boundPort = port;
            recomputeBaseUrl();
            getLogger().info("HTTP 分发已启动：0.0.0.0:" + port);
        } catch (IOException e) {
            boundPort = port;
            recomputeBaseUrl();
            getLogger().log(java.util.logging.Level.SEVERE, "HTTP 分发启动失败（端口被占用？）：" + port, e);
            http = null;
        }
    }

    private void stopHttp() {
        if (http != null) {
            try {
                http.stop(0);
            } catch (Exception ignored) {
            }
            http = null;
        }
        if (httpPool != null) {
            httpPool.shutdownNow();
            httpPool = null;
        }
    }

    private void restartHttp() {
        stopHttp();
        startHttp();
    }

    private void handle(HttpExchange ex) throws IOException {
        try {
            String path = ex.getRequestURI().getPath();
            String method = ex.getRequestMethod();

            // 启动器提交加密票据（POST），浏览器预检放行
            if ("/handshake".equals(path)) {
                if ("OPTIONS".equalsIgnoreCase(method)) {
                    ex.getResponseHeaders().set("Access-Control-Allow-Origin", "*");
                    ex.getResponseHeaders().set("Access-Control-Allow-Methods", "POST, OPTIONS");
                    ex.getResponseHeaders().set("Access-Control-Allow-Headers", "Content-Type");
                    ex.sendResponseHeaders(204, -1);
                    return;
                }
                if ("POST".equalsIgnoreCase(method)) {
                    handleHandshake(ex);
                    return;
                }
                sendText(ex, 405, "只支持 POST");
                return;
            }

            if (!"GET".equalsIgnoreCase(method) && !"HEAD".equalsIgnoreCase(method)) {
                sendText(ex, 405, "只支持 GET");
                return;
            }
            if ("/".equals(path) || "/index.html".equals(path)) {
                sendHtml(ex, page());
                return;
            }
            if ("/health".equals(path)) {
                sendText(ex, 200, "ok");
                return;
            }
            if ("/pack.zip".equals(path)) {
                File pack = dataFile(getConfig().getString("resource-pack.file", "pack.zip"));
                if (pack.isFile()) {
                    sendFile(ex, pack, "application/zip");
                } else {
                    sendText(ex, 404, "资源包尚未上传");
                }
                return;
            }
            if (path.startsWith("/client/")) {
                String name = path.substring("/client/".length());
                if (name.contains("..") || name.contains("/") || name.contains("\\")) {
                    sendText(ex, 400, "非法文件名");
                    return;
                }
                if (!isDistributed(name)) {
                    sendText(ex, 404, "未登记的文件");
                    return;
                }
                File f = new File(new File(getDataFolder(), "clientmods"), name);
                if (!f.isFile()) {
                    sendText(ex, 404, "文件未上传：" + name);
                    return;
                }
                sendFile(ex, f, "application/java-archive");
                return;
            }
            sendText(ex, 404, "not found");
        } catch (Exception e) {
            getLogger().log(java.util.logging.Level.WARNING, "HTTP 请求处理失败", e);
            try {
                sendText(ex, 500, "internal error");
            } catch (Exception ignored) {
            }
        } finally {
            ex.close();
        }
    }

    /**
     * 启动器握手：请求体只放加密后的票据，明文格式为
     * {"v":1,"uuid":"...","name":"...","nonce":"...","ts":1234567890}
     * 外层只暴露 payload，服务端不信任任何未加密字段。
     */
    private void handleHandshake(HttpExchange ex) throws IOException {
        ex.getResponseHeaders().set("Access-Control-Allow-Origin", "*");
        try {
            if (!getConfig().getBoolean("verification.enabled", true)) {
                sendJson(ex, 403, "{\"ok\":false,\"error\":\"verification disabled\"}");
                return;
            }
            if (launcherKey() == null) {
                sendJson(ex, 500, "{\"ok\":false,\"error\":\"launcher key invalid\"}");
                return;
            }

            byte[] body = readLimited(ex.getRequestBody(), MAX_HANDSHAKE_BODY);
            String payload = extractString(new String(body, StandardCharsets.UTF_8), "payload");
            if (payload == null || payload.isBlank()) {
                sendJson(ex, 400, "{\"ok\":false,\"error\":\"payload missing\"}");
                return;
            }

            DecryptedTicket ticket = decryptTicket(payload);
            long ttl = Math.max(30L, getConfig().getLong("verification.launcher-ticket-seconds", 180L));
            launcherTickets.put(ticket.uuid(),
                    new LauncherTicket(ticket.name(), System.currentTimeMillis() + ttl * 1000L));
            getLogger().info("启动器票据已登记：" + ticket.name() + " / " + ticket.uuid() + "，有效期 " + ttl + "s");
            sendJson(ex, 200, "{\"ok\":true,\"ttl\":" + ttl + "}");
        } catch (IllegalArgumentException badBase64) {
            sendJson(ex, 400, "{\"ok\":false,\"error\":\"bad base64\"}");
        } catch (Exception e) {
            getLogger().log(java.util.logging.Level.WARNING, "启动器握手处理失败", e);
            sendJson(ex, 500, "{\"ok\":false,\"error\":\"internal error\"}");
        } finally {
            ex.close();
        }
    }

    /**
     * 解密并校验启动器票据。HTTP 直连和 API 中转轮询都走这里。
     * 抛 IllegalArgumentException 表示票据内容/时间窗/nonce 不合法。
     */
    private DecryptedTicket decryptTicket(String payload) throws Exception {
        byte[] key = launcherKey();
        if (key == null) throw new IllegalArgumentException("launcher key invalid");
        byte[] sealed = Base64.getDecoder().decode(payload);
        if (sealed.length < 12 + 16 + 8) throw new IllegalArgumentException("payload too short");

        byte[] nonce = Arrays.copyOfRange(sealed, 0, 12);
        byte[] cipherText = Arrays.copyOfRange(sealed, 12, sealed.length);
        Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
        cipher.init(Cipher.DECRYPT_MODE, new SecretKeySpec(key, "AES"), new GCMParameterSpec(128, nonce));
        cipher.updateAAD(HANDSHAKE_AAD.getBytes(StandardCharsets.UTF_8));
        byte[] plain;
        try {
            plain = cipher.doFinal(cipherText);
        } catch (Exception bad) {
            throw new IllegalArgumentException("decrypt failed");
        }

        String json = new String(plain, StandardCharsets.UTF_8);
        String uuidText = extractString(json, "uuid");
        String name = extractString(json, "name");
        String clientNonce = extractString(json, "nonce");
        long ts = extractLong(json, "ts", 0L);
        UUID uuid = parseUuid(uuidText);
        if (uuid == null || name == null || !name.matches("^[A-Za-z0-9_]{3,16}$")
                || clientNonce == null || clientNonce.length() < 16 || clientNonce.length() > 64
                || ts <= 0) {
            throw new IllegalArgumentException("bad ticket");
        }

        long now = System.currentTimeMillis();
        if (Math.abs(now - ts * 1000L) > MAX_CLOCK_SKEW_MS) {
            throw new IllegalArgumentException("ticket expired");
        }
        Long previous = usedNonces.putIfAbsent(clientNonce, now + MAX_CLOCK_SKEW_MS * 2);
        if (previous != null && previous > now) {
            throw new IllegalArgumentException("replay");
        }
        cleanupNonces(now);
        return new DecryptedTicket(uuid, name);
    }

    private byte[] launcherKey() {
        String raw = getConfig().getString("verification.launcher-key", DEFAULT_LAUNCHER_KEY);
        if (raw == null || raw.isBlank()) raw = DEFAULT_LAUNCHER_KEY;
        try {
            byte[] key = Base64.getDecoder().decode(raw.trim());
            if (key.length == 32) return key;
        } catch (IllegalArgumentException ignored) {
        }
        getLogger().warning("verification.launcher-key 必须是 32 字节 AES 密钥的 Base64");
        return null;
    }

    // ---------------------------------------------------------------- API 中转轮询
    // 插件在 FRP 后面，外部连不到 38212；启动器把票据 POST 到 api.mcfhm.cn，
    // 插件每秒主动来取，解密后再把结果回传给 API，API 再放行正在等待的启动器。

    private void startRelayPolling() {
        if (!getConfig().getBoolean("verification.relay-enabled", true)) {
            getLogger().info("启动器握手中转轮询已关闭");
            return;
        }
        relayHttp = HttpClient.newBuilder().connectTimeout(Duration.ofSeconds(8)).build();
        long seconds = Math.max(1L, getConfig().getLong("verification.relay-poll-seconds", 1L));
        relayTask = Bukkit.getScheduler().runTaskTimerAsynchronously(this, this::pollRelay,
                seconds * 20L, seconds * 20L);
        getLogger().info("启动器握手中转轮询已启动：" + relayBaseUrl());
    }

    private void stopRelayPolling() {
        if (relayTask != null) {
            relayTask.cancel();
            relayTask = null;
        }
    }

    private String relayBaseUrl() {
        String raw = getConfig().getString("verification.relay-url", DEFAULT_RELAY_URL);
        if (raw == null || raw.isBlank()) raw = DEFAULT_RELAY_URL;
        return raw.trim().replaceAll("/+$", "");
    }

    private String relayKey() {
        String raw = getConfig().getString("verification.relay-key", DEFAULT_RELAY_KEY);
        return raw == null || raw.isBlank() ? DEFAULT_RELAY_KEY : raw.trim();
    }

    private void pollRelay() {
        if (!isEnabled() || relayHttp == null || !relayBusy.compareAndSet(false, true)) return;
        try {
            HttpRequest request = HttpRequest.newBuilder()
                    .uri(URI.create(relayBaseUrl() + "/api/plugin/handshake/poll"))
                    .timeout(Duration.ofSeconds(10))
                    .header("x-fhm-handshake-key", relayKey())
                    .GET()
                    .build();
            relayHttp.sendAsync(request, HttpResponse.BodyHandlers.ofString(StandardCharsets.UTF_8))
                    .whenComplete((response, error) -> {
                        try {
                            if (error != null) {
                                warnRelay("轮询失败：" + error.getMessage());
                                return;
                            }
                            if (response.statusCode() != 200) {
                                warnRelay("轮询返回 HTTP " + response.statusCode());
                                return;
                            }
                            String body = response.body();
                            String id = extractString(body, "id");
                            String payload = extractString(body, "payload");
                            if (id != null && payload != null) handleRelayTicket(id, payload);
                        } finally {
                            relayBusy.set(false);
                        }
                    });
        } catch (Exception e) {
            relayBusy.set(false);
            warnRelay("轮询异常：" + e.getMessage());
        }
    }

    private void handleRelayTicket(String id, String payload) {
        try {
            DecryptedTicket ticket = decryptTicket(payload);
            long ttl = Math.max(30L, getConfig().getLong("verification.launcher-ticket-seconds", 180L));
            launcherTickets.put(ticket.uuid(),
                    new LauncherTicket(ticket.name(), System.currentTimeMillis() + ttl * 1000L));
            getLogger().info("启动器票据已登记（中转）：" + ticket.name() + " / " + ticket.uuid()
                    + "，有效期 " + ttl + "s");
            sendRelayResult(id, true, "");
        } catch (Exception e) {
            getLogger().info("启动器票据解密失败（中转）：" + e.getMessage());
            sendRelayResult(id, false, e.getMessage());
        }
    }

    private void sendRelayResult(String id, boolean ok, String error) {
        if (relayHttp == null) return;
        try {
            String errorJson = error == null ? "" : error.replace("\\", "\\\\").replace("\"", "\\\"");
            String body = "{\"id\":\"" + id + "\",\"ok\":" + ok
                    + (ok ? "" : ",\"error\":\"" + errorJson + "\"") + "}";
            HttpRequest request = HttpRequest.newBuilder()
                    .uri(URI.create(relayBaseUrl() + "/api/plugin/handshake/result"))
                    .timeout(Duration.ofSeconds(10))
                    .header("x-fhm-handshake-key", relayKey())
                    .header("Content-Type", "application/json")
                    .POST(HttpRequest.BodyPublishers.ofString(body, StandardCharsets.UTF_8))
                    .build();
            relayHttp.sendAsync(request, HttpResponse.BodyHandlers.ofString(StandardCharsets.UTF_8))
                    .thenAccept(response -> {
                        if (response.statusCode() != 200) {
                            warnRelay("回传结果 HTTP " + response.statusCode());
                        }
                    });
        } catch (Exception e) {
            warnRelay("回传结果异常：" + e.getMessage());
        }
    }

    private void warnRelay(String message) {
        long now = System.currentTimeMillis();
        if (now - lastRelayWarnAt < 30_000L) return;
        lastRelayWarnAt = now;
        getLogger().warning("启动器握手中转：" + message);
    }

    private byte[] readLimited(InputStream in, int max) throws IOException {
        byte[] buffer = new byte[max];
        int total = 0;
        int n;
        while (total < max && (n = in.read(buffer, total, max - total)) > 0) {
            total += n;
        }
        if (total >= max && in.read() >= 0) {
            throw new IOException("request body too large");
        }
        return Arrays.copyOf(buffer, total);
    }

    private void cleanupNonces(long now) {
        usedNonces.entrySet().removeIf(e -> e.getValue() <= now);
        launcherTickets.entrySet().removeIf(e -> e.getValue().expiresAt() <= now);
    }

    private UUID parseUuid(String raw) {
        if (raw == null) return null;
        String text = raw.trim().replace("-", "");
        if (text.length() != 32) return null;
        try {
            return UUID.fromString(text.substring(0, 8) + "-" + text.substring(8, 12) + "-"
                    + text.substring(12, 16) + "-" + text.substring(16, 20) + "-" + text.substring(20));
        } catch (IllegalArgumentException e) {
            return null;
        }
    }

    private String extractString(String json, String key) {
        Matcher m = Pattern.compile("\"" + Pattern.quote(key) + "\"\\s*:\\s*\"([^\"]*)\"").matcher(json);
        return m.find() ? m.group(1) : null;
    }

    private long extractLong(String json, String key, long fallback) {
        Matcher m = Pattern.compile("\"" + Pattern.quote(key) + "\"\\s*:\\s*(\\d+)").matcher(json);
        if (!m.find()) return fallback;
        try {
            return Long.parseLong(m.group(1));
        } catch (NumberFormatException e) {
            return fallback;
        }
    }

    private void sendJson(HttpExchange ex, int code, String body) throws IOException {
        byte[] bytes = body.getBytes(StandardCharsets.UTF_8);
        ex.getResponseHeaders().set("Content-Type", "application/json; charset=utf-8");
        ex.sendResponseHeaders(code, bytes.length);
        try (OutputStream os = ex.getResponseBody()) {
            os.write(bytes);
        }
    }

    private boolean isDistributed(String fileName) {
        for (Map<?, ?> entry : getConfig().getMapList("client-mods")) {
            if (fileName.equals(String.valueOf(entry.get("file")))) {
                return true;
            }
        }
        return false;
    }

    private void sendText(HttpExchange ex, int code, String body) throws IOException {
        byte[] bytes = body.getBytes(StandardCharsets.UTF_8);
        ex.getResponseHeaders().set("Content-Type", "text/plain; charset=utf-8");
        ex.sendResponseHeaders(code, bytes.length);
        if (!"HEAD".equalsIgnoreCase(ex.getRequestMethod())) {
            try (OutputStream os = ex.getResponseBody()) {
                os.write(bytes);
            }
        }
    }

    private void sendHtml(HttpExchange ex, String html) throws IOException {
        byte[] bytes = html.getBytes(StandardCharsets.UTF_8);
        ex.getResponseHeaders().set("Content-Type", "text/html; charset=utf-8");
        ex.sendResponseHeaders(200, bytes.length);
        if (!"HEAD".equalsIgnoreCase(ex.getRequestMethod())) {
            try (OutputStream os = ex.getResponseBody()) {
                os.write(bytes);
            }
        }
    }

    private void sendFile(HttpExchange ex, File file, String type) throws IOException {
        long len = file.length();
        ex.getResponseHeaders().set("Content-Type", type);
        ex.getResponseHeaders().set("Content-Disposition", "attachment; filename=\"" + file.getName() + "\"");
        ex.sendResponseHeaders(200, len);
        if ("HEAD".equalsIgnoreCase(ex.getRequestMethod())) {
            return;
        }
        try (InputStream in = Files.newInputStream(file.toPath()); OutputStream os = ex.getResponseBody()) {
            byte[] buf = new byte[8192];
            int n;
            while ((n = in.read(buf)) > 0) {
                os.write(buf, 0, n);
            }
        }
    }

    // ---------------------------------------------------------------- 资源包

    private void refreshPack(boolean announce) {
        String name = getConfig().getString("resource-pack.file", "pack.zip");
        File pack = dataFile(name);
        if (!pack.isFile()) {
            packHash = null;
            if (announce) {
                getLogger().warning("资源包不存在：" + pack.getAbsolutePath());
            }
            return;
        }
        long stamp = pack.lastModified() + pack.length();
        if (stamp == packStamp && packHash != null) {
            return;
        }
        try {
            packHash = sha1(pack);
            packStamp = stamp;
            if (packId == null) {
                packId = UUID.nameUUIDFromBytes(("fhm-pack:" + name).getBytes(StandardCharsets.UTF_8));
            }
            if (announce) {
                getLogger().info("资源包已登记：" + name + "，SHA-1=" + hex(packHash));
            }
        } catch (Exception e) {
            packHash = null;
            getLogger().log(java.util.logging.Level.WARNING, "资源包哈希计算失败", e);
        }
    }

    private byte[] sha1(File f) throws Exception {
        MessageDigest md = MessageDigest.getInstance("SHA-1");
        try (InputStream in = Files.newInputStream(f.toPath())) {
            byte[] buf = new byte[8192];
            int n;
            while ((n = in.read(buf)) > 0) {
                md.update(buf, 0, n);
            }
        }
        return md.digest();
    }

    private String hex(byte[] arr) {
        StringBuilder sb = new StringBuilder(arr.length * 2);
        for (byte b : arr) {
            sb.append(String.format("%02x", b));
        }
        return sb.toString();
    }

    private void pushPack(Player player, boolean force) {
        refreshPack(false);
        if (!getConfig().getBoolean("resource-pack.enabled", true)) {
            player.sendMessage(Component.text("[繁花梦] 资源包推送未开启", NamedTextColor.GRAY));
            return;
        }
        if (packHash == null) {
            player.sendMessage(Component.text("[繁花梦] 服务端资源包还没上传，先不用管", NamedTextColor.GRAY));
            return;
        }
        String prompt = getConfig().getString("resource-pack.prompt", "欢迎来到繁花梦，是否加载官方资源包？");
        boolean require = getConfig().getBoolean("resource-pack.require", false);
        try {
            player.setResourcePack(packId, baseUrl + "/pack.zip", packHash,
                    Component.text(prompt), require || force);
        } catch (Exception e) {
            getLogger().log(java.util.logging.Level.WARNING, "资源包推送失败", e);
        }
    }

    // ---------------------------------------------------------------- 端到端验证

    private boolean verificationEnabled() {
        return getConfig().getBoolean("verification.enabled", true);
    }

    private String mode() {
        return getConfig().getString("verification.mode", "required").toLowerCase(Locale.ROOT);
    }

    private boolean protocolEnabled() {
        return getConfig().getBoolean("protocol.enabled", true);
    }

    private Token issueToken(Player player) {
        String code = randomCode(getConfig().getInt("verification.code-length", 6));
        long ttl = getConfig().getLong("verification.timeout-seconds", 300L);
        Token token = new Token(code, System.currentTimeMillis() + ttl * 1000L);
        pending.put(player.getUniqueId(), token);
        return token;
    }

    private String randomCode(int len) {
        StringBuilder sb = new StringBuilder(len);
        for (int i = 0; i < len; i++) {
            sb.append(ALPHABET.charAt(random.nextInt(ALPHABET.length())));
        }
        return sb.toString();
    }

    private void sendKey(Player player, Token token) {
        try {
            player.sendPluginMessage(this, CH_OUT, token.code().getBytes(StandardCharsets.UTF_8));
        } catch (Exception ignored) {
            // 原版客户端没有监听器
        }
    }

    private void freeze(Player player) {
        if (!"required".equals(mode())) {
            return;
        }
        try {
            player.addPotionEffect(new PotionEffect(PotionEffectType.BLINDNESS, -1, 0, false, false, false));
            player.addPotionEffect(new PotionEffect(PotionEffectType.SLOWNESS, -1, 4, false, false, false));
        } catch (Exception ignored) {
        }
        Title title = Title.title(
                Component.text("正在验证客户端", NamedTextColor.AQUA),
                Component.text("请保持客户端组件运行", NamedTextColor.GRAY),
                Title.Times.times(Duration.ZERO, Duration.ofSeconds(3), Duration.ofMillis(500)));
        player.showTitle(title);
    }

    private void unfreeze(Player player) {
        try {
            player.removePotionEffect(PotionEffectType.BLINDNESS);
            player.removePotionEffect(PotionEffectType.SLOWNESS);
            player.clearTitle();
        } catch (Exception ignored) {
        }
    }

    private void startHandshake(Player player) {
        Token token = issueToken(player);
        acked.remove(player.getUniqueId());
        sendKey(player, token);

        if ("required".equals(mode())) {
            freeze(player);
        }

        if (getConfig().getBoolean("verification.manual-fallback", false)) {
            sendChatFallback(player, token);
        }

        if ("required".equals(mode())) {
            long timeout = getConfig().getLong("verification.ack-timeout-seconds", 10L);
            BukkitTask old = ackTasks.remove(player.getUniqueId());
            if (old != null) {
                old.cancel();
            }
            BukkitTask task = Bukkit.getScheduler().runTaskLater(this, () -> {
                ackTasks.remove(player.getUniqueId());
                Player p = Bukkit.getPlayer(player.getUniqueId());
                if (p == null || !p.isOnline()) {
                    return;
                }
                if (!acked.contains(p.getUniqueId())) {
                    kickWithNotice(p, noticeLines("verification.fail-notice"));
                }
            }, Math.max(1L, timeout * 20L));
            ackTasks.put(player.getUniqueId(), task);

            // 客户端 mod 可能晚于 Join 事件完成通道登记，补发两次密钥
            UUID uid = player.getUniqueId();
            long ackTimeout = timeout;
            for (long delay : new long[]{3L, 6L}) {
                if (delay >= ackTimeout) {
                    continue;
                }
                Bukkit.getScheduler().runTaskLater(this, () -> {
                    Player p = Bukkit.getPlayer(uid);
                    if (p == null || !p.isOnline() || acked.contains(uid)) {
                        return;
                    }
                    Token t = pending.get(uid);
                    if (t == null || t.expiresAt() <= System.currentTimeMillis()) {
                        return;
                    }
                    sendKey(p, t);
                }, delay * 20L);
            }
        }
    }

    private void sendChatFallback(Player player, Token token) {
        String cmd = "/fhm verify " + token.code();
        player.sendMessage(Component.text("[繁花梦] 密钥：", NamedTextColor.GRAY)
                .append(Component.text(token.code(), NamedTextColor.GOLD, TextDecoration.BOLD))
                .append(Component.space())
                .append(Component.text("[回传 ok]", NamedTextColor.GREEN, TextDecoration.UNDERLINED)
                        .clickEvent(ClickEvent.runCommand(cmd))
                        .hoverEvent(HoverEvent.showText(Component.text("发送 " + cmd)))));
    }

    private void kickWithNotice(Player player, List<Component> lines) {
        Component msg = Component.text("繁花梦 · 公告", NamedTextColor.RED, TextDecoration.BOLD);
        for (Component line : lines) {
            msg = msg.append(Component.newline()).append(line);
        }
        try {
            player.kick(msg);
        } catch (Exception e) {
            player.kickPlayer("繁花梦 · 验证失败");
        }
    }

    private List<Component> noticeLines(String path) {
        List<Component> out = new ArrayList<>();
        String raw = getConfig().getString(path, "");
        if (raw != null) {
            for (String line : raw.split("\\R")) {
                if (!line.isBlank()) {
                    out.add(Component.text(line.trim(), NamedTextColor.GRAY));
                }
            }
        }
        if (out.isEmpty()) {
            out.add(Component.text("启动器加密校验未通过，请使用繁花梦启动器启动游戏。", NamedTextColor.GRAY));
        }
        return out;
    }

    /** 密钥回传正确后：走协议或直接放行 */
    private void onAckVerified(Player player, String code, String source) {
        Token token = pending.get(player.getUniqueId());
        if (token == null || System.currentTimeMillis() > token.expiresAt()
                || !token.code().equalsIgnoreCase(code == null ? "" : code.trim())) {
            player.sendMessage(Component.text("[繁花梦] 密钥校验失败。", NamedTextColor.RED));
            return;
        }

        pending.remove(player.getUniqueId());
        acked.add(player.getUniqueId());
        BukkitTask ackTask = ackTasks.remove(player.getUniqueId());
        if (ackTask != null) {
            ackTask.cancel();
        }
        getLogger().info("玩家 " + player.getName() + " 客户端回传成功（" + source + "）");

        if (protocolEnabled()) {
            unfreeze(player);
            showProtocol(player);
            long timeout = getConfig().getLong("protocol.timeout-seconds", 60L);
            BukkitTask old = protocolTasks.remove(player.getUniqueId());
            if (old != null) {
                old.cancel();
            }
            BukkitTask task = Bukkit.getScheduler().runTaskLater(this, () -> {
                protocolTasks.remove(player.getUniqueId());
                Player p = Bukkit.getPlayer(player.getUniqueId());
                if (p == null || !p.isOnline() || verified.contains(p.getUniqueId())) {
                    return;
                }
                kickWithNotice(p, noticeLines("protocol.timeout-notice"));
            }, Math.max(1L, timeout * 20L));
            protocolTasks.put(player.getUniqueId(), task);
        } else {
            finalizeJoin(player, source);
        }
    }

    private void finalizeJoin(Player player, String source) {
        BukkitTask task = protocolTasks.remove(player.getUniqueId());
        if (task != null) {
            task.cancel();
        }
        verified.add(player.getUniqueId());
        saveVerified();
        unfreeze(player);
        player.sendMessage(Component.text("验证通过，欢迎来到繁花梦。", NamedTextColor.GREEN));
        player.showTitle(Title.title(
                Component.text("欢迎", NamedTextColor.AQUA),
                Component.text("繁花梦 · FHM", NamedTextColor.GRAY),
                Title.Times.times(Duration.ZERO, Duration.ofSeconds(2), Duration.ofMillis(600))));
        getLogger().info("玩家 " + player.getName() + " 完成验证并入服（" + source + "）");
    }

    private void showProtocol(Player player) {
        String title = getConfig().getString("protocol.title", "繁花梦服务器协议");
        String body = getConfig().getString("protocol.body", "");
        String accept = getConfig().getString("protocol.accept-label", "同意并进入");
        String decline = getConfig().getString("protocol.decline-label", "拒绝并断开");

        List<DialogBody> lines = new ArrayList<>();
        if (body != null) {
            for (String line : body.split("\\R")) {
                if (!line.isBlank()) {
                    lines.add(DialogBody.plainMessage(Component.text(line.trim(), NamedTextColor.WHITE)));
                }
            }
        }

        try {
            Dialog dialog = Dialog.create(builder -> builder.empty()
                    .base(DialogBase.builder(Component.text(title, NamedTextColor.AQUA))
                            .body(lines)
                            .canCloseWithEscape(false)
                            .pause(true)
                            .build())
                    .type(DialogType.confirmation(
                            ActionButton.create(Component.text(accept, NamedTextColor.GREEN),
                                    Component.text("点击后进入服务器"), 120,
                                    DialogAction.staticAction(ClickEvent.runCommand("/fhm accept"))),
                            ActionButton.create(Component.text(decline, NamedTextColor.RED),
                                    Component.text("点击后断开连接"), 120,
                                    DialogAction.staticAction(ClickEvent.runCommand("/fhm decline"))))));
            player.showDialog(dialog);
        } catch (Throwable t) {
            getLogger().warning("协议窗口打开失败，降级为聊天按钮：" + t.getMessage());
            player.sendMessage(Component.text("繁花梦 · 服务器协议", NamedTextColor.AQUA, TextDecoration.BOLD));
            for (DialogBody line : lines) {
                player.sendMessage(Component.text(body == null ? "" : body, NamedTextColor.GRAY));
                break;
            }
            player.sendMessage(Component.text("[同意并进入]", NamedTextColor.GREEN, TextDecoration.UNDERLINED)
                    .clickEvent(ClickEvent.runCommand("/fhm accept")));
            player.sendMessage(Component.text("[拒绝并断开]", NamedTextColor.RED, TextDecoration.UNDERLINED)
                    .clickEvent(ClickEvent.runCommand("/fhm decline")));
        }
    }

    // ---------------------------------------------------------------- 进服引导

    @EventHandler
    public void onJoin(PlayerJoinEvent event) {
        Player player = event.getPlayer();

        if (verificationEnabled()) {
            if (!consumeLauncherTicket(player)) {
                kickWithNotice(player, noticeLines("verification.fail-notice"));
                return;
            }
            pushPack(player, false);
            return;
        }

        pushPack(player, false);
    }

    /** 新流程：启动器已经提交过合法票据，这里只消费一次并按玩家名核对。 */
    private boolean consumeLauncherTicket(Player player) {
        UUID id = player.getUniqueId();
        LauncherTicket ticket = launcherTickets.remove(id);
        if (ticket == null || ticket.expiresAt() <= System.currentTimeMillis()) {
            return false;
        }
        if (!ticket.name().equalsIgnoreCase(player.getName())) {
            getLogger().warning("启动器票据玩家名不匹配：" + ticket.name() + " != " + player.getName());
            return false;
        }
        acked.add(id);
        pending.remove(id);
        BukkitTask ackTask = ackTasks.remove(id);
        if (ackTask != null) ackTask.cancel();
        getLogger().info("玩家 " + player.getName() + " 启动器校验通过（" + id + "）");

        if (protocolEnabled()) {
            showProtocol(player);
            long timeout = getConfig().getLong("protocol.timeout-seconds", 60L);
            BukkitTask old = protocolTasks.remove(id);
            if (old != null) old.cancel();
            BukkitTask task = Bukkit.getScheduler().runTaskLater(this, () -> {
                protocolTasks.remove(id);
                Player p = Bukkit.getPlayer(id);
                if (p == null || !p.isOnline() || verified.contains(id)) return;
                kickWithNotice(p, noticeLines("protocol.timeout-notice"));
            }, Math.max(1L, timeout * 20L));
            protocolTasks.put(id, task);
        } else {
            finalizeJoin(player, "启动器加密校验");
        }
        return true;
    }

    @EventHandler
    public void onQuit(PlayerQuitEvent event) {
        UUID id = event.getPlayer().getUniqueId();
        pending.remove(id);
        acked.remove(id);
        for (Map<UUID, BukkitTask> map : List.of(ackTasks, protocolTasks)) {
            BukkitTask task = map.remove(id);
            if (task != null) {
                task.cancel();
            }
        }
    }

    // ---------------------------------------------------------------- 聊天组件

    private List<Component> linkLines() {
        List<Component> out = new ArrayList<>();
        out.add(Component.text("  ▸ ", NamedTextColor.DARK_GRAY)
                .append(Component.text("安装说明页", NamedTextColor.WHITE))
                .append(Component.space())
                .append(Component.text("[打开]", NamedTextColor.GREEN, TextDecoration.UNDERLINED)
                        .clickEvent(ClickEvent.openUrl(baseUrl + "/"))
                        .hoverEvent(HoverEvent.showText(Component.text("浏览器打开 " + baseUrl + "/")))));

        for (Map<?, ?> m : getConfig().getMapList("client-mods")) {
            String file = String.valueOf(m.get("file"));
            String label = m.containsKey("name") ? String.valueOf(m.get("name")) : file;
            String note = m.containsKey("note") ? String.valueOf(m.get("note")) : null;
            File f = new File(new File(getDataFolder(), "clientmods"), file);
            Component c = Component.text("  ▸ ", NamedTextColor.DARK_GRAY)
                    .append(Component.text(label + "（" + file + "）", NamedTextColor.WHITE))
                    .append(Component.space())
                    .append(Component.text("[下载]", NamedTextColor.GREEN, TextDecoration.UNDERLINED)
                            .clickEvent(ClickEvent.openUrl(baseUrl + "/client/" + file))
                            .hoverEvent(HoverEvent.showText(Component.text(
                                    f.isFile() ? "点击下载 " + file : "还没上传到服务端：" + file))));
            if (note != null) {
                c = c.append(Component.text("  " + note, NamedTextColor.DARK_GRAY));
            }
            out.add(c);
        }
        return out;
    }

    private Component addressLine() {
        return Component.text("  服务器地址：", NamedTextColor.GRAY)
                .append(Component.text(serverAddress(), NamedTextColor.AQUA, TextDecoration.BOLD)
                        .clickEvent(ClickEvent.copyToClipboard(serverAddress()))
                        .hoverEvent(HoverEvent.showText(Component.text("点击复制"))));
    }

    // ---------------------------------------------------------------- 说明页

    private String page() {
        String address = serverAddress();
        StringBuilder sb = new StringBuilder();
        sb.append("<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">");
        sb.append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
        sb.append("<title>繁花梦 · 启动器准备</title><style>");
        sb.append("body{margin:0;background:#0e1114;color:#d6dde2;font:15px/1.7 -apple-system,Segoe UI,Noto Sans SC,sans-serif}");
        sb.append(".wrap{max-width:720px;margin:0 auto;padding:48px 24px}");
        sb.append("h1{font-size:20px;letter-spacing:.5px;margin:0 0 6px;border-left:3px solid #38c4ad;padding-left:12px}");
        sb.append(".sub{color:#7d8a93;margin:0 0 32px;font-size:13px}");
        sb.append("ol{padding-left:20px;margin:0}");
        sb.append("li{margin:0 0 20px}");
        sb.append(".box{border:1px solid #232a30;padding:14px 16px;margin:10px 0}");
        sb.append("a{color:#38c4ad;text-decoration:none;border-bottom:1px solid rgba(56,196,173,.4)}");
        sb.append("code{background:#161b1f;padding:2px 6px;border:1px solid #232a30;font-size:13px}");
        sb.append(".tag{color:#7d8a93;font-size:12px}");
        sb.append("footer{margin-top:36px;padding-top:16px;border-top:1px solid #232a30;color:#5d6a73;font-size:12px}");
        sb.append("</style></head><body><div class=\"wrap\">");
        sb.append("<h1>繁花梦 · 启动器准备</h1>");
        sb.append("<p class=\"sub\">Paper · 进服校验由繁花梦启动器完成，不再需要安装客户端 mod</p>");
        sb.append("<ol>");

        sb.append("<li><b>第 1 步：下载繁花梦启动器</b></li>");
        sb.append("<p class=\"tag\">启动器会随服务端更新，进服前自动完成加密校验。</p>");
        sb.append("<li><b>第 2 步：登录 Microsoft 正版账户</b></li>");
        sb.append("<li><b>第 3 步：点启动，等待校验通过</b><div class=\"box\">");
        sb.append("<p>启动器会向服务端提交一次性加密票据，服务端解密成功后才放行。</p>");
        sb.append("<p class=\"tag\">使用其他启动器无法生成合法票据，会被服务端拒绝进服。</p></div></li>");
        sb.append("<li><b>第 4 步：同意服务器协议</b>");
        sb.append("<p>地址 <code>").append(escape(address)).append("</code>；进服后会弹出服务器协议，同意即可进入。</p></li>");
        sb.append("</ol>");

        sb.append("<footer>繁花梦 FHM · FHMClientKit · 启动器加密准入 · 端口 ").append(boundPort)
                .append("</footer>");
        sb.append("</div></body></html>");
        return sb.toString();
    }

    private String escape(String s) {
        if (s == null) {
            return "";
        }
        return s.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;").replace("\"", "&quot;");
    }

    // ---------------------------------------------------------------- 命令

    @Override
    public boolean onCommand(CommandSender sender, Command command, String label, String[] args) {
        String sub = args.length == 0 ? "" : args[0].toLowerCase(Locale.ROOT);
        switch (sub) {
            case "accept" -> {
                if (!(sender instanceof Player p)) {
                    return true;
                }
                if (verified.contains(p.getUniqueId())) {
                    return true;
                }
                if (!acked.contains(p.getUniqueId())) {
                    p.sendMessage(Component.text("[繁花梦] 还没有通过客户端验证。", NamedTextColor.RED));
                    return true;
                }
                finalizeJoin(p, "同意服务器协议");
            }
            case "decline" -> {
                if (!(sender instanceof Player p)) {
                    return true;
                }
                kickWithNotice(p, List.of(
                        Component.text("你拒绝了服务器协议。", NamedTextColor.GRAY),
                        Component.text("如果改变主意，重新进服即可再次确认。", NamedTextColor.GRAY)));
            }
            case "verify" -> {
                sender.sendMessage(Component.text("[繁花梦] 进服校验已改为启动器自动完成，不再需要手动回传密钥。",
                        NamedTextColor.GRAY));
            }
            case "reset" -> {
                if (!sender.hasPermission("fhm.admin")) {
                    sender.sendMessage("没有权限");
                    return true;
                }
                if (args.length < 2) {
                    sender.sendMessage("用法：/fhm reset <玩家名>");
                    return true;
                }
                Player target = Bukkit.getPlayerExact(args[1]);
                if (target == null) {
                    sender.sendMessage("玩家不在线：" + args[1]);
                    return true;
                }
                verified.remove(target.getUniqueId());
                acked.remove(target.getUniqueId());
                launcherTickets.remove(target.getUniqueId());
                saveVerified();
                sender.sendMessage("已清除 " + target.getName() + " 的状态；请用繁花梦启动器重新启动游戏进服");
            }
            case "pack" -> {
                if (sender instanceof Player p) {
                    pushPack(p, false);
                } else {
                    for (Player p : getServer().getOnlinePlayers()) {
                        pushPack(p, false);
                    }
                }
                sender.sendMessage("已推送资源包");
            }
            case "reload" -> {
                if (!sender.hasPermission("fhm.admin")) {
                    sender.sendMessage("没有权限");
                    return true;
                }
                reloadConfig();
                ensureDirs();
                restartHttp();
                refreshPack(true);
                sender.sendMessage("已重载：入口 " + baseUrl + "，资源包 " + (packHash == null ? "未配置" : hex(packHash)));
            }
            case "info" -> {
                sender.sendMessage("入口：" + baseUrl);
                sender.sendMessage("HTTP：" + (http == null ? "未运行" : "运行中，端口 " + boundPort));
                sender.sendMessage("准入：启动器加密票据，票据有效期 "
                        + getConfig().getLong("verification.launcher-ticket-seconds", 180L) + "s");
                sender.sendMessage("协议：" + (protocolEnabled() ? getConfig().getString("protocol.title") : "关闭")
                        + "，超时 " + getConfig().getLong("protocol.timeout-seconds", 60L) + "s");
                sender.sendMessage("已验证 " + verified.size() + " 人，待进服票据 " + launcherTickets.size() + " 张");
                sender.sendMessage("握手端点：POST " + baseUrl + "/handshake（AES-256-GCM）");
            }
            default -> sender.sendMessage("用法：/fhm [accept|decline|reset <玩家>|pack|reload|info]");
        }
        return true;
    }

    @Override
    public List<String> onTabComplete(CommandSender sender, Command command, String alias, String[] args) {
        if (args.length == 1) {
            return Arrays.asList("accept", "decline", "reset", "pack", "reload", "info");
        }
        if (args.length == 2 && "reset".equalsIgnoreCase(args[0])) {
            List<String> names = new ArrayList<>();
            for (Player p : getServer().getOnlinePlayers()) {
                names.add(p.getName());
            }
            return names;
        }
        return List.of();
    }
}
