using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FhmLauncher.Models;
using FhmLauncher.Services;

namespace FhmLauncher.Views;

public partial class ProfileView : UserControl
{
    private readonly ApiClient _api = new(ApiClient.DefaultBaseUrl);
    private LauncherSettings _settings = new();
    private CancellationTokenSource _skinCts;
    private string _skinKey = "__init__";
    private string _capeKey = "__init__";
    private string _capeSignature = "";
    private string _capePreviewKey = "__init__";
    private bool _capeLoaded;
    private bool _bindingCape;
    private bool _capeBusy;
    private int _statsGeneration;
    private string _statsUser = "";
    private bool _statsLoaded;
    private bool _statsLoading;
    private DateTime _statsRefreshUtc = DateTime.MinValue;
    private BitmapSource _skinBackBase;
    private BitmapSource _capeTexture;

    private static readonly Dictionary<string, string> CapeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Migrator"] = "迁移者披风",
        ["MineCon 2011"] = "MineCon 2011 披风",
        ["MineCon 2012"] = "MineCon 2012 披风",
        ["MineCon 2013"] = "MineCon 2013 披风",
        ["MineCon 2015"] = "MineCon 2015 披风",
        ["MineCon 2016"] = "MineCon 2016 披风",
        ["Realms"] = "Realms 披风",
        ["Mojang"] = "Mojang 披风",
        ["Crowdin"] = "Crowdin 译者披风",
        ["Translator"] = "译者披风",
        ["Turtle"] = "海龟披风",
        ["Optifine"] = "OptiFine 披风",
        ["Cherry Blossom"] = "樱花披风",
        ["Vanilla"] = "原版披风",
        ["Menace"] = "入侵披风",
        ["Purple Heart"] = "紫色心形披风",
        ["Home"] = "家园披风",
        ["Pan"] = "薄煎饼披风",
        ["Minecraft Experience"] = "Minecraft 体验披风",
        ["Common"] = "普通披风",
        ["Builder"] = "建造者披风",
        ["15th Anniversary"] = "15 周年纪念披风",
        ["Follower's"] = "追随者披风",
        ["Founder's"] = "创始人披风",
        ["Birthday"] = "生日披风",
        ["Chinese New Year"] = "春节披风",
        ["Aurora"] = "极光披风",
        ["Copper"] = "铜披风",
        ["Yearn"] = "渴望披风",
        ["Zombie Horse"] = "僵尸马披风",
        ["MCC 15th Year"] = "MCC 15 周年披风",
        ["Mojang Office"] = "Mojang 办公室披风",
        ["Mojang Studios"] = "Mojang Studios 披风",
        ["Twisted"] = "扭曲披风",
        ["Hero"] = "英雄披风",
        ["Moonlight Trail"] = "月光小径披风",
        ["Crafter"] = "工匠披风",
        ["Twitch"] = "Twitch 披风",
        ["Minecon"] = "MineCon 披风",
        ["Cape"] = "经典披风"
    };

    public sealed class CapeOption
    {
        public string Id { get; init; } = "";
        public string DisplayName { get; init; } = "";
    }

    private static string CapeDisplayName(string name)
    {
        var key = (name ?? "").Trim();
        if (string.IsNullOrEmpty(key)) return "披风";
        foreach (var suffix in new[] { " Cape", " cape" })
        {
            if (key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                key = key[..^suffix.Length].Trim();
                break;
            }
        }
        if (CapeNames.TryGetValue(key, out var translated)) return translated;
        return $"披风 · {key}";
    }

    public ProfileView() => InitializeComponent();

    /// <summary>Microsoft 账户登录/切换后通知主窗口重建账号卡与当前页。</summary>
    public event Action AuthChanged;

    public void Bind(LauncherConfig cfg, ServerStatus status, LauncherSettings settings)
    {
        _settings = settings;
        var auth = MicrosoftAuthService.LoadSaved();
        var signedIn = auth != null && !string.IsNullOrWhiteSpace(auth.Name);
        var name = signedIn ? auth.Name : "未登录";

        ProfileName.Text = name;
        AvatarText.Text = signedIn ? name[..1].ToUpperInvariant() : "?";
        AccountTypeValue.Text = "Microsoft 正版";
        AccountTypeValue.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        ProfileStatusDot.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        LoginButton.Content = signedIn ? "切换账号" : "登录 Microsoft";
        LoginButton.Style = (Style)FindResource(signedIn ? "BtnPlain" : "BtnGhost");
        LoginButton.Foreground = (Brush)FindResource(signedIn ? "Text3" : "Primary");

        if (!signedIn)
        {
            _statsGeneration++;
            _statsUser = "";
            _statsLoaded = false;
            _statsLoading = false;
            _statsRefreshUtc = DateTime.MinValue;
            ShowStatsSignedOut();
            ApiStateDot.Fill = (Brush)FindResource("Orange");
            ApiStateDot.ToolTip = "登录后同步个人统计";
        }
        else
        {
            var userChanged = name != _statsUser;
            if (userChanged)
            {
                _statsGeneration++;
                _statsUser = name;
                _statsLoaded = false;
                _statsLoading = false;
                _statsRefreshUtc = DateTime.MinValue;
            }

            // 首次加载或账号切换时显示占位；同一账号的周期刷新保留旧数字，
            // 不要让每 20 秒一次的状态轮询把“34 分钟”闪成“读取中”。
            if (!_statsLoaded && !_statsLoading && _statsRefreshUtc == DateTime.MinValue)
            {
                ShowStatsLoading();
                ApiStateDot.Fill = (Brush)FindResource("Orange");
                ApiStateDot.ToolTip = "正在读取个人统计";
            }

            var statsDue = !_statsLoading &&
                           DateTime.UtcNow - _statsRefreshUtc >= TimeSpan.FromSeconds(60);
            if (statsDue)
            {
                _statsLoading = true;
                _statsRefreshUtc = DateTime.UtcNow;
                _statsGeneration++;
                if (!_statsLoaded) ShowStatsLoading();
                _ = ApplyPlayerStatsAsync(name, _statsGeneration);
            }
        }

        _ = ApplySkinAsync(signedIn ? auth : null, name);
        _ = ApplyCapeAsync(signedIn ? auth : null);
    }

    private void ShowStatsLoading()
    {
        PtBig.Inlines.Clear();
        PtBig.Inlines.Add(new Run("—") { FontSize = 30, FontWeight = System.Windows.FontWeights.SemiBold,
            Foreground = (Brush)FindResource("Text3") });
        PtBig.Inlines.Add(new Run(" 读取中") { FontSize = 12.5, Foreground = (Brush)FindResource("Text3") });
    }

    private void ShowStatsSignedOut()
    {
        PtBig.Inlines.Clear();
        PtBig.Inlines.Add(new Run("—") { FontSize = 30, FontWeight = System.Windows.FontWeights.SemiBold,
            Foreground = (Brush)FindResource("Text3") });
        PtBig.Inlines.Add(new Run(" 未登录") { FontSize = 12.5, Foreground = (Brush)FindResource("Text3") });
        TodayValue.Text = "—";
        WeekValue.Text = "—";
        FirstJoinValue.Text = "—";
    }

    private void ShowStatsNoData()
    {
        PtBig.Inlines.Clear();
        PtBig.Inlines.Add(new Run("—") { FontSize = 30, FontWeight = System.Windows.FontWeights.SemiBold,
            Foreground = (Brush)FindResource("Text3") });
        PtBig.Inlines.Add(new Run(" 暂无数据") { FontSize = 12.5, Foreground = (Brush)FindResource("Text3") });
        TodayValue.Text = "暂无";
        WeekValue.Text = "暂无";
        FirstJoinValue.Text = "暂无";
    }

    /// <summary>取这名玩家在服务器上的真实时长：总计/今日/本周/首次进服。</summary>
    private async Task ApplyPlayerStatsAsync(string name, int generation)
    {
        PlayerStats stats;
        try
        {
            stats = await _api.GetPlayerStatsAsync(name);
        }
        catch
        {
            if (generation != _statsGeneration) return;
            _statsLoading = false;
            ApiStateDot.Fill = (Brush)FindResource("Orange");
            ApiStateDot.ToolTip = "个人统计接口暂不可用";
            if (!_statsLoaded) ShowStatsNoData();
            return;
        }
        // 账号快速切换时，旧请求返回后不能覆盖新账号的数据。
        if (generation != _statsGeneration) return;
        _statsLoading = false;
        if (!stats.Found)
        {
            _statsLoaded = false;
            ShowStatsNoData();
            ApiStateDot.Fill = (Brush)FindResource("Orange");
            ApiStateDot.ToolTip = "暂无个人记录";
            return;
        }

        var total = stats.PlaytimeSeconds;
        PtBig.Inlines.Clear();
        var h = total / 3600;
        var m = (total % 3600) / 60;
        if (h > 0)
        {
            PtBig.Inlines.Add(new Run(h.ToString()) { FontSize = 30, FontWeight = System.Windows.FontWeights.SemiBold });
            PtBig.Inlines.Add(new Run(" 小时 ") { FontSize = 12.5, Foreground = (Brush)FindResource("Text3") });
        }
        PtBig.Inlines.Add(new Run(m.ToString()) { FontSize = 30, FontWeight = System.Windows.FontWeights.SemiBold });
        PtBig.Inlines.Add(new Run(" 分钟") { FontSize = 12.5, Foreground = (Brush)FindResource("Text3") });

        TodayValue.Text = ShortDuration(stats.TodaySeconds);
        WeekValue.Text = ShortDuration(stats.WeekSeconds);
        FirstJoinValue.Text = stats.FirstPlayed is DateTime first
            ? first.ToString("yyyy-MM-dd")
            : "暂无";
        ApiStateDot.Fill = (Brush)FindResource("StatusDot");
        ApiStateDot.ToolTip = "已同步个人统计";
        _statsLoaded = true;
    }

    private static string ShortDuration(long seconds)
    {
        if (seconds <= 0) return "0 分钟";
        if (seconds < 3600) return $"{Math.Max(1, seconds / 60)} 分钟";
        var h = seconds / 3600;
        var m = (seconds % 3600) / 60;
        return m > 0 ? $"{h} 小时 {m} 分" : $"{h} 小时";
    }

    private async Task ApplySkinAsync(MicrosoftAuthService.AuthSession auth, string name)
    {
        var key = auth == null ? "" : auth.Uuid + "|" + auth.SkinUrl;
        if (key == _skinKey) return;

        _skinKey = key;
        _skinCts?.Cancel();
        var cts = new CancellationTokenSource();
        _skinCts = cts;

        ResetSkin(name);
        if (auth == null)
        {
            ShowSkinHint("登录 Microsoft 后可预览皮肤与披风");
            return;
        }
        if (string.IsNullOrWhiteSpace(auth.SkinUrl) || string.IsNullOrWhiteSpace(auth.Uuid))
        {
            ShowSkinHint("该账户没有可用皮肤");
            return;
        }

        ShowSkinPreview();
        var set = await SkinService.LoadAsync(auth.SkinUrl, auth.Uuid);
        if (cts.IsCancellationRequested || _skinKey != key) return;
        if (set == null)
        {
            ShowSkinHint("皮肤数据暂时无法获取");
            _skinKey = "";
            return;
        }

        ShowSkinPreview();
        AvatarImage.Source = set.Avatar;
        AvatarImage.Visibility = Visibility.Visible;
        AvatarText.Visibility = Visibility.Collapsed;
        SkinFrontImage.Source = set.Front;
        SkinFrontImage.Visibility = Visibility.Visible;
        SkinFrontPlaceholder.Visibility = Visibility.Collapsed;
        _skinBackBase = set.Back;
        UpdateSkinBack();
    }

    private void UpdateSkinBack()
    {
        if (_skinBackBase == null)
        {
            SkinBackImage.Source = null;
            SkinBackImage.Visibility = Visibility.Collapsed;
            SkinBackPlaceholder.Visibility = Visibility.Visible;
            return;
        }

        SkinBackImage.Source = _capeTexture == null
            ? _skinBackBase
            : SkinService.WearCape(_skinBackBase, _capeTexture);
        SkinBackImage.Visibility = Visibility.Visible;
        SkinBackPlaceholder.Visibility = Visibility.Collapsed;
    }

    private void ShowSkinHint(string text)
    {
        SkinHint.Text = text;
        SkinHint.Visibility = Visibility.Visible;
        SkinPreview.Visibility = Visibility.Collapsed;
    }

    private void ShowSkinPreview()
    {
        SkinHint.Visibility = Visibility.Collapsed;
        SkinPreview.Visibility = Visibility.Visible;
    }

    private void ResetSkin(string name)
    {
        AvatarImage.Source = null;
        AvatarImage.Visibility = Visibility.Collapsed;
        AvatarText.Text = string.IsNullOrEmpty(name) || name == "未登录" ? "?" : name[..1].ToUpperInvariant();
        AvatarText.Visibility = Visibility.Visible;
        _skinBackBase = null;
        SkinFrontImage.Source = null;
        SkinFrontImage.Visibility = Visibility.Collapsed;
        SkinFrontPlaceholder.Visibility = Visibility.Visible;
        SkinBackImage.Source = null;
        SkinBackImage.Visibility = Visibility.Collapsed;
        SkinBackPlaceholder.Visibility = Visibility.Visible;
    }

    private async Task ApplyCapeAsync(MicrosoftAuthService.AuthSession auth)
    {
        var key = MicrosoftAuthService.AccountKey(auth);
        if (key != _capeKey)
        {
            _capeKey = key;
            _capeSignature = "";
            _capeLoaded = false;
            _bindingCape = true;
            CapeCombo.ItemsSource = null;
            CapeCombo.IsEnabled = false;
            CapePreview.Source = null;
            CapePreviewBox.Visibility = Visibility.Collapsed;
            _capeTexture = null;
            UpdateSkinBack();
            _bindingCape = false;
        }

        if (auth == null)
        {
            CapePanel.Visibility = Visibility.Collapsed;
            return;
        }
        CapePanel.Visibility = Visibility.Visible;
        if (auth.Capes.Count > 0)
        {
            // 状态轮询每 20 秒会重绑一次；只有披风列表或当前披风变了才重建下拉，
            // 否则会把玩家正在看的选项重置回 active。
            var signature = auth.Uuid + "|" + string.Join(",",
                auth.Capes.Select(c => c.Id + ":" + (c.Active ? "1" : "0")));
            if (!_capeLoaded || signature != _capeSignature)
            {
                _capeLoaded = true;
                _capeSignature = signature;
                PopulateCape(auth);
            }
            return;
        }
        if (_capeLoaded) return;

        MicrosoftAuthService.AuthSession updated;
        try
        {
            updated = await MicrosoftAuthService.RefreshProfileAsync(auth);
        }
        catch
        {
            if (_capeKey != key) return;
            // 这次没拿到披风列表，不能把 _capeLoaded 永久置 true；
            // 下一次状态轮询/切页还要有机会重试。
            _capeLoaded = false;
            CapeCombo.IsEnabled = false;
            CapeCombo.ToolTip = "披风列表暂时无法获取";
            return;
        }

        if (updated == null || _capeKey != key) return;
        _capeLoaded = true;
        PopulateCape(updated);
    }

    private void PopulateCape(MicrosoftAuthService.AuthSession auth)
    {
        _bindingCape = true;
        var items = new List<CapeOption>
        {
            new() { Id = "", DisplayName = "不显示披风" }
        };
        items.AddRange(auth.Capes.Select(cape => new CapeOption
        {
            Id = cape.Id,
            DisplayName = CapeDisplayName(cape.Name)
        }));
        CapeCombo.DisplayMemberPath = null;
        CapeCombo.SelectedValuePath = "Id";
        CapeCombo.ItemsSource = items;
        var active = auth.Capes.FirstOrDefault(c => c.Active);
        CapeCombo.SelectedValue = active?.Id ?? "";
        CapeCombo.IsEnabled = auth.Capes.Count > 0;
        CapeCombo.ToolTip = auth.Capes.Count == 0
            ? "该账户没有可用披风"
            : "切换后同步到 Minecraft 账户，进入游戏生效";
        _bindingCape = false;

        _ = LoadCapePreviewAsync(active, auth.Uuid, auth.Uuid + "|" + (active?.Url ?? ""));
    }

    /// <summary>披风贴图整张是 64×32，小预览只取背面那一块（12,1 起 10×16）。</summary>
    private static ImageSource CropCapeBack(BitmapSource cape)
    {
        if (cape == null || cape.PixelWidth < 22 || cape.PixelHeight < 17) return cape;
        try
        {
            return new CroppedBitmap(cape, new Int32Rect(12, 1, 10, 16));
        }
        catch
        {
            return cape;
        }
    }

    private async Task LoadCapePreviewAsync(MicrosoftAuthService.CapeInfo cape, string uuid, string key)
    {
        _capePreviewKey = key;
        if (cape == null || string.IsNullOrWhiteSpace(cape.Url))
        {
            CapePreview.Source = null;
            CapePreviewBox.Visibility = Visibility.Collapsed;
            _capeTexture = null;
            UpdateSkinBack();
            return;
        }

        var image = await SkinService.LoadCapeAsync(cape.Url, uuid);
        if (_capePreviewKey != key) return;
        if (image == null)
        {
            _capeTexture = null;
            UpdateSkinBack();
            return;
        }
        CapePreview.Source = CropCapeBack(image);
        CapePreviewBox.Visibility = Visibility.Visible;
        _capeTexture = image;
        UpdateSkinBack();
    }

    private async void CapeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_bindingCape || _capeBusy) return;
        var auth = MicrosoftAuthService.LoadSaved();
        if (auth == null || !auth.Capes.Any()) return;

        var selectedId = CapeCombo.SelectedValue as string ?? "";
        var currentId = auth.Capes.FirstOrDefault(c => c.Active)?.Id ?? "";
        if (selectedId == currentId) return;

        var key = MicrosoftAuthService.AccountKey(auth);
        _capeBusy = true;
        CapeCombo.IsEnabled = false;
        try
        {
            var updated = await MicrosoftAuthService.SetCapeAsync(auth, selectedId);
            if (updated == null || _capeKey != key) return;
            PopulateCape(updated);
            var name = updated.Capes.FirstOrDefault(c => c.Active)?.Name;
            NotifyCenter.Show(string.IsNullOrWhiteSpace(name) ? "已隐藏披风" : $"已切换披风：{CapeDisplayName(name)}");
        }
        catch (Exception ex)
        {
            if (_capeKey != key) return;
            PopulateCape(MicrosoftAuthService.LoadSaved() ?? auth);
            UiDialog.Warn(Window.GetWindow(this), "披风切换失败", ex.Message);
        }
        finally
        {
            _capeBusy = false;
            if (_capeKey == key) CapeCombo.IsEnabled = CapeCombo.Items.Count > 1;
        }
    }

    private void Login_Click(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var session = MicrosoftLoginWindow.Login(owner);
        if (session == null) return;

        var settings = SettingsStore.Load();
        settings.AccountType = "msa";
        settings.AccountName = session.Name;
        settings.AccountUuid = session.Uuid;
        settings.AccountXuid = session.Xuid;
        SettingsStore.Save(settings);

        NotifyCenter.Show($"已登录 Microsoft 账户：{session.Name}");
        AuthChanged?.Invoke();
    }
}
