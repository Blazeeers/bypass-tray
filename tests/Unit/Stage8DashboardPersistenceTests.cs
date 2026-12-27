using System.IO;
using System.Text.Json.Nodes;
using BypassTray.Application.Settings;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// P2-10: правки раскладки главной с экрана «Профили» (закрепить/открепить плитку или члена
/// группы, перепривязать источник, отметить/переставить в группе) и правки виджетов сохраняются
/// сразу: после команды файл клиентских настроек содержит изменение (проверка через
/// JsonClientSettingsStore — тот же механизм, что у App: SettingsChanged → store.Save).
/// Ветки «ничего не изменилось» файл не переписывают. Закрепление не переключает активный вид.
/// </summary>
public class Stage8DashboardPersistenceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "BypassTrayP210", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>Управляемое ядро: профили alpha/beta, активен alpha (harness как у Stage8ProfileGroupTests).</summary>
    private static FakeGateway Core()
    {
        var gateway = new FakeGateway();
        var profiles = new JsonObject
        {
            ["alpha"] = new JsonObject { ["name"] = "Альфа", ["rules"] = new JsonArray() },
            ["beta"] = new JsonObject { ["name"] = "Бета", ["rules"] = new JsonArray() },
        };
        gateway.InvokeHandler = (method, _) => method switch
        {
            "settings.get" => Task.FromResult<JsonNode?>(new JsonObject
            {
                ["settings"] = new JsonObject
                {
                    ["routing_profiles"] = (JsonObject)profiles.DeepClone(),
                    ["routing_catalog"] = new JsonObject(),
                    ["routing_active"] = "alpha",
                    ["automation"] = new JsonObject { ["preset"] = "manual", ["default_path"] = "direct" },
                },
                ["config_rev"] = 1,
            }),
            "settings.patch" => Task.FromResult<JsonNode?>(new JsonObject()),
            "routing.state" => Task.FromResult<JsonNode?>(new JsonObject
            {
                ["routing_active"] = "alpha",
                ["profile_pending"] = false,
            }),
            "reachability.status" => Task.FromResult<JsonNode?>(new JsonObject { ["mode"] = "off" }),
            "connection.nodes" => Task.FromResult<JsonNode?>(new JsonObject { ["nodes"] = new JsonArray() }),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        };
        return gateway;
    }

    private static MainViewModel NewVm(FakeGateway gateway, ClientSettings settings) =>
        new(gateway, @"C:\data", @"C:\data", clientSettings: settings);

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

    /// <summary>l1 (активная: graph + events) и l2 (пустая).</summary>
    private static ClientSettings SettingsWithLayouts()
    {
        var settings = new ClientSettings();
        settings.Dashboard.Layouts =
        [
            new DashboardLayoutDef
            {
                Id = "l1",
                Name = "Вид 1",
                Items =
                {
                    new DashboardItemDef { InstanceId = "i1", Kind = "graph", Span = "full" },
                    new DashboardItemDef { InstanceId = "i2", Kind = "events", Span = "half" },
                },
            },
            new DashboardLayoutDef { Id = "l2", Name = "Вид 2" },
        ];
        settings.Dashboard.ActiveLayoutId = "l1";
        return settings;
    }

    /// <summary>l1 (активная) с группой profiles g1 и заданным profileIds.</summary>
    private static ClientSettings SettingsWithGroup(params string[] profileIds)
    {
        var settings = SettingsWithLayouts();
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
        DashboardLayoutOps.FindLayout(settings.Dashboard, "l1")!.Items.Add(group);
        return settings;
    }

    /// <summary>l1 (активная) с одиночной плиткой профиля.</summary>
    private static ClientSettings SettingsWithProfileTile(string profileId, string source = @"C:\data")
    {
        var settings = new ClientSettings();
        settings.Dashboard.Layouts =
        [
            new DashboardLayoutDef
            {
                Id = "l1",
                Name = "Вид 1",
                Items =
                {
                    new DashboardItemDef
                    {
                        InstanceId = "i1",
                        Kind = DashboardKindCatalog.ProfileKind,
                        Span = "half",
                        Options = new JsonObject { ["profileId"] = profileId, ["source"] = source },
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

    // ================= 1. Закрепление одиночной плитки — сразу на диск =================

    [Fact]
    public void Pin_SingleTile_SavedImmediately_ReloadSeesTile_ActiveViewUnchanged()
    {
        var settings = SettingsWithLayouts();
        var store = new JsonClientSettingsStore(_dir);
        var saves = 0;
        var vm = NewVm(Core(), settings);
        vm.SettingsChanged += () => { saves++; store.Save(settings); };

        vm.SelectedProfile = new RoutingProfileView("beta", "Бета", 0, false, string.Empty);
        vm.SelectedPinLayoutId = "l1";
        vm.PinProfileToHomeCommand.Execute(null);

        Assert.Equal(1, saves); // запись сразу после команды, без второго действия
        var reloaded = store.Load(); // новый экземпляр ClientSettings — с диска
        var layout = DashboardLayoutOps.FindLayout(reloaded.Dashboard, "l1")!;
        var item = Assert.Single(layout.Items, i => i.Kind == DashboardKindCatalog.ProfileKind);
        Assert.Equal("beta", DashboardOptions.GetString(item, "profileId"));
        Assert.Equal(@"C:\data", DashboardOptions.GetString(item, "source"));
        Assert.Equal("l1", reloaded.Dashboard.ActiveLayoutId); // активный вид остался прежним
        Assert.Equal("beta", Tile(vm).ProfileId); // плитка и на главной (вид активный)
    }

    // ================= 2. Закрепление в НЕ активный вид =================

    [Fact]
    public void Pin_ToInactiveView_SavedThere_ActiveLayoutUnchanged()
    {
        var settings = SettingsWithLayouts();
        var store = new JsonClientSettingsStore(_dir);
        var saves = 0;
        var vm = NewVm(Core(), settings);
        vm.SettingsChanged += () => { saves++; store.Save(settings); };

        vm.SelectedProfile = new RoutingProfileView("alpha", "Альфа", 0, false, string.Empty);
        vm.SelectedPinLayoutId = "l2"; // не активный вид
        vm.PinProfileToHomeCommand.Execute(null);

        Assert.Equal(1, saves);
        var reloaded = store.Load();
        Assert.Equal("l1", reloaded.Dashboard.ActiveLayoutId); // закрепление не переключает активный вид
        Assert.Equal("l1", vm.ActiveLayoutId);
        var l2 = DashboardLayoutOps.FindLayout(reloaded.Dashboard, "l2")!;
        var item = Assert.Single(l2.Items, i => i.Kind == DashboardKindCatalog.ProfileKind);
        Assert.Equal("alpha", DashboardOptions.GetString(item, "profileId"));
        // Активный вид не тронут: плитка появится в нём, когда пользователь выберет l2.
        Assert.Equal(["graph", "events"],
            DashboardLayoutOps.FindLayout(reloaded.Dashboard, "l1")!.Items.Select(i => i.Kind));
        Assert.DoesNotContain(vm.DashboardTiles, t => t.Profile is not null);
    }

    // ================= 3. Открепление одиночной плитки =================

    [Fact]
    public void Unpin_SingleTile_SavedImmediately_ProfileUntouchedInCore()
    {
        var gateway = Core();
        var settings = SettingsWithProfileTile("alpha");
        var store = new JsonClientSettingsStore(_dir);
        var saves = 0;
        var vm = NewVm(gateway, settings);
        vm.SettingsChanged += () => { saves++; store.Save(settings); };

        vm.DashboardProfileUnpinCommand.Execute(Tile(vm));

        Assert.Equal(1, saves);
        var reloaded = store.Load();
        Assert.Empty(DashboardLayoutOps.FindLayout(reloaded.Dashboard, "l1")!.Items);
        Assert.Equal(0, gateway.InvokeCount("settings.patch")); // профиль в ядре не тронут
    }

    // ================= 4. Открепление члена группы =================

    [Fact]
    public void Unpin_GroupMember_SavedImmediately_IdsWithoutProfile()
    {
        var gateway = Core();
        var settings = SettingsWithGroup("alpha", "beta");
        var store = new JsonClientSettingsStore(_dir);
        var saves = 0;
        var vm = NewVm(gateway, settings);
        vm.SettingsChanged += () => { saves++; store.Save(settings); };

        var member = Group(vm).Tiles.Single(t => t.ProfileId == "alpha");
        vm.DashboardProfileUnpinCommand.Execute(member);

        Assert.Equal(1, saves);
        var reloaded = store.Load();
        var item = DashboardLayoutOps.FindItem(DashboardLayoutOps.FindLayout(reloaded.Dashboard, "l1")!, "g1")!;
        Assert.Equal(["beta"], DashboardOptions.GetStringList(item, "profileIds"));
        Assert.Equal(0, gateway.InvokeCount("settings.patch")); // профиль в ядре не тронут
    }

    // ================= 5. Группа: отметка и порядок =================

    [Fact]
    public async Task GroupPick_ToggleAndMove_SavedImmediately()
    {
        var settings = SettingsWithGroup("alpha");
        var store = new JsonClientSettingsStore(_dir);
        var saves = 0;
        var vm = NewVm(Core(), settings);
        vm.SettingsChanged += () => { saves++; store.Save(settings); };
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2);

        vm.ToggleGroupPick("beta", true); // отметка → [alpha, beta]
        Assert.Equal(1, saves);
        var reloaded = store.Load();
        var item = DashboardLayoutOps.FindItem(DashboardLayoutOps.FindLayout(reloaded.Dashboard, "l1")!, "g1")!;
        Assert.Equal(["alpha", "beta"], DashboardOptions.GetStringList(item, "profileIds"));

        vm.MoveGroupPick("alpha", +1); // [beta, alpha]
        Assert.Equal(2, saves);
        reloaded = store.Load();
        item = DashboardLayoutOps.FindItem(DashboardLayoutOps.FindLayout(reloaded.Dashboard, "l1")!, "g1")!;
        Assert.Equal(["beta", "alpha"], DashboardOptions.GetStringList(item, "profileIds"));
    }

    // ================= 6. Перепривязка источника =================

    [Fact]
    public void Rebind_SavedImmediately_SourceInFile()
    {
        var settings = SettingsWithProfileTile("alpha", @"D:\other"); // Foreign-плитка
        var store = new JsonClientSettingsStore(_dir);
        var saves = 0;
        var vm = NewVm(Core(), settings);
        vm.SettingsChanged += () => { saves++; store.Save(settings); };

        var tile = Tile(vm);
        Assert.True(tile.IsForeign);
        vm.DashboardProfileRebindCommand.Execute(tile);

        Assert.Equal(1, saves);
        var reloaded = store.Load();
        var item = DashboardLayoutOps.FindItem(DashboardLayoutOps.FindLayout(reloaded.Dashboard, "l1")!, "i1")!;
        Assert.Equal(@"C:\data", DashboardOptions.GetString(item, "source"));
        Assert.Equal(@"C:\data", Tile(vm).Source);
    }

    // ================= 7. Ветки «ничего не изменилось» — файл не переписывается =================

    [Fact]
    public async Task NoOpOperations_DontRewriteFile()
    {
        var settings = SettingsWithGroup("alpha");
        var store = new JsonClientSettingsStore(_dir);
        var saves = 0;
        var vm = NewVm(Core(), settings);
        vm.SettingsChanged += () => { saves++; store.Save(settings); };
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2);

        // Ничего не изменилось: отметка повтором, выход за границы, неизвестный профиль.
        vm.ToggleGroupPick("alpha", true); // уже в группе
        vm.MoveGroupPick("alpha", +1); // единственная в группе
        vm.MoveGroupPick("gamma", +1); // профиля нет в группе
        vm.ToggleGroupPick("gamma", true); // профиля нет в списке
        Assert.Equal(0, saves);
        Assert.False(File.Exists(store.FilePath)); // файл ещё не создавался

        vm.ToggleGroupPick("beta", true); // первая реальная запись
        Assert.Equal(1, saves);
        var text = File.ReadAllText(store.FilePath);

        vm.ToggleGroupPick("beta", true); // повтор — без записи
        Assert.Equal(1, saves);
        Assert.Equal(text, File.ReadAllText(store.FilePath));

        // «Уже закреплён»: второе закрепление того же профиля — без записи.
        vm.SelectedProfile = new RoutingProfileView("beta", "Бета", 0, false, string.Empty);
        vm.SelectedPinLayoutId = "l1";
        vm.PinProfileToHomeCommand.Execute(null);
        Assert.Equal(2, saves);
        var afterPin = File.ReadAllText(store.FilePath);
        var pinnedTile = Tile(vm);
        vm.PinProfileToHomeCommand.Execute(null); // уже закреплён
        Assert.Equal(2, saves);
        Assert.Equal(afterPin, File.ReadAllText(store.FilePath));

        // «Нечего откреплять»: повторное открепление уже убранной плитки — без записи.
        vm.DashboardProfileUnpinCommand.Execute(pinnedTile);
        Assert.Equal(3, saves);
        var afterUnpin = File.ReadAllText(store.FilePath);
        vm.DashboardProfileUnpinCommand.Execute(pinnedTile); // плитки в раскладке уже нет
        Assert.Equal(3, saves);
        Assert.Equal(afterUnpin, File.ReadAllText(store.FilePath));

        // Снятие отметки члена группы — реальное изменение (запись есть).
        vm.ToggleGroupPick("alpha", false);
        Assert.Equal(4, saves);
        var reloaded = store.Load();
        var groupItem = DashboardLayoutOps.FindItem(DashboardLayoutOps.FindLayout(reloaded.Dashboard, "l1")!, "g1")!;
        Assert.Equal(["beta"], DashboardOptions.GetStringList(groupItem, "profileIds"));
    }

    // ================= 8. Правки виджетов и сброс — тоже сохраняются сразу =================

    [Fact]
    public void WidgetVisibilityAndOrder_AndReset_SavedImmediately()
    {
        var settings = SettingsWithLayouts();
        var store = new JsonClientSettingsStore(_dir);
        var saves = 0;
        var vm = NewVm(Core(), settings);
        vm.SettingsChanged += () => { saves++; store.Save(settings); };

        vm.SetWidgetEnabled("i1", false); // скрыть graph
        Assert.Equal(1, saves);
        var reloaded = store.Load();
        Assert.False(DashboardLayoutOps.FindItem(DashboardLayoutOps.FindLayout(reloaded.Dashboard, "l1")!, "i1")!.Visible);

        vm.MoveWidget("i2", -1); // events на первое место
        Assert.Equal(2, saves);
        reloaded = store.Load();
        Assert.Equal(["events", "graph"],
            DashboardLayoutOps.FindLayout(reloaded.Dashboard, "l1")!.Items.Select(i => i.Kind));

        vm.MoveWidget("i2", -1); // уже на первом месте — без записи
        vm.SetWidgetEnabled("nope", true); // элемента нет — без записи
        Assert.Equal(2, saves);

        vm.ResetSettingsCommand.Execute(null); // сброс вида активной раскладки
        Assert.Equal(3, saves);
        reloaded = store.Load();
        Assert.Empty(DashboardLayoutOps.FindLayout(reloaded.Dashboard, "l1")!.Items);
        Assert.Empty(reloaded.Navigation.Hidden);
    }
}