using System.Text.Json;
using System.Text.Json.Nodes;
using BypassTray.Application.Scenarios;
using BypassTray.Application.Settings;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// P2-6: «Избранные профили» — плитка-группа kind=profiles с упорядоченным profileIds.
/// Экран «Профили»: отметка/порядок в блоке «Избранные профили» (вид — как у «Закрепить на
/// главной»); конструктор правит состав группы только в копии черновика; «Готово» применяет
/// атомарно. Одиночное закрепление (RunPinProfileToHome) и источник группы на родителе не сломаны.
/// </summary>
public class Stage8ProfileGroupTests
{
    private static MainViewModel NewVm(FakeGateway gateway, ClientSettings? settings = null) =>
        new(gateway, @"C:\data", @"C:\data", clientSettings: settings);

    /// <summary>
    /// Управляемое ядро: профили alpha/beta, активен alpha (тот же harness, что у
    /// Stage8DashboardSourceTests); записи в ядро считаются (профиль не должен удаляться).
    /// </summary>
    private sealed class Core
    {
        private JsonObject _profiles;
        private string _active;

        public Core()
        {
            _profiles = new JsonObject
            {
                ["alpha"] = new JsonObject { ["name"] = "Альфа", ["rules"] = new JsonArray() },
                ["beta"] = new JsonObject { ["name"] = "Бета", ["rules"] = new JsonArray() },
            };
            _active = "alpha";
            Gateway.InvokeHandler = (method, _) => method switch
            {
                "settings.get" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["settings"] = new JsonObject
                    {
                        ["routing_profiles"] = (JsonObject)_profiles.DeepClone(),
                        ["routing_catalog"] = new JsonObject(),
                        ["routing_active"] = _active,
                        ["automation"] = new JsonObject { ["preset"] = "manual", ["default_path"] = "direct" },
                    },
                    ["config_rev"] = 1,
                }),
                "settings.patch" => Task.FromResult<JsonNode?>(Patch()),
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

        private JsonObject Patch()
        {
            Patches++;
            return new JsonObject();
        }
    }

    /// <summary>Раскладки l1 (активная) и l2; в l1 — группа profiles с заданным profileIds.</summary>
    private static ClientSettings SettingsWithGroup(params string[] profileIds)
    {
        var settings = new ClientSettings();
        var group = new DashboardItemDef
        {
            InstanceId = "g1",
            Kind = DashboardKindCatalog.ProfilesKind,
            Span = "full",
            Options = new JsonObject
            {
                ["profileIds"] = new JsonArray([.. profileIds.Select(id => (JsonNode)id)]),
                ["source"] = @"C:\data",
            },
        };
        settings.Dashboard.Layouts =
        [
            new DashboardLayoutDef { Id = "l1", Name = "Вид 1", Items = { group } },
            new DashboardLayoutDef { Id = "l2", Name = "Вид 2" },
        ];
        settings.Dashboard.ActiveLayoutId = "l1";
        return settings;
    }

    private static DashboardItemDef GroupItem(ClientSettings settings, string layoutId = "l1") =>
        DashboardLayoutOps.FindItem(DashboardLayoutOps.FindLayout(settings.Dashboard, layoutId)!, "g1")!;

    private static DashboardProfilesGroupView Group(MainViewModel vm) =>
        vm.DashboardTiles.Select(t => t.ProfilesGroup).Single(g => g is not null)!;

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

    // ================= 1. Создание группы отметкой =================

    [Fact]
    public async Task ToggleGroupPick_NoGroupInTargetView_CreatesProfilesItem_WithSourceAndOrder()
    {
        var core = new Core();
        var settings = new ClientSettings();
        settings.Dashboard.Layouts =
        [
            new DashboardLayoutDef { Id = "l1", Name = "Вид 1" },
            new DashboardLayoutDef { Id = "l2", Name = "Вид 2" },
        ];
        settings.Dashboard.ActiveLayoutId = "l1";
        var vm = NewVm(core.Gateway, settings);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2);

        // Группа создаётся в выбранном виде (SelectedPinLayoutId), а не в активном.
        vm.SelectedPinLayoutId = "l2";
        vm.ToggleGroupPick("alpha", true);
        var layout = DashboardLayoutOps.FindLayout(settings.Dashboard, "l2")!;
        var item = Assert.Single(layout.Items, i => i.Kind == DashboardKindCatalog.ProfilesKind);
        Assert.Equal(["alpha"], DashboardOptions.GetStringList(item, "profileIds"));
        Assert.Equal(@"C:\data", DashboardOptions.GetString(item, "source")); // текущий каталог данных
        Assert.Equal(DashboardSpanParsing.FullValue, item.Span);
        // P2-10: создание группы в другом виде не переключает активный вид.
        Assert.Equal("l1", settings.Dashboard.ActiveLayoutId);
        Assert.Equal("l1", vm.ActiveLayoutId);
        Assert.Empty(DashboardLayoutOps.FindLayout(settings.Dashboard, "l1")!.Items); // активный вид не тронут

        vm.ToggleGroupPick("beta", true); // дописывается в конец
        vm.ToggleGroupPick("beta", true); // повтор — без дубликата
        vm.ToggleGroupPick("gamma", true); // профиля нет в списке — ничего не меняется
        Assert.Equal(["alpha", "beta"], DashboardOptions.GetStringList(item, "profileIds"));
    }

    // ================= 2. Снятие отметки =================

    [Fact]
    public async Task ToggleGroupPick_Uncheck_RemovesId_KeepsOthersOrder_ItemStays_ProfileNotDeleted()
    {
        var core = new Core();
        var settings = SettingsWithGroup("alpha", "beta");
        var vm = NewVm(core.Gateway, settings);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2);

        vm.ToggleGroupPick("alpha", false);
        Assert.Equal(["beta"], DashboardOptions.GetStringList(GroupItem(settings), "profileIds"));

        vm.ToggleGroupPick("beta", false); // снятие всех: элемент остаётся, список пуст
        var item = GroupItem(settings);
        Assert.Equal(DashboardKindCatalog.ProfilesKind, item.Kind);
        Assert.Empty(DashboardOptions.GetStringList(item, "profileIds"));
        Assert.False(Group(vm).HasSelection); // на главной — «Выбрать профили»
        Assert.Equal(2, vm.Profiles.Count); // профили не удалены
        Assert.Equal(0, core.Patches); // ни одной записи в ядро
    }

    // ================= 3. Порядок =================

    [Fact]
    public async Task MoveGroupPick_Reorders_WithinBounds_UnknownProfileNoop()
    {
        var core = new Core();
        var settings = SettingsWithGroup("alpha", "beta");
        var vm = NewVm(core.Gateway, settings);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2);

        vm.MoveGroupPick("alpha", +1); // alpha с 0-й позиции на 1-ю → [beta, alpha]
        Assert.Equal(["beta", "alpha"], DashboardOptions.GetStringList(GroupItem(settings), "profileIds"));
        vm.MoveGroupPick("alpha", +1); // уже в конце — без сдвига
        Assert.Equal(["beta", "alpha"], DashboardOptions.GetStringList(GroupItem(settings), "profileIds"));
        vm.MoveGroupPick("beta", +1); // beta с 0-й позиции на 1-ю → [alpha, beta]
        Assert.Equal(["alpha", "beta"], DashboardOptions.GetStringList(GroupItem(settings), "profileIds"));
        vm.MoveGroupPick("alpha", -1); // alpha уже в начале — без сдвига
        Assert.Equal(["alpha", "beta"], DashboardOptions.GetStringList(GroupItem(settings), "profileIds"));
        vm.MoveGroupPick("gamma", +1); // профиля нет в группе — без изменений
        Assert.Equal(["alpha", "beta"], DashboardOptions.GetStringList(GroupItem(settings), "profileIds"));
    }

    // ================= 4. Список строк экрана «Профили» =================

    [Fact]
    public async Task GroupPickItems_AllProfiles_CheckedInGroupOrderThenRest_RebuildsOnViewSwitch()
    {
        var core = new Core();
        var settings = SettingsWithGroup("beta"); // в группе только beta
        var vm = NewVm(core.Gateway, settings);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2);

        vm.SelectedPinLayoutId = "l1";
        // Отмеченные — в порядке profileIds, затем остальные в порядке списка профилей.
        Assert.Equal(["beta", "alpha"], vm.GroupPickItems.Select(p => p.ProfileId));
        Assert.Equal([true, false], vm.GroupPickItems.Select(p => p.IsIncluded));
        Assert.Equal([false, false], vm.GroupPickItems.Select(p => p.CanMoveUp)); // beta — единственная в группе
        Assert.Equal([false, false], vm.GroupPickItems.Select(p => p.CanMoveDown));

        // Отметка через строку списка: профиль добавляется в конец группы, список пересобирается.
        vm.GroupPickItems.Single(p => p.ProfileId == "alpha").IsIncluded = true;
        Assert.Equal(["beta", "alpha"], vm.GroupPickItems.Select(p => p.ProfileId));
        Assert.Equal([true, true], vm.GroupPickItems.Select(p => p.IsIncluded));
        Assert.Equal([false, true], vm.GroupPickItems.Select(p => p.CanMoveUp)); // alpha — вторая
        Assert.Equal([true, false], vm.GroupPickItems.Select(p => p.CanMoveDown)); // beta — первая
        Assert.Equal(["beta", "alpha"], DashboardOptions.GetStringList(GroupItem(settings), "profileIds"));

        // Смена вида: у l2 группы нет — ничего не отмечено (список пересобран).
        vm.SelectedPinLayoutId = "l2";
        Assert.All(vm.GroupPickItems, p => Assert.False(p.IsIncluded));
        // Готовый вид «Мои профили»: элемент profiles без profileIds — тоже ничего не отмечено.
        vm.SelectedPinLayoutId = DashboardPresets.ProfilesId;
        Assert.Equal(2, vm.GroupPickItems.Count);
        Assert.All(vm.GroupPickItems, p => Assert.False(p.IsIncluded));
    }

    // ================= 5. Плитки группы на главной =================

    [Fact]
    public async Task GroupTiles_FollowProfileIdsOrder_AfterRebuild_StateAndSourceCorrect()
    {
        var core = new Core();
        var settings = SettingsWithGroup("alpha", "beta");
        var vm = NewVm(core.Gateway, settings);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2);

        var group = Group(vm);
        Assert.Equal(["alpha", "beta"], group.Tiles.Select(t => t.ProfileId));
        Assert.All(group.Tiles, t => Assert.Equal(@"C:\data", t.Source)); // источник — на родителе
        Assert.Equal(DashboardProfileTileState.Active, group.Tiles[0].State); // alpha активен
        Assert.Equal(DashboardProfileTileState.Ok, group.Tiles[1].State);

        vm.MoveGroupPick("alpha", +1); // перестройка главной — плитки в новом порядке
        var after = Group(vm);
        Assert.Equal(["beta", "alpha"], after.Tiles.Select(t => t.ProfileId));
        Assert.All(after.Tiles, t => Assert.Equal(@"C:\data", t.Source));
    }

    // ================= 6. Конструктор: правки только в копии =================

    [Fact]
    public async Task Builder_GroupMemberEdits_OnlyDraft_UntilDone_UndoAndCancelLeaveNoTrace()
    {
        var core = new Core();
        var settings = SettingsWithGroup("alpha", "beta");
        var vm = NewVm(core.Gateway, settings);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2);
        var before = JsonSerializer.Serialize(settings.Dashboard);
        var saved = 0;
        vm.SettingsChanged += () => saved++;

        var builder = new DashboardBuilderViewModel(vm);
        builder.SaveRequested += (layouts, activeId, draft) => vm.ApplyBuilderDraft(layouts, activeId, draft);
        var item = builder.Items.Single(i => i.IsProfilesKind);
        builder.SelectedInstanceId = item.InstanceId;

        // Состав группы: отмеченные в порядке profileIds, затем остальные.
        Assert.Equal(["alpha", "beta"], builder.SelectedItem!.GroupMembers.Select(m => m.ProfileId));
        Assert.Equal([true, true], builder.SelectedItem.GroupMembers.Select(m => m.IsIncluded));

        builder.MoveGroupMember(item.InstanceId, "alpha", +1); // [beta, alpha]
        builder.SetGroupMemberIncluded(item.InstanceId, "beta", false); // [alpha]
        Assert.True(builder.IsDirty);
        Assert.Equal(before, JsonSerializer.Serialize(settings.Dashboard)); // настройки не тронуты
        Assert.Equal(0, saved);
        var members = builder.SelectedItem!.GroupMembers;
        Assert.Equal(["alpha"], members.Where(m => m.IsIncluded).Select(m => m.ProfileId));
        Assert.Equal(["beta"], members.Where(m => !m.IsIncluded).Select(m => m.ProfileId));

        builder.Undo(); // [beta, alpha]
        builder.Undo(); // [alpha, beta] — возврат к снимку
        Assert.False(builder.IsDirty);
        Assert.Equal(before, JsonSerializer.Serialize(settings.Dashboard));

        builder.MoveGroupMember(item.InstanceId, "alpha", +1); // правка снова
        builder.Cancel(); // отмена окна — без следов
        Assert.True(builder.ClosingConfirmed);
        Assert.Equal(before, JsonSerializer.Serialize(settings.Dashboard));
        Assert.Equal(0, saved);
    }

    [Fact]
    public async Task Builder_FirstProfileAdd_SetsSourceOnItem_OnlyInDraft()
    {
        var core = new Core();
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
                        InstanceId = "g1",
                        Kind = DashboardKindCatalog.ProfilesKind,
                        Span = "full",
                    }, // без source и profileIds
                },
            },
        ];
        settings.Dashboard.ActiveLayoutId = "l1";
        var vm = NewVm(core.Gateway, settings);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2);
        var before = JsonSerializer.Serialize(settings.Dashboard);

        var builder = new DashboardBuilderViewModel(vm);
        builder.SaveRequested += (layouts, activeId, draft) => vm.ApplyBuilderDraft(layouts, activeId, draft);
        builder.SelectedInstanceId = "g1";
        builder.SetGroupMemberIncluded("g1", "alpha", true);
        Assert.Equal(before, JsonSerializer.Serialize(settings.Dashboard)); // до «Готово» настройки не тронуты

        builder.Done();
        var applied = DashboardLayoutOps.FindItem(DashboardLayoutOps.FindLayout(settings.Dashboard, "l1")!, "g1")!;
        Assert.Equal(["alpha"], DashboardOptions.GetStringList(applied, "profileIds"));
        Assert.Equal(@"C:\data", DashboardOptions.GetString(applied, "source")); // первый профиль — источник проставлен
    }

    [Fact]
    public async Task Builder_Done_AppliesProfileIdsAndOrder_Atomic()
    {
        var core = new Core();
        var settings = SettingsWithGroup("alpha", "beta");
        var vm = NewVm(core.Gateway, settings);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2);
        var saved = 0;
        var closed = 0;
        vm.SettingsChanged += () => saved++;

        var builder = new DashboardBuilderViewModel(vm);
        builder.SaveRequested += (layouts, activeId, draft) => vm.ApplyBuilderDraft(layouts, activeId, draft);
        builder.CloseRequested += () => closed++;
        builder.SelectedInstanceId = "g1";
        builder.MoveGroupMember("g1", "alpha", +1); // [beta, alpha]
        builder.SetGroupMemberIncluded("g1", "beta", false); // [alpha]

        builder.Done();
        Assert.Equal(1, saved);
        Assert.Equal(1, closed);
        var applied = GroupItem(settings);
        Assert.Equal(["alpha"], DashboardOptions.GetStringList(applied, "profileIds"));
        Assert.Equal(@"C:\data", DashboardOptions.GetString(applied, "source")); // источник родителя сохранён
        Assert.Equal(["alpha"], Group(vm).Tiles.Select(t => t.ProfileId)); // главная перестроена из применённого
    }

    // ================= 7. Регресс: одиночное закрепление и группа =================

    [Fact]
    public async Task PinProfileToHome_SingleTile_StillWorks_AlongsideGroup()
    {
        var core = new Core();
        var settings = new ClientSettings();
        settings.Dashboard.Layouts =
        [
            new DashboardLayoutDef
            {
                Id = "l1",
                Name = "Вид",
                Items =
                {
                    new DashboardItemDef { InstanceId = "i1", Kind = "graph", Span = "full" },
                },
            },
        ];
        settings.Dashboard.ActiveLayoutId = "l1";
        var vm = NewVm(core.Gateway, settings);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2);

        vm.SelectedProfile = vm.Profiles.Single(p => p.Id == "beta");
        vm.PinProfileToHomeCommand.Execute(null);
        var tile = vm.DashboardTiles.Select(t => t.Profile).Single(t => t is not null)!;
        Assert.Equal("beta", tile.ProfileId);
        Assert.Equal(@"C:\data", tile.Source);

        // Группа рядом: одиночная плитка не мешает creation группы и наоборот.
        vm.ToggleGroupPick("alpha", true);
        var group = Group(vm);
        Assert.Equal(["alpha"], group.Tiles.Select(t => t.ProfileId));
        Assert.NotNull(vm.DashboardTiles.Select(t => t.Profile).Single(t => t is not null));
    }
}