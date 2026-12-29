using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Graph;

/// <summary>
/// Реальный поставщик графа: опрос connections.list (постранично, курсор — позиция),
/// routing.state, reachability.status, state.get, quality.nodes; сборка модели через GraphBuilder;
/// ряд трафика через TrafficSeries. Один запрос в полёте; опрос только при видимости
/// и без паузы; смена instance_id не смешивается со старыми наблюдениями.
/// </summary>
public sealed class GraphProvider : IGraphProvider
{
    private const int MaxPages = 5; // защита от бесконечной пагинации (limit=500 × 5 страниц)

    private readonly ICoreGateway _gateway;
    private readonly IClock _clock;
    private readonly TrafficSeries _traffic = new();
    private readonly TimeSpan _interval;
    private readonly object _gate = new();

    private GraphModel? _current;
    private GraphFilter _filter = GraphFilter.None;
    private List<FlowInfo> _lastFlows = [];
    private string? _flowsError;
    private JsonNode? _lastRouting;
    private JsonNode? _lastReachability;
    private JsonNode? _lastStateData;
    private JsonNode? _lastQuality;
    private string? _lastInstanceId;
    private readonly List<CoreEvent> _events = [];
    private int _inFlight;
    private bool _visible;
    private bool _paused;
    private bool _stale;
    private DateTimeOffset? _lastSuccessAt;
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;

    public GraphProvider(ICoreGateway gateway, IClock clock, TimeSpan? interval = null)
    {
        _gateway = gateway;
        _clock = clock;
        _interval = interval is { } i && i < TimeSpan.FromSeconds(2) ? TimeSpan.FromSeconds(2) : interval ?? TimeSpan.FromSeconds(2);
        _gateway.CoreEventReceived += OnEvent;
    }

    public GraphModel? Current
    {
        get { lock (_gate) return _current; }
    }

    public IReadOnlyList<TrafficPoint> Traffic => _traffic.Points;

    /// <summary>Последние потоки из connections.list (живой виджет главной: «куда идёт трафик»).</summary>
    public IReadOnlyList<FlowInfo> CurrentFlows
    {
        get { lock (_gate) return [.. _lastFlows]; }
    }

    /// <summary>Ошибка последнего connections.list (null — ошибки нет): «ошибка» отличается от «пусто».</summary>
    public string? FlowsError
    {
        get { lock (_gate) return _flowsError; }
    }

    /// <summary>Режим reachability из последнего reachability.status (effective_mode, иначе mode);
    /// null — нет данных. Пустой список потоков при режиме != all_captured — ограничение ядра
    /// (relay flowproxy видит потоки только в all_captured), а не «соединений нет».</summary>
    public string? ReachabilityMode
    {
        get
        {
            lock (_gate)
                return JsonNodeHelpers.GetString(_lastReachability?["effective_mode"])
                    ?? JsonNodeHelpers.GetString(_lastReachability?["mode"]);
        }
    }

    public event Action<GraphModel>? ModelUpdated;

    public bool IsPaused => _paused;

    /// <summary>Видимость графа (флаги ставит UI: окно видно и граф реально показывается).</summary>
    public bool IsVisible => _visible;

    /// <summary>Фактический интервал опроса: не короче 2 с (меньший параметр поднимается до границы).</summary>
    public TimeSpan Interval => _interval;

    /// <summary>Данные устарели: последний опрос не принёс свежего снимка (нет связи/ошибка).</summary>
    public bool IsStale
    {
        get { lock (_gate) return _stale; }
    }

    /// <summary>Время последнего успешного опроса (null — ещё не было).</summary>
    public DateTimeOffset? LastSuccessAt
    {
        get { lock (_gate) return _lastSuccessAt; }
    }

    /// <summary>Активный фильтр (применяется к модели при публикации).</summary>
    public GraphFilter Filter
    {
        get { lock (_gate) return _filter; }
        set
        {
            GraphModel? republished = null;
            lock (_gate)
            {
                _filter = value;
                if (_current is not null)
                    republished = PublishCore();
            }
            if (republished is not null)
                ModelUpdated?.Invoke(republished);
        }
    }

    public void SetVisible(bool visible)
    {
        var wasVisible = _visible;
        _visible = visible;
        if (visible)
        {
            StartLoop();
            // Восстановление видимости: устаревшие данные обновляются сразу,
            // не дожидаясь первого тика цикла опроса.
            if (!wasVisible && IsDataStaleForRefresh())
                _ = Task.Run(() => RefreshAsync(CancellationToken.None));
        }
        else
        {
            StopLoop();
        }
    }

    /// <summary>Данные устарели для немедленного обновления: снимка нет, опроса не было
    /// или с последнего успешного опроса прошла не меньше чем интервал.</summary>
    private bool IsDataStaleForRefresh()
    {
        lock (_gate)
            return _current is null || _lastSuccessAt is null || _clock.UtcNow - _lastSuccessAt.Value >= _interval;
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (!paused)
        {
            // Возврат из паузы: свежий снимок (ряд не смешиваем со старыми данными).
            _traffic.Reset();
            _ = Task.Run(() => RefreshAsync(CancellationToken.None));
        }
    }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0)
            return; // один запрос в полёте
        try
        {
            if (!_gateway.IsConnected)
            {
                // Нет связи: последний снимок помечается устаревшим, новый не строится.
                MarkStale();
                return;
            }

            try
            {
                var flows = await FetchFlowsAsync(cancellationToken).ConfigureAwait(false);
                var routing = await SafeInvokeAsync("routing.state", null, cancellationToken).ConfigureAwait(false);
                var reachability = await SafeInvokeAsync("reachability.status", null, cancellationToken).ConfigureAwait(false);
                var stateResult = await SafeInvokeAsync("state.get", null, cancellationToken).ConfigureAwait(false);
                var quality = await SafeInvokeAsync("quality.nodes", null, cancellationToken).ConfigureAwait(false);

                var instanceId = _gateway.CurrentSnapshot.InstanceId;
                var stateData = stateResult?["data"] as JsonObject;

                lock (_gate)
                {
                    _lastFlows = flows;
                    _lastRouting = routing;
                    _lastReachability = reachability;
                    _lastStateData = stateData;
                    _lastQuality = quality;
                    // Смена instance_id: старые наблюдения не смешиваются с новыми
                    // (сброс ряда выполняет TrafficSeries по instanceId).
                    _lastInstanceId = instanceId;
                }

                _traffic.Update(flows, instanceId, _clock.UtcNow);
                GraphModel model;
                lock (_gate)
                {
                    model = PublishCore();
                    _lastSuccessAt = _clock.UtcNow;
                    _stale = false;
                }
                ModelUpdated?.Invoke(model);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Ошибка опроса: последний успешный снимок помечается устаревшим.
                MarkStale();
            }
        }
        finally
        {
            Volatile.Write(ref _inFlight, 0);
        }
    }

    /// <summary>Пометить данные устаревшими: опубликовать текущий снимок с IsStale=true (один раз).</summary>
    private void MarkStale()
    {
        GraphModel? stale = null;
        lock (_gate)
        {
            _stale = true;
            if (_current is { } current && !current.IsStale)
            {
                stale = current with { IsStale = true };
                _current = stale;
            }
        }
        if (stale is not null)
            ModelUpdated?.Invoke(stale);
    }

    public GraphModel? CaptureForCompare() => Current;

    public GraphDiff BuildDiff(GraphModel? before)
    {
        var after = Current;
        if (before is null || after is null)
            return GraphDiff.Empty;

        var beforeById = before.Vertices.ToDictionary(v => v.Id);
        var afterById = after.Vertices.ToDictionary(v => v.Id);
        var added = after.Vertices.Where(v => !beforeById.ContainsKey(v.Id)).ToList();
        var removed = before.Vertices.Where(v => !afterById.ContainsKey(v.Id)).ToList();
        var changed = after.Vertices
            .Where(v => beforeById.TryGetValue(v.Id, out var b) && b != v)
            .Select(v => (beforeById[v.Id], v))
            .ToList();
        var addedEdges = after.Edges.Where(e => !before.Edges.Contains(e)).ToList();
        var removedEdges = before.Edges.Where(e => !after.Edges.Contains(e)).ToList();
        var changedObs = after.Observations
            .Where(o => !before.Observations.Contains(o))
            .ToList();
        return new GraphDiff(added, removed, changed, addedEdges, removedEdges, changedObs);
    }

    // --- цикл опроса ---

    private void StartLoop()
    {
        lock (_gate)
        {
            if (_loopTask is { IsCompleted: false })
                return;
            _loopCts?.Dispose();
            _loopCts = new CancellationTokenSource();
            var token = _loopCts.Token;
            _loopTask = Task.Run(() => LoopAsync(token));
        }
    }

    private void StopLoop()
    {
        lock (_gate)
        {
            _loopCts?.Cancel();
            _loopCts = null;
            _loopTask = null;
        }
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_interval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            // Опрос только когда граф открыт, окно не свёрнуто и нет паузы вида.
            if (!_visible || _paused)
                continue;
            try
            {
                await RefreshAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                // Ошибка опроса не роняет цикл; состояние покажет карточка вершины.
            }
        }
    }

    // --- данные ---

    /// <summary>
    /// connections.list постранично: cursor — позиция (кодированный flow_id),
    /// next_cursor пуст на последней странице; limit 1..500.
    /// Список — только активные потоки relay (не все сокеты процесса).
    /// Ошибка метода отличается от «пустого списка»: причина запоминается в FlowsError
    /// (пустое состояние графа объясняет разницу), остальные методы по-прежнему
    /// через SafeInvokeAsync («нет данных», не сбой графа).
    /// </summary>
    private async Task<List<FlowInfo>> FetchFlowsAsync(CancellationToken cancellationToken)
    {
        var result = new List<FlowInfo>();
        string? cursor = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var parameters = new JsonObject { ["limit"] = 500 };
            if (cursor is not null)
                parameters["cursor"] = cursor;
            JsonNode? response;
            try
            {
                response = await _gateway.InvokeAsync("connections.list", parameters, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lock (_gate)
                    _flowsError = ex is CoreCallException call ? call.Error.Message : ex.Message;
                break;
            }
            lock (_gate)
                _flowsError = null;
            if (response?["connections"] is not JsonArray array)
                break;
            foreach (var item in array)
                if (FlowInfo.TryParse(item) is { } flow)
                    result.Add(flow);
            cursor = JsonNodeHelpers.GetString(response?["next_cursor"]);
            if (string.IsNullOrEmpty(cursor))
                break;
        }
        return result;
    }

    private async Task<JsonNode?> SafeInvokeAsync(string method, JsonObject? parameters, CancellationToken cancellationToken)
    {
        try
        {
            return await _gateway.InvokeAsync(method, parameters, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return null; // недоступный метод — «нет данных», не сбой графа
        }
    }

    private void OnEvent(CoreEvent coreEvent)
    {
        lock (_gate)
        {
            _events.Add(coreEvent);
            if (_events.Count > 200)
                _events.RemoveAt(0);
        }
    }

    /// <summary>Собрать и опубликовать модель из последних сырых данных (с фильтром).</summary>
    private GraphModel PublishCore()
    {
        List<CoreEvent> eventsCopy;
        lock (_gate)
            eventsCopy = [.. _events];

        var model = GraphBuilder.Build(
            _lastInstanceId, _lastFlows, _lastRouting, _lastReachability,
            _lastStateData, _lastQuality, eventsCopy, _clock.UtcNow);
        var filtered = GraphFilterApply.Apply(model, _filter, _clock.UtcNow);
        _current = filtered;
        return filtered;
    }
}