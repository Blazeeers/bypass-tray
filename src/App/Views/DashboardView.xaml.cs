using System.Windows;
using System.Windows.Media;
using BypassTray.App.ViewModels;

namespace BypassTray.App.Views;

/// <summary>
/// Экран «Главная» (вынесен из MainWindow.xaml, этап 2а; макет этапа 3).
/// DataContext — Screen из ContentControl; состояние — MainViewModel окна.
/// Esc-закрытие панели подробностей возвращает фокус корню главной (GraphDetailsClosed).
/// </summary>
public partial class DashboardView
{
    private MainViewModel? _vm;

    public DashboardView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _vm = FindWindowViewModel();
        if (_vm is not null)
            _vm.GraphDetailsClosed += OnGraphDetailsClosed;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.GraphDetailsClosed -= OnGraphDetailsClosed;
            _vm = null;
        }
    }

    /// <summary>Esc-закрытие панели подробностей: фокус — корню главной.</summary>
    private void OnGraphDetailsClosed() => DashboardRoot.Focus();

    /// <summary>Экспорт снимка графа из меню главной: диалог файла → команда VM (обезличенный).</summary>
    private void OnExportSnapshotClick(object sender, RoutedEventArgs e)
    {
        if (FindWindowViewModel() is not MainViewModel vm)
            return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Экспорт снимка графа",
            Filter = "Markdown|*.md|JSON|*.json",
            FileName = "graph-snapshot",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            vm.ExportSnapshotCommand.Execute(dialog.FileName);
    }

    private MainViewModel? FindWindowViewModel()
    {
        DependencyObject? dep = this;
        while (dep is not null && dep is not Window)
            dep = VisualTreeHelper.GetParent(dep);
        return dep is Window { DataContext: MainViewModel vm } ? vm : null;
    }
}