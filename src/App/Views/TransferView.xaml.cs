using System.Windows;
using System.Windows.Controls;
using BypassTray.App.ViewModels;

namespace BypassTray.App.Views;

/// <summary>Экран «Перенос» (вынесен из MainWindow.xaml, этап 2б). DataContext — Screen из ContentControl.</summary>
public partial class TransferView
{
    public TransferView()
    {
        InitializeComponent();
    }

    /// <summary>Резервная копия перед переносом: диалог сохранения файла (transfer.export).</summary>
    private void OnExportBackupClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not MainWindow { DataContext: MainViewModel vm })
            return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Резервная копия переносимых полей (JSON)",
            Filter = "JSON-файл переноса|*.json|Все файлы|*.*",
            FileName = "transfer-backup",
            DefaultExt = ".json",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            vm.ExportBackupCommand.Execute(dialog.FileName);
    }

    /// <summary>Анализ файла переноса (transfer.analyze).</summary>
    private void OnAnalyzeTransferClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not MainWindow { DataContext: MainViewModel vm })
            return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Файл переноса (формат версии 1)",
            Filter = "JSON-файл переноса|*.json|Все файлы|*.*",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            vm.AnalyzeTransferCommand.Execute(dialog.FileName);
    }

    /// <summary>Импорт файла переноса (transfer.import).</summary>
    private void OnImportTransferClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not MainWindow { DataContext: MainViewModel vm })
            return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Файл переноса (формат версии 1)",
            Filter = "JSON-файл переноса|*.json|Все файлы|*.*",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            vm.ImportTransferCommand.Execute(dialog.FileName);
    }

}