using System.Globalization;
using FhmLinux.Models;

namespace FhmLinux.Services;

/// <summary>宽松版本号比较：按 . - + _ 分段，逐段比前导数字。1.10.0 &gt; 1.9.0，1.0.0 == 1.0。</summary>
public static class VersionCompare
{
    public static int Compare(string? a, string? b)
    {
        var pa = Split(a);
        var pb = Split(b);
        var len = Math.Max(pa.Length, pb.Length);
        for (var i = 0; i < len; i++)
        {
            var x = i < pa.Length ? pa[i] : 0;
            var y = i < pb.Length ? pb[i] : 0;
            if (x != y) return x < y ? -1 : 1;
        }
        return 0;
    }

    public static bool IsLower(string? version, string? min) => Compare(version, min) < 0;

    public static bool Equivalent(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
        return Compare(a, b) == 0;
    }

    private static long[] Split(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return Array.Empty<long>();
        var parts = version.Split('.', '-', '+', '_');
        var result = new List<long>(parts.Length);
        foreach (var part in parts)
        {
            var digits = new string(part.TakeWhile(char.IsDigit).ToArray());
            result.Add(long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0);
        }
        return result.ToArray();
    }
}

public static class SettingsStore
{
    private static readonly string FilePath = Path.Combine(DataPaths.LauncherRoot, "settings.json");

    public static LauncherSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var parsed = System.Text.Json.JsonSerializer.Deserialize<LauncherSettings>(File.ReadAllText(FilePath));
                if (parsed != null) return Normalize(parsed);
            }
        }
        catch { }
        // 首次启动按物理内存给推荐值，别在 4 GB 机器上默认 4 GB
        return Normalize(new LauncherSettings { MemoryMb = PlatformInfo.RecommendedMemoryMb() });
    }

    private static LauncherSettings Normalize(LauncherSettings s)
    {
        // 物理内存不够时把历史设置拉回到可启动的区间（4 GB 机器上 4096 会直接把系统拖死）
        var ceiling = (int)Math.Max(1536, Math.Min(16384, PlatformInfo.TotalPhysicalMb() - 1024));
        if (s.MemoryMb < 512 || s.MemoryMb > ceiling)
            s.MemoryMb = PlatformInfo.RecommendedMemoryMb();
        if (string.IsNullOrWhiteSpace(s.Resolution)) s.Resolution = "1280 × 720";
        if (string.IsNullOrWhiteSpace(s.McVersion)) s.McVersion = "26.3";
        if (string.IsNullOrWhiteSpace(s.GameVersion)) s.GameVersion = s.McVersion;
        if (string.IsNullOrWhiteSpace(s.InstanceId)) s.InstanceId = "default";
        if (string.IsNullOrWhiteSpace(s.Theme)) s.Theme = "light";
        if (string.IsNullOrWhiteSpace(s.DownloadSource)) s.DownloadSource = "mirror";
        return s;
    }

    public static bool Save(LauncherSettings settings)
    {
        try
        {
            Directory.CreateDirectory(DataPaths.LauncherRoot);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(settings, JsonOptions.Indented));
            File.Move(tmp, FilePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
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
