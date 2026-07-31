using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AxelCleaner.ViewModels;

namespace AxelCleaner.Views;

public partial class MainWindow : Window
{
    public MainWindow() => InitializeComponent();

    private MainViewModel Vm => (MainViewModel)DataContext;

    private void OnNav(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { CommandParameter: string raw }) return;
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
            Vm.SelectedPage = index;
    }

    private void OnTitleBarDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { ToggleMaximize(); return; }
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        Vm.Shutdown();
        base.OnClosed(e);
        Application.Current.Shutdown();
    }
}
