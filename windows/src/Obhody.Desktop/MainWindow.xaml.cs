using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using Obhody.Desktop.ViewModels;

namespace Obhody.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;

        viewModel.PropertyChanged += OnViewModelChanged;
        GraphHost.NodeActivated += nodeId => _viewModel.SelectedNodeId = nodeId;
        SyncBanners();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.DeferredCaption)
            or nameof(MainViewModel.ErrorMessage)
            or nameof(MainViewModel.ShowListInsteadOfGraph))
        {
            SyncBanners();
        }
    }

    private void SyncBanners()
    {
        DeferredBanner.Visibility = string.IsNullOrEmpty(_viewModel.DeferredCaption)
            ? Visibility.Collapsed
            : Visibility.Visible;
        ErrorBanner.Visibility = string.IsNullOrEmpty(_viewModel.ErrorMessage)
            ? Visibility.Collapsed
            : Visibility.Visible;
        GraphHost.Visibility = _viewModel.ShowListInsteadOfGraph ? Visibility.Collapsed : Visibility.Visible;
        NodeList.Visibility = _viewModel.ShowListInsteadOfGraph ? Visibility.Visible : Visibility.Collapsed;
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        // Esc закрывает верхний слой: сначала ошибку, затем отложенный баннер.
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            if (!string.IsNullOrEmpty(_viewModel.ErrorMessage))
            {
                _viewModel.DismissErrorCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (!string.IsNullOrEmpty(_viewModel.DeferredCaption))
            {
                _viewModel.KeepDeferredCommand.Execute(null);
                e.Handled = true;
            }
        }

        base.OnPreviewKeyDown(e);
    }
}