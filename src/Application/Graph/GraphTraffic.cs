using System.Diagnostics;

namespace BypassTray.Application.Graph;

/// <summary>
/// Точка временного ряда. Вычисленные значения (скорость из счётчиков) помечаются
/// признаком Computed — в UI и экспорте они показываются с пометкой «вычислено».
/// </summary>
public sealed record TrafficPoint(
    DateTimeOffset Time,
    double RxRate,
    double TxRate,
    int FlowCount,
    bool Computed);

/// <summary>
/// Временной ряд трафика для графика «График трафика».
///
/// Источники (контракт ядра):
/// - rx_bytes/tx_bytes у потоков connections.list — накопительные счётчики потока;
///   скорость = разность счётчиков за монотонный интервал (Stopwatch);
/// - при сбросе счётчика (новое значение меньше прежнего) — новый ряд;
/// - при смене instance_id — новый ряд (наблюдения не смешиваются);
/// - если счётчиков нет (потоков нет) — история числа потоков.
/// Демонстрационные данные в рабочем режиме не рисуются: пока данных нет — «нет данных».
/// </summary>
public sealed class TrafficSeries
{
    private readonly object _gate = new();
    private readonly Func<double> _seconds;
    private readonly List<TrafficPoint> _points = [];
    private readonly Dictionary<string, (long Rx, long Tx)> _counters = [];
    private string? _instanceId;
    private double _lastSeconds;
    private bool _hasLast;

    public TrafficSeries(Func<double>? secondsProvider = null)
    {
        _seconds = secondsProvider ?? (() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
    }

    public IReadOnlyList<TrafficPoint> Points
    {
        get { lock (_gate) return [.. _points]; }
    }

    /// <summary>Текущий ряд: true, если счётчики сброшены/сменился экземпляр (ряд начат заново).</summary>
    public bool IsFreshSeries { get; private set; }

    /// <summary>Обновить ряд снимком потоков. instanceId — экземпляр ядра из снимка state.get.</summary>
    public void Update(IReadOnlyList<FlowInfo> flows, string? instanceId, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!string.Equals(_instanceId, instanceId, StringComparison.Ordinal))
            {
                // Смена instance_id: старые наблюдения не смешиваются с новыми.
                _points.Clear();
                _counters.Clear();
                _hasLast = false;
                _instanceId = instanceId;
                IsFreshSeries = true;
            }

            var seconds = _seconds();
            var rx = 0.0;
            var tx = 0.0;
            var reset = false;
            foreach (var flow in flows)
            {
                if (_counters.TryGetValue(flow.FlowId, out var previous))
                {
                    if (flow.RxBytes < previous.Rx || flow.TxBytes < previous.Tx)
                        reset = true; // сброс счётчика — новый ряд
                    rx += flow.RxBytes - Math.Min(previous.Rx, flow.RxBytes);
                    tx += flow.TxBytes - Math.Min(previous.Tx, flow.TxBytes);
                }
                _counters[flow.FlowId] = (flow.RxBytes, flow.TxBytes);
            }

            // Удалённые потоки больше не участвуют в разностях.
            foreach (var id in _counters.Keys.ToList())
                if (flows.All(f => f.FlowId != id))
                    _counters.Remove(id);

            double rxRate = 0;
            double txRate = 0;
            if (_hasLast && seconds > _lastSeconds && !reset)
            {
                var interval = seconds - _lastSeconds;
                rxRate = rx / interval;
                txRate = tx / interval;
            }
            else if (reset)
            {
                // Сброс счётчика: ряд начинается заново, скорость за интервал не вычисляется.
                _points.Clear();
                IsFreshSeries = true;
            }

            _lastSeconds = seconds;
            _hasLast = true;
            _points.Add(new TrafficPoint(now, rxRate, txRate, flows.Count, Computed: flows.Count > 0));
            if (_points.Count > 600)
                _points.RemoveAt(0);
        }
    }

    /// <summary>Сброс ряда (пауза вида с возвратом — свежий снимок).</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _points.Clear();
            _counters.Clear();
            _hasLast = false;
            IsFreshSeries = false;
        }
    }
}