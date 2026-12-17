using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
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

        _viewModel.ConfirmPanicAsync += () => Task.FromResult(
            ConfirmDialog.Ask(this, "Аварийно отключить все соединения?"));
        viewModel.PropertyChanged += OnViewModelChanged;
        Loaded += (_, _) => SyncErrorBanner();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ErrorMessage))
        {
            SyncErrorBanner();
        }
    }

    private void SyncErrorBanner()
    {
        ErrorBanner.Visibility = string.IsNullOrEmpty(_viewModel.ErrorMessage)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        // Модификаторы: Ctrl+K — палитра команд, Ctrl+, — настройки.
        if (e.Key == Key.K && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            _viewModel.OpenPaletteCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.OemComma && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            _viewModel.SelectedPage = PageId.Settings;
            e.Handled = true;
            return;
        }

        // Esc закрывает верхний слой: палитра, затем ошибка.
        if (e.Key == Key.Escape)
        {
            if (_viewModel.IsPaletteOpen)
            {
                _viewModel.IsPaletteOpen = false;
                e.Handled = true;
                return;
            }

            if (!string.IsNullOrEmpty(_viewModel.ErrorMessage))
            {
                _viewModel.DismissErrorCommand.Execute(null);
                e.Handled = true;
                return;
            }
        }

        base.OnPreviewKeyDown(e);
    }
}