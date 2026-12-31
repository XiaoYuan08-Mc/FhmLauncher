using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using FhmMac.ViewModels;

namespace FhmMac.Views;

public partial class MainWindow : Window
{
    public MainWindow() => AvaloniaXamlLoader.Load(this);

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
    }

    private void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (DataContext is MainViewModel { Dialog: { } dialog } && dialog.CanCloseWithEsc)
        {
            dialog.Close(0);
            e.Handled = true;
        }
    }
}
