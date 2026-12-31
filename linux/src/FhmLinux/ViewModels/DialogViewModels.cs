using System.Collections.ObjectModel;
using System.Windows.Input;
using Avalonia.Threading;
using FhmLinux.Models;
using FhmLinux.Services;

namespace FhmLinux.ViewModels;

public abstract class DialogViewModel : ObservableObject
{
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string Glyph { get; set; } = "";
    public bool CanCloseWithEsc { get; set; } = true;

    public event Action<int>? CloseRequested;

    public void Close(int result) => CloseRequested?.Invoke(result);
}

public sealed class MessageDialogViewModel : DialogViewModel
{
    public string Body { get; set; } = "";
    public string? Badge { get; set; }
    public string? LinkText { get; set; }
    public string? LinkUrl { get; set; }
    public string PrimaryText { get; set; } = "知道了";
    public string? SecondaryText { get; set; }
    public bool ScrollBody { get; set; }
    public bool PrimaryIsDestructive { get; set; }
    public bool ShowClose { get; set; } = true;
    public string? Caption { get; set; }

    public ICommand PrimaryCommand { get; }
    public ICommand SecondaryCommand { get; }
    public ICommand LinkCommand { get; }
    public ICommand CloseCommand { get; }

    public bool HasSecondary => !string.IsNullOrWhiteSpace(SecondaryText);
    public bool HasBadge => !string.IsNullOrWhiteSpace(Badge);
    public bool HasLink => !string.IsNullOrWhiteSpace(LinkText) && !string.IsNullOrWhiteSpace(LinkUrl);

    public MessageDialogViewModel()
    {
        PrimaryCommand = new RelayCommand(() => Close(1));
        SecondaryCommand = new RelayCommand(() => Close(0));
        CloseCommand = new RelayCommand(() => Close(0));
        LinkCommand = new RelayCommand(() =>
        {
            if (!string.IsNullOrWhiteSpace(LinkUrl)) PlatformInfo.OpenUrl(LinkUrl!);
        });
    }
}

public sealed class ProgressDialogViewModel : DialogViewModel
{
    private double _progress;
    private bool _indeterminate = true;
    private string _stage = "准备中…";
    private string _detail = "";
    private bool _canCancel = true;

    public double Progress { get => _progress; set => Set(ref _progress, value); }
    public bool IsIndeterminate { get => _indeterminate; set => Set(ref _indeterminate, value); }
    public string Stage { get => _stage; set => Set(ref _stage, value); }
    public string Detail { get => _detail; set => Set(ref _detail, value); }
    public bool CanCancel { get => _canCancel; set => Set(ref _canCancel, value); }

    public ICommand CancelCommand { get; }
    public event Action? CancelRequested;

    public ProgressDialogViewModel()
    {
        Glyph = "↓";
        CanCloseWithEsc = false;
        CancelCommand = new RelayCommand(() =>
        {
            CanCancel = false;
            Stage = "正在取消…";
            CancelRequested?.Invoke();
        });
    }

    public void Report(string stage, double percent, string detail)
    {
        Dispatcher.UIThread.Post(() =>
        {
            Stage = stage;
            Progress = Math.Clamp(percent, 0, 100);
            IsIndeterminate = percent <= 0.01;
            Detail = detail;
        });
    }

    public void Report(GameInstallProgress p) => Report(StageText(p.Stage), p.Percent, p.Message);

    public void Report(LaunchProgressInfo p) => Report(StageText(p.Stage), p.Percent, p.Message);

    private static string StageText(string stage) => stage switch
    {
        "meta" => "读取版本信息",
        "client" => "下载客户端",
        "libs" => "安装依赖库",
        "natives" => "解压本地库",
        "assets" => "同步游戏资源",
        "fabric" => "装配 Fabric",
        "pack" => "准备整合包",
        "java" => "准备 Java",
        "done" => "完成",
        _ => "准备中"
    };
}

public sealed class LoginDialogViewModel : DialogViewModel
{
    private string _userCode = "";
    private string _status = "正在向 Microsoft 申请登录代码…";
    private bool _busy = true;
    private string _countdown = "";

    public string UserCode { get => _userCode; set => Set(ref _userCode, value); }
    public string Status { get => _status; set => Set(ref _status, value); }
    public bool Busy { get => _busy; set => Set(ref _busy, value); }
    public string Countdown { get => _countdown; set => Set(ref _countdown, value); }
    public string VerificationUri { get; set; } = "https://www.microsoft.com/link";

    public ICommand OpenBrowserCommand { get; }
    public ICommand CopyCodeCommand { get; }
    public ICommand CancelCommand { get; }
    public event Action? Cancelled;

    public LoginDialogViewModel()
    {
        Title = "登录 Microsoft 账户";
        Subtitle = "使用正版账户进入繁花梦，登录信息只保存在本机。";
        Glyph = "◈";
        OpenBrowserCommand = new RelayCommand(() => PlatformInfo.OpenUrl(VerificationUri));
        CopyCodeCommand = new RelayCommand(() => Ui.Copy(UserCode));
        CancelCommand = new RelayCommand(() =>
        {
            Cancelled?.Invoke();
            Close(0);
        });
    }
}

public sealed class JavaDialogViewModel : DialogViewModel
{
    private JavaRuntime? _selected;
    private bool _downloading;
    private double _progress;
    private string _status = "";
    private bool _busy;

    public int RequiredMajor { get; }
    public ObservableCollection<JavaRuntime> Choices { get; } = new();
    public JavaRuntime? Selected { get => _selected; set => Set(ref _selected, value); }
    public bool Downloading { get => _downloading; set => Set(ref _downloading, value); }
    public double Progress { get => _progress; set => Set(ref _progress, value); }
    public string Status { get => _status; set => Set(ref _status, value); }
    public bool Busy { get => _busy; set => Set(ref _busy, value); }

    public ICommand ConfirmCommand { get; }
    public ICommand DownloadCommand { get; }
    public ICommand RescanCommand { get; }
    public ICommand PickCommand { get; }
    public ICommand CancelCommand { get; }

    public JavaDialogViewModel(int requiredMajor)
    {
        RequiredMajor = requiredMajor;
        Title = "需要 Java 运行时";
        Subtitle = $"当前版本需要 Java {requiredMajor} 或更高版本。可以自动下载，也可以指定本机已有的 JDK。";
        Glyph = "☕";
        ConfirmCommand = new RelayCommand(() =>
        {
            if (Selected != null) Close(1);
        });
        DownloadCommand = new RelayCommand(() => _ = DownloadAsync());
        RescanCommand = new RelayCommand(() => _ = RescanAsync());
        PickCommand = new RelayCommand(() => _ = PickAsync());
        CancelCommand = new RelayCommand(() => Close(0));
        _ = RescanAsync();
    }

    public string? ResultJavaPath { get; private set; }
    public int ResultMajor { get; private set; }
    public string DownloadText => $"下载 Java {RequiredMajor}";

    private async Task RescanAsync()
    {
        Busy = true;
        Status = "正在扫描本机 Java…";
        try
        {
            var list = await JavaService.ScanAsync(true);
            Choices.Clear();
            foreach (var item in list.OrderBy(j => j.Major)) Choices.Add(item);
            Selected = Choices.FirstOrDefault(j => j.Major >= RequiredMajor) ?? Choices.FirstOrDefault();
            Status = Choices.Count == 0 ? "没有找到可用的 Java，可以直接下载一个。" : $"找到 {Choices.Count} 个 Java 运行时。";
        }
        catch (Exception ex) { Status = "扫描失败：" + ex.Message; }
        finally { Busy = false; }
    }

    private async Task DownloadAsync()
    {
        if (Downloading) return;
        Downloading = true;
        Busy = true;
        Status = $"正在下载 Java {RequiredMajor}…";
        try
        {
            var progress = new Progress<LaunchProgressInfo>(p => Dispatcher.UIThread.Post(() =>
            {
                Progress = p.Percent;
                Status = string.IsNullOrWhiteSpace(p.Message) ? p.Stage : p.Message;
            }));
            var path = await JavaService.EnsureAsync(RequiredMajor, progress, CancellationToken.None);
            var major = await JavaService.MajorVersionAsync(path);
            ResultJavaPath = path;
            ResultMajor = major;
            Status = $"Java {major} 已就绪";
            Close(1);
        }
        catch (Exception ex)
        {
            Status = "下载失败：" + ex.Message;
        }
        finally
        {
            Downloading = false;
            Busy = false;
        }
    }

    private async Task PickAsync()
    {
        var path = await Ui.PickJavaAsync();
        if (string.IsNullOrWhiteSpace(path)) return;
        Busy = true;
        Status = "正在校验所选 Java…";
        try
        {
            var major = await JavaService.MajorVersionAsync(path);
            if (major < RequiredMajor)
            {
                Status = $"所选 Java 版本过低（Java {major}），需要 Java {RequiredMajor} 或更高。";
                return;
            }
            ResultJavaPath = path;
            ResultMajor = major;
            Close(1);
        }
        finally { Busy = false; }
    }
}

public interface IUiHost
{
    Task<int> ShowDialogAsync(DialogViewModel dialog);
    void Toast(string message);
    void Shutdown();
    Task<string?> PickJavaExecutableAsync();
    void RefreshAccountUi();
    void RefreshStatusUi();
    void SetAlwaysOnTop(bool topmost);
}

public static class Ui
{
    public static IUiHost? Host { get; set; }

    public static Task<int> ShowAsync(DialogViewModel dialog) =>
        Host?.ShowDialogAsync(dialog) ?? Task.FromResult(0);

    public static void Toast(string message) => Host?.Toast(message);
    public static void Shutdown() => Host?.Shutdown();
    public static Task<string?> PickJavaAsync() =>
        Host?.PickJavaExecutableAsync() ?? Task.FromResult<string?>(null);

    public static void Copy(string text)
    {
        try
        {
            if (Avalonia.Application.Current?.ApplicationLifetime is
                Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop &&
                desktop.MainWindow?.Clipboard != null)
            {
                _ = desktop.MainWindow.Clipboard.SetTextAsync(text ?? "");
                Toast("已复制到剪贴板");
            }
        }
        catch { }
    }

    public static async Task<bool> ConfirmAsync(string title, string body, string primary = "继续", string? secondary = "取消", string? linkText = null, string? linkUrl = null)
    {
        var dialog = new MessageDialogViewModel
        {
            Title = title,
            Body = body,
            PrimaryText = primary,
            SecondaryText = secondary,
            LinkText = linkText,
            LinkUrl = linkUrl,
            Glyph = "?"
        };
        return await ShowAsync(dialog) == 1;
    }
}
