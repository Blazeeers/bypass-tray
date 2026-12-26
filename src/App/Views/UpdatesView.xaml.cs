using System.Windows;
using BypassTray.App.ViewModels;

namespace BypassTray.App.Views;

/// <summary>Экран «Обновления» (вынесен из MainWindow.xaml, этап 2б). DataContext — Screen из ContentControl.</summary>
public partial class UpdatesView
{
    public UpdatesView()
    {
        InitializeComponent();
    }

    /// <summary>Выбор каталогов kit_dir и candidate_dir (два диалога выбора каталога).</summary>
    private void OnSelectKitDirsClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not MainWindow { DataContext: MainViewModel vm })
            return;
        var kitDialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Каталог комплекта ядра (kit_dir)",
        };
        if (kitDialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        var candidateDialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Каталог кандидата (candidate_dir)",
        };
        if (candidateDialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        vm.SetKitDirs(kitDialog.FolderName, candidateDialog.FolderName);
    }
}