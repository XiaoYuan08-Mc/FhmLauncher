using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using FhmLauncher.Models;
using FhmLauncher.Services;

namespace FhmLauncher.Views;

public partial class AboutView : UserControl
{
    private record Comp(string Name, string Value);

    private static List<Comp> BuildComponents(LauncherConfig cfg)
    {
        var changelogSource = cfg?.Changelog is { Count: > 0 }
            ? "服务端下发 · 本地兜底"
            : "本地兜底";
        return new List<Comp>
        {
            new(".NET 10 / WPF 运行时", "Microsoft"),
            new("JSON 解析", "System.Text.Json"),
            new("版本清单与下载", "launchermeta.mojang.com · BMCLAPI 镜像"),
            new("Fabric 装配", "meta.fabricmc.net"),
            new("更新日志", changelogSource),
            new("文档中心", "docx.mcfhm.cn")
        };
    }

    private readonly ApiClient _api = new(ApiClient.DefaultBaseUrl);
    private LauncherConfig _config = new();

    public AboutView() => InitializeComponent();

    public void Bind(LauncherConfig cfg, ServerStatus status, LauncherSettings settings)
    {
        _config = cfg ?? new LauncherConfig();
        VersionText.Text = $"v{App.AppVersion}";
        Components.ItemsSource = BuildComponents(_config);
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.IsEnabled = false;
        var original = button.Content;
        button.Content = "检查中…";
        try
        {
            var cfg = await _api.GetConfigAsync();
            var min = cfg.MinLauncherVersion;
            var update = cfg.Update;
            var belowMin = !string.IsNullOrWhiteSpace(min) && VersionCompare.IsLower(App.AppVersion, min);
            var hasNewer = !string.IsNullOrWhiteSpace(update.LatestVersion) &&
                           VersionCompare.IsLower(App.AppVersion, update.LatestVersion);

            if (!belowMin && !hasNewer)
            {
                UpdateHint.Text = $"已检查 · 当前 v{App.AppVersion} 为最新";
                UiDialog.Info(Window.GetWindow(this), "检查更新",
                    $"当前已是最新版本（v{App.AppVersion}）。");
                return;
            }

            var force = belowMin || update.ForceUpdate;
            var body = belowMin
                ? $"当前版本 {App.AppVersion} 低于最低要求 {min}，请更新后再启动游戏。"
                : $"发现新版本 {update.LatestVersion}。"
                  + (string.IsNullOrWhiteSpace(update.ReleaseNotes) ? "" : "\n" + update.ReleaseNotes);

            UpdateHint.Text = hasNewer ? $"发现新版本 v{update.LatestVersion}" : $"需要更新至 v{min}";
            if (!string.IsNullOrWhiteSpace(update.DownloadUrl) && UpdateService.CanSelfUpdate)
            {
                var window = new UpdateWindow(update, force) { Owner = Window.GetWindow(this) };
                window.ShowDialog();
            }
            else if (!string.IsNullOrWhiteSpace(update.DownloadUrl))
            {
                // 非单文件 exe（例如 dotnet run）不能覆盖自身，退回浏览器打开更新地址。
                if (UiDialog.Confirm(Window.GetWindow(this), "检查更新",
                        body + "\n\n当前运行方式不支持自动覆盖，是否打开下载地址？", "打开", "稍后"))
                {
                    if (!UiDialog.OpenExternal(update.DownloadUrl))
                        UiDialog.Warn(Window.GetWindow(this), "检查更新", "下载地址不是有效的网页链接。");
                }
            }
            else
            {
                if (force) UiDialog.Warn(Window.GetWindow(this), "检查更新", body + "\n\n服务端还没有配置 exe 更新直链。");
                else UiDialog.Info(Window.GetWindow(this), "检查更新", body + "\n\n服务端还没有配置 exe 更新直链。");
            }
        }
        catch (Exception ex)
        {
            UpdateHint.Text = "检查更新失败";
            UiDialog.Warn(Window.GetWindow(this), "检查更新", "无法连接更新服务：" + ex.Message);
        }
        finally
        {
            button.Content = original;
            button.IsEnabled = true;
        }
    }

    private void Privacy_Click(object sender, RoutedEventArgs e)
    {
        if (!UiDialog.OpenExternal("https://mc.mcfhm.cn/privacy.html"))
            UiDialog.Warn(Window.GetWindow(this), "隐私政策", "无法打开隐私政策页面。");
    }

    private void Agreement_Click(object sender, RoutedEventArgs e)
    {
        var agreed = AgreementWindow.Ask(Window.GetWindow(this));
        if (agreed)
        {
            UiDialog.Info(Window.GetWindow(this), "用户协议", "已记录：同意用户协议。");
            return;
        }

        var alreadyAccepted = SettingsStore.Load().AgreementAccepted;
        UiDialog.Info(Window.GetWindow(this), "用户协议",
            alreadyAccepted
                ? "已关闭用户协议，保留之前的同意状态。"
                : "已关闭用户协议，未记录同意状态。");
    }
}
