using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Scenarios;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Unit-тесты инспектора маркеров: false/0/null/отсутствие, регистрация неизвестного поля,
/// маскирование значения-секрета, словарь кодов контракта, фильтр «изменилось после действия».
/// </summary>
public class MarkerInspectorTests
{
    [Fact]
    public void Distinguishes_False_Zero_Null_Missing()
    {
        var inspector = new MarkerInspector();
        var health = JsonNode.Parse("""
        {
          "status": "ok",
          "readiness": { "storage": false, "worker": 0, "config": null }
        }
        """);
        inspector.Update("core.health", health);

        var entries = inspector.Entries().ToDictionary(e => e.Def.Path);
        Assert.Equal("false", entries["core.health.readiness.storage"].Current.Display);
        Assert.Equal("0", entries["core.health.readiness.worker"].Current.Display);
        Assert.Equal("null", entries["core.health.readiness.config"].Current.Display);
        // readiness.session в ответе нет — «поля нет» (не null и не false).
        Assert.Equal("поля нет", entries["core.health.readiness.session"].Current.Display);
        Assert.False(entries["core.health.readiness.session"].Current.Present);
    }

    [Fact]
    public void UnknownFields_AutoRegistered_ByNameAndType()
    {
        var inspector = new MarkerInspector();
        var health = JsonNode.Parse("""
        {
          "status": "ok",
          "future_field": { "nested": 1 },
          "array_field": [1, 2]
        }
        """);
        inspector.Update("core.health", health);

        var entries = inspector.Entries().ToDictionary(e => e.Def.Path);
        Assert.True(entries.ContainsKey("core.health.future_field"));
        Assert.Equal("object", entries["core.health.future_field"].Def.TypeName);
        Assert.Equal("неизвестное поле", entries["core.health.future_field"].Def.DescriptionRu);
        Assert.True(entries.ContainsKey("core.health.array_field"));
        Assert.Equal("array", entries["core.health.array_field"].Def.TypeName);
        // Неизвестное листовое поле status тоже регистрируется (в реестре его нет).
        Assert.Equal("string", entries["core.health.status"].Def.TypeName);
        // Вложенное неизвестное поле регистрируется по полному пути и типу.
        Assert.Equal("int", entries["core.health.future_field.nested"].Def.TypeName);
    }

    [Fact]
    public void KnownField_NotDuplicatedAsUnknown()
    {
        var inspector = new MarkerInspector();
        inspector.Update("core.health", JsonNode.Parse("""{ "readiness": { "storage": true } }"""));
        var storage = inspector.Entries().Count(e => e.Def.Path == "core.health.readiness.storage");
        Assert.Equal(1, storage);
    }

    [Fact]
    public void SecretValue_MaskedBeforeDisplay()
    {
        var inspector = new MarkerInspector();
        var health = JsonNode.Parse("""{ "token": "token=SUPERSECRETVALUE1234567890abcdef" }""");
        inspector.Update("core.health", health);

        var entry = inspector.Entries().First(e => e.Def.Path == "core.health.token");
        Assert.DoesNotContain("SUPERSECRETVALUE", entry.DisplayValue);
        Assert.Contains("[секрет]", entry.DisplayValue);
    }

    [Fact]
    public void CodeDictionary_MatchesRegistry()
    {
        // registry.json ядра 466daef: 17 кодов ошибок, 8 состояний задания, 3 терминальных.
        Assert.Equal(17, MarkerCodeDictionary.ErrorCodes.Count);
        Assert.Equal(8, MarkerCodeDictionary.JobStates.Count);
        Assert.Equal(3, MarkerCodeDictionary.JobTerminal.Count);
        Assert.Equal(["succeeded", "failed", "cancelled"], MarkerCodeDictionary.JobTerminal);
        // Все коды ошибок имеют обработчик в коде клиента (CoreErrorClassifier).
        Assert.All(MarkerCodeDictionary.ErrorCodes, c => Assert.Contains(c.Name, MarkerCodeDictionary.HandledErrorCodes));
        // Числа совпадают с реестром.
        Assert.Contains(MarkerCodeDictionary.ErrorCodes, c => c.Name == "BUSY" && c.Code == -32002);
        Assert.Contains(MarkerCodeDictionary.ErrorCodes, c => c.Name == "RESPONSE_TOO_LARGE" && c.Code == -32012);
    }

    [Fact]
    public void ChangedSinceAction_Filter()
    {
        var inspector = new MarkerInspector();
        inspector.Update("core.health", JsonNode.Parse("""{ "status": "ok" }"""));
        var before = inspector.Entries().First(e => e.Def.Path == "core.health.status");
        Assert.NotNull(before.ChangedAt);

        // Отметка времени операции ПОСЛЕ изменения — поле отфильтровано.
        inspector.MarkAction(before.ChangedAt!.Value.AddMinutes(1));
        Assert.DoesNotContain(inspector.Entries(), e => e.Def.Path == "core.health.status");

        // Отметка ВРЕМЕНИ ИЗМЕНЕНИЯ — поле показано.
        inspector.MarkAction(before.ChangedAt!.Value.AddSeconds(-1));
        Assert.Contains(inspector.Entries(), e => e.Def.Path == "core.health.status");
    }

    [Fact]
    public void Search_ByFieldAndValue()
    {
        var inspector = new MarkerInspector();
        inspector.Update("core.health", JsonNode.Parse("""{ "status": "ok" }"""));
        inspector.Search = "readiness";
        Assert.All(inspector.Entries(), e => Assert.Contains("readiness", e.Def.Path, StringComparison.OrdinalIgnoreCase));
        inspector.Search = string.Empty;
        Assert.Contains(inspector.Entries(), e => e.Def.Path == "core.health.status");
    }

    [Fact]
    public void EventGap_Registered_AsMarker()
    {
        var inspector = new MarkerInspector();
        inspector.OnCoreEvent(new CoreEvent("inst-1", 1, "session.changed", null));
        inspector.OnCoreEvent(new CoreEvent("inst-1", 5, "session.changed", null)); // пропуск 2..4
        Assert.Contains(inspector.Entries(), e => e.Def.Path == "ipc.event_gap"
            && e.Current.Display.Contains("пропуск"));
    }

    [Fact]
    public void ActionRequiredEvent_Registered()
    {
        var inspector = new MarkerInspector();
        inspector.OnCoreEvent(new CoreEvent("inst-1", 1, "routing.action_required",
            JsonNode.Parse("""{ "blocked_by": "ask_before_switch" }""")));
        var entry = inspector.Entries().First(e => e.Def.Path == "event.routing.action_required");
        Assert.True(entry.Current.Present);
        Assert.Contains("ask_before_switch", entry.Current.Display);
    }

    [Fact]
    public void ComputedMarker_MarkedAsComputed()
    {
        var inspector = new MarkerInspector();
        inspector.AddComputedMarker("traffic.rx_rate", "123 Б/с");
        var entry = inspector.Entries().First(e => e.Def.Path == "traffic.rx_rate");
        Assert.True(entry.Computed);
        Assert.Contains("вычислено", entry.DisplayValue);
    }

    [Fact]
    public void ObservedCodes_Journal()
    {
        var inspector = new MarkerInspector();
        inspector.ObserveErrorCode("BUSY");
        Assert.Contains("BUSY", inspector.ObservedCodes);
    }

    [Fact]
    public void PreviousValue_TrackedOnSecondUpdate()
    {
        var inspector = new MarkerInspector();
        inspector.Update("core.health", JsonNode.Parse("""{ "status": "ok" }"""));
        inspector.Update("core.health", JsonNode.Parse("""{ "status": "degraded" }"""));
        var entry = inspector.Entries().First(e => e.Def.Path == "core.health.status");
        Assert.Equal("degraded", entry.Current.Display);
        Assert.Equal("ok", entry.Previous.Display);
    }
}