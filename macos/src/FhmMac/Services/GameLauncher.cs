using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FhmMac.Models;

namespace FhmMac.Services;

public sealed class LaunchOptions
{
    public string VersionId { get; set; } = "";
    public string PlayerName { get; set; } = "";
    public string Uuid { get; set; } = "";
    public string AccessToken { get; set; } = "0";
    public string UserType { get; set; } = "msa";
    public string Xuid { get; set; } = "0";
    public string ClientId { get; set; } = "0";
    public string GameDir { get; set; } = "";
    public int MemoryMb { get; set; } = 4096;
    public int Width { get; set; } = 1280;
    public int Height { get; set; } = 720;
    public bool Fullscreen { get; set; }
    public string JvmArgs { get; set; } = "";
    public string JavaPath { get; set; } = "";
    public int JavaMajor { get; set; }
    public string ServerAddress { get; set; } = "";
    public bool AutoConnect { get; set; }
}

/// <summary>
/// 版本继承解析 + 平台规则过滤 + natives 解压 + 变量替换，最终拉起 java 进程。
/// macOS 必须带 -XstartOnFirstThread（LWJGL3 要求），classpath 用冒号分隔。
/// </summary>
public static class GameLauncher
{
    private static readonly string[] PlaceholderKeys =
    {
        "auth_player_name", "version_name", "game_directory", "assets_root", "assets_index_name",
        "auth_uuid", "auth_access_token", "auth_session", "clientid", "auth_xuid", "user_type",
        "version_type", "natives_directory", "launcher_name", "launcher_version", "classpath",
        "classpath_separator", "library_directory", "resolution_width", "resolution_height"
    };

    public static Process Launch(LaunchOptions o, out string commandLine)
    {
        if (string.IsNullOrWhiteSpace(o.VersionId)) throw new InvalidOperationException("未选择游戏版本");
        if (!GameInstaller.IsInstalled(o.VersionId))
            throw new InvalidOperationException($"版本 {o.VersionId} 尚未安装，请先准备整合包");

        var physicalMb = PlatformInfo.TotalPhysicalMb();
                // 原来上限是「物理内存 - 1G、下限 512」：内存探测异常时会把 Xmx 压到 512M，反而更容易 OOM
        var memCap = physicalMb < 2048 ? 8192 : (int)Math.Max(1024, physicalMb - Math.Max(1024, physicalMb / 8));
        o.MemoryMb = Math.Clamp(o.MemoryMb, 1024, memCap);
        o.Width = Math.Clamp(o.Width, 320, 7680);
        o.Height = Math.Clamp(o.Height, 240, 4320);

        var plan = GetPlan(o.VersionId);
        var nativesDir = Path.Combine(DataPaths.Versions, o.VersionId, "natives");
        Directory.CreateDirectory(nativesDir);
        if (!NativesReady(o.VersionId, nativesDir)) PrepareVersion(o.VersionId);
        if (!File.Exists(plan.ClientJar)) throw new InvalidOperationException("客户端 jar 缺失，请重新安装版本");

        var values = new Dictionary<string, string>
        {
            ["auth_player_name"] = o.PlayerName,
            ["version_name"] = o.VersionId,
            ["game_directory"] = o.GameDir,
            ["assets_root"] = DataPaths.Assets,
            ["assets_index_name"] = plan.AssetIndex,
            ["auth_uuid"] = string.IsNullOrWhiteSpace(o.Uuid) ? OfflineUuid(o.PlayerName) : o.Uuid,
            ["auth_access_token"] = string.IsNullOrWhiteSpace(o.AccessToken) ? "0" : o.AccessToken,
            ["auth_session"] = string.IsNullOrWhiteSpace(o.Uuid) || string.IsNullOrWhiteSpace(o.AccessToken) || o.AccessToken == "0"
                ? "-" : $"token:{o.AccessToken}:{o.Uuid}",
            ["clientid"] = string.IsNullOrWhiteSpace(o.ClientId) ? "0" : o.ClientId,
            ["auth_xuid"] = string.IsNullOrWhiteSpace(o.Xuid) ? "0" : o.Xuid,
            ["user_type"] = string.IsNullOrWhiteSpace(o.UserType) ? "msa" : o.UserType,
            ["version_type"] = plan.VersionType,
            ["natives_directory"] = nativesDir,
            ["launcher_name"] = "FhmLauncher",
            ["launcher_version"] = PlatformInfo.AppVersion,
            ["classpath"] = plan.Classpath,
            ["classpath_separator"] = ":",
            ["library_directory"] = DataPaths.Libraries,
            ["resolution_width"] = o.Width.ToString(),
            ["resolution_height"] = o.Height.ToString()
        };

        var jvmArgs = new List<string>
        {
            $"-Xmx{o.MemoryMb}M",
            $"-Xms{Math.Min(o.MemoryMb, 2048)}M",
            "-XX:+UseG1GC",
            "-XX:+ParallelRefProcEnabled",
            "-XX:MaxGCPauseMillis=200",
            "-XX:+UnlockExperimentalVMOptions",
            "-XX:G1NewSizePercent=30",
            "-XX:G1MaxNewSizePercent=40",
            "-XX:G1HeapRegionSize=8M",
            "-XX:G1ReservePercent=20",
            "-XX:G1MixedGCCountTarget=4",
            "-XX:InitiatingHeapOccupancyPercent=15",
            "-XX:SurvivorRatio=32",
            "-XX:MaxTenuringThreshold=1",
            "-Dfile.encoding=UTF-8",
            "-Djava.library.path=" + nativesDir,
            "-Dminecraft.launcher.brand=FhmLauncher",
            $"-Dminecraft.launcher.version={PlatformInfo.AppVersion}",
            "-Dapple.awt.application.appearance=system"
        };

        if (!string.IsNullOrWhiteSpace(o.JvmArgs))
            foreach (var token in SplitArgs(o.JvmArgs)) jvmArgs.Add(token);

        var versionJvm = plan.JvmTemplates;
        foreach (var arg in versionJvm) jvmArgs.Add(Substitute(arg, values));

        // macOS LWJGL3 必须在主线程启动；版本 JSON 有的写、有的漏，这里兜底
        if (!jvmArgs.Any(a => a.Contains("startOnFirstThread", StringComparison.OrdinalIgnoreCase)))
            jvmArgs.Add("-XstartOnFirstThread");

        if (!versionJvm.Any(a => a.Contains("${classpath") || a == "-cp" || a == "-classpath"))
        {
            jvmArgs.Add("-cp");
            jvmArgs.Add(plan.Classpath);
        }
        jvmArgs.Add(plan.MainClass);

        var gameArgs = plan.GameTemplates.Count > 0
            ? plan.GameTemplates.Select(a => Substitute(a, values)).ToList()
            : SplitArgs(plan.LegacyGameArgs ?? "").Select(a => Substitute(a, values)).ToList();

        if (o.Fullscreen) gameArgs.Add("--fullscreen");
        else
        {
            gameArgs.Add("--width");
            gameArgs.Add(o.Width.ToString());
            gameArgs.Add("--height");
            gameArgs.Add(o.Height.ToString());
        }

        if (o.AutoConnect && !string.IsNullOrWhiteSpace(o.ServerAddress) && plan.QuickPlay)
        {
            gameArgs.Add("--quickPlayMultiplayer");
            gameArgs.Add(WithDefaultPort(o.ServerAddress));
        }

        var java = o.JavaPath;
        if (string.IsNullOrWhiteSpace(java) || !File.Exists(java))
            throw new InvalidOperationException("Java 运行时未就绪，请在设置里选择或自动下载 Java");
        var required = plan.RequiredJava;
        if (required > 0 && o.JavaMajor > 0 && o.JavaMajor < required)
            throw new InvalidOperationException($"该版本需要 Java {required}，当前选择的是 Java {o.JavaMajor}");

        var args = new List<string>(jvmArgs);
        args.AddRange(gameArgs);
        commandLine = RedactCommandLine(string.Join(" ", args.Select(Quote)), o);

        var psi = new ProcessStartInfo
        {
            FileName = java,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = o.GameDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        var javaHome = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(java)!, ".."));
        psi.Environment["JAVA_HOME"] = javaHome;

        Directory.CreateDirectory(DataPaths.Logs);
        var logPath = Path.Combine(DataPaths.Logs, "launcher.log");
        try
        {
            File.WriteAllText(logPath,
                $"[FhmLauncher] {DateTime.Now:s} launch {o.VersionId}{Environment.NewLine}[cmd] {java} {commandLine}{Environment.NewLine}",
                new UTF8Encoding(false));
        }
        catch { }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => AppendLog(logPath, e.Data);
        process.ErrorDataReceived += (_, e) => AppendLog(logPath, e.Data);
        if (!process.Start()) throw new InvalidOperationException("游戏进程启动失败");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    // stdout/stderr 两条回调线程同时往一个文件里追加，原来没有锁：偶发 IOException 被 catch 吞掉，
    // 而那几行往往正好是崩溃堆栈，排查时凭空少了关键信息
    private static readonly object LogLock = new();

    private static void AppendLog(string path, string? line)
    {
        if (string.IsNullOrEmpty(line)) return;
        lock (LogLock)
        {
            try { File.AppendAllText(path, line + Environment.NewLine, new UTF8Encoding(false)); } catch { }
        }
    }

    public sealed class VersionPlan
    {
        public List<string> ChainPaths { get; set; } = new();
        public List<long> ChainTicks { get; set; } = new();
        public string ClientJar { get; set; } = "";
        public string Classpath { get; set; } = "";
        public string MainClass { get; set; } = "net.minecraft.client.main.Main";
        public string AssetIndex { get; set; } = "legacy";
        public string VersionType { get; set; } = "release";
        public List<string> JvmTemplates { get; set; } = new();
        public List<string> GameTemplates { get; set; } = new();
        public string LegacyGameArgs { get; set; } = "";
        public int RequiredJava { get; set; }
        public bool QuickPlay { get; set; }

        public bool IsValid()
        {
            if (ChainPaths.Count == 0 || ChainPaths.Count != ChainTicks.Count) return false;
            for (var i = 0; i < ChainPaths.Count; i++)
            {
                try
                {
                    if (!File.Exists(ChainPaths[i])) return false;
                    if (File.GetLastWriteTimeUtc(ChainPaths[i]).Ticks != ChainTicks[i]) return false;
                }
                catch { return false; }
            }
            if (string.IsNullOrWhiteSpace(Classpath) || string.IsNullOrWhiteSpace(ClientJar)) return false;
            foreach (var path in Classpath.Split(':', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!File.Exists(path)) return false;
                if (GameInstaller.IsForeignPlatformNatives(path) || GameInstaller.IsForeignArchNatives(path, PlatformInfo.IsArm64))
                    return false;
            }
            return File.Exists(ClientJar);
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, VersionPlan> PlanCache = new();
    private static readonly object PlanLock = new();

    private static string PlanPath(string id) => Path.Combine(DataPaths.Versions, id, "fhm-plan-mac.json");

    public static VersionPlan GetPlan(string id)
    {
        if (!DataPaths.IsSafeId(id)) throw new InvalidOperationException("版本标识包含非法字符，已拒绝读取版本计划");
        lock (PlanLock)
        {
            if (PlanCache.TryGetValue(id, out var cached) && cached.IsValid()) return cached;
            try
            {
                var saved = JsonSerializer.Deserialize<VersionPlan>(File.ReadAllText(PlanPath(id)));
                if (saved != null && saved.IsValid())
                {
                    PlanCache[id] = saved;
                    return saved;
                }
            }
            catch { }

            var plan = BuildPlan(id);
            PlanCache[id] = plan;
            try { File.WriteAllText(PlanPath(id), JsonSerializer.Serialize(plan, JsonOptions.Indented)); } catch { }
            return plan;
        }
    }

    private static VersionPlan BuildPlan(string id)
    {
        var chain = LoadChain(id);
        var plan = new VersionPlan
        {
            MainClass = chain.Select(n => J.Str(J.Node(n, "mainClass"))).FirstOrDefault(s => s.Length > 0) ?? "net.minecraft.client.main.Main",
            AssetIndex = chain.Select(n => J.Str(J.Node(J.Node(n, "assetIndex"), "id"))).FirstOrDefault(s => s.Length > 0) ?? "legacy",
            VersionType = chain.Select(n => J.Str(J.Node(n, "type"))).FirstOrDefault(s => s.Length > 0) ?? "release",
            RequiredJava = chain.Select(n => J.Int(J.Node(J.Node(n, "javaVersion"), "majorVersion"))).FirstOrDefault(v => v > 0),
            QuickPlay = SupportsQuickPlay(chain),
            JvmTemplates = CollectArguments(chain, "jvm"),
            GameTemplates = CollectArguments(chain, "game"),
            LegacyGameArgs = chain.Select(n => J.Str(J.Node(n, "minecraftArguments"))).FirstOrDefault(s => s.Length > 0) ?? ""
        };

        foreach (var node in chain) plan.ChainPaths.Add(VersionJsonPath(node));
        foreach (var path in plan.ChainPaths) plan.ChainTicks.Add(File.GetLastWriteTimeUtc(path).Ticks);

        var libraries = new List<(string Name, string Path)>();
        foreach (var node in chain)
        {
            foreach (var lib in J.Array(J.Node(node, "libraries")))
            {
                if (!GameInstaller.RulesAllow(J.Node(lib, "rules"))) continue;
                var path = J.Str(J.Node(J.Node(J.Node(lib, "downloads"), "artifact"), "path"));
                if (string.IsNullOrWhiteSpace(path)) path = PathFromName(J.Str(J.Node(lib, "name")));
                if (string.IsNullOrWhiteSpace(path)) continue;
                var full = GameInstaller.SafeLibraryPath(path);
                if (full == null) continue;
                if (GameInstaller.IsForeignArchNatives(full, PlatformInfo.IsArm64) || GameInstaller.IsForeignPlatformNatives(full)) continue;
                if (libraries.Any(x => x.Path.Equals(full, StringComparison.Ordinal))) continue;
                libraries.Add((J.Str(J.Node(lib, "name")), full));
            }
        }

        string? clientJar = null;
        foreach (var node in chain)
        {
            var jarId = J.Str(J.Node(node, "jar"));
            if (!DataPaths.IsSafeId(jarId)) jarId = null;
            var candidate = !string.IsNullOrWhiteSpace(jarId)
                ? Path.Combine(DataPaths.Versions, jarId!, jarId + ".jar")
                : Path.Combine(Path.GetDirectoryName(VersionJsonPath(node))!, Path.GetFileName(Path.GetDirectoryName(VersionJsonPath(node)))! + ".jar");
            if (File.Exists(candidate)) { clientJar = candidate; break; }
            if (J.Node(J.Node(node, "downloads"), "client") != null) { clientJar = candidate; break; }
        }
        if (clientJar == null)
        {
            var vanillaId = FindVanillaProvider(chain);
            if (!DataPaths.IsSafeId(vanillaId)) throw new InvalidOperationException("版本清单中的客户端标识非法，已拒绝启动");
            clientJar = Path.Combine(DataPaths.Versions, vanillaId, vanillaId + ".jar");
        }
        if (!File.Exists(clientJar)) throw new InvalidOperationException("客户端 jar 缺失，请重新安装版本");

        var missing = libraries.Where(l => !File.Exists(l.Path)).Select(l => Path.GetFileName(l.Path)).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException($"缺少 {missing.Count} 个依赖库（首个：{missing[0]}），请重新安装该版本后启动");

        plan.ClientJar = clientJar;
        plan.Classpath = string.Join(":", libraries.Select(l => l.Path).Append(clientJar));
        PrepareVersion(id);
        return plan;
    }

    private static string VersionJsonPath(JsonNode node)
    {
        var id = J.Str(J.Node(node, "id"));
        if (!DataPaths.IsSafeId(id)) return Path.Combine(DataPaths.Versions, "__invalid__", "__invalid__.json");
        return Path.Combine(DataPaths.Versions, id, id + ".json");
    }

    private static string FindVanillaProvider(List<JsonNode> chain)
    {
        foreach (var node in chain)
            if (J.Node(node, "inheritsFrom") == null) return J.Str(J.Node(node, "id"));
        return J.Str(J.Node(chain[^1], "id"));
    }

    private static List<string> CollectArguments(List<JsonNode> chain, string section)
    {
        var result = new List<string>();
        foreach (var node in chain)
        {
            foreach (var item in J.Array(J.Node(J.Node(node, "arguments"), section)))
            {
                if (item is JsonObject obj)
                {
                    if (!GameInstaller.RulesAllow(J.Node(obj, "rules"))) continue;
                    var value = J.Node(obj, "value");
                    if (value is JsonArray arr)
                        foreach (var v in arr) AddIfNotBlank(result, J.Str(v));
                    else AddIfNotBlank(result, J.Str(value));
                }
                else AddIfNotBlank(result, J.Str(item));
            }
        }
        return result;
    }

    private static void AddIfNotBlank(List<string> list, string value)
    {
        if (!string.IsNullOrWhiteSpace(value)) list.Add(value);
    }

    private static string Substitute(string input, Dictionary<string, string> values)
    {
        if (string.IsNullOrEmpty(input)) return input;
        foreach (var key in PlaceholderKeys)
            input = input.Replace("${" + key + "}", values.TryGetValue(key, out var v) ? v : "");
        if (input.Contains("${")) input = Regex.Replace(input, "\\$\\{[^}]+\\}", "");
        return input;
    }

    public static List<string> SplitArgs(string line)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        foreach (var ch in line)
        {
            if (ch == '"') { quoted = !quoted; continue; }
            if (char.IsWhiteSpace(ch) && !quoted)
            {
                if (sb.Length > 0) { list.Add(sb.ToString()); sb.Clear(); }
                continue;
            }
            sb.Append(ch);
        }
        if (sb.Length > 0) list.Add(sb.ToString());
        return list;
    }

    private static string RedactCommandLine(string line, LaunchOptions o)
    {
        if (!string.IsNullOrWhiteSpace(o.AccessToken) && o.AccessToken != "0")
            line = line.Replace(o.AccessToken, "***", StringComparison.Ordinal);
        return line;
    }

    private static string Quote(string arg) => arg.Contains(' ') ? "\"" + arg + "\"" : arg;

    /// <summary>离线 UUID：与 Java UUID.nameUUIDFromBytes("OfflinePlayer:"+name) 一致。</summary>
    public static string OfflineUuid(string name)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x30);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        var hex = Convert.ToHexString(bytes).ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }

    private static string WithDefaultPort(string address) => address.Contains(':') ? address : address + ":25565";

    private static bool SupportsQuickPlay(List<JsonNode> chain)
    {
        var vanillaId = chain.Select(n => J.Str(J.Node(n, "id")))
            .LastOrDefault(id => Regex.IsMatch(id, "^\\d+\\.\\d+")) ?? "";
        var m = Regex.Match(vanillaId, "^(\\d+)\\.(\\d+)");
        if (!m.Success) return false;
        var major = int.Parse(m.Groups[1].Value);
        var minor = int.Parse(m.Groups[2].Value);
        return major > 1 || (major == 1 && minor >= 20);
    }

    public static int RequiredJavaMajor(string versionId)
    {
        try { return GetPlan(versionId).RequiredJava; }
        catch { return 0; }
    }

    private static string PathFromName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var parts = name.Split(':');
        if (parts.Length < 3) return "";
        var group = parts[0].Replace('.', '/');
        var artifact = parts[1];
        var version = parts[2];
        var classifier = parts.Length > 3 ? "-" + parts[3] : "";
        return $"{group}/{artifact}/{version}/{artifact}-{version}{classifier}.jar";
    }

    // ---------------- 版本链与 natives ----------------

    private sealed class ChainEntry
    {
        public List<string> Paths = new();
        public List<long> Ticks = new();
        public List<JsonNode> Nodes = new();
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ChainEntry> ChainCache = new();

    public static List<JsonNode> LoadChain(string id)
    {
        if (!DataPaths.IsSafeId(id)) throw new InvalidOperationException("版本标识包含非法字符");
        if (ChainCache.TryGetValue(id, out var hit) && ChainValid(hit)) return hit.Nodes;

        var nodes = new List<JsonNode>();
        var paths = new List<string>();
        var current = id;
        for (var depth = 0; depth < 10; depth++)
        {
            if (!DataPaths.IsSafeId(current)) break;
            var path = Path.Combine(DataPaths.Versions, current, current + ".json");
            if (!File.Exists(path)) break;
            JsonNode? node;
            try { node = JsonNode.Parse(File.ReadAllText(path)); }
            catch { break; }
            if (node is not JsonObject) break;
            nodes.Add(node);
            paths.Add(path);
            var parent = J.Str(J.Node(node, "inheritsFrom"));
            if (string.IsNullOrWhiteSpace(parent) || parent == current) break;
            current = parent;
        }
        if (nodes.Count == 0) throw new InvalidOperationException($"版本 {id} 的清单不存在，请重新安装");

        var entry = new ChainEntry { Nodes = nodes, Paths = paths };
        foreach (var p in paths) entry.Ticks.Add(File.GetLastWriteTimeUtc(p).Ticks);
        ChainCache[id] = entry;
        return nodes;
    }

    private static bool ChainValid(ChainEntry entry)
    {
        if (entry.Paths.Count == 0 || entry.Paths.Count != entry.Ticks.Count) return false;
        for (var i = 0; i < entry.Paths.Count; i++)
        {
            try
            {
                if (!File.Exists(entry.Paths[i])) return false;
                if (File.GetLastWriteTimeUtc(entry.Paths[i]).Ticks != entry.Ticks[i]) return false;
            }
            catch { return false; }
        }
        return true;
    }

    private const string NativesStampName = ".fhm-natives.stamp";

    private static long VersionStamp(string id)
    {
        try { return File.GetLastWriteTimeUtc(Path.Combine(DataPaths.Versions, id, id + ".json")).Ticks; }
        catch { return 0; }
    }

    private static bool NativesReady(string id, string nativesDir)
    {
        if (!Directory.Exists(nativesDir)) return false;
        try
        {
            var ready = File.ReadAllText(Path.Combine(nativesDir, ".fhm-ready")).Trim();
            if (ready != VersionStamp(id).ToString()) return false;
            var jars = CollectNativeJars(LoadChain(id));
            var signature = NativeSignature(jars);
            if (File.Exists(Path.Combine(nativesDir, NativesStampName)) &&
                File.ReadAllText(Path.Combine(nativesDir, NativesStampName)).Trim() == signature)
            {
                var manifest = Path.Combine(nativesDir, ".fhm-natives.manifest");
                if (!File.Exists(manifest)) return false;
                foreach (var rel in File.ReadAllLines(manifest))
                {
                    if (string.IsNullOrWhiteSpace(rel)) continue;
                    if (!File.Exists(Path.Combine(nativesDir, rel))) return false;
                }
                return true;
            }
        }
        catch { }
        return false;
    }

    private static void MarkPrepared(string id)
    {
        try
        {
            File.WriteAllText(Path.Combine(DataPaths.Versions, id, "natives", ".fhm-ready"), VersionStamp(id).ToString());
        }
        catch { }
    }

    /// <summary>预热当前版本：解析清单 + 提前解压 natives，点启动时这一步基本免费。</summary>
    public static void PrepareVersion(string id)
    {
        var nativesDir = Path.Combine(DataPaths.Versions, id, "natives");
        if (NativesReady(id, nativesDir)) return;
        var chain = LoadChain(id);
        EnsureNatives(nativesDir, CollectNativeJars(chain));
        MarkPrepared(id);
    }

    private static List<(string Jar, string Sub)> CollectNativeJars(List<JsonNode> chain)
    {
        var jars = new List<(string, string)>();
        foreach (var node in chain)
        {
            foreach (var lib in J.Array(J.Node(node, "libraries")))
            {
                if (!GameInstaller.RulesAllow(J.Node(lib, "rules"))) continue;
                var path = J.Str(J.Node(J.Node(J.Node(lib, "downloads"), "artifact"), "path"));
                if (string.IsNullOrWhiteSpace(path)) path = PathFromName(J.Str(J.Node(lib, "name")));
                if (string.IsNullOrWhiteSpace(path)) continue;
                if (!GameInstaller.IsMacNatives(path)) continue;
                var full = GameInstaller.SafeLibraryPath(path);
                if (full != null && File.Exists(full)) jars.Add((full, GameInstaller.NativeSubdir(path)));
            }
        }
        return jars.GroupBy(x => x.Item1).Select(g => g.First()).ToList();
    }

    private static void EnsureNatives(string nativesDir, List<(string Jar, string Sub)> jars)
    {
        Directory.CreateDirectory(nativesDir);
        var stampPath = Path.Combine(nativesDir, NativesStampName);
        var manifestPath = Path.Combine(nativesDir, ".fhm-natives.manifest");
        var signature = NativeSignature(jars);
        try
        {
            if (File.Exists(stampPath) && File.ReadAllText(stampPath).Trim() == signature && File.Exists(manifestPath))
            {
                var files = File.ReadAllLines(manifestPath);
                if (files.Length > 0 && files.All(rel => File.Exists(Path.Combine(nativesDir, rel)))) return;
            }
        }
        catch { }

        // 清空旧的 natives（只删本目录内容，避免旧 dylib 混进新版本）
        try
        {
            foreach (var file in Directory.EnumerateFiles(nativesDir)) File.Delete(file);
            foreach (var dir in Directory.EnumerateDirectories(nativesDir)) Directory.Delete(dir, true);
        }
        catch { }

        var extracted = new List<string>();
        foreach (var (jar, sub) in jars)
        {
            try { extracted.AddRange(GameInstaller.ExtractNatives(jar, nativesDir, sub)); }
            catch (Exception ex)
            {
                try
                {
                    File.AppendAllText(Path.Combine(DataPaths.Logs, "natives-error.log"),
                        $"{DateTime.Now:s} {Path.GetFileName(jar)} {ex.Message}{Environment.NewLine}");
                }
                catch { }
                throw;
            }
        }
        var manifest = extracted
            .Select(p => Path.GetRelativePath(nativesDir, Path.GetFullPath(p)))
            .Distinct()
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
        File.WriteAllLines(manifestPath, manifest);
        File.WriteAllText(stampPath, signature);
    }

    private static string NativeSignature(List<(string Jar, string Sub)> jars)
    {
        var sb = new StringBuilder();
        foreach (var (jar, sub) in jars.OrderBy(j => j.Jar, StringComparer.Ordinal))
        {
            try { sb.Append(jar).Append('|').Append(new FileInfo(jar).Length).Append('|').Append(File.GetLastWriteTimeUtc(jar).Ticks).Append('|').Append(sub).Append('\n'); }
            catch { }
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }
}
