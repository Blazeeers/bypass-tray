using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using BypassTray.App.ViewModels;
using MessageBox = System.Windows.MessageBox;

namespace BypassTray.App.Views;

public partial class DashboardBuilderWindow : Window
{
    private readonly DashboardBuilderCloseGate _gate = new();

    public DashboardBuilderWindow()
    {
        InitializeComponent();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Закрытие при правках требует выбора: сохранить / отбросить / вернуться. Решение — gate;
        // текущее закрытие отменяется всегда, а Done/Cancel и последующий Close выполняются после
        // выхода из обработчика (Dispatcher) — вложенного закрытия внутри OnClosing нет (P2-7).
        if (DataContext is DashboardBuilderViewModel builder)
        {
            BuilderCloseAnswer? answer = _gate.ShouldPrompt(builder.IsDirty, builder.ClosingConfirmed) ? Ask() : null;
            var decision = _gate.Decide(builder.IsDirty, builder.ClosingConfirmed, answer);
            if (decision.CancelCurrentClose)
            {
                e.Cancel = true;
                if (decision.PendingAction != BuilderCloseAction.None)
                    ScheduleAction(decision, builder);
                return;
            }
        }
        base.OnClosing(e);
    }

    private static BuilderCloseAnswer Ask() =>
        MessageBox.Show(
            "Есть несохранённые изменения главной.\n\n"
            + "«Да» — сохранить и закрыть, «Нет» — отбросить, «Отмена» — вернуться в редактор.",
            "Bypass Tray — закрыть редактор", MessageBoxButton.YesNoCancel, MessageBoxImage.Question) switch
        {
            MessageBoxResult.Yes => BuilderCloseAnswer.Yes,
            MessageBoxResult.No => BuilderCloseAnswer.No,
            _ => BuilderCloseAnswer.Cancel,
        };

    private void ScheduleAction(BuilderCloseDecision decision, DashboardBuilderViewModel builder) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            _gate.Reset();
            if (decision.PendingAction == BuilderCloseAction.Done)
                builder.Done();
            else
                builder.Cancel();
            // «Готово» с ошибкой записи закрытие не подтверждает — окно остаётся открытым с текстом ошибки.
            if (builder.ClosingConfirmed)
                Close();
        }));
}