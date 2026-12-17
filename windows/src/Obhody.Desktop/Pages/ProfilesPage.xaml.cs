using System.Windows;
using System.Windows.Controls;
using Obhody.Desktop.ViewModels;

namespace Obhody.Desktop.Pages;

public partial class ProfilesPage : UserControl
{
    public ProfilesPage() => InitializeComponent();

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel { } viewModel)
        {
            _ = viewModel.LoadProfilesCommand.ExecuteAsync(null);
        }
    }
}