using System.Windows;

namespace Obhody.Desktop;

/// <summary>Модальное подтверждение опасного действия (фаза 04: подтверждение).</summary>
public partial class ConfirmDialog : Window
{
    public bool Confirmed { get; private set; }

    public ConfirmDialog(string message)
    {
        InitializeComponent();
        MessageText.Text = message;
    }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        Confirmed = true;
        Close();
    }

    public static bool Ask(Window owner, string message)
    {
        var dialog = new ConfirmDialog(message) { Owner = owner };
        dialog.ShowDialog();
        return dialog.Confirmed;
    }
}