namespace Obhody.CoreClient;

/// <summary>
/// Паузы переподключения 0,5/1/2/5/10/30 с со случайным разбросом.
/// После исчерпания ступеней — повтор цикла с последней паузы.
/// </summary>
public static class ReconnectPolicy
{
    private static readonly double[] BaseDelaysSeconds = [0.5, 1, 2, 5, 10, 30];

    public static TimeSpan GetDelay(int attempt, Random jitter)
    {
        var index = Math.Min(attempt, BaseDelaysSeconds.Length - 1);
        var baseDelay = BaseDelaysSeconds[index];
        var spread = baseDelay * 0.25;
        return TimeSpan.FromSeconds(baseDelay + (jitter.NextDouble() * 2 - 1) * spread);
    }
}