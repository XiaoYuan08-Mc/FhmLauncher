using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using FhmLinux.Services;
using FhmLinux.ViewModels;
using FhmLinux.Views;

namespace FhmLinux;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var settings = SettingsStore.Load();
            var main = new MainViewModel(settings);
            var window = new MainWindow { DataContext = main };
            if (Environment.GetCommandLineArgs().Contains("--screenshot"))
            {
                window.SystemDecorations = SystemDecorations.None;
                window.ExtendClientAreaChromeHints = Avalonia.Platform.ExtendClientAreaChromeHints.NoChrome;
            }
            main.Window = window;
            Ui.Host = main;
            desktop.MainWindow = window;
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;

            if (settings.AlwaysOnTop) window.Topmost = true;

            window.Opened += async (_, _) =>
            {
                var args = Environment.GetCommandLineArgs();
                var mock = Environment.GetEnvironmentVariable("FHM_MOCK") == "1" || args.Contains("--mock");
                if (mock) main.ApplyMock();
                else await main.InitializeAsync();

                if (args.Contains("--screenshot"))
                {
                    var dir = ScreenshotDir();
                    if (dir != null) await ScreenshotRunner.RunAsync(window, main, dir);
                }
            };
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static string? ScreenshotDir()
    {
        var args = Environment.GetCommandLineArgs();
        var index = Array.IndexOf(args, "--screenshot");
        if (index < 0) return null;
        if (index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal)) return args[index + 1];
        return Path.Combine(DataPaths.LauncherRoot, "screenshots");
    }
}

/// <summary>只用于设计验收：把各页面渲染成 PNG，方便在 Windows 上检查 Linux 版布局。</summary>
internal static class ScreenshotRunner
{
    public static async Task RunAsync(MainWindow window, MainViewModel main, string dir)
    {
        Directory.CreateDirectory(dir);
        var pages = new (int Index, string Name)[]
        {
            (0, "01-home"), (1, "02-profile"), (2, "03-changelog"), (3, "04-settings"), (4, "05-about")
        };
        foreach (var (index, name) in pages)
        {
            main.SelectedIndex = index;
            await Task.Delay(500);
            Render(window, Path.Combine(dir, name + ".png"));
        }

        // 设置页四个分栏
        main.SelectedIndex = 3;
        foreach (var (section, name) in new[] { ("download", "06-settings-download"), ("ui", "07-settings-ui"), ("tools", "08-settings-tools") })
        {
            main.SettingsPage.SetSection(section);
            await Task.Delay(350);
            Render(window, Path.Combine(dir, name + ".png"));
        }

        // 登录与进度弹窗
        main.SelectedIndex = 0;
        var login = new LoginDialogViewModel
        {
            UserCode = "K7QP-3M2X",
            Busy = false,
            Status = "在浏览器打开链接，输入下面的代码完成登录。",
            Countdown = "15 分钟内有效"
        };
        _ = main.ShowDialogAsync(login);
        await Task.Delay(400);
        Render(window, Path.Combine(dir, "09-login.png"));
        login.Close(0);
        await Task.Delay(250);

        var progress = new ProgressDialogViewModel
        {
            Title = "准备整合包",
            Subtitle = "fanhua 1.0.0 · Minecraft 26.3",
            Progress = 62,
            IsIndeterminate = false,
            Stage = "下载模组文件",
            Detail = "下载模组文件 184 / 236 · 31.2 MB / 44.5 MB"
        };
        _ = main.ShowDialogAsync(progress);
        await Task.Delay(400);
        Render(window, Path.Combine(dir, "10-progress.png"));

        progress.Close(0);
        await Task.Delay(250);
        main.SelectedIndex = 5;
        await Task.Delay(400);
        Render(window, Path.Combine(dir, "11-appeal.png"));
        window.Close();
        Environment.Exit(0);
    }

    private static void Render(Window window, string path)
    {
        try
        {
            var size = window.Bounds.Size;
            if (size.Width < 10 || size.Height < 10) return;
            var pixel = new PixelSize((int)size.Width, (int)size.Height);
            using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(pixel, new Vector(96, 96));
            bitmap.Render(window);
            bitmap.Save(path);
        }
        catch (Exception ex)
        {
            Console.WriteLine("screenshot failed: " + ex.Message);
        }
    }
}
