using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FhmLauncher.Models;

namespace FhmLauncher.Services;

/// <summary>
/// 公告弹窗去重：按「标题 + 级别 + 正文 + 链接 + updatedAt」生成指纹，
/// 玩家关闭或确认过同一份公告后不再重复弹出；服务端重新保存（updatedAt 变化）视为新公告。
/// </summary>
public static class AnnouncementGate
{
    private static readonly string StatePath = Path.Combine(DataPaths.Config, "announcement-state.json");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private sealed class State
    {
        public string LastKey { get; set; } = "";
        public string LastTitle { get; set; } = "";
        public string ConfirmedAt { get; set; } = "";
    }

    /// <summary>公告指纹：服务端每次保存都会刷新 updatedAt，因此同一份内容只弹一次。</summary>
    public static string BuildKey(AnnouncementInfo ann)
    {
        var raw = string.Join("\n", new[]
        {
            (ann?.Title ?? "").Trim(),
            (ann?.Level ?? "").Trim().ToLowerInvariant(),
            ann?.Body ?? "",
            (ann?.LinkText ?? "").Trim(),
            (ann?.LinkUrl ?? "").Trim(),
            (ann?.UpdatedAt ?? "").Trim()
        });
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>这份公告是否已经确认过。</summary>
    public static bool IsConfirmed(string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        return string.Equals(Load().LastKey, key, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>玩家关闭或确认弹窗后记录指纹；写不进去就下次再弹，不影响启动。</summary>
    public static void MarkConfirmed(string key, AnnouncementInfo ann)
    {
        if (string.IsNullOrEmpty(key)) return;
        try
        {
            Directory.CreateDirectory(DataPaths.Config);
            var state = new State
            {
                LastKey = key,
                LastTitle = (ann?.Title ?? "").Trim(),
                ConfirmedAt = DateTime.Now.ToString("o")
            };
            var tmp = StatePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOptions));
            File.Move(tmp, StatePath, overwrite: true);
        }
        catch (Exception ex)
        {
            try
            {
                Directory.CreateDirectory(DataPaths.Logs);
                File.AppendAllText(Path.Combine(DataPaths.Logs, "announcement-error.log"),
                    $"{DateTime.Now:s} {ex.Message}{Environment.NewLine}");
            }
            catch { /* 状态写不进去只影响去重，不阻断启动 */ }
        }
    }

    private static State Load()
    {
        try
        {
            if (File.Exists(StatePath))
            {
                var state = JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath));
                if (state != null) return state;
            }
        }
        catch { /* 状态文件损坏时按未确认处理 */ }
        return new State();
    }
}
