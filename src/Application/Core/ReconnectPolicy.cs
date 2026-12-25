namespace BypassTray.Application.Core;

/// <summary>
/// Политика переподключения: экспоненциальная задержка с разбросом (jitter),
/// границы 0,5–15 секунд. Random внедряется для тестируемости.
/// </summary>
public sealed class ReconnectPolicy
{
    public const double MinDelaySeconds = 0.5;
    public const double MaxDelaySeconds = 15.0;

    private readonly Func<double> _random;

    public ReconnectPolicy(Func<double>? random = null) => _random = random ?? Random.Shared.NextDouble;

    /// <summary>Задержка перед attempt-й попыткой (attempt с 0), в диапазоне [0,5; 15] секунд.</summary>
    public TimeSpan NextDelay(int attempt)
    {
        var exponential = Math.Min(MaxDelaySeconds, MinDelaySeconds * Math.Pow(2, Math.Max(0, attempt)));
        // Разброс ±50% от базовой задержки, затем жёсткая граница диапазона.
        var jittered = exponential * (0.5 + _random());
        var seconds = Math.Clamp(jittered, MinDelaySeconds, MaxDelaySeconds);
        return TimeSpan.FromSeconds(seconds);
    }
}