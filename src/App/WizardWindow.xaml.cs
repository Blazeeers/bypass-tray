using System.Windows;
using Microsoft.Win32;
using BypassTray.App.ViewModels;

namespace BypassTray.App;

/// <summary>Тонкое окно мастера первого запуска: логика — WizardViewModel/OnboardingController.</summary>
public partial class WizardWindow : Window
{
    private WizardViewModel Vm => (WizardViewModel)DataContext;

    public WizardWindow()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            Vm.PickCoreExeRequested += OnPickCoreExe;
            Vm.ChangeDataDirRequested += OnChangeDataDir;
            Vm.PickComponentFileRequested += OnPickComponentFile;
        };
    }

    private void OnPickCoreExe()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Укажите bypass-manager.exe",
            Filter = "bypass-manager.exe|bypass-manager.exe|Исполняемые файлы|*.exe",
        };
        if (dialog.ShowDialog(this) == true)
            Vm.CoreExeText = dialog.FileName;
    }

    private void OnChangeDataDir()
    {
        var dialog = new OpenFolderDialog { Title = "Каталог данных (data-dir)" };
        if (dialog.ShowDialog(this) == true)
            Vm.DataDirText = dialog.FolderName;
    }

    private void OnPickComponentFile(string componentId)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Укажите файл компонента " + componentId,
            Filter = "Все файлы|*.*|Исполняемые файлы|*.exe",
        };
        if (dialog.ShowDialog(this) == true)
            _ = Vm.ComponentFilePickedAsync(componentId, dialog.FileName);
    }
}