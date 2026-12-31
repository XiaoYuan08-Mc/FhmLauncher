using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using FhmLauncher.Models;
using FhmLauncher.Services;

namespace FhmLauncher.Views;

/// <summary>封禁公告：展示服务端封禁原因、时间、到期时间与申诉地址，并阻止游戏启动。</summary>
public partial class BanNoticeWindow : Window
{
    private readonly string _appealUrl;

    public BanNoticeWindow(BanStatus status)
    {
        InitializeComponent();

        var notice = status.Notice ?? new BanNoticeInfo();
        var ban = status.Ban ?? new BanEntryInfo { Name = status.Name };
        _appealUrl = (notice.AppealUrl ?? "").Trim();
        if (string.IsNullOrWhiteSpace(_appealUrl)) _appealUrl = "https://ss.mcfhm.cn";

        TitleText.Text = string.IsNullOrWhiteSpace(notice.Title) ? "封禁通知" : notice.Title.Trim();
        PlayerText.Text = string.IsNullOrWhiteSpace(ban.Name) ? status.Name : ban.Name;
        ReasonText.Text = string.IsNullOrWhiteSpace(ban.Reason) ? "未填写原因" : ban.Reason;
        CreatedText.Text = FormatTime(ban.Created, "未知");
        ExpiresText.Text = ban.IsPermanent ? "永久封禁" : FormatTime(ban.Expires, "未知");

        var intro = (notice.Intro ?? "").Trim();
        if (!notice.Enabled || intro.Length == 0)
        {
            IntroPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            IntroText.Text = intro;
        }

        AppealUrlText.Text = "在启动器内提交申诉、查看处理进度";
        AppealButton.Content = "提交作弊申诉";
        AppealHint.Text = "申诉使用当前正版账户，无需打开浏览器。";

        var synced = FormatTime(status.LastSyncAt, "");
        CheckedText.Text = status.Fresh
            ? (synced.Length > 0 ? "封禁名单同步于 " + synced : "封禁名单已同步")
            : "封禁名单暂未同步，进服时服务端仍会拦截";

        UiMotion.DialogIn(this);
    }

    /// <summary>弹出封禁公告；调用方应在返回后终止本次启动。</summary>
    public static void ShowBan(Window owner, BanStatus status)
    {
        var win = new BanNoticeWindow(status);
        if (owner != null) win.Owner = owner;
        win.ShowDialog();
    }

    private static string FormatTime(string iso, string fallback)
    {
        if (string.IsNullOrWhiteSpace(iso)) return fallback;
        try
        {
            return DateTime.Parse(iso).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        }
        catch
        {
            return iso;
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Appeal_Click(object sender, RoutedEventArgs e)
    {
        var main = Owner as FhmLauncher.MainWindow ?? Application.Current.MainWindow as FhmLauncher.MainWindow;
        Close();
        main?.OpenAppeals();
    }

    private void CopyAppeal_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText("玩家：" + PlayerText.Text + "\n原因：" + ReasonText.Text);
            AppealHint.Text = "封禁详情已复制到剪贴板。";
        }
        catch
        {
            AppealHint.Text = "复制失败，请手动选中上方地址复制。";
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
