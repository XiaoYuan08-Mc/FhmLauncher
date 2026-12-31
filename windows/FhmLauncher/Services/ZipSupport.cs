using System.IO.Compression;
using System.Text;

namespace FhmLauncher.Services;

/// <summary>
/// Windows 资源管理器、老版 7-Zip / WinRAR 打的 zip 常把中文名按 GBK 写进去、又不打 UTF-8 标记，
/// .NET 默认按 UTF-8 解码会得到一串替换字符（U+FFFD），解压出来文件名全是乱码、mod 加载不到。
/// 这里在检测到替换字符时用 GBK(936) 重开一次；两次都不行就退回默认行为。
/// </summary>
internal static class ZipSupport
{
    private static bool _codePagesRegistered;

    public static ZipArchive OpenRead(string path) => OpenRead(path, out _);

    public static ZipArchive OpenRead(string path, out Encoding encoding)
    {
        var archive = ZipFile.OpenRead(path);
        if (!HasBrokenNames(archive))
        {
            encoding = Encoding.UTF8;
            return archive;
        }

        archive.Dispose();
        encoding = TryGbk();
        if (!encoding.Equals(Encoding.UTF8))
        {
            var retried = ZipFile.Open(path, ZipArchiveMode.Read, encoding);
            if (!HasBrokenNames(retried)) return retried;
            retried.Dispose();
        }

        encoding = Encoding.UTF8;
        return ZipFile.OpenRead(path);
    }

    private static bool HasBrokenNames(ZipArchive archive)
    {
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.Contains('\uFFFD')) return true;
        }
        return false;
    }

    private static Encoding TryGbk()
    {
        if (!_codePagesRegistered)
        {
            try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
            _codePagesRegistered = true;
        }
        try { return Encoding.GetEncoding(936); } catch { return Encoding.UTF8; }
    }
}