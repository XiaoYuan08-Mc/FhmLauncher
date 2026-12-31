using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using FhmLauncher.Models;
using FhmLauncher.Services;

namespace FhmLauncher.Views;

public partial class ChangelogView : UserControl
{
    private record LogEntry(string Type, string Text);
    private record LogRelease(string Ver, string Date, bool Current, List<LogEntry> Items);

    private static readonly List<LogRelease> Releases = new()
    {
        new("v26.3", "2026-11-24", true, new List<LogEntry>
        {
            new("fix", "服务器核心与客户端版本升级至 26.3"),
            new("add", "适配 26.3 的客户端资源与运行环境")
        }),
        new("v1.21.11", "2026-06-12", false, new List<LogEntry>
        {
            new("add", "生存主服正式上线：城镇、家园、拍卖、商店、结婚、酿酒、钓鱼等全部玩法"),
            new("add", "箱子商店 + 全球拍卖行，自由经济体系"),
            new("add", "容器锁 + 领地保护 + 方块记录，三重防熊"),
            new("add", "一键砍树、快速落叶等便利优化"),
            new("add", "在线时长奖励系统：1h/5h/12h/24h 节点"),
            new("add", "游戏内语音聊天支持"),
            new("add", "背包自动备份，14 天内可恢复"),
            new("add", "苦力怕爆炸不破坏地形（彩色纸屑特效）"),
            new("add", "自定义钓鱼、农场系统、史莱姆区块查询"),
            new("add", "聊天翻译支持 30+ 种语言"),
            new("fix", "核心版本升级至 1.21.11")
        }),
        new("v1.21.1", "", false, new List<LogEntry>
        {
            new("add", "大厅 & 跑酷服首次上线")
        })
    };

    private string _currentVersion = "";
    private string _renderedSig = "";
    private List<LogRelease> _displayReleases = Releases;

    /// <summary>点击刷新时交给主窗口重新请求 /api/config；没有订阅时退回只重画本地缓存。</summary>
    public event Func<Task> RefreshRequested;

    public ChangelogView() => InitializeComponent();

    public void Bind(LauncherConfig cfg, ServerStatus status, LauncherSettings settings)
    {
        _currentVersion = status.Version;
        var remote = MapReleases(cfg.Changelog);
        _displayReleases = remote.Count > 0 ? remote : Releases;
        var sig = _currentVersion + "|" + Signature(remote);
        if (sig == _renderedSig && Timeline.Children.Count > 0) return;
        _renderedSig = sig;
        Render();
    }

    private static List<LogRelease> MapReleases(List<ChangelogRelease> releases)
    {
        var result = new List<LogRelease>();
        if (releases == null) return result;
        foreach (var release in releases)
        {
            if (release == null || string.IsNullOrWhiteSpace(release.Version)) continue;
            var items = new List<LogEntry>();
            foreach (var item in release.Items ?? new List<ChangelogItem>())
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Text)) continue;
                items.Add(new LogEntry(item.Type, item.Text));
            }
            result.Add(new LogRelease(
                release.Version,
                release.Date,
                release.Current || (release.Label ?? "").Contains("当前"),
                items));
        }
        return result;
    }

    private static string Signature(List<LogRelease> releases)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var release in releases)
        {
            sb.Append(release.Ver).Append('\u001f')
              .Append(release.Date).Append('\u001f')
              .Append(release.Current ? '1' : '0').Append('\u001f');
            foreach (var item in release.Items)
                sb.Append(item.Type).Append('\u001e').Append(item.Text).Append('\u001f');
        }
        return sb.ToString();
    }

    private void Render()
    {
        Timeline.Children.Clear();
        foreach (var release in _displayReleases)
        {
            var item = new StackPanel { Margin = new Thickness(0, 0, 0, 24) };

            var headLine = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            headLine.Children.Add(new TextBlock
            {
                Text = release.Ver, FontSize = 15, FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("Text")
            });
            headLine.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(release.Date) ? "初始部署" : release.Date,
                FontSize = 11.5, Margin = new Thickness(10, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource("Text3")
            });
            if (release.Current)
            {
                var badge = new Border
                {
                    Background = (Brush)FindResource("GreenSoft"), CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(10, 1, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                badge.Child = new TextBlock
                {
                    Text = "当前",
                    Foreground = (Brush)FindResource("Green"), FontSize = 10.5, FontWeight = FontWeights.SemiBold
                };
                headLine.Children.Add(badge);
            }
            item.Children.Add(headLine);

            foreach (var entry in release.Items)
            {
                var rowPanel = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
                var tag = MakeTag(entry.Type);
                DockPanel.SetDock(tag, Dock.Left);
                rowPanel.Children.Add(tag);
                rowPanel.Children.Add(new TextBlock
                {
                    Text = entry.Text, TextWrapping = TextWrapping.Wrap, FontSize = 12.5,
                    Foreground = (Brush)FindResource("Text2"), Margin = new Thickness(12, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
                item.Children.Add(rowPanel);
            }

            Timeline.Children.Add(item);
        }
    }

    private Border MakeTag(string type)
    {
        var (text, bg, fg) = type switch
        {
            "add" => ("新增", "TagGreenBg", "TagGreenFg"),
            "fix" => ("修复", "TagOrangeBg", "TagOrangeFg"),
            _ => ("调整", "ChipBg2", "Text2")
        };
        var tag = new Border
        {
            CornerRadius = new CornerRadius(4), Width = 34, Height = 18,
            Background = (Brush)FindResource(bg),
            Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center
        };
        tag.Child = new TextBlock
        {
            Text = text, FontSize = 10.5, FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource(fg)
        };
        return tag;
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (RefreshRequested == null)
        {
            Render();
            return;
        }

        RefreshButton.IsEnabled = false;
        try
        {
            await RefreshRequested();
        }
        finally
        {
            RefreshButton.IsEnabled = true;
        }
    }
}



