using System.Windows;
using BypassTray.App.ViewModels;

namespace BypassTray.App.Views;

/// <summary>Экран «Сеанс» (вынесен из MainWindow.xaml, этап 2а). DataContext — Screen из ContentControl.</summary>
public partial class SessionView
{
    public SessionView()
    {
        InitializeComponent();
    }

    /// <summary>Экспорт обезличенного снимка: выбор файла (JSON/MD) в ViewModel.</summary>
    private void OnExportSnapshotClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
            return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Экспорт обезличенного снимка графа",
            Filter = "JSON|*.json|Markdown|*.md",
            FileName = "graph-snapshot",
            DefaultExt = ".json",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            vm.ExportSnapshotCommand.Execute(dialog.FileName);
    }
}
