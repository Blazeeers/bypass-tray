using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Graph;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Unit-тесты модели графа (этап 5): поток без общего ID не объединяется,
/// группировка «Сводка» только при подтверждении, ошибка → место и код,
/// отсутствие данных → «неизвестно»; расчёт скорости по счётчикам; фильтры.
/// </summary>
public class GraphTests
{
    private static FlowInfo Flow(string id, string target = "masked.example", string upstream = "direct",
        string protocol = "tcp", long rx = 0, long tx = 0, long ageMs = 0) =>
        new(id, target, 443, protocol, upstream, rx, tx, 0, 0, false, ageMs, 0, 0, true);

    private static GraphModel Build(
        IReadOnlyList<FlowInfo>? flows = null,
        JsonNode? routing = null,
        JsonNode? reachability = null,
        JsonNode? stateData = null,
        JsonNode? quality = null,
        IReadOnlyList<CoreEvent>? events = null,
        GraphBuilder.GroupConfirmation? groupConfirmation = null) =>
        GraphBuilder.Build("inst-1", flows ?? [], routing, reachability, stateData, quality, events,
            DateTimeOffset.UtcNow, groupConfirmation);

    // --- модель: потоки ---

    [Fact]
    public void FlowsWithoutCommonId_AreNotMerged()
    {
        // Два потока с одинаковым target, но разными flow_id — отдельные вершины
        // (ключ потока — flow_id ядра в пределах instance_id).
        var model = Build([Flow("f1"), Flow("f2")]);
        var targets = model.Vertices.Where(v => v.Kind == VertexKind.ProgramOrTarget).ToList();
        Assert.Equal(2, targets.Count);
        Assert.Equal(2, targets.Select(t => t.Id).Distinct().Count());
    }

    [Fact]
    public void GroupSummary_OnlyWithCoreConfirmation()
    {
        var flows = new[] { Flow("g1"), Flow("g2"), Flow("x1") };

        // Подтверждения нет (ядро его не даёт) — все вершины отдельные.
        var withoutConfirmation = Build(flows);
        Assert.Equal(3, withoutConfirmation.Vertices.Count(v => v.Kind == VertexKind.ProgramOrTarget));
        Assert.DoesNotContain(withoutConfirmation.Vertices, v => v.Title.StartsWith("Сводка"));

        // Подтверждение есть — группировка «Сводка» для g1/g2, x1 отдельно.
        var withConfirmation = Build(flows,
            groupConfirmation: f => f.FlowId.StartsWith("g", StringComparison.Ordinal) ? "grp" : null);
        var summary = withConfirmation.Vertices.FirstOrDefault(v => v.Title.StartsWith("Сводка"));
        Assert.NotNull(summary);
        Assert.Contains("2 потоков", summary!.Title);
        Assert.Equal(1, withConfirmation.Vertices.Count(v => v.Kind == VertexKind.ProgramOrTarget));
    }

    [Fact]
    public void ErrorEvent_SetsLocationAndCode()
    {
        // routing.action_required с blocked_by — место отказа (решение ядра) и код ошибки.
        var data = new JsonObject { ["blocked_by"] = "switch_node_off" };
        var events = new[] { new CoreEvent("inst-1", 1, "routing.action_required", data) };
        var model = Build(events: events);
        var decision = model.Vertices.First(v => v.Id == "decision");
        Assert.Equal("switch_node_off", decision.ErrorCode);
        Assert.True(decision.HasError);
        Assert.Contains("switch_node_off", decision.Subtitle);
    }

    [Fact]
    public void MissingData_UnknownVertices_NotConfusedWithNoErrors()
    {
        // Нет данных — вершина «неизвестно» с подписью «нет данных» (не «ошибок нет»).
        var model = Build();
        var unknown = model.Vertices.Where(v => v.Kind == VertexKind.Unknown).ToList();
        Assert.Contains(unknown, v => v.Id == "capture" && v.Subtitle.Contains("нет данных"));
        Assert.Contains(unknown, v => v.Id == "decision" && v.Subtitle.Contains("нет данных"));
        Assert.All(unknown, v => Assert.False(v.HasError));
    }

    [Fact]
    public void Zapret2_OnlyWhenConfirmed_DashedFromDirect()
    {
        // Без данных о zapret узел не выдумывается.
        Assert.DoesNotContain(Build([Flow("f1", upstream: "direct")]).Vertices, v => v.Id == "zapret2");

        // Наблюдаемый поток с тегом zapret — zapret2 есть, связь пунктиром от прямого пути.
        var model = Build([Flow("f1", upstream: "zapret")]);
        var zapret = model.Vertices.FirstOrDefault(v => v.Id == "zapret2");
        Assert.NotNull(zapret);
        var edge = model.Edges.FirstOrDefault(e => e.From == "path/direct" && e.To == "zapret2");
        Assert.NotNull(edge);
        Assert.Equal(EdgeStyle.RuleDashed, edge!.Style);
    }

    [Fact]
    public void UnknownUpstreamTag_PathUnknown_NoInventedNodes()
    {
        // Неизвестный тег relay — «путь неизвестен», вымышленные узлы не приписываются.
        var model = Build([Flow("f1", upstream: "weird-tag")]);
        var path = model.Vertices.First(v => v.Id.StartsWith("path/unknown", StringComparison.Ordinal));
        Assert.Equal(VertexKind.Unknown, path.Kind);
        Assert.Equal("unknown", path.Path);
    }

    [Fact]
    public void TgwsFlow_NoFabricatedNodes()
    {
        // TGWS: путь не наблюдаем за пределами relay — вершина потока есть, вымышленных узлов нет.
        var model = Build([Flow("f1", upstream: "tgws")]);
        Assert.Contains(model.Vertices, v => v.Id == "path/tgws" && v.Kind == VertexKind.LocalProxy);
        Assert.DoesNotContain(model.Vertices, v => v.Title.Contains("Telegram") && v.Id != "path/tgws");
    }

    [Fact]
    public void InstanceId_StoredInModel()
    {
        var model = Build([Flow("f1")]);
        Assert.Equal("inst-1", model.InstanceId);
    }

    // --- ряд трафика ---

    [Fact]
    public void TrafficSpeed_FromCounterDeltasOverMonotonicInterval()
    {
        var seconds = 0.0;
        var series = new TrafficSeries(() => seconds);
        var now = DateTimeOffset.UtcNow;

        seconds = 0;
        series.Update([Flow("f1", rx: 100, tx: 50)], "inst-1", now);
        seconds = 10;
        series.Update([Flow("f1", rx: 300, tx: 150)], "inst-1", now);
        seconds = 20;
        series.Update([Flow("f1", rx: 600, tx: 350)], "inst-1", now);

        var points = series.Points;
        Assert.Equal(3, points.Count);
        Assert.Equal(0, points[0].RxRate); // первая точка — интервала ещё нет
        Assert.Equal(20, points[1].RxRate, 3); // (300-100)/10
        Assert.Equal(10, points[1].TxRate, 3);
        Assert.Equal(30, points[2].RxRate, 3); // (600-300)/10
        Assert.All(points, p => Assert.True(p.Computed)); // «вычислено»
    }

    [Fact]
    public void TrafficCounterReset_StartsNewSeries()
    {
        var seconds = 0.0;
        var series = new TrafficSeries(() => seconds);
        var now = DateTimeOffset.UtcNow;

        seconds = 0;
        series.Update([Flow("f1", rx: 1000)], "inst-1", now);
        seconds = 10;
        series.Update([Flow("f1", rx: 2000)], "inst-1", now);
        Assert.Equal(2, series.Points.Count);

        seconds = 20;
        series.Update([Flow("f1", rx: 10)], "inst-1", now); // сброс счётчика
        Assert.True(series.IsFreshSeries);
        Assert.Single(series.Points); // ряд начат заново
        Assert.Equal(0, series.Points[0].RxRate);
    }

    [Fact]
    public void TrafficNoCounters_FlowCountHistory()
    {
        var seconds = 0.0;
        var series = new TrafficSeries(() => seconds);
        var now = DateTimeOffset.UtcNow;

        seconds = 0;
        series.Update([], "inst-1", now);
        seconds = 5;
        series.Update([], "inst-1", now);

        var points = series.Points;
        Assert.Equal(2, points.Count);
        Assert.All(points, p => Assert.Equal(0, p.FlowCount));
        Assert.All(points, p => Assert.False(p.Computed)); // нет счётчиков — не «вычислено»
    }

    [Fact]
    public void TrafficInstanceChange_NewSeries()
    {
        var seconds = 0.0;
        var series = new TrafficSeries(() => seconds);
        var now = DateTimeOffset.UtcNow;

        seconds = 0;
        series.Update([Flow("f1", rx: 100)], "inst-1", now);
        seconds = 10;
        series.Update([Flow("f1", rx: 200)], "inst-1", now);
        Assert.Equal(2, series.Points.Count);

        seconds = 20;
        series.Update([Flow("f1", rx: 50)], "inst-2", now); // другой instance_id
        Assert.Single(series.Points); // старые наблюдения не смешаны с новыми
    }

    // --- фильтры (применяются к модели) ---

    [Fact]
    public void Filter_Protocol()
    {
        var model = Build([Flow("f1", protocol: "tcp"), Flow("f2", protocol: "udp")]);
        var filtered = GraphFilterApply.Apply(model, new GraphFilter(Protocol: "udp"), DateTimeOffset.UtcNow);
        var targets = filtered.Vertices.Where(v => v.Kind == VertexKind.ProgramOrTarget).ToList();
        Assert.Single(targets);
        Assert.Equal("udp", targets[0].Protocol);
        // Структурные вершины сохраняются.
        Assert.Contains(filtered.Vertices, v => v.Id == "capture");
    }

    [Fact]
    public void Filter_Path()
    {
        var model = Build([Flow("f1", upstream: "direct"), Flow("f2", upstream: "vpn")]);
        var filtered = GraphFilterApply.Apply(model, new GraphFilter(Path: "vpn"), DateTimeOffset.UtcNow);
        Assert.Contains(filtered.Vertices, v => v.Id == "path/vpn");
        Assert.DoesNotContain(filtered.Vertices, v => v.Id == "path/direct");
    }

    [Fact]
    public void Filter_TimeWindow()
    {
        var model = Build([Flow("f1", ageMs: 60_000), Flow("f2", ageMs: 10 * 60_000)]);
        var filtered = GraphFilterApply.Apply(model, new GraphFilter(TimeWindowMinutes: 5), DateTimeOffset.UtcNow);
        var targets = filtered.Vertices.Where(v => v.Kind == VertexKind.ProgramOrTarget).ToList();
        Assert.Single(targets);
        Assert.Equal("f1", targets[0].Id.Substring("target/inst-1/".Length));
    }

    [Fact]
    public void Filter_ErrorsOnly()
    {
        var data = new JsonObject { ["blocked_by"] = "fallback_off" };
        var model = Build(events: [new CoreEvent("inst-1", 1, "routing.action_required", data)]);
        var filtered = GraphFilterApply.Apply(model, new GraphFilter(ErrorsOnly: true), DateTimeOffset.UtcNow);
        Assert.Contains(filtered.Vertices, v => v.HasError);
        Assert.All(filtered.Vertices.Where(v => v.Kind == VertexKind.ProgramOrTarget),
            v => Assert.False(v.HasError)); // потоков без ошибок нет — вершин потоков нет
    }

    [Fact]
    public void Filter_None_ReturnsSameModel()
    {
        var model = Build([Flow("f1")]);
        Assert.Same(model, GraphFilterApply.Apply(model, GraphFilter.None, DateTimeOffset.UtcNow));
    }
}