using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FhmLauncher.Models;
using FhmLauncher.Services;

namespace FhmLauncher.Views;

public partial class ModpackView : UserControl
{
    private readonly ModpackService _service;
    private readonly HashSet<string> _selected = new();
    private List<ModpackInfo> _packs = new();
    private LauncherSettings _settings = new();
    private bool _busy;
    private string _signature = "";

    /// <summary>玩家点了「使用此包」，外层刷新当前实例显示。</summary>
    public event Action InstanceChanged;

    public ModpackView(ModpackService service)
    {
        _service = service;
        InitializeComponent();
    }

    public void Bind(LauncherConfig cfg, ServerStatus status, LauncherSettings settings)
    {
        _settings = settings;
        _packs = cfg.Modpacks.List ?? new List<ModpackInfo>();

        var sig = new List<string>();
        foreach (var pack in _packs)
        {
            var installed = _service.GetInstalled(pack.Id);
            sig.Add(pack.Id + ":" + pack.Version + ":" + (installed?.Version ?? "-") + ":" + (installed?.VersionId ?? "-"));
        }
        sig.Add("#" + (_settings.InstanceId ?? ""));
        var signature = string.Join("|", sig);

        if (_busy) return; // 安装 / 下载过程中不重建卡片，避免打断进度
        if (signature == _signature && ListPanel.Children.Count > 0)
        {
            UpdateSelectionUi();
            return;
        }
        _signature = signature;
        Render();
    }

    private void Render()
    {
        _selected.RemoveWhere(id => !_packs.Exists(p => p.Id == id));
        ListPanel.Children.Clear();
        EmptyHint.Visibility = _packs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DownloadSelectedButton.Visibility = _packs.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        foreach (var pack in _packs)
        {
            ListPanel.Children.Add(BuildCard(pack));
        }
        UpdateSelectionUi();
    }

    private Border BuildCard(ModpackInfo pack)
    {
        var installed = _service.GetInstalled(pack.Id);
        var sameVersion = installed != null && VersionCompare.Equivalent(installed.Version, pack.Version);
        var ready = installed != null && sameVersion && _service.IsReady(pack.Id);

        var card = new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = (Brush)FindResource("Hairline"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(0, 14, 0, 14),
            Margin = new Thickness(0)
        };

        var actionCol = new StackPanel { Width = 132, VerticalAlignment = VerticalAlignment.Center };
        var installButton = new Button
        {
            Style = (Style)FindResource("PackAction"),
            Foreground = Brushes.White
        };
        var useButton = new Button
        {
            Style = (Style)FindResource("BtnGhost"),
            Height = 27,
            Margin = new Thickness(0, 6, 0, 0),
            FontSize = 11.5,
            Content = "使用此包",
            IsEnabled = installed != null
        };
        var progress = new ProgressBar { Style = (Style)FindResource("SlimProgress"), Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
        var progressMsg = new TextBlock { FontSize = 11, Foreground = (Brush)FindResource("Text3"), Margin = new Thickness(0, 5, 0, 0), TextWrapping = TextWrapping.Wrap };
        actionCol.Children.Add(installButton);
        actionCol.Children.Add(useButton);
        actionCol.Children.Add(progress);
        actionCol.Children.Add(progressMsg);

        var left = new StackPanel();

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        var check = new CheckBox
        {
            Style = (Style)FindResource("PackCheck"),
            Tag = pack.Id,
            IsChecked = _selected.Contains(pack.Id),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            ToolTip = "选择下载"
        };
        check.Checked += (_, _) => { _selected.Add(pack.Id); UpdateSelectionUi(); };
        check.Unchecked += (_, _) => { _selected.Remove(pack.Id); UpdateSelectionUi(); };
        titleRow.Children.Add(check);
        titleRow.Children.Add(new TextBlock { Text = pack.Name, FontSize = 14.5, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("Text") });
        if (pack.Recommended)
        {
            var badge = new Border
            {
                Background = (Brush)FindResource("GreenSoft"), CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(8, 1, 0, 0)
            };
            badge.Child = new TextBlock { Text = "推荐", Foreground = (Brush)FindResource("Green"), FontSize = 10.5, FontWeight = FontWeights.SemiBold };
            titleRow.Children.Add(badge);
        }
        left.Children.Add(titleRow);

        var meta = new TextBlock { Margin = new Thickness(27, 5, 0, 0), FontSize = 11.5, Foreground = (Brush)FindResource("Text3") };
        var metaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(pack.McVersion)) metaParts.Add("MC " + pack.McVersion);
        metaParts.Add(LoaderName(pack.Loader));
        if (!string.IsNullOrWhiteSpace(pack.Version)) metaParts.Add("包版本 " + pack.Version);
        if (pack.SizeBytes > 0) metaParts.Add(FormatSize(pack.SizeBytes));
        meta.Text = string.Join(" · ", metaParts);
        left.Children.Add(meta);

        if (!string.IsNullOrWhiteSpace(pack.ReleaseNotes))
        {
            var notes = new TextBlock { Margin = new Thickness(28, 6, 0, 0), FontSize = 11.5, Foreground = (Brush)FindResource("Text3"), TextWrapping = TextWrapping.Wrap, Text = pack.ReleaseNotes };
            left.Children.Add(notes);
        }

        RefreshButton(installButton, installed, sameVersion, ready);
        RefreshUseButton(useButton, pack, installed, ready);

        installButton.Click += async (_, _) => await InstallAsync(pack, installButton, progress, progressMsg);
        useButton.Click += (_, _) => UsePack(pack, installed);

        var root = new DockPanel();
        DockPanel.SetDock(actionCol, Dock.Right);
        root.Children.Add(actionCol);
        root.Children.Add(left);
        card.Child = root;
        return card;
    }

    private void RefreshButton(Button button, InstalledInstance installed, bool sameVersion, bool ready)
    {
        if (installed == null)
        {
            button.Content = "安装";
            button.Background = (Brush)FindResource("Primary");
            button.Foreground = Brushes.White;
            button.IsEnabled = true;
        }
        else if (sameVersion && ready)
        {
            button.Content = "已安装 v" + installed.Version;
            button.Background = (Brush)FindResource("GreenSoft");
            button.Foreground = (Brush)FindResource("Green");
            button.IsEnabled = true;
        }
        else if (sameVersion)
        {
            button.Content = "待装配游戏版本";
            button.Background = (Brush)FindResource("Primary");
            button.Foreground = Brushes.White;
            button.IsEnabled = true;
        }
        else
        {
            button.Content = "更新";
            button.Background = (Brush)FindResource("Primary");
            button.Foreground = Brushes.White;
            button.IsEnabled = true;
        }
    }

    private void RefreshUseButton(Button button, ModpackInfo pack, InstalledInstance installed, bool ready)
    {
        var current = string.Equals(_settings.InstanceId, pack.Id, StringComparison.OrdinalIgnoreCase);
        if (current)
        {
            button.Content = "当前使用";
            button.Foreground = (Brush)FindResource("Green");
            button.IsEnabled = false;
        }
        else
        {
            button.Content = installed == null ? "装好后使用" : ready ? "使用此包" : "待装配";
            button.Foreground = (Brush)FindResource("Text2");
            button.IsEnabled = installed != null && ready;
        }
    }

    private void UsePack(ModpackInfo pack, InstalledInstance installed)
    {
        if (installed == null || !_service.IsReady(pack.Id)) return;
        _settings.InstanceId = pack.Id;
        _settings.McVersion = pack.McVersion;
        _settings.Loader = pack.Loader;
        _settings.LoaderVersion = pack.LoaderVersion;
        if (!string.IsNullOrWhiteSpace(installed.VersionId)) _settings.GameVersion = installed.VersionId;
        SettingsStore.Save(_settings);
        NotifyCenter.Show("已切换到整合包 " + pack.Name);
        InstanceChanged?.Invoke();
    }

    private async Task InstallAsync(ModpackInfo pack, Button button, ProgressBar progress, TextBlock msg)
    {
        if (_busy) return;
        _busy = true;
        button.IsEnabled = false;
        button.Content = "安装中…";
        progress.Visibility = Visibility.Visible;
        progress.Value = 0;
        msg.Visibility = Visibility.Visible;
        DownloadSelectedButton.IsEnabled = false;

        try
        {
            var progressReport = new Progress<ModpackProgress>(p =>
            {
                progress.Value = p.Percent;
                msg.Text = p.Message;
            });
            await _service.InstallFullAsync(pack, progressReport, CancellationToken.None);
            msg.Text = "整合包与游戏版本已就绪";
            var installed = _service.GetInstalled(pack.Id);
            var ready = _service.IsReady(pack.Id);
            RefreshButton(button, installed, installed != null && VersionCompare.Equivalent(installed.Version, pack.Version), ready);
            button.IsEnabled = true;
            NotifyCenter.Show("整合包 " + pack.Name + " 已安装并装配完成，可以点「使用此包」");
        }
        catch (Exception ex)
        {
            msg.Text = "安装失败：" + ex.Message;
            button.Content = "重试";
            button.IsEnabled = true;
            progress.Visibility = Visibility.Collapsed;
            UiDialog.Warn(Window.GetWindow(this), "整合包安装失败", ex.Message);
        }
        finally
        {
            _busy = false;
            _signature = "";
            Render();
        }
    }

    private async void DownloadSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var targets = _packs.FindAll(pack => _selected.Contains(pack.Id));
        if (targets.Count == 0) return;
        if (!UiDialog.Confirm(Window.GetWindow(this), "下载整合包",
                $"将下载 {targets.Count} 个整合包，下载完成后可分别启动。是否继续？", "开始下载", "取消"))
            return;

        _busy = true;
        DownloadSelectedButton.IsEnabled = false;
        BatchBar.Visibility = Visibility.Visible;
        BatchText.Visibility = Visibility.Visible;
        var errors = new List<string>();
        var index = 0;

        try
        {
        foreach (var pack in targets)
        {
            index++;
            var installed = _service.GetInstalled(pack.Id);
            if (installed != null && VersionCompare.Equivalent(installed.Version, pack.Version) && _service.IsReady(pack.Id))
            {
                BatchText.Text = pack.Name + " 已安装，跳过";
                continue;
            }

            BatchText.Text = $"({index}/{targets.Count}) {pack.Name} · 准备下载";
            BatchBar.Value = (index - 1) * 100.0 / targets.Count;
            var progress = new Progress<ModpackProgress>(p =>
            {
                BatchBar.Value = ((index - 1) * 100.0 + p.Percent) / targets.Count;
                BatchText.Text = $"({index}/{targets.Count}) {pack.Name} · {p.Message}";
            });
            try
            {
                await _service.InstallFullAsync(pack, progress, CancellationToken.None);
            }
            catch (Exception ex)
            {
                errors.Add(pack.Name + "：" + ex.Message);
            }
        }

        _busy = false;
        BatchBar.Value = 100;
        BatchText.Text = errors.Count == 0 ? "所选整合包已安装并装配完成" : $"完成，{errors.Count} 个失败";
        _selected.Clear();
        _signature = "";
        Render();
        if (errors.Count > 0)
            UiDialog.Warn(Window.GetWindow(this), "部分整合包下载失败", string.Join("\n", errors));
        else
            NotifyCenter.Show("所选整合包已安装并装配完成");
        await Task.Delay(1200);
        BatchBar.Visibility = Visibility.Collapsed;
        BatchText.Visibility = Visibility.Collapsed;
        }
        finally
        {
            // 循环外异常也不能把 _busy 永久留在 true，否则整个下载页点不动。
            if (_busy)
            {
                _busy = false;
                _signature = "";
                try { Render(); } catch { }
            }
            DownloadSelectedButton.IsEnabled = !_busy && _selected.Count > 0;
        }
    }

    private void UpdateSelectionUi()
    {
        SelectionText.Text = _selected.Count == 0 ? "" : $"已选 {_selected.Count} 个整合包";
        SelectionText.Visibility = _selected.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        DownloadSelectedButton.IsEnabled = !_busy && _selected.Count > 0;
    }

    private static string LoaderName(string loader) => loader switch
    {
        "vanilla" => "原版",
        "forge" => "Forge",
        "fabric" => "Fabric",
        "quilt" => "Quilt",
        "neoforge" => "NeoForge",
        "purpur" => "Purpur",
        "paper" => "Paper",
        _ => loader
    };

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.0") + " KB";
        if (bytes < 1024 * 1024 * 1024) return (bytes / 1024.0 / 1024.0).ToString("0.0") + " MB";
        return (bytes / 1024.0 / 1024.0 / 1024.0).ToString("0.00") + " GB";
    }
}
