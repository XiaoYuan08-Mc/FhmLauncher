using System.IO;
using System.Windows;

namespace FhmLauncher.Services;

/// <summary>主题只影响资源字典；切换后由调用方重启启动器生效。</summary>
public static class ThemeManager
{
    public const string Light = "light";
    public const string Dark = "dark";

    public static string Current { get; private set; } = Light;

    public static bool IsDark => Current == Dark;

    public static string Normalize(string theme) =>
        string.Equals(theme, Dark, StringComparison.OrdinalIgnoreCase) ? Dark : Light;

    public static void Apply(string theme)
    {
        Current = Normalize(theme);
        var source = new Uri(
            $"pack://application:,,,/FhmLauncher;component/Themes/{(IsDark ? "Dark" : "Light")}.xaml",
            UriKind.Absolute);
        var dictionary = new ResourceDictionary { Source = source };
        var merged = Application.Current.Resources.MergedDictionaries;
        merged.Clear();
        merged.Add(dictionary);
    }

    /// <summary>重启当前启动器；开发宿主（dotnet run）下返回 false，由调用方改为提示。</summary>
    public static bool Restart()
    {
        var exe = UpdateService.CurrentExePath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return false;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
                Arguments = "--restart"
            });
            Application.Current.Shutdown();
            return true;
        }
        catch
        {
            return false;
        }
    }
}
