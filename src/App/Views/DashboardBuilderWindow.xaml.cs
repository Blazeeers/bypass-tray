using System.ComponentModel;
using System.Windows;
using BypassTray.App.ViewModels;
using MessageBox = System.Windows.MessageBox;

namespace BypassTray.App.Views;

public partial class DashboardBuilderWindow : Window
{
    public DashboardBuilderWindow()
    {
        InitializeComponent();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Закрытие при правках требует выбора: сохранить / отбросить / вернуться.
        // «Готово»/«Отмена» подтверждают закрытие сами (ClosingConfirmed) — повторного вопроса нет.
        if (DataContext is DashboardBuilderViewModel { IsDirty: true } builder && !builder.ClosingConfirmed)
        {
            var answer = MessageBox.Show(
                "Есть несохранённые изменения главной.\n\n"
                + "«Да» — сохранить и закрыть, «Нет» — отбросить, «Отмена» — вернуться в редактор.",
                "Bypass Tray — закрыть редактор", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Cancel)
            {
                e.Cancel = true;
                return;
            }
            if (answer == MessageBoxResult.Yes)
                builder.Done();
            else
                builder.Cancel();
            // «Готово» с ошибкой записи закрытие не подтверждает — окно остаётся открытым.
            if (!builder.ClosingConfirmed)
                e.Cancel = true;
            return; // CloseRequested → Close() повторным проходом (ClosingConfirmed уже true)
        }
        base.OnClosing(e);
    }
}