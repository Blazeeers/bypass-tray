using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Scenarios;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Пакет 8: честные подписи состояния эскалации/автоматики.
/// «Попытка» ядра (escalation_attempts) — это применение политики эскалации
/// (оверрайд включён), а не сбой ресурса; escalation_failed — список эскалированных
/// сервисов. Клиент не должен читать «сбой» там, где «политика применена,
/// ресурс проверяется»; отказ (restart_failed) формулируется как отказ.
/// Сценарии эмулируются на поддельном шлюзе с управляемыми метками времени
/// (тестовая группа — youtube, как в живом наблюдении 28.12.2026).
/// </summary>
public class Package8EscalationLabelsTests
{
    private static CoreEvent AutomationAction(string action, string? target, string? reason, bool ok, string? group = null, long seq = 1)
    {
        var data = new JsonObject
        {
            ["action"] = action,
            ["target"] = target,
            ["source"] = reason == "escalation" || reason == "escalation_recover" ? "escalation" : reason == "zapret_off" ? "zapret_off" : null,
            ["reason"] = reason,
            ["ok"] = ok,
        };
        if (group is not null)
            data["group"] = group;
        return new CoreEvent("test", seq, "automation.action", data);
    }

    private static JsonObject RoutingState(string? lastAction, string? lastReason) => new()
    {
        ["automation"] = new JsonObject
        {
            ["last_action"] = lastAction,
            ["last_reason"] = lastReason,
        },
    };

    private static JsonObject Settings() => new()
    {
        ["settings"] = new JsonObject { ["automation"] = new JsonObject { ["preset"] = "automatic" } },
    };

    private static JsonObject Reach() => new()
    {
        ["automation"] = new JsonObject { ["preset"] = "automatic" },
    };

    // --- 1. Текст automation.action: «политика применена» не «сбой» ---

    [Fact]
    public void EscalationApplied_PolicyApplied_NotFailure()
    {
        var msg = EventMessageFormatter.Format(
            AutomationAction("enable_overrides", "youtube", "escalation", ok: true, seq: 42));
        Assert.Contains("Действие выполнено", msg);
        Assert.Contains("политика эскалации применена", msg);
        Assert.Contains("доступность ресурса проверяется", msg);
        Assert.DoesNotContain("сбой", msg, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("отказ", msg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("seq 42", msg);
    }

    [Fact]
    public void ZapretOff_Applied_NotFailure()
    {
        var msg = EventMessageFormatter.Format(
            AutomationAction("enable_overrides", "youtube", "zapret_off", ok: true));
        Assert.Contains("Действие выполнено", msg);
        Assert.Contains("политика применена", msg);
        Assert.DoesNotContain("сбой", msg, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReconfigureFailed_HonestFailure()
    {
        var msg = EventMessageFormatter.Format(
            AutomationAction("reconfigure_xray", "xray", "restart_failed", ok: false));
        Assert.Contains("Действие не выполнено", msg);
        Assert.Contains("отказ перезапуска (сбой)", msg);
    }

    [Fact]
    public void ExecutorUnavailable_NotPerformed_NotFailure()
    {
        var msg = EventMessageFormatter.Format(
            AutomationAction("reconfigure_xray", "xray", "executor_unavailable", ok: false));
        Assert.Contains("Действие не выполнено", msg);
        Assert.Contains("исполнитель недоступен — не выполнялось", msg);
        // «Не выполнялось» — не сбой политики: слово «сбой» не добавляется.
        Assert.DoesNotContain("сбой", msg, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EscalationRecover_RecoveryConfirmed()
    {
        var msg = EventMessageFormatter.Format(
            AutomationAction("remove_overrides", null, "escalation_recover", ok: true));
        Assert.Contains("эскалация снята", msg);
        Assert.Contains("восстановление подтверждено", msg);
        Assert.DoesNotContain("сбой", msg, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OtherTopic_SeqPreserved()
    {
        var msg = EventMessageFormatter.Format(new CoreEvent("test", 7, "routing.changed", null));
        Assert.Equal("seq 7", msg);
    }

    [Fact]
    public void AutomationAction_NotErrorSeverity()
    {
        // automation.action — «важно», не «ошибка» (даже при ok=false тема не меняется).
        Assert.Equal(EventSeverity.Warning,
            EventSeverityClassifier.FromTopic("automation.action"));
    }

    // --- 2. Панель «Автоматика»: честные подписи last_action/last_reason ---

    [Fact]
    public void Panel_Applied_PolicyAppliedNotFailure()
    {
        var view = AutomationModel.Build(Settings(), RoutingState("reconfigure_xray", "applied"), Reach());
        Assert.Contains("последнее действие: перенастройка движка (xray)", view.SelfHealingText);
        Assert.Contains("применено (политика применена движку)", view.SelfHealingText);
        Assert.DoesNotContain("сбой", view.SelfHealingText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Panel_RestartFailed_HonestFailure()
    {
        var view = AutomationModel.Build(Settings(), RoutingState("reconfigure_xray", "restart_failed"), Reach());
        Assert.Contains("отказ перезапуска (сбой)", view.SelfHealingText);
    }

    [Fact]
    public void Panel_ExecutorUnavailable_NotFailure()
    {
        var view = AutomationModel.Build(Settings(), RoutingState("reconfigure_xray", "executor_unavailable"), Reach());
        Assert.Contains("исполнитель недоступен — перенастройка не выполнялась", view.SelfHealingText);
        Assert.DoesNotContain("сбой", view.SelfHealingText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Panel_UnknownReason_RawPreserved()
    {
        var view = AutomationModel.Build(Settings(), RoutingState("switch_node", "rank:quality"), Reach());
        Assert.Contains("switch_node", view.SelfHealingText);
        Assert.Contains("rank:quality", view.SelfHealingText);
    }

    [Fact]
    public void Panel_NoAction_NoActionsText()
    {
        var view = AutomationModel.Build(Settings(), RoutingState(null, null), Reach());
        Assert.Contains("действий не было", view.SelfHealingText);
    }

    // --- 3. Сценарий на поддельном шлюзе: основная цепочка эскалации ---

    [Fact]
    public async Task Scenario_FullChain_FakeGateway()
    {
        var gateway = new FakeGateway();
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data");

        // Шаг 1: основной путь — действий ядра не было.
        var step1 = AutomationModel.Build(Settings(), RoutingState(null, null), Reach());
        Assert.Contains("действий не было", step1.SelfHealingText);
        Assert.Empty(vm.EventRows);

        // Шаг 2: недоступный модуль (zapret_off) — политика применена, не сбой.
        gateway.RaiseCoreEvent(AutomationAction("enable_overrides", "youtube", "zapret_off", ok: true, seq: 1));
        var row2 = Assert.Single(vm.EventRows);
        Assert.Contains("политика применена", row2.Message);
        Assert.DoesNotContain("сбой", row2.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(EventSeverity.Warning, row2.Severity);

        // Шаг 3: успешный резерв (vpn) — эскалация применена, ресурс проверяется.
        gateway.RaiseCoreEvent(AutomationAction("enable_overrides", "youtube", "escalation", ok: true, seq: 2));
        var row3 = vm.EventRows.Last();
        Assert.Contains("доступность ресурса проверяется", row3.Message);
        Assert.DoesNotContain("сбой", row3.Message, StringComparison.OrdinalIgnoreCase);

        // Панель после применения: причина «applied» — не сбой.
        var step3 = AutomationModel.Build(Settings(), RoutingState("reconfigure_xray", "applied"), Reach());
        Assert.Contains("применено", step3.SelfHealingText);

        // Шаг 4: отказ резерва — честный «сбой».
        gateway.RaiseCoreEvent(AutomationAction("reconfigure_xray", "xray", "restart_failed", ok: false, seq: 3));
        var row4 = vm.EventRows.Last();
        Assert.Contains("отказ перезапуска (сбой)", row4.Message);

        // Шаг 5: восстановление — эскалация снята, счётчик обнулён (ядро).
        gateway.RaiseCoreEvent(AutomationAction("remove_overrides", null, "escalation_recover", ok: true, seq: 4));
        var row5 = vm.EventRows.Last();
        Assert.Contains("восстановление подтверждено", row5.Message);
        Assert.DoesNotContain("сбой", row5.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(4, vm.EventRows.Count);
    }

    // --- 4. Повторный запуск сеанса: старая ошибка не считается новой ---

    [Fact]
    public void SessionRestart_OldError_NotCountedAsNew()
    {
        // Управляемые часы: старая ошибка — T0, новый сеанс — T1 (позже окна фильтра).
        var t0 = new DateTimeOffset(2026, 12, 28, 9, 18, 0, TimeSpan.Zero);
        var t1 = t0.AddHours(2);
        var old = new EventRow("automation.action", EventSeverity.Warning, t0,
            EventMessageFormatter.Format(AutomationAction("reconfigure_xray", "xray", "restart_failed", ok: false, seq: 3)));
        var fresh = new EventRow("automation.action", EventSeverity.Warning, t1,
            EventMessageFormatter.Format(AutomationAction("enable_overrides", "youtube", "escalation", ok: true, seq: 9)));

        // Фильтр «5 минут» от T1: старая ошибка не попадает — не считается новой.
        var recent = EventFilterModel.Filter([old, fresh], EventTimeRange.Last5Minutes, null, t1);
        Assert.Single(recent);
        Assert.EndsWith("(seq 9)", recent[0].Message);

        // «Все»: старая ошибка видна, но со своей меткой времени (историческая).
        var all = EventFilterModel.Filter([old, fresh], EventTimeRange.All, null, t1);
        Assert.Equal(2, all.Count);
        Assert.Equal(t0, all[0].ReceivedAt);

        // Панель: старая причина в бюджете ядра показывается как историческая
        // («последнее действие»), а не как текущий сбой сеанса.
        var panel = AutomationModel.Build(Settings(), RoutingState("reconfigure_xray", "restart_failed"), Reach());
        Assert.Contains("последнее действие", panel.SelfHealingText);
        Assert.Contains("отказ перезапуска (сбой)", panel.SelfHealingText);
    }
}