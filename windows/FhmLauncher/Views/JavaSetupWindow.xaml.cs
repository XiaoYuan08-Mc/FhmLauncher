using System.Windows;
using System.Windows.Input;
using FhmLauncher.Services;

namespace FhmLauncher.Views;

public partial class JavaSetupWindow : Window
{
    private readonly int _required;
    private readonly CancellationTokenSource _cts = new();
    private bool _running;

    /// <summary>成功后就绪的 java.exe 路径。</summary>
    public string JavaExe { get; private set; }

    public JavaSetupWindow(int required)
    {
        InitializeComponent();
        _required = required;
        TitleText.Text = $"准备 Java {required} 运行环境";
        DescText.Text = $"当前版本需要 Java {required}。启动器会自动下载对应的 JDK 到自己的文件夹，玩家无需单独安装 Java。";
        UiMotion.DialogIn(this);
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FHM_SHOT_DIALOG")))
            Loaded += async (_, _) => await StartAsync();
        Closing += (_, _) => { try { _cts.Cancel(); } catch { } };
    }

    private async Task StartAsync()
    {
        if (_running) return;
        _running = true;
        var progress = new Progress<(double Percent, string Message)>(p =>
        {
            Bar.Value = Math.Clamp(p.Percent, 0, 1);
            PercentText.Text = (p.Percent * 100).ToString("0") + "%";
            StatusText.Text = p.Message;
        });

        try
        {
            var check = JavaProvisioner.FindSuitable(_required);
            if (check != null)
            {
                JavaExe = check;
                DialogResult = true;
                Close();
                return;
            }

            JavaExe = await JavaProvisioner.EnsureAsync(_required, progress, _cts.Token);
            StatusText.Text = "Java 已就绪，马上进入游戏…";
            DialogResult = true;
            Close();
        }
        catch (OperationCanceledException)
        {
            Close();
        }
        catch (Exception ex)
        {
            _running = false;
            StatusText.Text = "准备失败：" + ex.Message;
            CancelBtn.Content = "关闭";
            CancelBtn.IsEnabled = true;
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _cts.Cancel();
        Close();
    }
}
