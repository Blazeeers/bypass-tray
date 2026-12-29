using System.Globalization;
using System.Text.Json.Nodes;
using BypassTray.Application.Scenarios;
using Xunit;

namespace BypassTray.Unit;

/// <summary>Форматирование узлов VPN: «—» при отсутствии метаданных ядра, pending-выбор, скорость.</summary>
public class VpnNodesModelTests
{
    public VpnNodesModelTests()
    {
        // Форматирование чисел — в культуре UI (запятая-разделитель).
        Thread.CurrentThread.CurrentCulture = new CultureInfo("ru-RU");
    }
    private static JsonObject NodesResult() => JsonNode.Parse("""
    {
      "catalog_rev": 7,
      "config_rev": 3,
      "nodes": [
        { "id": "node-a", "name": "Узел А", "engine": "xray" },
        { "id": "node-b", "name": "Узел Б" }
      ]
    }
    """)!.AsObject();

    private static JsonObject QualityResult() => JsonNode.Parse("""
    {
      "nodes": [
        { "node": "node-a", "rx_bps": 1536, "tx_bps": 512, "coverage": 0.8, "last_seen_ms": 1797800000000, "source": "passive" }
      ]
    }
    """)!.AsObject();

    [Fact]
    public void MissingMetrics_Dash_NotZero_NotEmpty()
    {
        var views = VpnNodesModel.Build(NodesResult(), QualityResult(), null, null);
        Assert.Equal(2, views.Count);
        var nodeA = views.Single(v => v.Id == "node-a");
        var nodeB = views.Single(v => v.Id == "node-b");

        // Пакет C2 (п.6): ядро метаданные не отдаёт — «—» (не «Нет данных», не 0, не пусто).
        Assert.Equal("—", nodeB.SpeedText);
        Assert.Equal("—", nodeB.CoverageText);
        Assert.Equal("—", nodeB.LastSeenText);
        Assert.Equal("—", nodeB.SourceText);
        Assert.Equal("—", nodeB.EngineText); // у node-b движок не указан
        Assert.Equal("—", nodeB.AvailabilityText);

        Assert.Equal("xray", nodeA.EngineText);
        Assert.Equal("↓ 1,5 КБ/с ↑ 512 Б/с", nodeA.SpeedText);
        Assert.Equal("покрытие 80%", nodeA.CoverageText);
        Assert.Equal("пассивное наблюдение", nodeA.SourceText);
        Assert.NotEqual("—", nodeA.LastSeenText); // дата оценки есть
    }

    [Fact]
    public void MissingMetadata_HintText_ExplanesDash()
    {
        // Пакет C2 (п.6): короткое пояснение, почему в колонках «—».
        var views = VpnNodesModel.Build(NodesResult(), null, null, null);
        var nodeB = views.Single(v => v.Id == "node-b");
        Assert.True(VpnNodesModel.HasMissingMetadata(nodeB));
        Assert.Contains("метаданные", VpnNodesModel.MetadataHint);
        Assert.Contains("движок", VpnNodesModel.MetadataHint);
    }

    [Fact]
    public void PendingNode_ShowsAfterRestart_NotClaimedApplied()
    {
        var stateData = JsonNode.Parse("""
        { "active_node": "node-b", "applied_node": "node-a", "pending_node": "node-b" }
        """)!.AsObject();
        var views = VpnNodesModel.Build(NodesResult(), QualityResult(), stateData, null);
        var nodeB = views.Single(v => v.Id == "node-b");
        Assert.True(nodeB.IsPending);
        Assert.False(nodeB.IsApplied);
        Assert.Contains("Применится после перезапуска сеанса", nodeB.Note);

        var nodeA = views.Single(v => v.Id == "node-a");
        Assert.True(nodeA.IsApplied);
        Assert.Contains("Применён текущим поколением", nodeA.Note);
    }

    [Fact]
    public void QualityEmpty_ReasonPresent()
    {
        var reason = VpnNodesModel.QualityEmptyReason(null, NodesResult());
        Assert.Contains("quality.nodes пуст", reason);
        Assert.Equal(string.Empty, VpnNodesModel.QualityEmptyReason(QualityResult(), NodesResult()));
    }

    [Fact]
    public void FormatSpeed_HumanReadable()
    {
        Assert.Equal("↓ 512 Б/с ↑ 0 Б/с", SpeedOf(512));
        Assert.Equal("↓ 2 КБ/с ↑ 0 Б/с", SpeedOf(2048));
        Assert.Equal("↓ 1,5 МБ/с ↑ 0 Б/с", SpeedOf(1572864));
    }

    private static string SpeedOf(long bps) =>
        VpnNodesModel.FormatSpeed(new JsonObject { ["rx_bps"] = bps, ["tx_bps"] = 0L });
}