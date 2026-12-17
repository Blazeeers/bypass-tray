using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Obhody.Desktop.ViewModels;

namespace Obhody.Desktop.Pages;

public partial class OverviewPage : UserControl
{
    private MainViewModel? _viewModel;

    public OverviewPage()
    {
        InitializeComponent();
        Loaded += (_, _) => SyncBanners();
        DataContextChanged += (_, _) => AttachViewModel();
        GraphHost.NodeActivated += nodeId =>
        {
            if (_viewModel is not null)
            {
                _viewModel.SelectedNodeId = nodeId;
            }
        };
    }

    private void AttachViewModel()
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelChanged;
        }

        _viewModel = DataContext as MainViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelChanged;
        }

        SyncBanners();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.DeferredCaption) or nameof(MainViewModel.ShowListInsteadOfGraph))
        {
            SyncBanners();
        }
    }

    private void SyncBanners()
    {
        if (_viewModel is null)
        {
            return;
        }

        DeferredBanner.Visibility = string.IsNullOrEmpty(_viewModel.DeferredCaption)
            ? Visibility.Collapsed
            : Visibility.Visible;
        GraphHost.Visibility = _viewModel.ShowListInsteadOfGraph ? Visibility.Collapsed : Visibility.Visible;
        NodeList.Visibility = _viewModel.ShowListInsteadOfGraph ? Visibility.Visible : Visibility.Collapsed;
    }
}