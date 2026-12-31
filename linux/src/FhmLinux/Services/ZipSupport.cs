using System.IO.Compression;
using System.Text;

namespace FhmLinux.Services;

/// <summary>
/// Windows 侧打的整合包常把中文文件名按 GBK 写进 zip、又不打 UTF-8 标记，
/// .NET 默认按 UTF-8 解码会得到一串替换字符（U+FFFD），解出来文件名全乱、mod 加载不到。
/// 检测到替换字符时用 GBK(936) 重开一次，两次都不行就退回默认行为。
/// </summary>
internal static class ZipSupport
{
    private static bool _codePagesRegistered;

    public static ZipArchive OpenRead(string path)
    {
        var archive = ZipFile.OpenRead(path);
        if (!HasBrokenNames(archive)) return archive;

        archive.Dispose();
        var gbk = TryGbk();
        if (!gbk.Equals(Encoding.UTF8))
        {
            var retried = ZipFile.Open(path, ZipArchiveMode.Read, gbk);
            if (!HasBrokenNames(retried)) return retried;
            retried.Dispose();
        }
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