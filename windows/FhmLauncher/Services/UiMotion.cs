using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FhmLauncher.Services;

/// <summary>统一的轻量动效：对话框淡入 + 轻微放大，和主界面保持同一套节奏。</summary>
public static class UiMotion
{
    /// <summary>关闭后所有对话框直接显示，不再淡入缩放。</summary>
    public static bool Enabled { get; set; } = true;

    public static void DialogIn(Window window, double fromScale = 0.97)
    {
        window.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            window.Close();
        };

        var content = window.Content as FrameworkElement;
        if (!Enabled)
        {
            window.Opacity = 1;
            return;
        }

        var scale = new ScaleTransform(fromScale, fromScale);
        window.Opacity = 0;

        if (content != null)
        {
            content.RenderTransformOrigin = new Point(0.5, 0.5);
            content.RenderTransform = scale;
        }

        window.Loaded += (_, _) =>
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            window.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            if (content == null) return;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(fromScale, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(fromScale, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        };
    }
}
