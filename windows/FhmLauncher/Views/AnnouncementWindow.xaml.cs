using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using FhmLauncher.Models;
using FhmLauncher.Services;

namespace FhmLauncher.Views;

/// <summary>服务端下发的公告弹窗：模态显示，玩家关闭或点击确认后才继续。</summary>
public partial class AnnouncementWindow : Window
{
    private readonly string _linkUrl;

    public AnnouncementWindow(AnnouncementInfo ann)
    {
        InitializeComponent();
        ann ??= new AnnouncementInfo();

        var level = (ann.Level ?? "").Trim().ToLowerInvariant();
        var (badge, bg, fg) = level switch
        {
            "urgent" => ("紧急", "UrgentSoft", "Urgent"),
            "warning" => ("重要", "OrangeSoft", "Orange"),
            _ => ("公告", "PrimarySoft", "Primary")
        };
        LevelText.Text = badge;
        LevelBadge.Background = (Brush)FindResource(bg);
        LevelText.Foreground = (Brush)FindResource(fg);

        TitleText.Text = string.IsNullOrWhiteSpace(ann.Title) ? "服务器公告" : ann.Title.Trim();
        BodyText.Text = string.IsNullOrWhiteSpace(ann.Body) ? "（公告内容为空）" : ann.Body;
        MetaText.Text = FormatMeta(ann.UpdatedAt);
        FooterText.Text = level == "urgent"
            ? "请阅读后点击「我知道了」继续"
            : "关闭后可在主页公告栏再次查看";

        _linkUrl = (ann.LinkUrl ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(_linkUrl))
        {
            LinkPanel.Visibility = Visibility.Visible;
            LinkUrlText.Text = _linkUrl;
            LinkButton.Content = string.IsNullOrWhiteSpace(ann.LinkText) ? "查看详情" : ann.LinkText.Trim();
        }

        Loaded += (_, _) =>
        {
            // 正文超出可视区时把焦点给滚动区，键盘可以直接翻页；短公告直接落在确认按钮上。
            if (BodyText.ActualHeight > BodyScroll.ActualHeight + 1) BodyScroll.Focus();
            else ConfirmButton.Focus();
        };
        UiMotion.DialogIn(this);
    }

    private static string FormatMeta(string iso)
    {
        if (!string.IsNullOrWhiteSpace(iso))
        {
            try { return "发布于 " + DateTime.Parse(iso).ToLocalTime().ToString("yyyy-MM-dd HH:mm"); }
            catch { /* 时间格式不对时退回通用文案 */ }
        }
        return "来自繁花梦服务器";
    }

    private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Link_Click(object sender, RoutedEventArgs e)
    {
        if (UiDialog.OpenExternal(_linkUrl)) return;
        UiDialog.Warn(this, "公告", "链接不是有效的网页地址，请手动复制访问。\n\n" + _linkUrl);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
