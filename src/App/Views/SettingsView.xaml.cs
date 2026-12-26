using System.Windows;
using System.Windows.Controls;
using BypassTray.App.ViewModels;

namespace BypassTray.App.Views;

/// <summary>Экран «Настройки» (вынесен из MainWindow.xaml, этап 2б). DataContext — Screen из ContentControl.</summary>
public partial class SettingsView
{
    public SettingsView()
    {
        InitializeComponent();
    }

    /// <summary>Каталог ядра (data-dir): FolderBrowserDialog → vm.SetCoreDir.</summary>
    private void OnBrowseCoreDirClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not MainWindow { DataContext: MainViewModel vm })
            return;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Каталог ядра (data-dir)" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            vm.SetCoreDir(dialog.FolderName);
    }

    /// <summary>Тестовый каталог: FolderBrowserDialog → vm.SetTestDir.</summary>
    private void OnBrowseTestDirClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not MainWindow { DataContext: MainViewModel vm })
            return;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Тестовый каталог" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            vm.SetTestDir(dialog.FolderName);
    }

    /// <summary>Путь к bypass-manager.exe: OpenFileDialog → vm.SetCoreExePath.</summary>
    private void OnBrowseCoreExeClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not MainWindow { DataContext: MainViewModel vm })
            return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "bypass-manager.exe",
            Filter = "Исполняемый файл|*.exe|Все файлы|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            vm.SetCoreExePath(dialog.FileName);
    }

    /// <summary>Путь к bypass-updater.exe: OpenFileDialog → vm.SetUpdaterExePath.</summary>
    private void OnBrowseUpdaterExeClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not MainWindow { DataContext: MainViewModel vm })
            return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "bypass-updater.exe",
            Filter = "Исполняемый файл|*.exe|Все файлы|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            vm.SetUpdaterExePath(dialog.FileName);
    }
}