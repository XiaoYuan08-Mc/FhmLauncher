using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FhmLauncher.Models;

namespace FhmLauncher.Services;

/// <summary>启动参数（由设置页与实例信息组装）。</summary>
public class LaunchOptions
{
    public string VersionId { get; set; } = "";
    public string PlayerName { get; set; } = "Player";
    public string Uuid { get; set; } = "";
    public string AccessToken { get; set; } = "";
    public string UserType { get; set; } = "msa";
    /// <summary>Only set after the launcher API has validated the Minecraft token and issued a join ticket.</summary>
    public bool PremiumVerified { get; set; }
    public string Xuid { get; set; } = "0";
    public string ClientId { get; set; } = "0";
    public string GameDir { get; set; } = "";
    public int MemoryMb { get; set; } = 2048;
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
/// 版本继承解析 + 规则过滤 + natives 解压 + 变量替换，最终拉起 java 进程。
/// 支持原版（arguments / minecraftArguments）与 Fabric（inheritsFrom 继承链）。
/// </summary>
public class GameLauncher
{
    public static readonly string[] PlaceholderKeys =
    {
        "auth_player_name", "version_name", "game_directory", "assets_root", "assets_index_name",
        "auth_uuid", "auth_access_token", "auth_session", "clientid", "auth_xuid", "user_type",
        "version_type", "natives_directory", "launcher_name", "launcher_version", "classpath",
        "classpath_separator", "library_directory", "resolution_width", "resolution_height"
    };

    /// <summary>启动游戏，返回进程。抛异常表示启动失败（信息可直接展示）。</summary>
    public static Process Launch(LaunchOptions o, out string commandLine)
    {
        if (o == null) throw new ArgumentNullException(nameof(o));
        if (!o.PremiumVerified || !string.Equals(o.UserType, "msa", StringComparison.Ordinal))
            throw new InvalidOperationException("必须先完成 Microsoft 正版验证和服务器准入校验，才能启动游戏");
        if (!System.Text.RegularExpressions.Regex.IsMatch(o.PlayerName ?? "", "^[A-Za-z0-9_]{3,16}$")
            || !System.Text.RegularExpressions.Regex.IsMatch(o.Uuid ?? "", "^(?:[a-fA-F0-9]{32}|[a-fA-F0-9]{8}(?:-[a-fA-F0-9]{4}){3}-[a-fA-F0-9]{12})$")
            || string.IsNullOrWhiteSpace(o.AccessToken)
            || o.AccessToken == "0")
            throw new InvalidOperationException("正版账号档案无效，请重新登录后再试");
        if (string.IsNullOrWhiteSpace(o.VersionId)) throw new InvalidOperationException("未选择游戏版本");
        if (!GameInstaller.IsInstalled(o.VersionId))
            throw new InvalidOperationException($"版本 {o.VersionId} 尚未安装，请先在设置里下载");

        var phaseClock = Stopwatch.StartNew();
        var phases = new List<string>();
        void Phase(string name) => phases.Add($"{name}={phaseClock.ElapsedMilliseconds}ms");

        var physicalMb = HardwareInfo.TotalPhysicalMb();
        // 内存识别异常（受限容器 / API 失败）时不要把 Xmx 压到几百 M：那会让整合包直接跑不动。
        // 正常情况给系统留 1/8 或 1G（取大者）的余量。
        var maxHeap = physicalMb < 2048
            ? 8192
            : Math.Max(1024, physicalMb - Math.Max(1024, physicalMb / 8));
        o.MemoryMb = Math.Clamp(o.MemoryMb, 1024, maxHeap);
        o.Width = Math.Clamp(o.Width, 320, 7680);
        o.Height = Math.Clamp(o.Height, 240, 4320);

        var plan = GetPlan(o.VersionId);
        var nativesDir = Path.Combine(DataPaths.Versions, o.VersionId, "natives");
        Directory.CreateDirectory(nativesDir);

        // natives 没准备过才现场做；正常预热过这里只剩一次文件存在判断
        if (!NativesReady(o.VersionId, nativesDir))
            PrepareVersion(o.VersionId);

        if (!File.Exists(plan.ClientJar))
            throw new InvalidOperationException("客户端 jar 缺失，请重新下载版本");
        Phase("files");

        var classpath = plan.Classpath;

        var values = new Dictionary<string, string>
        {
            ["auth_player_name"] = o.PlayerName,
            ["version_name"] = o.VersionId,
            ["game_directory"] = o.GameDir,
            ["assets_root"] = DataPaths.Assets,
            ["assets_index_name"] = plan.AssetIndex,
            ["auth_uuid"] = o.Uuid.Replace("-", "", StringComparison.Ordinal),
            ["auth_access_token"] = o.AccessToken,
            ["auth_session"] = $"token:{o.AccessToken}:{o.Uuid}",
            ["clientid"] = string.IsNullOrWhiteSpace(o.ClientId) ? "0" : o.ClientId,
            ["auth_xuid"] = string.IsNullOrWhiteSpace(o.Xuid) ? "0" : o.Xuid,
            ["user_type"] = "msa",
            ["version_type"] = plan.VersionType,
            ["natives_directory"] = nativesDir,
            ["launcher_name"] = "FhmLauncher",
            ["launcher_version"] = App.AppVersion,
            ["classpath"] = classpath,
            ["classpath_separator"] = ";",
            ["library_directory"] = DataPaths.Libraries,
            ["resolution_width"] = o.Width.ToString(),
            ["resolution_height"] = o.Height.ToString()
        };

        var jvmArgs = new List<string>
        {
            $"-Xmx{o.MemoryMb}M",
            $"-Xms{Math.Min(o.MemoryMb, 2048)}M",
            "-XX:+UseG1GC",
            // 整合包（100+ mod）用 G1 默认参数会在加载期频繁停顿，按 Aikar 的常用组合收紧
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
            $"-Dminecraft.launcher.brand=FhmLauncher",
            $"-Dminecraft.launcher.version={App.AppVersion}"
        };

        if (!string.IsNullOrWhiteSpace(o.JvmArgs))
        {
            foreach (var token in SplitArgs(o.JvmArgs)) jvmArgs.Add(token);
        }

        // 版本自带的 JVM 参数（例如 -cp ${classpath}、模块化参数）
        var versionJvm = plan.JvmTemplates;
        foreach (var arg in versionJvm) jvmArgs.Add(Substitute(arg, values));

        if (!versionJvm.Any(a => a.Contains("${classpath") || a == "-cp" || a == "-classpath"))
        {
            jvmArgs.Add("-cp");
            jvmArgs.Add(classpath);
        }

        jvmArgs.Add(plan.MainClass);

        var gameArgs = plan.GameTemplates.Count > 0
            ? plan.GameTemplates.Select(a => Substitute(a, values)).ToList()
            : SplitArgs(plan.LegacyGameArgs ?? "").Select(a => Substitute(a, values)).ToList();
        if (o.Fullscreen) gameArgs.Add("--fullscreen");
        else
        {
            gameArgs.Add("--width"); gameArgs.Add(o.Width.ToString());
            gameArgs.Add("--height"); gameArgs.Add(o.Height.ToString());
        }

        if (o.AutoConnect && !string.IsNullOrWhiteSpace(o.ServerAddress) && plan.QuickPlay)
        {
            gameArgs.Add("--quickPlayMultiplayer");
            gameArgs.Add(WithDefaultPort(o.ServerAddress));
        }

        var java = ResolveJava(o.JavaPath, plan.RequiredJava, o.JavaMajor);
        var args = new List<string>(jvmArgs);        args.AddRange(gameArgs);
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
        Phase("args");

        Directory.CreateDirectory(DataPaths.Logs);
        // 游戏自身会写 logs/latest.log，启动器进程输出单独放 launcher.log，避免互相占用
        var logPath = Path.Combine(DataPaths.Logs, "launcher.log");

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => AppendLog(logPath, e.Data);
        process.ErrorDataReceived += (_, e) => AppendLog(logPath, e.Data);
        if (!process.Start()) throw new InvalidOperationException("游戏进程启动失败");
        Phase("start");

        // 日志头写到进程起来之后再落盘，点启动前不再多一次同步写文件
        try { File.WriteAllText(logPath, $"[FhmLauncher] {DateTime.Now:s} launch {o.VersionId}{Environment.NewLine}[cmd] {java} {commandLine}{Environment.NewLine}", Encoding.UTF8); } catch { }
        Phase("log");
        if (phaseClock.ElapsedMilliseconds > 80)
            LaunchPreload.LogTiming("launch-phases " + string.Join(" ", phases));

        // 游戏加载期给稍高优先级，整合包加载不被后台任务抢 CPU
        try { process.PriorityClass = ProcessPriorityClass.AboveNormal; } catch { }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    // stdout/stderr 两条回调线程同时往一个文件里追加，原来没有锁：偶发 IOException 被 catch 吞掉，
    // 而那几行往往正好是崩溃堆栈，排查时凭空少了关键信息
    private static readonly object LogLock = new();

    private static void AppendLog(string path, string line)
    {
        if (string.IsNullOrEmpty(line)) return;
        lock (LogLock)
        {
            try { File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8); } catch { }
        }
    }

    /// <summary>启动用的版本预构建结果：classpath、主类、参数模板都在启动器空闲时算好。</summary>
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
            // 只要依赖库被清理掉，旧计划就不能继续复用；重新 BuildPlan 会给出明确缺失提示。
            foreach (var path in Classpath.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!File.Exists(path)) return false;
                // 旧版计划可能仍把 arm64 原生库放在 classpath，发现后强制重建。
                if (GameInstaller.IsForeignArchNatives(path)) return false;
            }
            return File.Exists(ClientJar);
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, VersionPlan> PlanCache = new();
    private static readonly object PlanLock = new();

    private static string PlanPath(string id) => Path.Combine(DataPaths.Versions, id, "fhm-plan.json");

    public static VersionPlan GetPlan(string id)
    {
        if (!DataPaths.IsSafeId(id))
            throw new InvalidOperationException("版本标识包含非法字符，已拒绝读取版本计划。");
        lock (PlanLock)
        {
            var cached = PlanCache.TryGetValue(id, out var hit) ? hit : null;
            // 同一进程里装了新版本/修了版本 JSON 后，缓存计划必须重新验证，
            // 不能只凭 id 命中就继续用旧的 classpath 和客户端 jar。
            if (cached != null && cached.IsValid()) return cached;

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
            try { File.WriteAllText(PlanPath(id), JsonSerializer.Serialize(plan)); } catch { }
            return plan;
        }
    }

    private static VersionPlan BuildPlan(string id)
    {
        var chain = LoadChain(id);
        var plan = new VersionPlan
        {
            MainClass = chain.Select(n => n["mainClass"]?.ToString()).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))
                        ?? "net.minecraft.client.main.Main",
            AssetIndex = chain.Select(n => n["assetIndex"]?["id"]?.ToString()).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "legacy",
            VersionType = chain.Select(n => n["type"]?.ToString()).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "release",
            RequiredJava = chain.Select(n => n["javaVersion"]?["majorVersion"]?.GetValue<int>() ?? 0).FirstOrDefault(v => v > 0),
            QuickPlay = SupportsQuickPlay(chain),
            JvmTemplates = CollectArguments(chain, "jvm"),
            GameTemplates = CollectArguments(chain, "game"),
            LegacyGameArgs = chain.Select(n => n["minecraftArguments"]?.ToString()).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? ""
        };

        foreach (var node in chain)
            plan.ChainPaths.Add(VersionJsonPath(node));
        foreach (var path in plan.ChainPaths)
            plan.ChainTicks.Add(File.GetLastWriteTimeUtc(path).Ticks);

        var libraries = new List<(string Name, string Path)>();
        foreach (var node in chain)
        {
            if (node["libraries"] is not JsonArray arr) continue;
            foreach (var lib in arr)
            {
                if (!GameInstaller.RulesAllow(lib["rules"])) continue;
                var name = lib["name"]?.ToString() ?? "";
                var path = lib["downloads"]?["artifact"]?["path"]?.ToString();
                if (string.IsNullOrWhiteSpace(path)) path = NameToPath(name);
                if (string.IsNullOrWhiteSpace(path)) continue;
                var full = GameInstaller.SafeLibraryPath(path);
                if (full == null) continue;
                if (GameInstaller.IsForeignArchNatives(full)) continue;
                if (libraries.Any(x => x.Path.Equals(full, StringComparison.OrdinalIgnoreCase))) continue;
                libraries.Add((name, full));
            }
        }

        string clientJar = null;
        foreach (var node in chain)
        {
            var jarId = node["jar"]?.ToString();
            if (!DataPaths.IsSafeId(jarId)) jarId = null;
            var candidate = !string.IsNullOrWhiteSpace(jarId)
                ? Path.Combine(DataPaths.Versions, jarId, jarId + ".jar")
                : Path.Combine(Path.GetDirectoryName(VersionJsonPath(node)), Path.GetFileName(Path.GetDirectoryName(VersionJsonPath(node))) + ".jar");
            if (File.Exists(candidate)) { clientJar = candidate; break; }
            if (node["downloads"]?["client"] != null) { clientJar = candidate; break; }
        }
        if (clientJar == null)
        {
            var vanillaId = FindVanillaProvider(chain);
            if (!DataPaths.IsSafeId(vanillaId))
                throw new InvalidOperationException("版本清单中的客户端标识非法，已拒绝启动");
            clientJar = Path.Combine(DataPaths.Versions, vanillaId, vanillaId + ".jar");
        }
        if (!File.Exists(clientJar))
            throw new InvalidOperationException("客户端 jar 缺失，请重新下载版本");

        var missingLibs = libraries.Where(l => !File.Exists(l.Path)).Select(l => Path.GetFileName(l.Path)).ToList();
        if (missingLibs.Count > 0)
            throw new InvalidOperationException(
                $"缺少 {missingLibs.Count} 个依赖库（首个：{missingLibs[0]}），请重新安装该版本后启动");

        plan.ClientJar = clientJar;
        plan.Classpath = string.Join(";", libraries.Select(l => l.Path).Append(clientJar));
        PrepareVersion(id);
        return plan;
    }

    private static long VersionStamp(string id)
    {
        try { return File.GetLastWriteTimeUtc(Path.Combine(DataPaths.Versions, id, id + ".json")).Ticks; }
        catch { return 0; }
    }

    private const string NativesStampName = ".fhm-natives.stamp";
    private const string NativesManifestName = ".fhm-natives.manifest";

    private static bool NativesReady(string id, string nativesDir)
    {
        var stamp = VersionStamp(id);
        if (!Directory.Exists(nativesDir)) return false;

        // 跨进程标记：上次启动已经解压过，且版本清单没动；
        // 还要核对 jar 签名和文件清单，避免 natives 被清理工具删掉/替换后仍误判为就绪。
        try
        {
            var ready = File.ReadAllText(Path.Combine(nativesDir, ".fhm-ready")).Trim();
            if (ready != stamp.ToString()) return false;

            var jars = CollectNativeJars(LoadChain(id));
            var signature = NativeSignature(jars);
            if (File.Exists(Path.Combine(nativesDir, NativesStampName)) &&
                File.ReadAllText(Path.Combine(nativesDir, NativesStampName)).Trim() == signature &&
                NativesManifestReady(nativesDir))
            {
                return true;
            }
        }
        catch { }
        return false;
    }

    private static void MarkPrepared(string id)
    {
        var stamp = VersionStamp(id);
        try
        {
            File.WriteAllText(Path.Combine(DataPaths.Versions, id, "natives", ".fhm-ready"), stamp.ToString());
        }
        catch { }
    }

    /// <summary>预热当前版本：解析清单 + 提前解压 natives，点启动时这一步基本免费。</summary>
    public static void PrepareVersion(string id)
    {
        if (!DataPaths.IsSafeId(id))
            throw new InvalidOperationException("版本标识包含非法字符，已拒绝准备版本。");
        var nativesDir = Path.Combine(DataPaths.Versions, id, "natives");
        if (NativesReady(id, nativesDir)) return;

        var chain = LoadChain(id);
        EnsureNatives(nativesDir, CollectNativeJars(chain));
        MarkPrepared(id);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> CacheWarmMarks = new();

    /// <summary>
    /// 把整合包要读的 jar 提前顺序读一遍，让 Windows 文件缓存先热起来。
    /// 只做一次，低优先级后台跑，不挡启动。
    /// </summary>
    public static void WarmFileCache(string versionId, string gameDir)
    {
        if (string.IsNullOrWhiteSpace(versionId) || !DataPaths.IsSafeId(versionId)) return;
        var key = versionId + "|" + (gameDir ?? "");
        if (!CacheWarmMarks.TryAdd(key, 0)) return;

        _ = Task.Run(() =>
        {
            var buffer = new byte[1 << 20];
            var total = 0L;
            var clock = Stopwatch.StartNew();
            try
            {
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                try
                {
                    var chain = LoadChain(versionId);
                    foreach (var node in chain)
                    {
                        if (node["libraries"] is not JsonArray arr) continue;
                        foreach (var lib in arr)
                        {
                            if (!GameInstaller.RulesAllow(lib["rules"])) continue;
                            var artifact = lib["downloads"]?["artifact"]?["path"]?.ToString();
                            var full = string.IsNullOrWhiteSpace(artifact) ? null : GameInstaller.SafeLibraryPath(artifact);
                            if (full != null && !GameInstaller.IsForeignArchNatives(full)) files.Add(full);
                        }
                    }
                }
                catch { }

                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(DataPaths.Versions))
                    {
                        foreach (var file in Directory.EnumerateFiles(dir, "*.jar", SearchOption.TopDirectoryOnly))
                            files.Add(file);
                    }
                }
                catch { }

                var dirs = new List<string> { DataPaths.Mods };
                if (!string.IsNullOrWhiteSpace(gameDir)) dirs.Add(Path.Combine(gameDir, "mods"));
                foreach (var dir in dirs)
                {
                    try
                    {
                        if (!Directory.Exists(dir)) continue;
                        foreach (var file in Directory.EnumerateFiles(dir, "*.jar", SearchOption.TopDirectoryOnly))
                            files.Add(file);
                    }
                    catch { }
                }

                foreach (var file in files)
                {
                    if (total >= 1500L * 1024 * 1024 || clock.ElapsedMilliseconds > 15000) break;
                    if (LaunchPreload.IsLaunching) return;
                    try
                    {
                        var info = new FileInfo(file);
                        if (!info.Exists || info.Length == 0) continue;
                        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                            buffer.Length, FileOptions.SequentialScan);
                        while (fs.Read(buffer, 0, buffer.Length) > 0)
                        {
                            if (LaunchPreload.IsLaunching) return;
                        }
                        total += info.Length;
                    }
                    catch { }
                }
            }
            catch
            {
                CacheWarmMarks.TryRemove(key, out _);
            }
        });
    }

    private static List<(string Jar, string Sub)> CollectNativeJars(List<JsonNode> chain)
    {
        var list = new List<(string Jar, string Sub)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string jar, string sub)
        {
            if (string.IsNullOrWhiteSpace(jar)) return;
            // 同一个 jar 可能需要解到不同分类子目录，不能只按 jar 去重；
            // 文件不存在也要保留，交给 ExtractNatives 报明确错误，不能静默跳过。
            var key = jar + "|" + (sub ?? "");
            if (!seen.Add(key)) return;
            list.Add((jar, sub ?? ""));
        }

        foreach (var node in chain)
        {
            if (node["libraries"] is not JsonArray arr) continue;
            foreach (var lib in arr)
            {
                if (!GameInstaller.RulesAllow(lib["rules"])) continue;

                var key = lib["natives"]?["windows"]?.ToString();
                if (!string.IsNullOrWhiteSpace(key))
                {
                    key = key.Replace("${arch}", Environment.Is64BitProcess ? "64" : "32");
                    var path = lib["downloads"]?["classifiers"]?[key]?["path"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        var jar = GameInstaller.SafeLibraryPath(path);
                        if (jar != null && !GameInstaller.IsForeignArchNatives(jar))
                            Add(jar, GameInstaller.NativeSubdir(path));
                    }
                }

                // 新版版本 JSON 用 natives-windows 分类器包，不在 natives 映射里
                var artifact = lib["downloads"]?["artifact"]?["path"]?.ToString();
                if (!string.IsNullOrWhiteSpace(artifact))
                {
                    var jar = GameInstaller.SafeLibraryPath(artifact);
                    if (jar != null && GameInstaller.IsWindowsNatives(jar))
                        Add(jar, GameInstaller.NativeSubdir(jar));
                }
            }
        }
        return list;
    }

    /// <summary>natives 目录带签名戳：jar 集合和文件时间都没变、清单也完整，就不再重复解压。</summary>
    private static void EnsureNatives(string nativesDir, List<(string Jar, string Sub)> jars)
    {
        Directory.CreateDirectory(nativesDir);
        var stampPath = Path.Combine(nativesDir, NativesStampName);
        var manifestPath = Path.Combine(nativesDir, NativesManifestName);

        if (jars.Count == 0)
        {
            File.WriteAllLines(manifestPath, Array.Empty<string>(), new UTF8Encoding(false));
            File.WriteAllText(stampPath, "none");
            return;
        }

        var signature = NativeSignature(jars);

        try
        {
            if (File.Exists(stampPath) && File.ReadAllText(stampPath).Trim() == signature &&
                NativesManifestReady(nativesDir))
                return;
        }
        catch { }

        var extracted = new List<string>();
        foreach (var (jar, sub) in jars)
            extracted.AddRange(GameInstaller.ExtractNatives(jar, nativesDir, sub));

        WriteNativesManifest(nativesDir, manifestPath, extracted);
        File.WriteAllText(stampPath, signature);
    }

    private static string NativeSignature(List<(string Jar, string Sub)> jars)
    {
        if (jars.Count == 0) return "none";
        var sb = new StringBuilder();
        foreach (var (jar, sub) in jars
                     .OrderBy(j => j.Jar, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(j => j.Sub, StringComparer.OrdinalIgnoreCase))
        {
            var info = new FileInfo(jar);
            sb.Append(jar).Append('|').Append(info.Length).Append('|')
              .Append(info.LastWriteTimeUtc.Ticks).Append('|').Append(sub).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static void WriteNativesManifest(string nativesDir, string manifestPath, IEnumerable<string> files)
    {
        var lines = files
            .Where(File.Exists)
            .Select(path => Path.GetRelativePath(nativesDir, Path.GetFullPath(path)))
            .Where(rel => !Path.IsPathRooted(rel) && !rel.Split(Path.DirectorySeparatorChar).Contains(".."))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(rel =>
            {
                var info = new FileInfo(Path.Combine(nativesDir, rel));
                return rel + "|" + info.Length;
            })
            .ToArray();
        File.WriteAllLines(manifestPath, lines, new UTF8Encoding(false));
    }

    private static bool NativesManifestReady(string nativesDir)
    {
        try
        {
            var manifestPath = Path.Combine(nativesDir, NativesManifestName);
            if (!File.Exists(manifestPath)) return false;
            var root = Path.GetFullPath(nativesDir).TrimEnd(Path.DirectorySeparatorChar)
                       + Path.DirectorySeparatorChar;

            foreach (var line in File.ReadAllLines(manifestPath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var sep = line.LastIndexOf('|');
                if (sep <= 0) return false;
                var rel = line[..sep];
                if (Path.IsPathRooted(rel) || rel.Split(Path.DirectorySeparatorChar).Contains(".."))
                    return false;
                if (!long.TryParse(line[(sep + 1)..], out var length)) return false;

                var full = Path.GetFullPath(Path.Combine(nativesDir, rel));
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
                var info = new FileInfo(full);
                if (!info.Exists || info.Length != length) return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private sealed class ChainEntry
    {
        public List<string> Paths = new();
        public List<long> Ticks = new();
        public List<JsonNode> Nodes = new();
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ChainEntry> ChainCache = new();

    /// <summary>读取版本 JSON 并向上解析 inheritsFrom 链（子版本在前），文件没变就复用上一次的解析结果。</summary>
    public static List<JsonNode> LoadChain(string id)
    {
        var cached = ChainCache.TryGetValue(id, out var entry) ? entry : null;
        if (cached != null && ChainValid(cached)) return cached.Nodes;

        var chain = new List<JsonNode>();
        var paths = new List<string>();
        var ticks = new List<long>();
        var current = id;
        var guard = 0;
        while (!string.IsNullOrWhiteSpace(current) && guard++ < 8)
        {
            if (!DataPaths.IsSafeId(current))
                throw new InvalidOperationException("版本标识包含非法字符，已拒绝启动。");
            var path = Path.Combine(DataPaths.Versions, current, current + ".json");
            if (!File.Exists(path)) throw new InvalidOperationException($"缺少版本文件：{current}.json");
            var node = JsonNode.Parse(File.ReadAllText(path));
            chain.Add(node);
            paths.Add(path);
            ticks.Add(File.GetLastWriteTimeUtc(path).Ticks);
            current = node["inheritsFrom"]?.ToString();
        }

        ChainCache[id] = new ChainEntry { Paths = paths, Ticks = ticks, Nodes = chain };
        return chain;
    }

    private static bool ChainValid(ChainEntry entry)
    {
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

    private static string VersionJsonPath(JsonNode node)
    {
        var id = node["id"]?.ToString() ?? "";
        if (!DataPaths.IsSafeId(id)) return Path.Combine(DataPaths.Versions, "__invalid__", "__invalid__.json");
        return Path.Combine(DataPaths.Versions, id, id + ".json");
    }

    private static string FindVanillaProvider(List<JsonNode> chain)
    {
        foreach (var node in chain)
            if (node["inheritsFrom"] == null) return node["id"]?.ToString() ?? "";
        return chain[^1]["id"]?.ToString() ?? "";
    }

    /// <summary>收集 jvm/game 两段 arguments，兼容旧版 minecraftArguments。</summary>
    private static List<string> CollectArguments(List<JsonNode> chain, string section)
    {
        var result = new List<string>();
        foreach (var node in chain)
        {
            if (node["arguments"]?[section] is not JsonArray arr) continue;
            foreach (var item in arr)
            {
                if (item is JsonObject obj)
                {
                    if (!GameInstaller.RulesAllow(obj["rules"])) continue;
                    var value = obj["value"];
                    if (value is JsonArray values)
                        foreach (var v in values) AddIfNotBlank(result, v?.ToString());
                    else AddIfNotBlank(result, value?.ToString());
                }
                else AddIfNotBlank(result, item?.ToString());
            }
        }
        return result;
    }

    private static List<string> CollectGameArguments(List<JsonNode> chain, Dictionary<string, string> values)
    {
        var result = new List<string>();
        var modern = CollectArguments(chain, "game");
        if (modern.Count > 0)
        {
            foreach (var arg in modern) result.Add(Substitute(arg, values));
            return result;
        }

        // 旧版：minecraftArguments 单串
        var legacy = chain.Select(n => n["minecraftArguments"]?.ToString()).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
        if (!string.IsNullOrWhiteSpace(legacy))
        {
            foreach (var token in SplitArgs(legacy)) result.Add(Substitute(token, values));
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
        // 未识别的占位符保持原样会导致启动失败，尽量清空
        if (input.Contains("${")) input = System.Text.RegularExpressions.Regex.Replace(input, "\\$\\{[^}]+\\}", "");
        return input;
    }

    /// <summary>按空格拆分参数串，支持双引号包裹。</summary>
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

    /// <summary>命令行用于日志/诊断时隐藏正版访问令牌，避免令牌落盘。</summary>
    private static string RedactCommandLine(string line, LaunchOptions o)
    {
        if (!string.IsNullOrWhiteSpace(o.AccessToken) && o.AccessToken != "0")
            line = line.Replace(o.AccessToken, "***", StringComparison.Ordinal);
        return line;
    }

    private static string Quote(string arg) => arg.Contains(' ') ? "\"" + arg + "\"" : arg;

    /// <summary>离线账号 UUID：与 Java UUID.nameUUIDFromBytes("OfflinePlayer:"+name) 一致（MD5 后置 version 3 / variant 位）。</summary>
    public static string OfflineUuid(string name)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x30); // version 3
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // IETF variant
        var hex = Convert.ToHexString(bytes).ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }

    private static string WithDefaultPort(string address) =>
        address.Contains(':') ? address : address + ":25565";

    /// <summary>1.20 及以上支持 --quickPlayMultiplayer；Fabric 的版本 id 里混有加载器号，必须取继承链末端的原版号。</summary>
    private static bool SupportsQuickPlay(List<JsonNode> chain)
    {
        var vanillaId = chain.Select(n => n["id"]?.ToString() ?? "")
            .LastOrDefault(id => System.Text.RegularExpressions.Regex.IsMatch(id, "^\\d+\\.\\d+"))
            ?? "";
        var m = System.Text.RegularExpressions.Regex.Match(vanillaId, "^(\\d+)\\.(\\d+)");
        if (!m.Success) return false;
        var major = int.Parse(m.Groups[1].Value);
        var minor = int.Parse(m.Groups[2].Value);
        return major > 1 || (major == 1 && minor >= 20);
    }

    /// <summary>版本（含继承链）要求的最低 Java 主版本。</summary>
    public static int RequiredJavaMajor(string versionId)
    {
        try { return GetPlan(versionId).RequiredJava; }
        catch { return 0; }
    }

    /// <summary>选择 Java：设置里指定的优先，其次扫描结果，最后 java.exe。</summary>
    public static string ResolveJava(string preferred, int required, int knownMajor = 0)
    {
        // 设置里记录的 Java 版本已经满足要求就直接用，不再起 java -version
        if (!string.IsNullOrWhiteSpace(preferred) && File.Exists(preferred) && required > 0 &&
            (knownMajor >= required || JavaScanner.MajorVersion(preferred) >= required))
            return preferred;
        var candidates = new List<(string Exe, int Major)>();
        if (!string.IsNullOrWhiteSpace(preferred) && File.Exists(preferred))
            candidates.Add((preferred, JavaScanner.MajorVersion(preferred)));
        foreach (var rt in JavaScanner.Scan())
        {
            var exe = Path.Combine(rt.Path, "bin", "java.exe");
            if (File.Exists(exe) && !candidates.Any(c => c.Exe.Equals(exe, StringComparison.OrdinalIgnoreCase)))
                candidates.Add((exe, JavaScanner.MajorFromVersion(rt.Version)));
        }
        if (candidates.Count == 0)
            throw new InvalidOperationException("未找到可用的 Java，请在设置里指定 java.exe");

        if (required <= 0) return candidates[0].Exe;
        // 选满足要求的最低版本，避免用过高版本 JDK 触发兼容性警告
        var match = candidates.Where(c => c.Major >= required).OrderBy(c => c.Major).FirstOrDefault();
        if (match.Exe != null) return match.Exe;
        throw new InvalidOperationException($"该版本需要 Java {required} 及以上，本机 Java 版本过低，请安装后再启动");
    }

    private static string NameToPath(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var parts = name.Split(':');
        if (parts.Length < 3) return null;
        var group = parts[0].Replace('.', '/');
        var artifact = parts[1];
        var version = parts[2];
        var classifier = parts.Length > 3 ? "-" + parts[3] : "";
        return $"{group}/{artifact}/{version}/{artifact}-{version}{classifier}.jar";
    }
}
