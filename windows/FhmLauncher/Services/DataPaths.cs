using System.IO;

namespace FhmLauncher.Services;

/// <summary>
/// PCL 风格布局：exe 旁边只出现两个文件夹——
///   .minecraft   游戏数据（版本、库、资源、实例、存档、日志）
///   FhmLauncher  启动器数据（配置、缓存、运行环境、启动器日志）
/// 不再创建 FhmLauncherData 之类的散落目录；exe 所在目录不可写时才整体回退到用户目录，结构保持一致。
/// </summary>
public static class DataPaths
{
    /// <summary>exe 所在目录（单文件发布下就是 exe 旁边）。</summary>
    public static readonly string ExeDir;

    /// <summary>游戏文件夹：exe\.minecraft</summary>
    public static readonly string GameRoot;

    /// <summary>启动器文件夹：exe\FhmLauncher</summary>
    public static readonly string LauncherRoot;

    public static readonly string Versions;
    public static readonly string Instances;
    public static readonly string Libraries;
    public static readonly string Assets;
    public static readonly string Mods;
    public static readonly string Saves;
    public static readonly string Resourcepacks;
    public static readonly string Shaderpacks;
    public static readonly string Screenshots;
    public static readonly string GameLogs;

    /// <summary>启动器日志目录（同时兼容旧的 Logs 引用）。</summary>
    public static readonly string Logs;
    public static readonly string Downloads;
    public static readonly string Jre;
    public static readonly string Config;

    /// <summary>兼容旧代码：默认游戏目录。</summary>
    public static readonly string Root;

    /// <summary>exe 目录不可写、数据被迫放到 %AppData% 时为 true；界面要提示玩家，否则会以为存档丢了。</summary>
    public static bool IsFallback { get; private set; }

    static DataPaths()
    {
        ExeDir = ResolveBase();
        GameRoot = Path.Combine(ExeDir, ".minecraft");
        LauncherRoot = Path.Combine(ExeDir, "FhmLauncher");
        Root = GameRoot;

        Versions = Path.Combine(GameRoot, "versions");
        Instances = Path.Combine(GameRoot, "instances");
        Libraries = Path.Combine(GameRoot, "libraries");
        Assets = Path.Combine(GameRoot, "assets");
        Mods = Path.Combine(GameRoot, "mods");
        Saves = Path.Combine(GameRoot, "saves");
        Resourcepacks = Path.Combine(GameRoot, "resourcepacks");
        Shaderpacks = Path.Combine(GameRoot, "shaderpacks");
        Screenshots = Path.Combine(GameRoot, "screenshots");
        GameLogs = Path.Combine(GameRoot, "logs");

        Logs = Path.Combine(LauncherRoot, "logs");
        Downloads = Path.Combine(LauncherRoot, "cache", "downloads");
        Jre = Path.Combine(LauncherRoot, "runtime");
        Config = Path.Combine(LauncherRoot, "config");

        EnsureCreated();
    }

    private static string ResolveBase()
    {
        var dir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        if (IsWritable(dir)) return dir;

        IsFallback = true;
        var fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "FhmLauncherPortable");
        Directory.CreateDirectory(fallback);
        return fallback;
    }

    private static bool IsWritable(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, ".fhm-write-probe");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void EnsureCreated()
    {
        foreach (var dir in new[]
        {
            GameRoot, Versions, Instances, Libraries, Assets, Mods, Saves,
            Resourcepacks, Shaderpacks, Screenshots, GameLogs,
            LauncherRoot, Logs, Downloads, Jre, Config
        })
        {
            try { Directory.CreateDirectory(dir); } catch { /* 个别目录不可用时不阻断启动 */ }
        }
    }

    /// <summary>实例目录：.minecraft\instances\&lt;id&gt;。</summary>
    public static string InstanceDir(string id) => Path.Combine(Instances, Sanitize(id));

    /// <summary>版本/整合包/实例 id 白名单：只允许字母、数字、点、下划线和短横线，且拒绝 . 与 ..。</summary>
    public static bool IsSafeId(string id)
    {
        var text = (id ?? "").Trim();
        if (text.Length is 0 or > 128 || text is "." or "..") return false;
        return text.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-');
    }

    /// <summary>实例登记文件：instances\&lt;id&gt;\instance.json。</summary>
    public static string InstanceFile(string id) => Path.Combine(InstanceDir(id), "instance.json");

    /// <summary>下载缓存文件：FhmLauncher\cache\downloads\&lt;id&gt;-&lt;version&gt;.zip。</summary>
    public static string DownloadCache(string id, string version) =>
        Path.Combine(Downloads, Sanitize(id) + "-" + Sanitize(version) + ".zip");

    private static string Sanitize(string name)
    {
        var parts = (name ?? "").Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries);
        var result = string.Join("_", parts).Trim();
        if (result.Length == 0) return "_";
        if (result is "." or "..") return "_" + result; // 防止 Path.Combine 回退到父目录
        return result;
    }
}
