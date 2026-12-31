using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using FhmLinux.ViewModels;
namespace FhmLinux.Views;
public partial class AppealView : UserControl
{
    public AppealView() => AvaloniaXamlLoader.Load(this);
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { (DataContext as AppealPageViewModel)?.Suspend(); base.OnDetachedFromVisualTree(e); }
}
