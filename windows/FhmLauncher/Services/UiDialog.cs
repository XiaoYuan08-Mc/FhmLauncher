using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace FhmLauncher.Services;

/// <summary>与应用同一套圆角、字重和动效的轻量提示框，替代系统 MessageBox。</summary>
public static class UiDialog
{
    private static readonly FontFamily UiFont =
        new("Segoe UI Variable Display, Microsoft YaHei UI, Segoe UI");

    public static void Info(Window owner, string title, string message, string button = "好")
        => Show(owner, title, message, button, null, null);

    public static void Warn(Window owner, string title, string message, string button = "知道了")
        => Show(owner, title, message, button, null, null);

    public static bool Confirm(Window owner, string title, string message,
        string ok = "确定", string cancel = "取消")
        => Show(owner, title, message, ok, cancel, null);

    public static bool ConfirmOpen(Window owner, string title, string message,
        string ok = "打开", string cancel = "取消")
        => Show(owner, title, message, ok, cancel, null);

    /// <summary>只允许通过系统浏览器打开 http/https，避免服务端下发 file:// 等本地协议。</summary>
    public static bool OpenExternal(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri)
            {
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool Show(Window owner, string title, string message,
        string okText, string cancelText, Action onOk)
    {
        var window = new Window
        {
            Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            SizeToContent = SizeToContent.Height,
            Width = 440,
            ShowInTaskbar = false,
            FontFamily = UiFont,
            FontWeight = FontWeights.SemiBold
        };

        var card = new Border
        {
            Margin = new Thickness(14),
            Background = (Brush)Application.Current.FindResource("CardBg"),
            CornerRadius = new CornerRadius(18),
            BorderBrush = (Brush)Application.Current.FindResource("DialogBorder"),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect
            {
                BlurRadius = 28,
                ShadowDepth = 3,
                Direction = 270,
                Opacity = 0.18,
                Color = (Color)Application.Current.FindResource("DialogShadowColor")
            }
        };

        var panel = new StackPanel { Margin = new Thickness(24, 22, 24, 20) };
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 19,
            FontWeight = FontWeights.Bold,
            Foreground = (Brush)Application.Current.FindResource("Text"),
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = message,
            FontSize = 13,
            FontWeight = FontWeights.Normal,
            Foreground = (Brush)Application.Current.FindResource("Text2"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21,
            Margin = new Thickness(0, 10, 0, 0)
        });

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 20, 0, 0)
        };

        if (cancelText != null)
        {
            var cancel = new Button
            {
                Content = cancelText,
                Style = (Style)Application.Current.FindResource("BtnGhost"),
                Height = 36,
                Margin = new Thickness(0, 0, 8, 0)
            };
            cancel.Click += (_, _) => window.DialogResult = false;
            actions.Children.Add(cancel);
        }

        var ok = new Button
        {
            Content = okText,
            Style = (Style)Application.Current.FindResource("BtnPrimary"),
            IsDefault = true
        };
        ok.Click += (_, _) =>
        {
            onOk?.Invoke();
            window.DialogResult = true;
        };
        actions.Children.Add(ok);

        panel.Children.Add(actions);
        card.Child = panel;
        window.Content = card;
        UiMotion.DialogIn(window);
        return window.ShowDialog() == true;
    }
}
