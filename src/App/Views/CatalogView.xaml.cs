using System.Windows;
using System.Windows.Controls;
using BypassTray.App.ViewModels;

namespace BypassTray.App.Views;

/// <summary>Экран «Каталог» (вынесен из MainWindow.xaml, этап 2б). DataContext — Screen из ContentControl.</summary>
public partial class CatalogView
{
    public CatalogView()
    {
        InitializeComponent();
    }

    /// <summary>Выбор файла пакета service_catalog.import (путь передаётся в ViewModel).</summary>
    private void OnImportCatalogClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not MainWindow { DataContext: MainViewModel vm })
            return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Пакет каталога сервисов (JSON, ≤ 256 КиБ)",
            Filter = "JSON-пакет каталога|*.json|Все файлы|*.*",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            vm.ImportCatalogCommand.Execute(dialog.FileName);
    }
}