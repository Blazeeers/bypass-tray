namespace BypassTray.Application.SingleInstance;

/// <summary>
/// Цикл ожидания сигнала активации от второго экземпляра. Таймаут ожидания цикл не завершает:
/// он живёт до отмены токена. Если дескриптор disposed в гонке с OnExit, цикл тихо завершается.
/// </summary>
public static class ActivationLoop
{
    public static void Run(EventWaitHandle activationEvent, CancellationToken token, Action onSignal, int timeoutMs = 500)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (activationEvent.WaitOne(timeoutMs))
                    onSignal();
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }
    }
}