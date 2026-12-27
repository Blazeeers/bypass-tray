using System.Text.Json;
using System.Text.Json.Nodes;
using BypassTray.Application.Settings;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// P2-8: плитка «Панель действий» (kind=actions, упорядоченный actionIds) — в конструкторе
/// вместо строки id через запятую список выбранного действия с поиском, порядком и перетаскиванием;
/// правки идут только в копию черновика, «Готово» применяет атомарно, «Отмена» не оставляет следов.
/// Одиночная плитка действия (kind=action) работает как раньше.
/// </summary>
public class Stage8BuilderActionsTests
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

    /// <summary>Раскладка l1 с панелью действий a1 и заданными actionIds (пусто — опции нет).</summary>
    private static ClientSettings SettingsWithActions(params string[] actionIds)
    {
        var settings = new ClientSettings();
        var item = new DashboardItemDef
        {
            InstanceId = "a1",
            Kind = DashboardKindCatalog.ActionsKind,
            Span = "full",
            Options = new JsonObject(),
        };
        if (actionIds.Length > 0)
            item.Options["actionIds"] = new JsonArray([.. actionIds.Select(id => (JsonNode)id)]);
        settings.Dashboard.Layouts = [new DashboardLayoutDef { Id = "l1", Name = "Вид", Items = { item } }];
        settings.Dashboard.ActiveLayoutId = "l1";
        return settings;
    }

    private static DashboardBuilderViewModel NewBuilder(MainViewModel vm)
    {
        var builder = new DashboardBuilderViewModel(vm);
        builder.SaveRequested += (layouts, activeId, draft) => vm.ApplyBuilderDraft(layouts, activeId, draft);
        builder.SelectedInstanceId = "a1";
        return builder;
    }

    // ================= 1. Добавление =================

    [Fact]
    public void AddAction_AppendsInOrder_DuplicateAndEmptyIgnored_UnknownIdNotAdded()
    {
        var vm = NewVm(ScriptedGateway(), SettingsWithActions());
        var builder = NewBuilder(vm);

        builder.AddAction("a1", "open-servers");
        builder.AddAction("a1", "open-events");
        builder.AddAction("a1", "open-servers");   // дубликат — игнорируется
        builder.AddAction("a1", "");               // пустой id — игнорируется
        builder.AddAction("a1", "no-such-action"); // каталогу неизвестен — не добавляется

        Assert.Equal(["open-servers", "open-events"], builder.GetActionIds("a1"));
        Assert.Equal(["open-servers", "open-events"], builder.SelectedItem!.SelectedActions.Select(r => r.Id));
    }

    // ================= 2. Удаление =================

    [Fact]
    public void RemoveAction_RemovesOnlyTarget_KeepsOthersOrder()
    {
        var vm = NewVm(ScriptedGateway(), SettingsWithActions("open-servers", "open-events", "run-quality-check"));
        var builder = NewBuilder(vm);

        builder.RemoveAction("a1", "open-events");
        Assert.Equal(["open-servers", "run-quality-check"], builder.GetActionIds("a1"));

        builder.RemoveAction("a1", "no-such"); // такого id нет — правки нет
        Assert.Equal(["open-servers", "run-quality-check"], builder.GetActionIds("a1"));
    }

    // ================= 3. Порядок =================

    [Fact]
    public void MoveAction_ShiftsWithinBounds_MoveActionToInsertsAtTarget_Clamps()
    {
        var vm = NewVm(ScriptedGateway(), SettingsWithActions("open-servers", "open-events", "run-quality-check"));
        var builder = NewBuilder(vm);

        builder.MoveAction("a1", "open-servers", +1); // [open-events, open-servers, run-quality-check]
        Assert.Equal(["open-events", "open-servers", "run-quality-check"], builder.GetActionIds("a1"));
        builder.MoveAction("a1", "run-quality-check", +1); // уже в конце — без сдвига
        builder.MoveAction("a1", "open-events", -1); // уже в начале — без сдвига
        builder.MoveAction("a1", "no-such", +1); // нет в списке — без изменений
        Assert.Equal(["open-events", "open-servers", "run-quality-check"], builder.GetActionIds("a1"));

        // MoveActionTo: вынуть id и вставить на позицию targetIndex итогового списка.
        builder.MoveActionTo("a1", "run-quality-check", 0); // [run-quality-check, open-events, open-servers]
        Assert.Equal(["run-quality-check", "open-events", "open-servers"], builder.GetActionIds("a1"));
        builder.MoveActionTo("a1", "open-events", 2); // вынуть → вставить на 2-ю позицию итогового списка
        Assert.Equal(["run-quality-check", "open-servers", "open-events"], builder.GetActionIds("a1"));
        builder.MoveActionTo("a1", "open-servers", 99); // зажат в границы (конец)
        Assert.Equal(["run-quality-check", "open-events", "open-servers"], builder.GetActionIds("a1"));
        builder.MoveActionTo("a1", "open-servers", -5); // зажат в границы (начало)
        Assert.Equal(["open-servers", "run-quality-check", "open-events"], builder.GetActionIds("a1"));
    }

    // ================= 4. Фильтр списка «Добавить действие» =================

    [Fact]
    public void ActionFilter_FiltersAvailable_CaseInsensitive_ByIdTitleCategory_SelectedExcluded()
    {
        var vm = NewVm(ScriptedGateway(), SettingsWithActions("open-servers"));
        var builder = NewBuilder(vm);
        var item = builder.SelectedItem!;

        // Пустой фильтр — все действия, которых нет в панели (порядок каталога).
        Assert.Equal(
            ["open-profiles", "open-events", "run-quality-check", "panic-disable"],
            item.AvailableActions.Select(a => a.Id));

        item.ActionFilter = "открыть"; // подстрока заголовка, без учёта регистра
        Assert.Equal(["open-profiles"], item.AvailableActions.Select(a => a.Id)); // open-servers уже выбран

        item.ActionFilter = "провер"; // заголовок
        Assert.Equal(["run-quality-check"], item.AvailableActions.Select(a => a.Id));

        item.ActionFilter = "Навигация"; // категория
        Assert.Equal(["open-profiles", "open-events"], item.AvailableActions.Select(a => a.Id));

        item.ActionFilter = "open-"; // id
        Assert.Equal(["open-profiles", "open-events"], item.AvailableActions.Select(a => a.Id));

        item.ActionFilter = ""; // очистка — снова все
        Assert.Equal(4, item.AvailableActions.Count);
    }

    // ================= 5. Неизвестный каталогу id =================

    [Fact]
    public void UnknownActionId_ShownAsNotKnown_Removable_KeptAcrossOtherEdits()
    {
        var vm = NewVm(ScriptedGateway(), SettingsWithActions("open-servers", "gone-action"));
        var builder = NewBuilder(vm);
        var item = builder.SelectedItem!;

        Assert.Equal(["open-servers", "gone-action"], item.SelectedActions.Select(r => r.Id));
        Assert.Equal([true, false], item.SelectedActions.Select(r => r.IsKnown));
        Assert.Equal("gone-action", item.SelectedActions[1].Title); // неизвестный — Title = id

        builder.AddAction("a1", "open-events"); // другая правка — неизвестный id сохраняется
        Assert.Equal(["open-servers", "gone-action", "open-events"], builder.GetActionIds("a1"));

        builder.RemoveAction("a1", "gone-action"); // удаление работает и для неизвестного
        Assert.Equal(["open-servers", "open-events"], builder.GetActionIds("a1"));
    }

    // ================= 6. Правки только в копии =================

    [Fact]
    public void Builder_ActionEdits_OnlyDraft_UntilDone_UndoAndCancelLeaveNoTrace()
    {
        var settings = SettingsWithActions("open-servers");
        var vm = NewVm(ScriptedGateway(), settings);
        var before = JsonSerializer.Serialize(settings.Dashboard);
        var saved = 0;
        vm.SettingsChanged += () => saved++;
        var builder = NewBuilder(vm);

        builder.AddAction("a1", "open-events");
        builder.MoveAction("a1", "open-servers", +1);
        Assert.True(builder.IsDirty);
        Assert.Equal(before, JsonSerializer.Serialize(settings.Dashboard)); // настройки не тронуты
        Assert.Equal(0, saved);

        builder.Undo(); // откат переноса → [open-servers, open-events]
        builder.Undo(); // откат добавления → [open-servers]
        Assert.False(builder.IsDirty);
        Assert.Equal(before, JsonSerializer.Serialize(settings.Dashboard));

        builder.AddAction("a1", "run-quality-check"); // правка снова
        builder.Cancel(); // отмена окна — без следов
        Assert.True(builder.ClosingConfirmed);
        Assert.Equal(before, JsonSerializer.Serialize(settings.Dashboard));
        Assert.Equal(0, saved);
    }

    [Fact]
    public void Builder_Done_AppliesActionIdsInOrder_HomeRebuiltSameOrder()
    {
        var settings = SettingsWithActions("open-servers");
        var vm = NewVm(ScriptedGateway(), settings);
        var saved = 0;
        var closed = 0;
        vm.SettingsChanged += () => saved++;
        var builder = NewBuilder(vm);
        builder.CloseRequested += () => closed++;

        builder.AddAction("a1", "open-events");
        builder.AddAction("a1", "run-quality-check");
        builder.MoveAction("a1", "open-servers", +1); // [open-events, open-servers, run-quality-check]

        builder.Done();
        Assert.Equal(1, saved);
        Assert.Equal(1, closed);
        var applied = DashboardLayoutOps.FindItem(DashboardLayoutOps.FindLayout(settings.Dashboard, "l1")!, "a1")!;
        Assert.Equal(["open-events", "open-servers", "run-quality-check"], DashboardOptions.GetStringList(applied, "actionIds"));
        // Главная перестроена из применённого: кнопки в том же порядке.
        var tile = vm.DashboardTiles.Single(t => t.Kind == DashboardKindCatalog.ActionsKind);
        Assert.Equal(["open-events", "open-servers", "run-quality-check"], tile.Actions.Select(a => a.Action.Id));
    }

    // ================= 7. Регресс: одиночное действие =================

    [Fact]
    public void SingleActionTile_StillWorks_NextToActionsPanel()
    {
        var settings = new ClientSettings();
        var single = new DashboardItemDef
        {
            InstanceId = "i1",
            Kind = DashboardKindCatalog.ActionKind,
            Span = "compact",
            Options = new JsonObject { ["actionId"] = "open-servers" },
        };
        var panel = new DashboardItemDef
        {
            InstanceId = "a1",
            Kind = DashboardKindCatalog.ActionsKind,
            Span = "full",
            Options = new JsonObject { ["actionIds"] = new JsonArray("open-events") },
        };
        settings.Dashboard.Layouts = [new DashboardLayoutDef { Id = "l1", Name = "Вид", Items = { single, panel } }];
        settings.Dashboard.ActiveLayoutId = "l1";
        var vm = NewVm(ScriptedGateway(), settings);
        vm.SetActiveLayout("l1"); // пересборка плиток: каталог действий строится в конструкторе после первой перестройки

        var actionTile = vm.DashboardTiles.Single(t => t.Kind == DashboardKindCatalog.ActionKind);
        Assert.NotNull(actionTile.Action);
        Assert.Equal("open-servers", actionTile.Action!.Action.Id);
        var panelTile = vm.DashboardTiles.Single(t => t.Kind == DashboardKindCatalog.ActionsKind);
        Assert.Equal(["open-events"], panelTile.Actions.Select(a => a.Action.Id));
    }
}