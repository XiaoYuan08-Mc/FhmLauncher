using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using FhmLauncher.Models;
using FhmLauncher.Services;

namespace FhmLauncher.Views;

public partial class HomeView : UserControl
{
    private AnnouncementInfo _announcement;
    private LauncherSettings _settings = new();
    private string _serverAddress = "mcfhm.cn";
    private bool _autoAddress;
    private readonly ApiClient _api = new(ApiClient.DefaultBaseUrl);

    public HomeView() => InitializeComponent();

    /// <summary>启动过程中完成 Microsoft 登录后，通知外层刷新侧栏账号。</summary>
    public event Action AuthChanged;

    public void Bind(LauncherConfig cfg, ServerStatus status, LauncherSettings settings)
    {
        _settings = settings;
        var srvName = string.IsNullOrWhiteSpace(cfg.ServerName) ? "繁花梦服务器" : cfg.ServerName;

        // 标题用短名，避免「繁花梦服务器服务器 · 生存服」这类重复
        var shortName = srvName.EndsWith("服务器") ? srvName[..^3] : srvName;
        if (string.IsNullOrWhiteSpace(shortName)) shortName = "繁花梦";
        ServerTitle.Text = shortName + " · 生存主服";

        var addr = string.IsNullOrWhiteSpace(cfg.ServerAddress) ? "mcfhm.cn" : cfg.ServerAddress;
        _serverAddress = addr;
        _autoAddress = EndpointSelector.IsAuto(addr);
        ServerAddr.Text = _autoAddress ? "自动选路" : addr;
        ServerAddr.ToolTip = _autoAddress ? "启动时自动选择延迟较低的线路" : "点击复制";
        ServerCard.ToolTip = _autoAddress ? "启动时自动选择延迟较低的线路" : "点击复制服务器地址";
        var ver = status.Version?.Trim() ?? "";
        ServerVersion.Text = string.IsNullOrEmpty(ver)
            ? "FHM-Core"
            : ver.StartsWith("FHM", StringComparison.OrdinalIgnoreCase) ? ver : "FHM-Core " + ver;

        BadgeText.Text = status.Online ? "在线" : "离线";
        StatusDot.Fill = (Brush)FindResource(status.Online ? "StatusDot" : "Orange");
        BadgeText.Foreground = (Brush)FindResource(status.Online ? "Green" : "Orange");

        SetMetric(StatOnline, status.Online ? status.PlayersOnline.ToString() : null);
        StatMax.Text = status.Online && status.PlayersMax > 0 ? "/ " + status.PlayersMax : "";

        var ptText = FormatShort(status.PlaytimeTotalSeconds);
        StatPlaytime.Visibility = ptText != null ? Visibility.Visible : Visibility.Collapsed;
        StatPlaytimePh.Visibility = ptText != null ? Visibility.Collapsed : Visibility.Visible;
        if (ptText != null) StatPlaytime.Text = ptText;

        if (!status.Online)
        {
            SetMetric(StatLatency, null);
            StatLatencyUnit.Text = "";
        }
        else if (status.LatencyMs is { } lat && lat <= 2000)
        {
            SetMetric(StatLatency, ((int)Math.Round(lat)).ToString());
            StatLatencyUnit.Text = "ms";
            StatLatency.Foreground = (Brush)FindResource(lat <= 800 ? "Green" : "Orange");
        }
        else
        {
            SetMetric(StatLatency, null);
            StatLatencyUnit.Text = "";
        }

        BindAnnouncement(cfg, status);
        BuildWorlds(status);
    }

    private static readonly double[] WorldColumnWeights = { 2.0, 1.3, 0.8, 0.9, 0.9, 0.8, 0.8 };

    /// <summary>世界数据：服务端上报了就按上报的来，没上报时按基础三维度占位，数值一律用「—」。</summary>
    private void BuildWorlds(ServerStatus status)
    {
        WorldRows.Children.Clear();

        var worlds = status.Worlds is { Count: > 0 } list ? list : null;
        if (worlds == null && Environment.GetEnvironmentVariable("FHM_MOCK") == "1")
        {
            worlds = new List<WorldStatus>
            {
                new() { Name = "world", Environment = "主世界", Players = 3, Day = 1284, Time = "18:40", Weather = "晴", Difficulty = "普通" },
                new() { Name = "world_nether", Environment = "下界", Players = 1, Day = 1284, Time = "18:40", Weather = "—", Difficulty = "普通" },
                new() { Name = "world_the_end", Environment = "末地", Players = 0, Day = 1177, Time = "18:40", Weather = "晴", Difficulty = "普通" }
            };
        }
        worlds ??= new List<WorldStatus>
        {
            new() { Name = "world", Environment = "主世界" },
            new() { Name = "world_nether", Environment = "下界" },
            new() { Name = "world_the_end", Environment = "末地" }
        };

        for (var i = 0; i < worlds.Count; i++)
        {
            var w = worlds[i];
            var row = new Grid { Height = 36 };
            foreach (var weight in WorldColumnWeights)
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(weight, GridUnitType.Star) });

            for (var c = 0; c < 7; c++)
            {
                var text = c switch
                {
                    0 => w.Name,
                    1 => string.IsNullOrWhiteSpace(w.Environment) ? "—" : w.Environment,
                    2 => w.Players is { } p ? p.ToString() : "—",
                    3 => w.Day is { } d ? d.ToString() : "—",
                    4 => string.IsNullOrWhiteSpace(w.Time) ? "—" : w.Time,
                    5 => string.IsNullOrWhiteSpace(w.Weather) ? "—" : w.Weather,
                    _ => string.IsNullOrWhiteSpace(w.Difficulty) ? "—" : w.Difficulty
                };
                var block = new TextBlock
                {
                    Text = text,
                    TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = text,
                    FontSize = 12.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontWeight = c == 0 ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = (Brush)FindResource(c == 0 ? "Text" : text == "—" ? "Text3" : "Text2")
                };
                if (c == 6) block.Margin = new Thickness(0, 0, 2, 0);
                Grid.SetColumn(block, c);
                row.Children.Add(block);
            }

            if (i < worlds.Count - 1)
            {
                var line = new Border
                {
                    BorderBrush = (Brush)FindResource("Hairline"),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    VerticalAlignment = VerticalAlignment.Bottom
                };
                Grid.SetColumnSpan(line, 7);
                row.Children.Add(line);
            }

            WorldRows.Children.Add(row);
        }
    }

    private void BindAnnouncement(LauncherConfig cfg, ServerStatus status)
    {
        var ann = status.AnnouncementInfo ?? (cfg.Announcement.Enabled ? cfg.Announcement : null);
        if (ann != null && ann.Enabled && !string.IsNullOrWhiteSpace(ann.Body))
        {
            _announcement = ann;
            AnnouncementBar.Visibility = Visibility.Visible;
            AnnouncementTitle.Text = string.IsNullOrWhiteSpace(ann.Title) ? "公告" : ann.Title;
            AnnouncementBody.Text = ann.Body;
            ApplyAnnouncementLevel(ann.Level);
            if (!string.IsNullOrWhiteSpace(ann.LinkUrl))
            {
                AnnouncementLink.Visibility = Visibility.Visible;
                AnnouncementLink.Content = string.IsNullOrWhiteSpace(ann.LinkText) ? "查看详情 ›" : ann.LinkText + " ›";
            }
            else
            {
                AnnouncementLink.Visibility = Visibility.Collapsed;
            }
            return;
        }
        if (!string.IsNullOrWhiteSpace(status.Announcement))
        {
            _announcement = null;
            AnnouncementBar.Visibility = Visibility.Visible;
            AnnouncementTitle.Text = "公告";
            AnnouncementBody.Text = status.Announcement;
            ApplyAnnouncementLevel("info");
            AnnouncementLink.Visibility = Visibility.Collapsed;
            return;
        }
        AnnouncementBar.Visibility = Visibility.Collapsed;
    }

    private void ApplyAnnouncementLevel(string level)
    {
        var (bg, fg) = level switch
        {
            "urgent" => ("UrgentSoft", "Urgent"),
            "warning" => ("OrangeSoft", "Orange"),
            _ => ("PrimarySoft", "Primary")
        };
        AnnouncementBar.Background = (Brush)FindResource(bg);
        AnnouncementTitle.Foreground = (Brush)FindResource(fg);
    }

    private void AnnouncementLink_Click(object sender, RoutedEventArgs e)
    {
        if (_announcement == null || string.IsNullOrWhiteSpace(_announcement.LinkUrl)) return;
        if (!UiDialog.OpenExternal(_announcement.LinkUrl))
            UiDialog.Warn(Window.GetWindow(this), "公告", "链接不是有效的网页地址。");
    }

    /// <summary>有值走大号数值，没值时统一成同一行的浅灰「暂无数据」，避免拿横线占位。</summary>
    private void SetMetric(TextBlock target, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            target.Text = "暂无数据";
            target.FontSize = 13;
            target.Foreground = (Brush)FindResource("Text3");
        }
        else
        {
            target.Text = value;
            target.FontSize = 30;
            target.Foreground = (Brush)FindResource("Text");
        }
    }

    private static string FormatShort(long seconds)
    {
        if (seconds <= 0) return null;
        var h = seconds / 3600;
        var m = (seconds % 3600) / 60;
        if (h <= 0) return m + "分";
        return m == 0 ? h + "时" : h + "时" + m + "分";
    }

    private async void QuickLaunch_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.IsEnabled = false;
        button.Content = "启动中…";
        try
        {
            var owner = Window.GetWindow(this);
            var launched = await LaunchCoordinator.LaunchAsync(owner, _api, _settings);
            if (launched)
            {
                AuthChanged?.Invoke();
                button.Content = "已启动";
                NotifyCenter.Show($"{_settings.AccountName} 正在进入繁花梦 · {_settings.GameVersion}");
                await Task.Delay(1600);
            }
        }
        catch (Exception ex)
        {
            UiDialog.Warn(Window.GetWindow(this), "启动失败", ex.Message);
        }
        finally
        {
            button.Content = "快速启动";
            button.IsEnabled = true;
        }
    }

    /// <summary>整条服务器信息带都可点击复制地址，按钮区域除外。</summary>
    private void ServerCard_Click(object sender, MouseButtonEventArgs e)
    {
        // 点在「快速启动」按钮上时不触发复制
        if (e.OriginalSource is DependencyObject d && FindAncestor<Button>(d) != null)
        {
            e.Handled = true;
            return;
        }

        // ServerAddr 和 ServerCard 绑了同一个处理函数，标记已处理避免冒泡后再执行一次。
        e.Handled = true;
        if (_autoAddress)
        {
            NotifyCenter.Show("启动器会自动选择延迟较低的线路，不需要手动填写地址");
            return;
        }
        try
        {
            Clipboard.SetText(_serverAddress);
            NotifyCenter.Show($"已复制服务器地址  {_serverAddress}");
        }
        catch
        {
            NotifyCenter.Show("复制失败，请手动填写 " + _serverAddress);
        }
    }

    private static T FindAncestor<T>(DependencyObject node) where T : DependencyObject
    {
        while (node != null)
        {
            if (node is T t) return t;
            // OriginalSource 可能是 Run/ContentElement，VisualTreeHelper 对它会抛异常。
            if (node is System.Windows.ContentElement content)
                node = System.Windows.ContentOperations.GetParent(content)
                       ?? (content as System.Windows.FrameworkContentElement)?.Parent;
            else
                node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }
}

