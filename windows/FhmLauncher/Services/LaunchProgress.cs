using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace FhmLauncher.Services;

/// <summary>启动过程对外广播状态，主窗口据此在侧栏显示转圈和阶段文字。</summary>
public static class LaunchProgress
{
    /// <summary>(文字, 是否完成)。完成后 spinner 收成对勾。</summary>
    public static event Action<string, bool> Changed;

    private static readonly Stopwatch Clock = new();

    public static void Begin()
    {
        Clock.Restart();
        Report("准备启动");
    }

    public static void Report(string text) => Report(text, false);

    public static void Report(string text, bool done) => Changed?.Invoke(text, done);

    public static int ElapsedSeconds => (int)(Clock.ElapsedMilliseconds / 1000);

    /// <summary>
    /// 进程拉起后盯着游戏的 latest.log：出现 Setting user 说明窗口已经在初始化，
    /// 出现「加入了游戏 / joined the game」说明真的进服了。
    /// </summary>
    public static async Task WatchGameAsync(string gameDir, CancellationToken ct)
    {
        var logPath = Path.Combine(gameDir, "logs", "latest.log");
        var watchStart = DateTime.Now;
        var deadline = DateTime.UtcNow.AddSeconds(180);
        var sawWindow = false;

        while (!ct.IsCancellationRequested && DateTime.UtcNow < deadline)
        {
            await Task.Delay(500, ct);
            try
            {
                if (!File.Exists(logPath)) continue;
                // 上一次会话的旧日志也会写着 Setting user，必须等文件被这次启动重写后再判断。
                if (File.GetLastWriteTime(logPath) < watchStart.AddSeconds(-1)) continue;
                var tail = ReadTail(logPath, 200);
                if (tail.Contains("加入了游戏") || tail.Contains("joined the game"))
                {
                    Report("已进入服务器", true);
                    return;
                }
                if (!sawWindow && tail.Contains("Setting user:"))
                {
                    sawWindow = true;
                    Report("游戏窗口已出现", true);
                }
            }
            catch { /* 日志正在轮转时忽略 */ }
        }
    }

    private static string ReadTail(string path, int lines)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var buffer = new List<string>(lines);
        string line;
        while ((line = reader.ReadLine()) != null)
        {
            buffer.Add(line);
            if (buffer.Count > lines) buffer.RemoveAt(0);
        }
        return string.Join("\n", buffer);
    }
}
