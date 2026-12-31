using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using FhmMac.ViewModels;
namespace FhmMac.Views;
public partial class AppealView : UserControl
{
    public AppealView() => AvaloniaXamlLoader.Load(this);
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { (DataContext as AppealPageViewModel)?.Suspend(); base.OnDetachedFromVisualTree(e); }
}
