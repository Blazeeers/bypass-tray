using System.Text.Json.Nodes;
using BypassTray.Application.Scenarios;
using BypassTray.Application.Settings;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// P3 (пакет 3): единая привязка быстрых действий к профилю-источнику. Источник хранится на КАЖДОЙ
/// ссылке (кнопка «source», панель «sources», группа — на родителе) и не берётся у первой плитки
/// с совпавшим profileId. Кнопка без плитки и ссылка без источника не пишут до подтверждения
/// пользователя («выберите профиль заново»); одинаковый ID профиля в подключениях A и B — ссылки A
/// не пишут в B; смена подключения во время чтения — перепроверка перед записью; миграция без
/// подключения источник не проставляет; двойной клик — одна запись; правки оформления ядру не пишут.
/// </summary>
public class Stage8DashboardLinkSourceTests
{
    private static MainViewModel NewVm(FakeGateway gateway, ClientSettings? settings = null) =>
        new(gateway, @"C:\data", @"C:\data", clientSettings: settings);

    /// <summary>
    /// Управляемое ядро: профили и активный профиль задаются тестом (подключения A и B с одинаковыми
    /// id и разными правилами — SetProfiles), записи и внешнее изменение списка управляемые.
    /// </summary>
    private sealed class Core
    {
        private JsonObject _profiles = new();
        private string _active = "alpha";
        private long _rev = 1;

        public Core()
        {
            SetProfiles(("alpha", "Альфа"), ("beta", "Бета"));
            Gateway.InvokeHandler = (method, parameters) => method switch
            {
                "settings.get" => Task.FromResult<JsonNode?>(Settings()),
                "settings.patch" => Patch(parameters),
                "routing.state" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["routing_active"] = _active,
                    ["profile_pending"] = false,
                }),
                "reachability.status" => Task.FromResult<JsonNode?>(new JsonObject { ["mode"] = "off" }),
                "connection.nodes" => Task.FromResult<JsonNode?>(new JsonObject { ["nodes"] = new JsonArray() }),
                _ => Task.FromResult<JsonNode?>(new JsonObject()),
            };
        }

        public FakeGateway Gateway { get; } = new();

        public int Patches { get; private set; }

        public string Active => _active;

        /// <summary>Состав профилей подключения: id и имя (правила — пустые; id могут совпадать между подключениями).</summary>
        public void SetProfiles(params (string Id, string Name)[] profiles)
        {
            _profiles = new JsonObject();
            foreach (var (id, name) in profiles)
                _profiles[id] = new JsonObject { ["name"] = name, ["rules"] = new JsonArray() };
        }

        /// <summary>Изменение ядра в обход клиента: профиль появится при перечитывании.</summary>
        public void ExternalProfileAdded(string id, string name) =>
            _profiles[id] = new JsonObject { ["name"] = name, ["rules"] = new JsonArray() };

        public JsonObject Settings() => new()
        {
            ["settings"] = new JsonObject
            {
                ["routing_profiles"] = (JsonObject)_profiles.DeepClone(),
                ["routing_catalog"] = new JsonObject(),
                ["routing_active"] = _active,
                ["automation"] = new JsonObject { ["preset"] = "manual", ["default_path"] = "direct" },
            },
            ["config_rev"] = _rev,
        };

        private Task<JsonNode?> Patch(JsonObject? parameters)
        {
            Patches++;
            var patch = parameters?["patch"] as JsonObject;
            if (patch is null)
                throw new InvalidOperationException("патч без поля patch");
            if (patch["routing_profiles"] is JsonObject profiles)
                _profiles = (JsonObject)profiles.DeepClone();
            if (patch["routing_active"] is JsonValue value && value.TryGetValue(out string? active))
                _active = active;
            _rev++;
            return Task.FromResult<JsonNode?>(new JsonObject());
        }
    }

    /// <summary>Раскладка с одним элементом заданного типа и опциями (пользовательская, активная).</summary>
    private static ClientSettings SettingsWithItem(string kind, JsonObject options, string instanceId = "i1")
    {
        var settings = new ClientSettings();
        settings.Dashboard.Layouts =
        [
            new DashboardLayoutDef
            {
                Id = "l1",
                Name = "Вид",
                Items =
                {
                    new DashboardItemDef
                    {
                        InstanceId = instanceId,
                        Kind = kind,
                        Span = "half",
                        Options = options,
                    },
                },
            },
        ];
        settings.Dashboard.ActiveLayoutId = "l1";
        return settings;
    }

    private static DashboardProfileTileView Tile(MainViewModel vm) =>
        vm.DashboardTiles.Select(t => t.Profile).Single(t => t is not null)!;

    private static DashboardProfilesGroupView Group(MainViewModel vm) =>
        vm.DashboardTiles.Select(t => t.ProfilesGroup).Single(g => g is not null)!;

    private static DashboardActionTileView ActionButton(MainViewModel vm) =>
        vm.DashboardTiles.Single(t => t.Action is not null).Action!;

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(5);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > limit)
                Assert.Fail("условие не достигнуто за " + limit);
            await Task.Delay(50);
        }
    }

    private static async Task<MainViewModel> LoadedVmAsync(Core core, ClientSettings? settings = null)
    {
        var vm = NewVm(core.Gateway, settings);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2);
        return vm;
    }

    // ================= 1. Кнопка без плитки: источник — свой, не null =================

    [Fact]
    public async Task ActionButtonWithoutTile_ForeignSource_NoPatch_ReSelectRequired()
    {
        var core = new Core();
        var vm = await LoadedVmAsync(core, SettingsWithItem(DashboardKindCatalog.ActionKind,
            new JsonObject { ["actionId"] = "apply-profile:beta", ["source"] = @"D:\other" }));

        // На текущем коде источник кнопки не хранится: клик уходит с null-источником и пишет профиль.
        vm.DashboardActionRunCommand.Execute(ActionButton(vm));
        await Task.Delay(200);
        Assert.Equal(0, core.Patches);
        Assert.Contains("выберите профиль заново", vm.DashboardProfileStatusText);
    }

    [Fact]
    public async Task ActionButtonWithoutTile_MatchingSource_OnePatch()
    {
        var core = new Core();
        var vm = await LoadedVmAsync(core, SettingsWithItem(DashboardKindCatalog.ActionKind,
            new JsonObject { ["actionId"] = "apply-profile:beta", ["source"] = @"C:\data" }));

        vm.DashboardActionRunCommand.Execute(ActionButton(vm));
        await WaitUntilAsync(() => core.Patches == 1);
        await Task.Delay(100);
        Assert.Equal(1, core.Patches);
        Assert.Equal("beta", core.Active);
    }

    // ================= 2. Панель действий: источник у каждой кнопки =================

    [Fact]
    public async Task ActionsPanel_PerIdSource_ForeignBlocked_MatchingApplies()
    {
        var core = new Core();
        var settings = SettingsWithItem(DashboardKindCatalog.ActionsKind, new JsonObject
        {
            ["actionIds"] = new JsonArray("apply-profile:alpha", "apply-profile:beta"),
            ["sources"] = new JsonObject
            {
                ["apply-profile:alpha"] = @"D:\other",
                ["apply-profile:beta"] = @"C:\data",
            },
        }, instanceId: "p1");
        var vm = await LoadedVmAsync(core, settings);

        var buttons = vm.DashboardTiles.Single(t => t.Actions.Count == 2).Actions;
        vm.DashboardActionRunCommand.Execute(buttons.Single(b => b.Action.Id == "apply-profile:alpha"));
        await Task.Delay(200);
        Assert.Equal(0, core.Patches); // чужая ссылка не пишет
        Assert.Contains("выберите профиль заново", vm.DashboardProfileStatusText);

        vm.DashboardActionRunCommand.Execute(buttons.Single(b => b.Action.Id == "apply-profile:beta"));
        await WaitUntilAsync(() => core.Patches == 1);
        await Task.Delay(100);
        Assert.Equal(1, core.Patches); // своя ссылка пишет
    }

    // ================= 3. Одинаковый ID в подключениях A и B =================

    [Fact]
    public async Task SameProfileIdInConnectionsAAndB_LinkFromA_BlockedInB_RebindUnblocks()
    {
        var core = new Core();
        var vm = await LoadedVmAsync(core, SettingsWithItem(DashboardKindCatalog.ActionKind,
            new JsonObject { ["actionId"] = "apply-profile:alpha", ["source"] = @"C:\data" }));

        // Подключение B: другой каталог, те же id профилей, другие правила (имена).
        core.Gateway.IsConnected = false;
        vm.CoreDirText = @"D:\new";
        vm.ConnectCoreCommand.Execute(null);
        await WaitUntilAsync(() => vm.CurrentProfileSource == @"D:\new");
        core.Gateway.IsConnected = true;
        core.SetProfiles(("alpha", "Альфа B"), ("beta", "Бета B"));
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2 && vm.DashboardTiles.Any(t => t.Action is not null));

        // В B ни одна ссылка из A не пишет до подтверждения пользователя.
        vm.DashboardActionRunCommand.Execute(ActionButton(vm));
        await Task.Delay(200);
        Assert.Equal(0, core.Patches);
        Assert.Contains("другому каталогу", vm.DashboardProfileStatusText);

        // Подтверждение: пользователь переназначает действие в конструкторе — источник перепривязывается.
        vm.OpenDashboardBuilderCommand.Execute(null);
        var builder = vm.DashboardBuilder!;
        builder.SaveRequested += (layouts, activeId, draft) => vm.ApplyBuilderDraft(layouts, activeId, draft);
        builder.SelectItem("i1");
        builder.SetActionId("i1", "apply-profile:alpha");
        builder.Done();

        vm.DashboardActionRunCommand.Execute(ActionButton(vm));
        await WaitUntilAsync(() => core.Patches == 1);
        await Task.Delay(100);
        Assert.Equal(1, core.Patches); // после подтверждения — одна запись в B
    }

    // ================= 4. Смена подключения во время чтения =================

    [Fact]
    public async Task ConnectionChangedDuringRead_NoPatch()
    {
        var core = new Core();
        var vm = await LoadedVmAsync(core, SettingsWithItem(DashboardKindCatalog.ProfileKind,
            new JsonObject { ["profileId"] = "beta", ["source"] = @"C:\data" }));

        var handler = core.Gateway.InvokeHandler!;
        core.Gateway.InvokeHandler = (method, parameters) =>
        {
            if (method == "settings.get")
                vm.CoreDirText = @"D:\new"; // каталог сменился, пока шла загрузка
            return handler(method, parameters);
        };

        vm.DashboardProfileApplyCommand.Execute(Tile(vm));
        await WaitUntilAsync(() => vm.DashboardProfileStatusText.Contains("другому каталогу"));
        await Task.Delay(100);
        Assert.Equal(0, core.Patches); // перепроверка перед записью отсекла смену подключения
    }

    // ================= 5. Отсутствующий профиль =================

    [Fact]
    public async Task MissingProfile_NoPatch()
    {
        var core = new Core();
        var vm = await LoadedVmAsync(core, SettingsWithItem(DashboardKindCatalog.ProfileKind,
            new JsonObject { ["profileId"] = "gamma", ["source"] = @"C:\data" }));

        vm.DashboardProfileApplyCommand.Execute(Tile(vm));
        await WaitUntilAsync(() => vm.DashboardProfileStatusText.Contains("недоступен"));
        Assert.Equal(0, core.Patches);
    }

    // ================= 6. Успешная перепривязка: одна запись + контрольное чтение =================

    [Fact]
    public async Task Rebind_ThenApply_OneWrite_ControlRead()
    {
        var core = new Core();
        var vm = await LoadedVmAsync(core, SettingsWithItem(DashboardKindCatalog.ProfileKind,
            new JsonObject { ["profileId"] = "gamma", ["source"] = @"D:\other" }));
        core.ExternalProfileAdded("gamma", "Гамма");

        vm.DashboardProfileRebindCommand.Execute(Tile(vm));
        var getsBefore = core.Gateway.InvokeCount("settings.get");
        vm.DashboardProfileApplyCommand.Execute(Tile(vm));
        await WaitUntilAsync(() => core.Patches == 1);
        await Task.Delay(100);
        Assert.Equal(1, core.Patches);
        Assert.True(core.Gateway.InvokeCount("settings.get") > getsBefore,
            "после записи должно быть контрольное чтение settings.get");
    }

    // ================= 7. Двойной клик — одна запись =================

    [Fact]
    public async Task DoubleClick_ProfileTile_SingleWrite()
    {
        var core = new Core();
        var vm = await LoadedVmAsync(core, SettingsWithItem(DashboardKindCatalog.ProfileKind,
            new JsonObject { ["profileId"] = "beta", ["source"] = @"C:\data" }));

        // Первый клик зависает на чтении: второй приходит во время выполнения (занятость).
        var gate = new TaskCompletionSource<JsonNode?>();
        var handler = core.Gateway.InvokeHandler!;
        core.Gateway.InvokeHandler = async (method, parameters) =>
        {
            if (method == "settings.get")
                await gate.Task;
            return await handler(method, parameters);
        };

        var tile = Tile(vm);
        vm.DashboardProfileApplyCommand.Execute(tile);
        vm.DashboardProfileApplyCommand.Execute(tile); // двойной клик
        gate.SetResult(null);
        await WaitUntilAsync(() => core.Patches == 1);
        await Task.Delay(100);
        Assert.Equal(1, core.Patches);
    }

    [Fact]
    public async Task DoubleClick_ActionButton_SingleWrite()
    {
        var core = new Core();
        var vm = await LoadedVmAsync(core, SettingsWithItem(DashboardKindCatalog.ActionKind,
            new JsonObject { ["actionId"] = "apply-profile:beta", ["source"] = @"C:\data" }));

        var gate = new TaskCompletionSource<JsonNode?>();
        var handler = core.Gateway.InvokeHandler!;
        core.Gateway.InvokeHandler = async (method, parameters) =>
        {
            if (method == "settings.get")
                await gate.Task;
            return await handler(method, parameters);
        };

        var button = ActionButton(vm);
        vm.DashboardActionRunCommand.Execute(button);
        vm.DashboardActionRunCommand.Execute(button); // двойной клик
        gate.SetResult(null);
        await WaitUntilAsync(() => core.Patches == 1);
        await Task.Delay(100);
        Assert.Equal(1, core.Patches);
    }

    // ================= 8. Смена оформления не пишет =================

    [Fact]
    public async Task BuilderAppearanceChanges_NoCoreWrites()
    {
        var core = new Core();
        var vm = await LoadedVmAsync(core);

        vm.OpenDashboardBuilderCommand.Execute(null);
        var builder = vm.DashboardBuilder!;
        builder.SaveRequested += (layouts, activeId, draft) => vm.ApplyBuilderDraft(layouts, activeId, draft);
        builder.AddKind(DashboardKindCatalog.ActionKind);
        var item = builder.Items.Single(i => i.Kind == DashboardKindCatalog.ActionKind);
        builder.AddAction(item.InstanceId, "apply-profile:beta");
        builder.SetSpan(item.InstanceId, DashboardSpan.Compact);
        builder.SetLabel(item.InstanceId, "Кнопка");
        builder.SetHideTitle(item.InstanceId, true);
        builder.Done(); // «Готово» — локальные настройки, без обращений к ядру
        await Task.Delay(200);

        Assert.Equal(0, core.Patches);
        Assert.Equal(0, core.Gateway.InvokeCount("settings.patch"));
        Assert.Equal("alpha", core.Active); // профиль не применён
    }

    // ================= 9. Миграция: без подключения источник не проставляется =================

    [Fact]
    public void Migration_Disconnected_NoSourceAssigned()
    {
        var core = new Core();
        core.Gateway.IsConnected = false;
        var settings = SettingsWithItem(DashboardKindCatalog.ProfileKind,
            new JsonObject { ["profileId"] = "beta" }); // без «source» — старая раскладка
        NewVm(core.Gateway, settings);

        var item = DashboardLayoutOps.FindItem(DashboardLayoutOps.FindLayout(settings.Dashboard, "l1")!, "i1")!;
        // Ссылка без источника не привязывается молча к неподтверждённому каталогу.
        Assert.Null(DashboardOptions.GetString(item, "source"));
    }

    // ================= 10. Группа: клик члена с чужим источником не пишет =================

    [Fact]
    public async Task GroupMember_ForeignGroup_Click_NoPatch()
    {
        var core = new Core();
        var settings = SettingsWithItem(DashboardKindCatalog.ProfilesKind,
            new JsonObject { ["profileIds"] = new JsonArray("beta"), ["source"] = @"D:\other" }, instanceId: "g1");
        var vm = await LoadedVmAsync(core, settings);

        vm.DashboardProfileApplyCommand.Execute(Group(vm).Tiles.Single());
        await Task.Delay(200);
        Assert.Equal(0, core.Patches);
        Assert.Contains("другому каталогу", vm.DashboardProfileStatusText);
    }

    // ================= 11. Плитка профиля со своим источником =================

    [Fact]
    public async Task ProfileTile_MatchingSource_Click_OnePatch()
    {
        var core = new Core();
        var vm = await LoadedVmAsync(core, SettingsWithItem(DashboardKindCatalog.ProfileKind,
            new JsonObject { ["profileId"] = "beta", ["source"] = @"C:\data" }));

        vm.DashboardProfileApplyCommand.Execute(Tile(vm));
        await WaitUntilAsync(() => core.Patches == 1);
        await Task.Delay(100);
        Assert.Equal(1, core.Patches);
        Assert.Equal("beta", core.Active);
    }
}