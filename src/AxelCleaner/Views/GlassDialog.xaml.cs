using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace AxelCleaner.Views;

public partial class GlassDialog : Window
{
    private GlassDialog()
    {
        InitializeComponent();
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
    }

    /// <summary>Modal yes/no. Returns true only when the user explicitly confirms.</summary>
    public static bool Confirm(
        string title, string message, string? details = null,
        string confirmText = "Продолжить", bool danger = false)
        => Show(title, message, details, confirmText, danger, showCancel: true) == true;

    /// <summary>Modal acknowledgement.</summary>
    public static void Info(string title, string message, string? details = null)
        => Show(title, message, details, "Готово", danger: false, showCancel: false);

    public static void Error(string title, string message, string? details = null)
        => Show(title, message, details, "Понятно", danger: true, showCancel: false);

    private static bool? Show(
        string title, string message, string? details,
        string confirmText, bool danger, bool showCancel)
    {
        // Prefer the active window, but always fall back to the main window: an ownerless
        // modal has ShowInTaskbar=False and can end up behind other apps with no way back.
        var app = Application.Current;
        var owner = app?.Windows
            .OfType<Window>()
            .FirstOrDefault(w => w.IsActive && w is not GlassDialog)
            ?? (app?.MainWindow is { } main && main is not GlassDialog ? main : null)
            ?? app?.Windows
                .OfType<Window>()
                .FirstOrDefault(w => w.IsVisible && w is not GlassDialog);

        var dialog = new GlassDialog
        {
            Owner = owner,
            ShowInTaskbar = owner is null,
            Topmost = owner is null,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner
        };

        dialog.TitleText.Text = title;
        dialog.MessageText.Text = message;
        dialog.ConfirmButton.Content = confirmText;
        dialog.CancelButton.Visibility = showCancel ? Visibility.Visible : Visibility.Collapsed;

        if (string.IsNullOrWhiteSpace(details))
        {
            dialog.DetailsCard.Visibility = Visibility.Collapsed;
        }
        else
        {
            dialog.DetailsText.Text = details;
        }

        if (danger)
        {
            dialog.IconGlyph.Text = "";
            dialog.IconGlyph.Foreground = (Brush)dialog.FindResource("Danger");
            dialog.IconBadge.Background = (Brush)dialog.FindResource("DangerSoft");
            dialog.ConfirmButton.Style = (Style)dialog.FindResource("DangerButton");
        }

        return dialog.ShowDialog();
    }

    private void OnConfirm(object sender, RoutedEventArgs e) { DialogResult = true; Close(); }
    private void OnCancel(object sender, RoutedEventArgs e) { DialogResult = false; Close(); }
}
