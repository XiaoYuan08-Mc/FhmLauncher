using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FhmLauncher.Services;

/// <summary>
/// 启动游戏前把可访问进程的工作集压回页面文件，给 JVM 腾出物理内存。
/// 只调用 Windows 的 EmptyWorkingSet，不结束进程、不改系统设置。
/// </summary>
public static class MemoryOptimizer
{
    private const uint ProcessQueryInformation = 0x0400;
    private const uint ProcessSetQuota = 0x0100;

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private static readonly string[] SkipNames =
    {
        "System", "Idle", "Registry", "Memory Compression", "Secure System",
        "explorer", "SearchHost", "StartMenuExperienceHost", "ShellExperienceHost", "TextInputHost", "dwm",
        "java", "javaw"
    };

    /// <summary>
    /// 只有可用物理内存低于 2GB 时才值得压缩：内存宽裕时压缩只是把马上要读的内容赶去页面文件，
    /// 让游戏启动更慢。
    /// </summary>
    public static bool ShouldTrim() => HardwareInfo.AvailablePhysicalMb() < 2048;

    /// <summary>返回成功压缩工作集的进程数量。跳过启动器自己和 java，避免把正在加载的游戏压回磁盘。</summary>
    public static int TrimWorkingSets()
    {
        var currentId = Environment.ProcessId;
        var trimmed = 0;

        foreach (var process in Process.GetProcesses())
        {
            if (process.Id <= 4 || process.Id == currentId) continue;
            try
            {
                if (process.WorkingSet64 < 128L * 1024 * 1024) continue;
                if (SkipNames.Any(n => string.Equals(n, process.ProcessName, StringComparison.OrdinalIgnoreCase))) continue;

                var handle = OpenProcess(ProcessQueryInformation | ProcessSetQuota, false, process.Id);
                if (handle == IntPtr.Zero) continue;
                try
                {
                    if (EmptyWorkingSet(handle)) trimmed++;
                }
                finally
                {
                    CloseHandle(handle);
                }
            }
            catch
            {
                // 权限不足或进程已退出时跳过
            }
            finally
            {
                process.Dispose();
            }
        }

        return trimmed;
    }
}
