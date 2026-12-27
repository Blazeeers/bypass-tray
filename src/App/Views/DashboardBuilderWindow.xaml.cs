using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using BypassTray.App.ViewModels;
using MessageBox = System.Windows.MessageBox;
using Button = System.Windows.Controls.Button;
using DataObject = System.Windows.DataObject;
using DragDropEffects = System.Windows.DragDropEffects;
using DragEventArgs = System.Windows.DragEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;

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

    // --- P2-8: перетаскивание выбранных действий в списке «Панель действий» ---

    private const string ActionDragFormat = "BypassTrayBuilderActionId";

    private Point _dragStart;
    private string? _dragActionId;

    private void SelectedActions_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(null);
        _dragActionId = null;
        // Нажатие на кнопку — клик (↑/↓/×), не начало перетаскивания.
        if (AncestorOfType<Button>(e.OriginalSource as DependencyObject) is not null)
            return;
        _dragActionId = RowFrom(e.OriginalSource)?.Id;
    }

    private void SelectedActions_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragActionId is null || e.LeftButton != MouseButtonState.Pressed)
            return;
        var position = e.GetPosition(null);
        if (Math.Abs(position.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(position.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        var id = _dragActionId;
        _dragActionId = null; // перетаскивание начинается один раз на нажатие
        DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(ActionDragFormat, id), DragDropEffects.Move);
    }

    private void SelectedActions_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(ActionDragFormat) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void SelectedActions_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(ActionDragFormat))
            return;
        e.Handled = true;
        if (sender is not FrameworkElement list || list.DataContext is not DashboardBuilderViewModel builder
                || builder.SelectedItem is not { } selected)
            return;
        if (e.Data.GetData(ActionDragFormat) is not string id || string.IsNullOrEmpty(id))
            return;
        var rows = selected.SelectedActions;
        var row = RowFrom(e.OriginalSource);
        // Бросок на строку — на её позицию; на пустое место — в конец списка.
        var targetIndex = rows.Count;
        if (row is not null)
        {
            for (var i = 0; i < rows.Count; i++)
            {
                if (rows[i].Id == row.Id)
                {
                    targetIndex = i;
                    break;
                }
            }
        }
        builder.DropAction(selected.InstanceId, id, targetIndex);
    }

    private static BuilderActionRow? RowFrom(object? source)
    {
        var current = source as DependencyObject;
        while (current is not null)
        {
            if (current is FrameworkElement { DataContext: BuilderActionRow row })
                return row;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private static T? AncestorOfType<T>(DependencyObject? source) where T : DependencyObject
    {
        var current = source;
        while (current is not null)
        {
            if (current is T match)
                return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}