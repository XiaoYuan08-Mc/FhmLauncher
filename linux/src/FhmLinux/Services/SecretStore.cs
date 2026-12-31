using System.Diagnostics;
using System.Text;

namespace FhmLinux.Services;

/// <summary>
/// Linux 令牌存储。优先走 Secret Service（libsecret 的 secret-tool，GNOME Keyring / KWallet 都实现），
/// 密码通过 stdin 传入，不落在命令行参数里；没有会话总线、没装 secret-tool 或钥匙环被锁时，
/// 回退到 0600 的 auth.json。任何情况下 refresh token 都不写日志。
/// </summary>
public static class SecretStore
{
    private const string Service = "cn.mcfhm.launcher.linux";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);
    private static string? _tool;
    private static bool _toolChecked;

    private static string? Tool()
    {
        if (_toolChecked) return _tool;
        _toolChecked = true;
        try
        {
            // 没有会话总线时 secret-tool 会失败或挂起，直接跳过
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")) &&
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_PID")))
                return null;
            _tool = PlatformInfo.Which("secret-tool");
        }
        catch { _tool = null; }
        return _tool;
    }

    public static string? Read(string account)
    {
        var tool = Tool();
        if (tool == null) return null;
        try
        {
            var psi = new ProcessStartInfo(tool)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("lookup");
            psi.ArgumentList.Add("service");
            psi.ArgumentList.Add(Service);
            psi.ArgumentList.Add("account");
            psi.ArgumentList.Add(account);
            using var p = Process.Start(psi);
            if (p == null) return null;
            var task = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit((int)Timeout.TotalMilliseconds)) { TryKill(p); return null; }
            var text = task.GetAwaiter().GetResult().TrimEnd('\r', '\n');
            return p.ExitCode == 0 && text.Length > 0 ? text : null;
        }
        catch { return null; }
    }

    public static bool Write(string account, string secret)
    {
        if (string.IsNullOrEmpty(secret)) return Delete(account);
        var tool = Tool();
        if (tool == null) return false;
        try
        {
            var psi = new ProcessStartInfo(tool)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("store");
            psi.ArgumentList.Add("--label");
            psi.ArgumentList.Add("繁花梦启动器");
            psi.ArgumentList.Add("service");
            psi.ArgumentList.Add(Service);
            psi.ArgumentList.Add("account");
            psi.ArgumentList.Add(account);
            using var p = Process.Start(psi);
            if (p == null) return false;
            p.StandardInput.Write(secret);
            p.StandardInput.Close();
            if (!p.WaitForExit((int)Timeout.TotalMilliseconds)) { TryKill(p); return false; }
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    public static bool Delete(string account)
    {
        var tool = Tool();
        if (tool == null) return false;
        try
        {
            var psi = new ProcessStartInfo(tool)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("clear");
            psi.ArgumentList.Add("service");
            psi.ArgumentList.Add(Service);
            psi.ArgumentList.Add("account");
            psi.ArgumentList.Add(account);
            using var p = Process.Start(psi);
            if (p == null) return false;
            if (!p.WaitForExit((int)Timeout.TotalMilliseconds)) { TryKill(p); return false; }
            // 0 = 已删除，1 = 本来就没有
            return p.ExitCode is 0 or 1;
        }
        catch { return false; }
    }

    private static void TryKill(Process p)
    {
        try { p.Kill(true); } catch { }
    }

    /// <summary>原子写入，权限 0600（Windows 上仅用于截图调试）。</summary>
    public static void WriteOwnerOnly(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch { }
        File.Move(tmp, path, overwrite: true);
    }
}
