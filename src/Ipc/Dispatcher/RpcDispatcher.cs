namespace BypassTray.Ipc.Dispatcher;

/// <summary>
/// Диспетчер входящих кадров: сопоставляет ответы по id, отдаёт события и ответы обработчикам.
/// Этап 0: каркас, маршрутизация будет добавлена на этапе 2.
/// </summary>
public sealed class RpcDispatcher
{
    private readonly Dictionary<long, TaskCompletionSource<string>> _pending = [];

    public void Dispatch(Frames.JsonRpcFrame frame)
    {
        // TODO (этап 2): сопоставление id, очередь событий, лимит 16 ожидающих на соединение.
    }
}