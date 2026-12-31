using System.Windows;
namespace FhmLauncher.Views;
public sealed class AppealWindow : Window
{
    public AppealWindow(bool autoLoad = true)
    {
        Title = "申诉页面预览"; Width = 850; Height = 700;
        SetResourceReference(BackgroundProperty, "CardBg");
        Content = new System.Windows.Controls.ScrollViewer { Content = new AppealView { AutoQuery = autoLoad }, Padding = new Thickness(30), VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto };
    }
}
