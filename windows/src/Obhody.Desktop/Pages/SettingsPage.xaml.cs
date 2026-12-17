using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Obhody.Desktop.ViewModels;

namespace Obhody.Desktop.Pages;

public partial class SettingsPage : UserControl
{
    public SettingsPage() => InitializeComponent();

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel { } viewModel)
        {
            _ = viewModel.LoadSettingsCommand.ExecuteAsync(null);
        }
    }

    private void OnThemeToggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton toggle || DataContext is not MainViewModel viewModel)
        {
            return;
        }

        viewModel.IsLightTheme = toggle.IsChecked == true;
        ThemeService.Apply(viewModel.IsLightTheme);
    }
}