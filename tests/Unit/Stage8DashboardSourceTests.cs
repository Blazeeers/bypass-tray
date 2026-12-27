using System.Text.Json.Nodes;
using BypassTray.Application.Scenarios;
using BypassTray.Application.Settings;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// P1-4: плитка профиля помнит каталог данных, из которого взята. Нормализация и сравнение
/// источников, Foreign-состояние (метка — идентификатор, клик не пишет), перепроверка источника
/// в сервисе (до чтения и после свежего чтения), миграция старых плиток, сброс кэша при смене
/// каталога/подключения, явная перепривязка, источник группы на родительском элементе.
/// </summary>
public class Stage8DashboardSourceTests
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

    /// <summary>
    /// Управляемое ядро: профили alpha/beta, активен alpha; записи и внешнее изменение списка
    /// управляемые (тот же harness, что у Stage8ProfileSwitchDraftTests).
    /// </summary>
    private sealed class Core
    {
        private JsonObject _profiles;
        private string _active;
        private long _rev = 1;

        public Core()
        {
            _profiles = new JsonObject
            {
                ["alpha"] = new JsonObject { ["name"] = "Альфа", ["rules"] = new JsonArray() },
                ["beta"] = new JsonObject { ["name"] = "Бета", ["rules"] = new JsonArray() },
            };
            _active = "alpha";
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

        /// <summary>Изменение ядра в обход клиента: профиль появится при перечитывании.</summary>
        public void ExternalProfileAdded(string id, string name) =>
            _profiles[id] = new JsonObject { ["name"] = name, ["rules"] = new JsonArray() };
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

    // ================= 1. Нормализация и сравнение источников =================

    [Fact]
    public void Source_Normalize_TrailingSeparatorAndCase_Equal_DifferentDisksNotEqual()
    {
        // Хвостовой разделитель снят; регистр и слэши не важны для сравнения (Matches), не для Normalize.
        Assert.Equal(@"C:\Data", DashboardProfileSource.Normalize(@"C:\Data\"));
        Assert.Equal(DashboardProfileSource.Normalize(@"C:\Data"), DashboardProfileSource.Normalize(@"C:\Data\"));
        Assert.True(DashboardProfileSource.Matches(@"C:\Data", "c:/data"));
        Assert.True(DashboardProfileSource.Matches(@"C:\Data\", "c:/data"));
        Assert.Equal(string.Empty, DashboardProfileSource.Normalize(null));
        Assert.Equal(string.Empty, DashboardProfileSource.Normalize("   "));
        Assert.True(DashboardProfileSource.Matches(null, ""));
        // Разные диски — разные источники; корень диска не теряет разделитель.
        Assert.False(DashboardProfileSource.Matches(@"C:\data", @"D:\data"));
        Assert.Equal(@"C:\", DashboardProfileSource.Normalize(@"C:\"));
    }

    // ================= 2. Закрепление помнит источник =================

    [Fact]
    public async Task Pin_ProfileTile_RemembersSource_MatchingSource_OkState()
    {
        var core = new Core();
        var vm = NewVm(core.Gateway);
        vm.SelectedProfile = new RoutingProfileView("beta", "Бета", 0, false, string.Empty);
        vm.SelectedPinLayoutId = DashboardPresets.SimpleId;
        vm.PinProfileToHomeCommand.Execute(null);

        var pinned = Tile(vm);
        Assert.Equal(@"C:\data", pinned.Source); // нормализованный текущий каталог
        Assert.Equal(DashboardProfileTileState.Loading, pinned.State); // список ещё не загружен

        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.DashboardTiles.Any(t =>
            t.Profile is { State: not DashboardProfileTileState.Loading }));
        var refreshed = Tile(vm);
        Assert.Equal(@"C:\data", refreshed.Source);
        Assert.Equal(DashboardProfileTileState.Ok, refreshed.State); // источник совпал — обычное состояние
    }

    // ================= 3. Иностранная плитка =================

    [Fact]
    public async Task ForeignTile_State_Label_Click_NoPatch_StatusExplains()
    {
        var core = new Core();
        var vm = NewVm(core.Gateway, SettingsWithItem(DashboardKindCatalog.ProfileKind,
            new JsonObject { ["profileId"] = "alpha", ["source"] = @"D:\other" }));
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2);

        var tile = Tile(vm);
        Assert.Equal(DashboardProfileTileState.Foreign, tile.State);
        Assert.True(tile.IsForeign);
        Assert.False(tile.CanApply); // кнопка применения неактивна
        Assert.Contains("другого каталога", tile.StateText);
        // Метка — идентификатор, а не имя из текущего каталога (оно может совпасть случайно).
        Assert.Equal("alpha", tile.Label);

        var callsBefore = core.Gateway.Calls.Count;
        vm.DashboardProfileApplyCommand.Execute(tile); // async void: ветка отказа синхронна
        Assert.Equal(callsBefore, core.Gateway.Calls.Count); // ноль обращений к ядру
        Assert.Equal(0, core.Patches);
        Assert.Contains("другому каталогу", vm.DashboardProfileStatusText);
        Assert.Contains(@"D:\other", vm.DashboardProfileStatusText);
    }

    // ================= 4. Сервис: перепроверка источника =================

    [Fact]
    public async Task Service_Apply_ForeignExpectedSource_SourceMismatch_NoCoreCalls()
    {
        var gateway = ScriptedGateway();
        gateway.InvokeHandler = (method, _) => method switch
        {
            "settings.get" => Task.FromResult<JsonNode?>(ProfilesSettings("", ("games", "Игры"))),
            "settings.patch" => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        };
        var service = new DashboardProfileService(gateway);
        var result = await service.ApplyAsync("games", @"D:\other", () => @"C:\data", CancellationToken.None);
        Assert.Equal(DashboardProfileApplyStatus.SourceMismatch, result.Status);
        Assert.Contains("другому каталогу", result.Message);
        Assert.Equal(0, gateway.InvokeCount("settings.patch"));
        Assert.Equal(0, gateway.InvokeCount("settings.get")); // до чтения дело не доходит
    }

    [Fact]
    public async Task Service_Apply_SourceChangedDuringLoad_SourceMismatch_NoPatch()
    {
        var gateway = ScriptedGateway();
        var current = @"C:\data";
        gateway.InvokeHandler = (method, _) =>
        {
            if (method == "settings.get")
            {
                current = @"D:\new"; // каталог сменился, пока шла загрузка
                return Task.FromResult<JsonNode?>(ProfilesSettings("", ("games", "Игры")));
            }
            return Task.FromResult<JsonNode?>(new JsonObject());
        };
        var service = new DashboardProfileService(gateway);
        var result = await service.ApplyAsync("games", @"C:\data", () => current, CancellationToken.None);
        Assert.Equal(DashboardProfileApplyStatus.SourceMismatch, result.Status);
        Assert.Equal(0, gateway.InvokeCount("settings.patch"));

        // Пустой текущий источник при непустом ожидаемом — чужой источник не пропускается.
        var empty = await service.ApplyAsync("games", @"C:\data", () => string.Empty, CancellationToken.None);
        Assert.Equal(DashboardProfileApplyStatus.SourceMismatch, empty.Status);
        Assert.Equal(0, gateway.InvokeCount("settings.patch"));
    }

    // ================= 5. Старые плитки без источника =================

    [Fact]
    public async Task LegacyTileWithoutSource_BoundToCurrent_MigrationSetsSource()
    {
        var core = new Core();
        var settings = SettingsWithItem(DashboardKindCatalog.ProfileKind,
            new JsonObject { ["profileId"] = "beta" }); // без «source» — старая раскладка
        var vm = NewVm(core.Gateway, settings);

        // Миграция при первой перестройке: источник проставлен в раскладке.
        var item = DashboardLayoutOps.FindItem(DashboardLayoutOps.FindLayout(settings.Dashboard, "l1")!, "i1")!;
        Assert.Equal(@"C:\data", DashboardOptions.GetString(item, "source"));

        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2);
        Assert.Equal(DashboardProfileTileState.Ok, Tile(vm).State); // считается текущей
    }

    // ================= 6. Смена каталога/подключения =================

    [Fact]
    public async Task CatalogChange_ResetsCache_TileForeign_OldDataNotShown()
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
                        InstanceId = "i1",
                        Kind = DashboardKindCatalog.ProfileKind,
                        Span = "half",
                        Options = new JsonObject { ["profileId"] = "alpha", ["source"] = @"C:\data" },
                    },
                    new DashboardItemDef
                    {
                        InstanceId = "i2",
                        Kind = DashboardKindCatalog.ProfileKind,
                        Span = "half",
                        Options = new JsonObject { ["profileId"] = "beta", ["source"] = @"D:\new" },
                    },
                },
            },
        ];
        settings.Dashboard.ActiveLayoutId = "l1";
        var vm = NewVm(core.Gateway, settings);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2);
        var before = vm.DashboardTiles.Single(t => t.InstanceId == "i1").Profile!;
        Assert.Equal(DashboardProfileTileState.Active, before.State); // источник совпал, данные текущие

        // Подключение к другому каталогу: кэш сбрасывается, источник меняется.
        core.Gateway.IsConnected = false;
        vm.CoreDirText = @"D:\new";
        vm.ConnectCoreCommand.Execute(null);
        await WaitUntilAsync(() => vm.CurrentProfileSource == @"D:\new");

        var foreign = vm.DashboardTiles.Single(t => t.InstanceId == "i1").Profile!;
        Assert.Equal(DashboardProfileTileState.Foreign, foreign.State);
        Assert.Equal("alpha", foreign.Label); // данные старого каталога не показаны
        // Плитка, привязанная к новому каталогу, — Loading (кэш сброшен), а не данные старого каталога.
        var reloading = vm.DashboardTiles.Single(t => t.InstanceId == "i2").Profile!;
        Assert.Equal(DashboardProfileTileState.Loading, reloading.State);
    }

    // ================= 7. Явная перепривязка =================

    [Fact]
    public async Task Rebind_SetsCurrentSource_UnavailableThenApplyWithExpectedSource()
    {
        var core = new Core();
        var vm = NewVm(core.Gateway, SettingsWithItem(DashboardKindCatalog.ProfileKind,
            new JsonObject { ["profileId"] = "gamma", ["source"] = @"D:\other" }));
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2);
        Assert.True(Tile(vm).IsForeign);

        vm.DashboardProfileRebindCommand.Execute(Tile(vm));
        var rebound = Tile(vm);
        Assert.Equal(@"C:\data", rebound.Source);
        Assert.False(rebound.IsForeign);
        Assert.Equal(DashboardProfileTileState.Unavailable, rebound.State); // gamma нет в текущих данных
        Assert.Contains("привязана к текущему каталогу", vm.DashboardProfileStatusText);

        core.ExternalProfileAdded("gamma", "Гамма");
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.DashboardTiles.Any(t =>
            t.Profile is { State: DashboardProfileTileState.Ok }));

        vm.DashboardProfileApplyCommand.Execute(Tile(vm));
        await WaitUntilAsync(() => core.Patches == 1);
        Assert.Equal(1, core.Patches); // применение после привязки уходит с ожидаемым источником
    }

    // ================= 8. Группа: источник на родителе =================

    [Fact]
    public async Task Group_Members_UseParentSource_ForeignGroup_AllForeign_RebindParent()
    {
        var core = new Core();
        var settings = SettingsWithItem(DashboardKindCatalog.ProfilesKind,
            new JsonObject
            {
                ["profileIds"] = new JsonArray("alpha", "beta"),
                ["source"] = @"D:\other",
            }, instanceId: "g1");
        var vm = NewVm(core.Gateway, settings);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2);

        var group = Group(vm);
        Assert.Equal(2, group.Tiles.Count);
        Assert.All(group.Tiles, t => Assert.True(t.IsForeign));
        Assert.All(group.Tiles, t => Assert.Equal(@"D:\other", t.Source));
        Assert.All(group.Tiles, t => Assert.Equal(t.ProfileId, t.Label)); // идентификатор, не имя текущего каталога

        // Перепривязка члена группы меняет источник родителя — все члены перестают быть Foreign.
        vm.DashboardProfileRebindCommand.Execute(group.Tiles[0]);
        var after = Group(vm);
        Assert.All(after.Tiles, t => Assert.False(t.IsForeign));
        Assert.All(after.Tiles, t => Assert.Equal(@"C:\data", t.Source));
    }

    /// <summary>settings.get с профилями: routing_profiles + routing_active (формат Stage3a).</summary>
    private static JsonObject ProfilesSettings(string active, params (string Id, string Name)[] profiles)
    {
        var obj = new JsonObject
        {
            ["routing_active"] = active,
            ["routing_profiles"] = new JsonObject(),
        };
        var profilesObj = (JsonObject)obj["routing_profiles"]!;
        foreach (var (id, name) in profiles)
            profilesObj[id] = new JsonObject { ["name"] = name, ["rules"] = new JsonArray() };
        return new JsonObject { ["settings"] = obj, ["config_rev"] = 1 };
    }
}