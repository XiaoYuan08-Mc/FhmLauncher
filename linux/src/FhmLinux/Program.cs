using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using FhmLinux.Services;

namespace FhmLinux;

internal static class Program
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Contains("--self-test"))
        {
            SelfTest.Run();
            return;
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }
}

/// <summary>无界面自检：用于 CI 和本机发布前冒烟，不触碰游戏目录。</summary>
internal static class SelfTest
{
    public static void Run()
    {
        var fail = 0;
        void Check(string name, bool ok, string detail = "")
        {
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(detail.Length > 0 ? "  " + detail : "")}");
            if (!ok) fail++;
        }

        Check("平台识别", PlatformInfo.OsName is "osx" or "windows" or "linux", $"{PlatformInfo.OsName}/{PlatformInfo.ArchRule}");
        Check("数据目录", DataPaths.LauncherRoot.Length > 0, DataPaths.LauncherRoot);
        Check("版本比较 1.10 > 1.9", VersionCompare.Compare("1.10.0", "1.9.0") > 0);
        Check("版本比较 1.4.0 == 1.4", VersionCompare.Equivalent("1.4.0", "1.4"));
        Check("离线 UUID", GameLauncher.OfflineUuid("Notch") == "b50ad385-829d-3141-a216-7e7d7539ba7f", GameLauncher.OfflineUuid("Notch"));
        Check("IPv6 回环握手地址", LauncherHandshake.ResolveUrl(new Models.LauncherConfig { ServerAddress = "[::1]:25565" }) == "http://[::1]:38212/handshake");
        Check("拒绝非 HTTP 协议", !EndpointPolicy.IsAllowedBase("ftp://127.0.0.1"));
        Check("拒绝伪造回环域名", !EndpointPolicy.IsAllowedBase("http://127.0.0.1.example.com"));
        Check("参数拆分", GameLauncher.SplitArgs("--width 1280 --name \"a b\"").Count == 4);
        Check("natives-linux 属于本平台", GameInstaller.IsPlatformNatives("org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3-natives-linux.jar"));
        Check("natives-windows 被排除", GameInstaller.IsForeignPlatformNatives("org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3-natives-windows.jar"));
        Check("x64 机器跳过 arm64 natives", GameInstaller.IsForeignArchNatives("lwjgl-3.3.3-natives-linux-arm64.jar", arm64: false));
        Check("arm64 机器接受 arm64 natives", !GameInstaller.IsForeignArchNatives("lwjgl-3.3.3-natives-linux-arm64.jar", arm64: true));
        Check("arm64 机器跳过 x64 natives", GameInstaller.IsForeignArchNatives("lwjgl-3.3.3-natives-linux.jar", arm64: true));
        Check("公告指纹稳定", AnnouncementGate.BuildKey(new Models.AnnouncementInfo { Title = "维护", Body = "今晚 23:00" })
            == AnnouncementGate.BuildKey(new Models.AnnouncementInfo { Title = "维护", Body = "今晚 23:00" }));
        Check("JSON 解析", J.Str(System.Text.Json.Nodes.JsonNode.Parse("{\"a\":\"b\"}")!["a"]) == "b");
        // 只使用内存测试身份，不访问或修改真实账户缓存。
        var profile = new ViewModels.ProfileViewModel(null!, new ApiClient("http://127.0.0.1:1"));
        profile.ApplyMock(new Models.AuthSession { Name = "FixtureA", Uuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", McAccessToken = "local-test-only" }, new Models.PlayerStats { Found = true, PlaytimeSeconds = 7200 });
        profile.SetSession(new Models.AuthSession { Name = "FixtureB", Uuid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", McAccessToken = "local-test-only" });
        Check("换号清空旧账户统计", profile.TotalText == "—" && profile.Uuid.StartsWith("b"));
        profile.SetSession(null);
        Check("退出清空身份与旧统计", !profile.IsLoggedIn && profile.TotalText == "—");
        Console.WriteLine(fail == 0 ? "ALL PASS" : $"{fail} FAILED");
        Environment.ExitCode = fail == 0 ? 0 : 1;
    }
}
