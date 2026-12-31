using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FhmLauncher.Services;

/// <summary>把 Mojang 皮肤纹理裁成头像和正/背面半身预览；下载结果缓存在 FhmLauncher\cache。</summary>
public static class SkinService
{
    public sealed class SkinSet
    {
        public BitmapSource Avatar { get; init; }
        public BitmapSource Front { get; init; }
        public BitmapSource Back { get; init; }
    }

    private static readonly HttpClient Http = CreateClient();
    private const int MaxTextureBytes = 8 * 1024 * 1024;
    private static readonly string[] AllowedTextureHosts = { "minecraft.net", "mojang.com", "mcfhm.cn" };
    private static readonly ConcurrentDictionary<string, Task<SkinSet>> Cache = new();
    private static readonly ConcurrentDictionary<string, Task<BitmapSource>> CapeCache = new();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FhmLauncher/1.0");
        return client;
    }

    public static Task<SkinSet> LoadAsync(string skinUrl, string uuid)
    {
        var url = NormalizeUrl(skinUrl);
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(uuid)) return Task.FromResult<SkinSet>(null);

        var key = uuid + "|" + url;
        return Cache.GetOrAdd(key, _ => LoadCoreAsync(url, uuid, key));
    }

    /// <summary>下载披风纹理，供披风下拉框左侧的小预览使用。</summary>
    public static Task<BitmapSource> LoadCapeAsync(string capeUrl, string uuid)
    {
        var url = NormalizeUrl(capeUrl);
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(uuid))
            return Task.FromResult<BitmapSource>(null);

        var key = uuid + "|" + url;
        return CapeCache.GetOrAdd(key, _ => LoadCapeCoreAsync(url, uuid, key));
    }

    private static async Task<BitmapSource> LoadCapeCoreAsync(string url, string uuid, string key)
    {
        try
        {
            var path = Path.Combine(DataPaths.LauncherRoot, "cache",
                $"cape-{string.Join("", uuid.Where(char.IsLetterOrDigit))}-{Hash(url)}.png");
            if (!File.Exists(path) || new FileInfo(path).Length < 100)
                await DownloadAsync(url, path);

            var cape = LoadBitmap(path);
            if (cape.PixelWidth < 32 || cape.PixelHeight < 16) return null;
            return cape;
        }
        catch
        {
            CapeCache.TryRemove(key, out _);
            return null;
        }
    }

    private static async Task<SkinSet> LoadCoreAsync(string url, string uuid, string key)
    {
        try
        {
            var path = CachePath(url, uuid);
            if (!File.Exists(path) || new FileInfo(path).Length < 100)
                await DownloadAsync(url, path);

            var skin = LoadBitmap(path);
            if (skin.PixelWidth < 64 || skin.PixelHeight < 32) throw new InvalidDataException("皮肤纹理尺寸不正确");
            return new SkinSet
            {
                Avatar = RenderHead(skin),
                Front = RenderBody(skin, true),
                Back = RenderBody(skin, false)
            };
        }
        catch
        {
            Cache.TryRemove(key, out _);
            return null;
        }
    }

    private static async Task DownloadAsync(string url, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var resp = await Http.GetAsync(url).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        if (resp.Content.Headers.ContentLength is > MaxTextureBytes)
            throw new InvalidDataException("皮肤纹理文件过大");
        var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        if (bytes.Length > MaxTextureBytes)
            throw new InvalidDataException("皮肤纹理文件过大");
        var temp = path + ".tmp";
        await File.WriteAllBytesAsync(temp, bytes).ConfigureAwait(false);
        File.Move(temp, path, true);
    }

    private static BitmapSource LoadBitmap(string path)
    {
        using var fs = File.OpenRead(path);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = fs;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private static string NormalizeUrl(string url)
    {
        var text = (url ?? "").Trim();
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            text = "https://" + text[7..];
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return "";
        if (uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo)) return "";
        if (!uri.IsDefaultPort && uri.Port != 443) return "";
        var host = uri.Host.ToLowerInvariant();
        var allowed = AllowedTextureHosts.Any(s =>
            host == s || host.EndsWith("." + s, StringComparison.Ordinal));
        return allowed ? uri.ToString() : "";
    }

    private static string CachePath(string url, string uuid)
    {
        var safeUuid = string.Join("", uuid.Where(char.IsLetterOrDigit));
        return Path.Combine(DataPaths.LauncherRoot, "cache", $"skin-{safeUuid}-{Hash(url)}.png");
    }

    private static string Hash(string url) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..12].ToLowerInvariant();

    /// <summary>头像只取 8×8 脸部，叠加帽子层；直接用像素块放大，避免 WPF 二次采样发虚。</summary>
    private static BitmapSource RenderHead(BitmapSource skin)
    {
        var pixels = ReadPixels(skin);
        var canvas = new PixelCanvas(64, 64);
        canvas.DrawBlock(pixels, skin.PixelWidth, 8, 8, 8, 8, 0, 0, 8);
        canvas.DrawBlock(pixels, skin.PixelWidth, 40, 8, 8, 8, 0, 0, 8);
        return canvas.ToBitmap();
    }

    /// <summary>正面/背面全身预览：输出 64×128，按 1:1 显示，避免界面缩放产生模糊。</summary>
    private static BitmapSource RenderBody(BitmapSource skin, bool front)
    {
        const int cell = 4;
        var pixels = ReadPixels(skin);
        var scale = skin.PixelWidth;
        var modern = skin.PixelWidth >= 64 && skin.PixelHeight >= 64;
        var canvas = new PixelCanvas(16 * cell, 32 * cell);

        void Part(int sx, int sy, int sw, int sh, int dx, int dy) =>
            canvas.DrawBlock(pixels, scale, sx, sy, sw, sh, dx * cell, dy * cell, cell);

        if (front)
        {
            // 手臂在躯干后面；64×64 皮肤才有独立的左臂贴图
            Part(44, 20, 4, 12, 0, 8);
            Part(modern ? 36 : 44, modern ? 52 : 20, 4, 12, 12, 8);
            if (modern) { Part(44, 36, 4, 12, 0, 8); Part(52, 52, 4, 12, 12, 8); }

            Part(20, 20, 8, 12, 4, 8);
            if (modern) Part(20, 36, 8, 12, 4, 8);

            Part(4, 20, 4, 12, 4, 20);
            Part(modern ? 20 : 4, modern ? 52 : 20, 4, 12, 8, 20);
            if (modern) { Part(4, 36, 4, 12, 4, 20); Part(4, 52, 4, 12, 8, 20); }

            Part(8, 8, 8, 8, 4, 0);
            Part(40, 8, 8, 8, 4, 0);
        }
        else
        {
            Part(48, 20, 4, 12, 0, 8);
            Part(modern ? 40 : 48, modern ? 52 : 20, 4, 12, 12, 8);
            if (modern) { Part(48, 36, 4, 12, 0, 8); Part(56, 52, 4, 12, 12, 8); }

            Part(32, 20, 8, 12, 4, 8);
            if (modern) Part(32, 36, 8, 12, 4, 8);

            Part(8, 20, 4, 12, 4, 20);
            Part(modern ? 24 : 8, modern ? 52 : 20, 4, 12, 8, 20);
            if (modern) { Part(8, 36, 4, 12, 4, 20); Part(8, 52, 4, 12, 8, 20); }

            Part(24, 8, 8, 8, 4, 0);
            Part(56, 8, 8, 8, 4, 0);
        }

        return canvas.ToBitmap();
    }

    /// <summary>把当前披风纹理覆盖到背面全身预览上，正面图不受影响。</summary>
    public static BitmapSource WearCape(BitmapSource back, BitmapSource cape)
    {
        if (back == null || cape == null) return back;
        try
        {
            var backPixels = ReadPixels(back);
            var canvas = new PixelCanvas(back.PixelWidth, back.PixelHeight, backPixels);
            var capePixels = ReadPixels(cape);
            var cell = back.PixelHeight / 32;
            if (cell <= 0) return back;
            var sourceX = HasOpaque(capePixels, cape.PixelWidth, 0, 0, 10, 16)
                ? 0
                : (cape.PixelWidth >= 20 && HasOpaque(capePixels, cape.PixelWidth, 10, 0, 10, 16) ? 10 : 0);
            canvas.DrawBlock(capePixels, cape.PixelWidth, sourceX, 0, 10, 16, 3 * cell, 8 * cell, cell);
            return canvas.ToBitmap();
        }
        catch
        {
            return back;
        }
    }

    private static bool HasOpaque(byte[] pixels, int width, int sx, int sy, int w, int h)
    {
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var index = ((sy + y) * width + sx + x) * 4;
                if (index + 3 < pixels.Length && pixels[index + 3] > 0) return true;
            }
        }
        return false;
    }

    private static byte[] ReadPixels(BitmapSource skin)
    {
        var converted = new FormatConvertedBitmap(skin, PixelFormats.Bgra32, null, 0);
        converted.Freeze();
        var bytes = new byte[converted.PixelWidth * converted.PixelHeight * 4];
        converted.CopyPixels(new Int32Rect(0, 0, converted.PixelWidth, converted.PixelHeight),
            bytes, converted.PixelWidth * 4, 0);
        return bytes;
    }

    private sealed class PixelCanvas
    {
        private readonly int _width;
        private readonly int _height;
        private readonly byte[] _pixels;

        public PixelCanvas(int width, int height, byte[] initial = null)
        {
            _width = width;
            _height = height;
            var size = width * height * 4;
            _pixels = initial is { Length: > 0 } && initial.Length >= size
                ? initial[..size]
                : new byte[size];
        }

        public void DrawBlock(byte[] source, int sourceWidth, int sx, int sy, int w, int h,
            int dx, int dy, int scale)
        {
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    var sourceIndex = ((sy + y) * sourceWidth + sx + x) * 4;
                    if (sourceIndex + 3 >= source.Length || source[sourceIndex + 3] == 0) continue;

                    for (var oy = 0; oy < scale; oy++)
                    {
                        var outY = dy + y * scale + oy;
                        if ((uint)outY >= (uint)_height) continue;
                        for (var ox = 0; ox < scale; ox++)
                        {
                            var outX = dx + x * scale + ox;
                            if ((uint)outX >= (uint)_width) continue;
                            Blend((outY * _width + outX) * 4, source, sourceIndex);
                        }
                    }
                }
            }
        }

        private void Blend(int destinationIndex, byte[] source, int sourceIndex)
        {
            var sourceAlpha = source[sourceIndex + 3];
            if (sourceAlpha == 0) return;
            if (sourceAlpha == 255)
            {
                _pixels[destinationIndex] = source[sourceIndex];
                _pixels[destinationIndex + 1] = source[sourceIndex + 1];
                _pixels[destinationIndex + 2] = source[sourceIndex + 2];
                _pixels[destinationIndex + 3] = 255;
                return;
            }

            var destinationAlpha = _pixels[destinationIndex + 3];
            if (destinationAlpha == 0)
            {
                _pixels[destinationIndex] = source[sourceIndex];
                _pixels[destinationIndex + 1] = source[sourceIndex + 1];
                _pixels[destinationIndex + 2] = source[sourceIndex + 2];
                _pixels[destinationIndex + 3] = (byte)sourceAlpha;
                return;
            }

            var alpha = sourceAlpha + destinationAlpha * (255 - sourceAlpha) / 255;
            for (var channel = 0; channel < 3; channel++)
            {
                _pixels[destinationIndex + channel] = (byte)(
                    (source[sourceIndex + channel] * sourceAlpha +
                     _pixels[destinationIndex + channel] * destinationAlpha * (255 - sourceAlpha) / 255) / alpha);
            }
            _pixels[destinationIndex + 3] = (byte)alpha;
        }

        public BitmapSource ToBitmap()
        {
            var bitmap = BitmapSource.Create(_width, _height, 96, 96, PixelFormats.Bgra32, null, _pixels, _width * 4);
            bitmap.Freeze();
            return bitmap;
        }
    }
}
