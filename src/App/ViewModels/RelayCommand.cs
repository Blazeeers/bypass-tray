using System.Windows.Input;

namespace BypassTray.App.ViewModels;

public sealed class RelayCommand : ICommand
{
    private readonly Action _execute;
    private readonly Func<bool>? _canExecute;
    private EventHandler? _canExecuteChanged;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    // Команда подписана на CommandManager.RequerySuggested — WPF перезапрашивает CanExecute при смене фокуса и вводе;
    // команды с общими гейтами (IsConnected/IsBusy) переоцениваются даже без явного RaiseCanExecuteChanged.
    // Локальное событие сохранено: RaiseCanExecuteChanged работает синхронно и только для этой команды.
    public event EventHandler? CanExecuteChanged
    {
        add
        {
            _canExecuteChanged += value;
            CommandManager.RequerySuggested += value;
        }
        remove
        {
            _canExecuteChanged -= value;
            CommandManager.RequerySuggested -= value;
        }
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke() ?? true;

    public void Execute(object? parameter)
    {
        try
        {
            _execute();
        }
        catch (Exception ex)
        {
            // Синхронная часть команды не роняет приложение: ошибка уходит в «Последняя ошибка».
            UnhandledErrorGuard.Report(ex);
        }
    }

    public void RaiseCanExecuteChanged() => _canExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class RelayCommandParam<T> : ICommand
{
    private readonly Action<T> _execute;
    private readonly Func<T, bool>? _canExecute;
    private EventHandler? _canExecuteChanged;

    public RelayCommandParam(Action<T> execute, Func<T, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    // См. комментарий у RelayCommand.CanExecuteChanged: та же страховка через CommandManager.RequerySuggested.
    public event EventHandler? CanExecuteChanged
    {
        add
        {
            _canExecuteChanged += value;
            CommandManager.RequerySuggested += value;
        }
        remove
        {
            _canExecuteChanged -= value;
            CommandManager.RequerySuggested -= value;
        }
    }

    public bool CanExecute(object? parameter) =>
        parameter is T && (_canExecute?.Invoke((T)parameter!) ?? true);

    public void Execute(object? parameter)
    {
        if (parameter is T typed)
        {
            try
            {
                _execute(typed);
            }
            catch (Exception ex)
            {
                UnhandledErrorGuard.Report(ex);
            }
        }
    }

    public void RaiseCanExecuteChanged() => _canExecuteChanged?.Invoke(this, EventArgs.Empty);
}