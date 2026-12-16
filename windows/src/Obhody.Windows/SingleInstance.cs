using System.IO.Pipes;
using System.Text;

namespace Obhody.Windows;

/// <summary>
/// Один экземпляр на пользователя и сеанс. Вторая копия активирует окно
/// существующего экземпляра через локальный именованный канал.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private const string MutexName = "Local\\Obhody.Windows.SingleInstance";
    private const string PipeName = "Obhody.Activate";

    private readonly Mutex _mutex;
    private bool _isPrimary;

    public SingleInstance()
    {
        _mutex = new Mutex(true, MutexName, out _isPrimary);
    }

    public bool IsPrimary => _isPrimary;

    /// <summary>Сообщает существующему экземпляру активировать окно.</summary>
    public static void SignalActivate()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            pipe.Connect(1500);
            var payload = Encoding.UTF8.GetBytes("activate\n");
            pipe.Write(payload, 0, payload.Length);
            pipe.Flush();
        }
        catch (TimeoutException)
        {
            // Экземпляр не отвечает — запускаемся сами.
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Запускает прослушивание канала активации. Возвращает токен отмены.</summary>
    public static CancellationToken StartActivationListener(Action onActivate)
    {
        var cts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.In, 1);
                    await pipe.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);
                    var buffer = new byte[64];
                    var read = await pipe.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
                    if (read > 0)
                    {
                        onActivate();
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (IOException)
                {
                    await Task.Delay(500, cts.Token).ConfigureAwait(false);
                }
            }
        }, cts.Token);
        return cts.Token;
    }

    public void Dispose()
    {
        if (_isPrimary)
        {
            _mutex.Dispose();
        }
    }
}