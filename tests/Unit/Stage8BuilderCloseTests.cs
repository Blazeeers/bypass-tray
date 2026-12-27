using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using BypassTray.Application.Settings;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// P2-7: закрытие конструктора при правках — решение принимает DashboardBuilderCloseGate,
/// окно только спрашивает и применяет: текущее закрытие отменяется, Done/Cancel и Close
/// выполняются после выхода из OnClosing. Чисто/подтверждено — закрытие обычное; «Отмена» —
/// окно остаётся, ворота свободны; «Да» — Done, окно закрывается лишь при успехе записи;
/// «Нет» — Cancel, настройки прежние; повтор в ожидании — без второго вопроса и действия.
/// </summary>
public class Stage8BuilderCloseTests
{
    private static FakeGateway ScriptedGateway()
    {
        var gateway = new FakeGateway();
        gateway.InvokeHandler = (method, _) => method switch
        {
            "routing.state" => Task.FromResult<JsonNode?>(new JsonObject { ["routing_active"] = "" }),
            "reachability.status" => Task.FromResult<JsonNode?>(new JsonObject()),
            "state.get" => Task.FromResult<JsonNode?>(new JsonObject { ["data"] = new JsonObject() }),
            "quality.nodes" => Task.FromResult<JsonNode?>(new JsonObject { ["nodes"] = new JsonArray() }),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        };
        return gateway;
    }

    private static MainViewModel NewVm(FakeGateway gateway, ClientSettings? settings = null) =>
        new(gateway, @"C:\data", @"C:\data", clientSettings: settings);

    private static ClientSettings SettingsWithLayout()
    {
        var settings = new ClientSettings();
        var layout = new DashboardLayoutDef { Id = "l1", Name = "Мой вид" };
        layout.Items.Add(new DashboardItemDef { InstanceId = "i1", Kind = "graph", Span = "full" });
        settings.Dashboard.Layouts = [layout];
        settings.Dashboard.ActiveLayoutId = "l1";
        settings.Dashboard.SchemaVersion = DashboardMigrator.CurrentSchemaVersion;
        return settings;
    }

    private static (DashboardBuilderViewModel Builder, DashboardBuilderCloseGate Gate) NewBuilder(ClientSettings settings, MainViewModel vm)
    {
        var builder = new DashboardBuilderViewModel(vm);
        builder.SaveRequested += (layouts, activeId, draft) => vm.ApplyBuilderDraft(layouts, activeId, draft);
        return (builder, new DashboardBuilderCloseGate());
    }

    [Fact]
    public void CloseGate_CleanOrConfirmed_NoIntercept_NoQuestion()
    {
        var settings = SettingsWithLayout();
        var vm = NewVm(ScriptedGateway(), settings);
        var (builder, gate) = NewBuilder(settings, vm);

        // Чисто: вопрос не задаётся, закрытие обычное (без перехвата).
        Assert.False(builder.IsDirty);
        Assert.False(gate.ShouldPrompt(builder.IsDirty, builder.ClosingConfirmed));
        var decision = gate.Decide(builder.IsDirty, builder.ClosingConfirmed, null);
        Assert.False(decision.CancelCurrentClose);
        Assert.Equal(BuilderCloseAction.None, decision.PendingAction);
        Assert.False(decision.CloseWindowAfter);
        Assert.False(gate.IsPending);

        // Подтверждено кнопкой (ClosingConfirmed) — даже при правках вопрос не повторяется.
        builder.AddKind("events");
        Assert.True(builder.IsDirty);
        builder.Cancel();
        Assert.True(builder.ClosingConfirmed);
        Assert.False(gate.ShouldPrompt(builder.IsDirty, builder.ClosingConfirmed));
        decision = gate.Decide(builder.IsDirty, builder.ClosingConfirmed, null);
        Assert.False(decision.CancelCurrentClose);
    }

    [Fact]
    public void CloseGate_Dirty_CancelAnswer_KeepsWindowOpen_EditsIntact_GateFree()
    {
        var settings = SettingsWithLayout();
        var vm = NewVm(ScriptedGateway(), settings);
        var before = JsonSerializer.Serialize(settings.Dashboard);
        var (builder, gate) = NewBuilder(settings, vm);
        builder.AddKind("events");

        Assert.True(gate.ShouldPrompt(builder.IsDirty, builder.ClosingConfirmed));
        var decision = gate.Decide(builder.IsDirty, builder.ClosingConfirmed, BuilderCloseAnswer.Cancel);
        Assert.True(decision.CancelCurrentClose); // текущее закрытие отменено
        Assert.Equal(BuilderCloseAction.None, decision.PendingAction); // ничего не вызывается
        Assert.False(decision.CloseWindowAfter); // окно не закрывается
        Assert.False(gate.IsPending); // ворота свободны — повторный запрос снова спросит
        Assert.True(gate.ShouldPrompt(builder.IsDirty, builder.ClosingConfirmed));

        Assert.Equal(before, JsonSerializer.Serialize(settings.Dashboard)); // настройки не тронуты
        Assert.True(builder.IsDirty); // правки целы
        Assert.Equal(["graph", "events"], builder.Items.Select(i => i.Kind));
    }

    [Fact]
    public void CloseGate_Dirty_Yes_DoneSuccess_ClosesOnce_EditsSaved()
    {
        var settings = SettingsWithLayout();
        var vm = NewVm(ScriptedGateway(), settings);
        var saved = 0;
        vm.SettingsChanged += () => saved++;
        var (builder, gate) = NewBuilder(settings, vm);
        builder.AddKind("events");

        var decision = gate.Decide(builder.IsDirty, builder.ClosingConfirmed, BuilderCloseAnswer.Yes);
        Assert.True(decision.CancelCurrentClose); // текущее закрытие отменено
        Assert.Equal(BuilderCloseAction.Done, decision.PendingAction);
        Assert.True(decision.CloseWindowAfter);
        Assert.True(gate.IsPending);

        // После выхода из обработчика: Done → успех → окно закрывается (один раз).
        gate.Reset();
        builder.Done();
        Assert.Equal(1, saved);
        Assert.True(builder.ClosingConfirmed);
        Assert.False(builder.IsDirty); // снимок базиса обновлён — правки применены
        Assert.True(decision.CloseWindowAfter && builder.ClosingConfirmed); // закрывать окно
    }

    [Fact]
    public void CloseGate_Dirty_Yes_SaveFails_WindowStaysOpen_ErrorShown_DraftIntact()
    {
        var settings = SettingsWithLayout();
        var vm = NewVm(ScriptedGateway(), settings);
        var before = JsonSerializer.Serialize(settings.Dashboard);
        var failSave = true;
        vm.SettingsChanged += () => { if (failSave) throw new IOException("диск полон"); };
        var (builder, gate) = NewBuilder(settings, vm);
        builder.AddKind("events");

        var decision = gate.Decide(builder.IsDirty, builder.ClosingConfirmed, BuilderCloseAnswer.Yes);
        gate.Reset();
        builder.Done();

        Assert.False(builder.ClosingConfirmed); // Done не подтвердил закрытие
        Assert.NotEmpty(builder.ErrorText); // ошибка показана
        Assert.Equal(before, JsonSerializer.Serialize(settings.Dashboard)); // секция не изменилась (откат)
        Assert.True(builder.IsDirty); // черновик цел
        Assert.False(decision.CloseWindowAfter && builder.ClosingConfirmed); // окно НЕ закрывается
    }

    [Fact]
    public void CloseGate_Dirty_No_CancelThenClose_SettingsUntouched()
    {
        var settings = SettingsWithLayout();
        var vm = NewVm(ScriptedGateway(), settings);
        var before = JsonSerializer.Serialize(settings.Dashboard);
        var (builder, gate) = NewBuilder(settings, vm);
        builder.AddKind("events");

        var decision = gate.Decide(builder.IsDirty, builder.ClosingConfirmed, BuilderCloseAnswer.No);
        Assert.True(decision.CancelCurrentClose);
        Assert.Equal(BuilderCloseAction.Cancel, decision.PendingAction);

        gate.Reset();
        builder.Cancel();
        Assert.True(builder.ClosingConfirmed); // окно закрывается после Cancel
        Assert.True(decision.CloseWindowAfter && builder.ClosingConfirmed);
        Assert.Equal(before, JsonSerializer.Serialize(settings.Dashboard)); // _clientSettings.Dashboard не изменён
    }

    [Fact]
    public void CloseGate_PendingRepeat_NoSecondQuestion_NoSecondAction()
    {
        var settings = SettingsWithLayout();
        var vm = NewVm(ScriptedGateway(), settings);
        var saved = 0;
        vm.SettingsChanged += () => saved++;
        var (builder, gate) = NewBuilder(settings, vm);
        builder.AddKind("events");

        var first = gate.Decide(builder.IsDirty, builder.ClosingConfirmed, BuilderCloseAnswer.Yes);
        Assert.True(first.CancelCurrentClose);
        Assert.True(gate.IsPending);
        Assert.False(gate.ShouldPrompt(builder.IsDirty, builder.ClosingConfirmed)); // повторный запрос не спрашивает

        var second = gate.Decide(builder.IsDirty, builder.ClosingConfirmed, null); // повторное закрытие в ожидании
        Assert.True(second.CancelCurrentClose); // перехват есть
        Assert.Equal(BuilderCloseAction.None, second.PendingAction); // без второго вопроса и без второго вызова Done/Cancel
        Assert.False(second.CloseWindowAfter);

        gate.Reset();
        builder.Done(); // действие выполняется один раз
        Assert.Equal(1, saved);
        Assert.True(builder.ClosingConfirmed);
    }
}