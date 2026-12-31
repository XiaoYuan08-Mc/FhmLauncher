using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace FhmLinux.Controls;

/// <summary>像素风头像：从皮肤图裁 8×8 头部，叠加帽子层，最近邻放大。</summary>
public class SkinAvatar : Control
{
    public static readonly StyledProperty<string?> SkinPathProperty =
        AvaloniaProperty.Register<SkinAvatar, string?>(nameof(SkinPath));

    public string? SkinPath
    {
        get => GetValue(SkinPathProperty);
        set => SetValue(SkinPathProperty, value);
    }

    private Bitmap? _bitmap;
    private string? _loadedPath;
    private readonly SolidColorBrush _placeholder = new(Color.Parse("#E9ECF7"));

    public SkinAvatar()
    {
        ClipToBounds = true;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SkinPathProperty)
        {
            Load();
            InvalidateVisual();
        }
    }

    private void Load()
    {
        var path = SkinPath;
        if (string.Equals(path, _loadedPath, StringComparison.Ordinal)) return;
        _loadedPath = path;
        try
        {
            _bitmap?.Dispose();
            _bitmap = null;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) _bitmap = new Bitmap(path);
        }
        catch { _bitmap = null; }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 1) return;
        var rect = new Rect(0, 0, size, size);
        if (_bitmap == null)
        {
            context.DrawRectangle(_placeholder, null, rect);
            var head = new Rect(size * 0.3, size * 0.22, size * 0.4, size * 0.34);
            var body = new Rect(size * 0.2, size * 0.62, size * 0.6, size * 0.34);
            var brush = new SolidColorBrush(Color.Parse("#C3C9E8"));
            context.DrawRectangle(brush, null, head, 3, 3);
            context.DrawRectangle(brush, null, body, 5, 5);
            return;
        }
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None }))
        {
            context.DrawImage(_bitmap, new Rect(8, 8, 8, 8), rect);
            context.DrawImage(_bitmap, new Rect(40, 8, 8, 8), rect);
        }
    }
}

/// <summary>本地图片（披风等），等比缩放，避免依赖 Image 的路径转换。</summary>
public class LocalImage : Control
{
    public static readonly StyledProperty<string?> SourcePathProperty =
        AvaloniaProperty.Register<LocalImage, string?>(nameof(SourcePath));

    public string? SourcePath
    {
        get => GetValue(SourcePathProperty);
        set => SetValue(SourcePathProperty, value);
    }

    private Bitmap? _bitmap;
    private string? _loaded;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SourcePathProperty) return;
        var path = SourcePath;
        if (string.Equals(path, _loaded, StringComparison.Ordinal)) return;
        _loaded = path;
        try
        {
            _bitmap?.Dispose();
            _bitmap = null;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) _bitmap = new Bitmap(path);
        }
        catch { _bitmap = null; }
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_bitmap == null) return;
        var source = new Rect(0, 0, _bitmap.PixelSize.Width, _bitmap.PixelSize.Height);
        var scale = Math.Min(Bounds.Width / source.Width, Bounds.Height / source.Height);
        var width = source.Width * scale;
        var height = source.Height * scale;
        var dest = new Rect((Bounds.Width - width) / 2, (Bounds.Height - height) / 2, width, height);
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None }))
            context.DrawImage(_bitmap, source, dest);
    }
}

/// <summary>2D 正面角色预览：头、身体、手臂、腿分层拼合，经典/纤细模型都支持。</summary>
public class SkinPreview : Control
{
    public static readonly StyledProperty<string?> SkinPathProperty =
        AvaloniaProperty.Register<SkinPreview, string?>(nameof(SkinPath));

    public static readonly StyledProperty<bool> SlimProperty =
        AvaloniaProperty.Register<SkinPreview, bool>(nameof(Slim));

    public string? SkinPath
    {
        get => GetValue(SkinPathProperty);
        set => SetValue(SkinPathProperty, value);
    }

    public bool Slim
    {
        get => GetValue(SlimProperty);
        set => SetValue(SlimProperty, value);
    }

    private Bitmap? _bitmap;
    private string? _loadedPath;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SkinPathProperty)
        {
            Load();
            InvalidateVisual();
        }
        else if (change.Property == SlimProperty) InvalidateVisual();
    }

    private void Load()
    {
        var path = SkinPath;
        if (string.Equals(path, _loadedPath, StringComparison.Ordinal)) return;
        _loadedPath = path;
        try
        {
            _bitmap?.Dispose();
            _bitmap = null;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) _bitmap = new Bitmap(path);
        }
        catch { _bitmap = null; }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_bitmap == null) return;
        var armWidth = Slim ? 3 : 4;
        const double totalWidth = 16;
        const double totalHeight = 32;
        var scale = Math.Min(Bounds.Width / totalWidth, Bounds.Height / totalHeight);
        if (scale <= 0) return;
        var originX = (Bounds.Width - totalWidth * scale) / 2;
        var originY = (Bounds.Height - totalHeight * scale) / 2;

        void Part(double x, double y, double w, double h, double dx, double dy)
        {
            var src = new Rect(x, y, w, h);
            var dest = new Rect(originX + dx * scale, originY + dy * scale, w * scale, h * scale);
            context.DrawImage(_bitmap, src, dest);
        }

        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None }))
        {
            // 腿
            Part(4, 20, 4, 12, 4, 20);
            Part(4, 36, 4, 12, 4, 20);
            Part(20, 52, 4, 12, 8, 20);
            Part(4, 52, 4, 12, 8, 20);
            // 身体
            Part(20, 20, 8, 12, 4, 8);
            Part(20, 36, 8, 12, 4, 8);
            // 手臂
            Part(44, 20, armWidth, 12, 0, 8);
            Part(44, 36, armWidth, 12, 0, 8);
            Part(36, 52, armWidth, 12, 12, 8);
            Part(52, 52, armWidth, 12, 12, 8);
            // 头
            Part(8, 8, 8, 8, 4, 0);
            Part(40, 8, 8, 8, 4, 0);
        }
    }
}
