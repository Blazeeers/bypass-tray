using BypassTray.Application.SingleInstance;
using Xunit;

namespace BypassTray.Unit;

public class ActivationLoopTests
{
    [Fact]
    public async Task SignalAfterTimeout_StillTriggersCallback()
    {
        using var activation = new EventWaitHandle(false, EventResetMode.AutoReset);
        using var cts = new CancellationTokenSource();
        var signaled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loop = Task.Run(() => ActivationLoop.Run(activation, cts.Token, () => signaled.TrySetResult(), timeoutMs: 50));
        await Task.Delay(200); // дольше таймаута: старый цикл к этому моменту уже завершился
        activation.Set();
        Assert.Same(signaled.Task, await Task.WhenAny(signaled.Task, Task.Delay(2000)));
        cts.Cancel();
        await loop.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task CancelToken_StopsLoop()
    {
        using var activation = new EventWaitHandle(false, EventResetMode.AutoReset);
        using var cts = new CancellationTokenSource();
        var loop = Task.Run(() => ActivationLoop.Run(activation, cts.Token, () => { }, timeoutMs: 50));
        cts.Cancel();
        await loop.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task DisposedHandle_LoopStopsQuietly()
    {
        var activation = new EventWaitHandle(false, EventResetMode.AutoReset);
        activation.Dispose();
        using var cts = new CancellationTokenSource();
        var loop = Task.Run(() => ActivationLoop.Run(activation, cts.Token, () => { }, timeoutMs: 50));
        await loop.WaitAsync(TimeSpan.FromSeconds(2));
    }
}