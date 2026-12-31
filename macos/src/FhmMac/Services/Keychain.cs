using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace FhmMac.Services;

/// <summary>
/// macOS 钥匙串读写。写入走 Security.framework，避免把 refresh token 放进
/// `security add-generic-password -w` 的命令行参数；读取仍可用 security 命令行。
/// 非 macOS 或钥匙串不可用时回退到 0600 文件。
/// </summary>
public static class Keychain
{
    private const string Service = "cn.mcfhm.launcher.mac";
    private const int ErrSecDuplicateItem = -25299;
    private const int ErrSecItemNotFound = -25300;

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainAddGenericPassword(
        IntPtr keychain,
        uint serviceNameLength,
        byte[] serviceName,
        uint accountNameLength,
        byte[] accountName,
        uint passwordLength,
        byte[] passwordData,
        out IntPtr itemRef);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainFindGenericPassword(
        IntPtr keychainOrArray,
        uint serviceNameLength,
        byte[] serviceName,
        uint accountNameLength,
        byte[] accountName,
        out uint passwordLength,
        out IntPtr passwordData,
        out IntPtr itemRef);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainItemModifyAttributesAndData(
        IntPtr itemRef,
        IntPtr attrList,
        uint length,
        byte[] data);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainItemDelete(IntPtr itemRef);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainItemFreeContent(IntPtr attrList, IntPtr data);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(IntPtr cf);

    public static string? Read(string account)
    {
        if (!PlatformInfo.IsMac) return null;
        try
        {
            var psi = new ProcessStartInfo("/usr/bin/security")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("find-generic-password");
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add(Service);
            psi.ArgumentList.Add("-a");
            psi.ArgumentList.Add(account);
            psi.ArgumentList.Add("-w");
            using var p = Process.Start(psi);
            if (p == null) return null;
            // 先异步把 stdout/stderr 抽空，避免管道满导致 WaitForExit 永远等；
            // 钥匙串弹授权框时最多等 3 秒就杀掉，不能把启动界面卡死。
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(3000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            var text = stdout.GetAwaiter().GetResult().Trim();
            _ = stderr.GetAwaiter().GetResult();
            return p.ExitCode == 0 && text.Length > 0 ? text : null;
        }
        catch { return null; }
    }

    public static bool Write(string account, string secret)
    {
        if (!PlatformInfo.IsMac) return false;
        try
        {
            var service = Encoding.UTF8.GetBytes(Service);
            var name = Encoding.UTF8.GetBytes(account);
            if (string.IsNullOrEmpty(secret))
                return DeleteNative(service, name);

            var password = Encoding.UTF8.GetBytes(secret);
            var status = SecKeychainAddGenericPassword(
                IntPtr.Zero,
                (uint)service.Length, service,
                (uint)name.Length, name,
                (uint)password.Length, password,
                out var item);

            if (status == ErrSecDuplicateItem)
            {
                status = SecKeychainFindGenericPassword(
                    IntPtr.Zero,
                    (uint)service.Length, service,
                    (uint)name.Length, name,
                    out _, out var oldData, out var existing);
                if (oldData != IntPtr.Zero)
                    SecKeychainItemFreeContent(IntPtr.Zero, oldData);

                if (status == 0 && existing != IntPtr.Zero)
                {
                    status = SecKeychainItemModifyAttributesAndData(
                        existing, IntPtr.Zero, (uint)password.Length, password);
                    if (status != 0)
                    {
                        SecKeychainItemDelete(existing);
                        status = SecKeychainAddGenericPassword(
                            IntPtr.Zero,
                            (uint)service.Length, service,
                            (uint)name.Length, name,
                            (uint)password.Length, password,
                            out item);
                    }
                    CFRelease(existing);
                }
            }

            if (item != IntPtr.Zero) CFRelease(item);
            return status == 0;
        }
        catch { return false; }
    }

    private static bool DeleteNative(byte[] service, byte[] account)
    {
        var status = SecKeychainFindGenericPassword(
            IntPtr.Zero,
            (uint)service.Length, service,
            (uint)account.Length, account,
            out _, out var data, out var item);
        if (data != IntPtr.Zero) SecKeychainItemFreeContent(IntPtr.Zero, data);
        if (status == ErrSecItemNotFound) return true;
        if (status != 0 || item == IntPtr.Zero) return false;
        try { return SecKeychainItemDelete(item) == 0; }
        finally { CFRelease(item); }
    }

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
