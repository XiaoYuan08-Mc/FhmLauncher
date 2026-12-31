using System.IO;
using System.Text.Json;

namespace FhmLauncher.Services;

/// <summary>本地启动器设置（本地持久化，存于 exe 旁 FhmLauncher/settings.json）。</summary>
public class LauncherSettings
{
    public string JavaPath { get; set; } = "";
    /// <summary>上次确认过的 Java 主版本，避免每次启动都跑 java -version。</summary>
    public int JavaMajor { get; set; }
    public int MemoryMb { get; set; } = 2048;
    public string Resolution { get; set; } = "1280 × 720";
    public bool Fullscreen { get; set; }
    public string JvmArgs { get; set; } = "";
    public bool AutoConnect { get; set; } = true;
    /// <summary>启动游戏前压缩后台进程工作集。默认关闭：全系统压缩会让刚启动的游戏重新读盘，反而更慢。</summary>
    public bool OptimizeMemoryBeforeLaunch { get; set; }
    public string AccountName { get; set; } = "";
    /// <summary>账户类型固定为 msa：启动器只使用 Microsoft 正版账户。</summary>
    public string AccountType { get; set; } = "msa";
    /// <summary>正版档案 UUID（32 位无连字符）。</summary>
    public string AccountUuid { get; set; } = "";
    /// <summary>Xbox Live XUID，正版启动参数需要。</summary>
    public string AccountXuid { get; set; } = "0";
    /// <summary>默认启动的版本目录 id（原版为 26.3，Fabric 为 fabric-loader-x-26.3）。</summary>
    public string GameVersion { get; set; } = "26.3";
    /// <summary>安装时选择的原版版本号（服务器当前核心版本）。</summary>
    public string McVersion { get; set; } = "26.3";
    /// <summary>加载器：vanilla / fabric。</summary>
    public string Loader { get; set; } = "vanilla";
    public string LoaderVersion { get; set; } = "";
    /// <summary>启动使用的实例（default 表示直接用数据根目录当 gameDir）。</summary>
    public string InstanceId { get; set; } = "default";
    /// <summary>是否已同意用户协议。</summary>
    public bool AgreementAccepted { get; set; }
    public string AgreementAcceptedAt { get; set; } = "";
    /// <summary>上次成功启动的时间（本地时间字符串）。</summary>
    public string LastLaunchAt { get; set; } = "";
    /// <summary>关闭页面切换、对话框淡入等动效，适合远程桌面或低性能设备。</summary>
    public bool ReduceMotion { get; set; }
    /// <summary>启动器窗口保持置顶。</summary>
    public bool AlwaysOnTop { get; set; }
    /// <summary>界面主题：light / dark；切换后重启启动器生效。</summary>
    public string Theme { get; set; } = "light";
    /// <summary>用 Rust 核心（fhm_core.dll）做资源下载；关闭或 dll 缺失时走原 C# 实现。</summary>
    // 默认开启共享核心；dll 缺失或加载失败时 RustCore.Enabled 仍会回退为 false。
    public bool UseRustCore { get; set; } = true;
}

public static class SettingsStore
{
    private static readonly string Dir = DataPaths.LauncherRoot;
    private static readonly string FilePath = Path.Combine(Dir, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static LauncherSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var parsed = JsonSerializer.Deserialize<LauncherSettings>(json);
                if (parsed != null) return parsed;
            }
        }
        catch { /* 配置损坏时回退默认 */ }
        return new LauncherSettings();
    }

    public static bool Save(LauncherSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(tmp, FilePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            // 设置写不进去时记一笔，界面层仍按不阻断启动处理。
            try
            {
                Directory.CreateDirectory(DataPaths.Logs);
                File.AppendAllText(Path.Combine(DataPaths.Logs, "settings-error.log"),
                    $"{DateTime.Now:s} {ex.Message}{Environment.NewLine}");
            }
            catch { }
            return false;
        }
    }
}
