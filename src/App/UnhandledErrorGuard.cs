using BypassTray.Diagnostics.Masking;

namespace BypassTray.App;

/// <summary>
/// Единая точка необработанных ошибок UI (Dispatcher, AppDomain, TaskScheduler, RelayCommand):
/// сообщение маскируется через ErrorMasker (без стека и токенов) и уходит в «Последняя ошибка»;
/// приложение продолжает работу.
/// </summary>
public static class UnhandledErrorGuard
{
    /// <summary>Получатель маскированного сообщения; задаётся в App.OnStartup.</summary>
    public static Action<string>? ErrorReported { get; set; }

    public static string Mask(Exception exception) => ErrorMasker.Mask(exception.Message);

    public static void Report(Exception exception)
    {
        try
        {
            ErrorReported?.Invoke(Mask(exception));
        }
        catch
        {
            // Получатель ошибки не должен ронять приложение: пропуск отчёта намеренный,
            // иначе обработчик необработанных ошибок сам стал бы источником падения.
        }
    }
}