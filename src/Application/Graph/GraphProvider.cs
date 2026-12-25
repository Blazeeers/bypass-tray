using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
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
    private JsonNode? _lastRouting;
    private JsonNode? _lastReachability;
    private JsonNode? _lastStateData;
    private JsonNode? _lastQuality;
    private string? _lastInstanceId;
    private readonly List<CoreEvent> _events = [];
    private int _inFlight;
    private bool _visible;
    private bool _paused;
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

    public event Action<GraphModel>? ModelUpdated;

    public bool IsPaused => _paused;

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
        _visible = visible;
        if (visible)
            StartLoop();
        else
            StopLoop();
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
                return;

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
                model = PublishCore();
            ModelUpdated?.Invoke(model);
        }
        finally
        {
            Volatile.Write(ref _inFlight, 0);
        }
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
            var response = await SafeInvokeAsync("connections.list", parameters, cancellationToken).ConfigureAwait(false);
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