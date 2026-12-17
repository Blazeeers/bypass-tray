using System.Windows;
using System.Windows.Controls;
using Obhody.Application;
using Obhody.Desktop.ViewModels;

namespace Obhody.Desktop.Pages;

public partial class ComponentsPage : UserControl
{
    public ComponentsPage() => InitializeComponent();

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel { } viewModel)
        {
            _ = viewModel.LoadComponentsCommand.ExecuteAsync(null);
        }
    }
}