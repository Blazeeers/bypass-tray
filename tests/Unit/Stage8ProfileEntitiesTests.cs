using System.Text.Json.Nodes;
using BypassTray.Application.Components;
using BypassTray.Application.Scenarios;
using BypassTray.Application.Settings;
using BypassTray.Application.State;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Пакет 4: профиль подключения (state.profiles/active_profile — ядро: internal/daemon/data.go
/// profiles.list/profiles.apply, settings.go ключ "profiles") и профиль маршрутизации
/// (routing_profiles/routing_active — settings.go ключи routing) — ДВЕ НЕЗАВИСИМЫЕ сущности.
/// Поток создания пишет только routing_profiles (settings.patch): профиль подключения не
/// создаётся, активное подключение не меняется. Шапка показывает профиль подключения,
/// плитка — профиль маршрутизации; подписи явные, отсутствие — конкретный текст.
/// Фейковое ядро с РАЗНЫМИ именами/id сессионного и маршрутного профиля (rabota ≠ moy).
/// </summary>
public class Stage8ProfileEntitiesTests
{
    /// <summary>
    /// Фейковое ядро: маршрутная сторона (settings.get/patch, routing.state) и сессионная
    /// (state.get: profiles/active_profile). Записи управляемые; state.profiles/active_profile
    /// поток создания трогать не должен — проверка по съёму значений.
    /// </summary>
    private sealed class Core
    {
        private JsonObject _profiles;
        private string _routingActive;
        private long _rev = 1;

        public Core(string routingActive = "")
        {
            _profiles = new JsonObject();
            _routingActive = routingActive;
            Gateway.InvokeHandler = (method, parameters) => method switch
            {
                "settings.get" => Task.FromResult<JsonNode?>(Settings()),
                "settings.patch" => Patch(parameters),
                "routing.state" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["routing_active"] = _routingActive,
                    ["profile_pending"] = false,
                }),
                // Сессионная сторона: профиль rabota, сеанс запущен (живой проход 28.12.2026).
                "state.get" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["data"] = new JsonObject
                    {
                        ["connection"] = new JsonObject { ["status"] = "running" },
                        ["profiles"] = (JsonArray)SessionProfiles.DeepClone(),
                        ["active_profile"] = SessionActive,
                    },
                }),
                "reachability.status" => Task.FromResult<JsonNode?>(new JsonObject { ["mode"] = "off" }),
                "connection.nodes" => Task.FromResult<JsonNode?>(new JsonObject { ["nodes"] = new JsonArray() }),
                _ => Task.FromResult<JsonNode?>(new JsonObject()),
            };
        }

        public FakeGateway Gateway { get; } = new();

        /// <summary>Сессионная сторона (state.get): не меняется потоком создания.</summary>
        public JsonArray SessionProfiles { get; } =
            [new JsonObject { ["id"] = "rabota", ["name"] = "Работа" }];

        public string SessionActive { get; set; } = "rabota";

        public int Patches { get; private set; }

        public List<JsonObject> PatchesSent { get; } = [];

        /// <summary>Отклонять любые патчи (отказ на шаге сохранения).</summary>
        public bool FailPatch { get; set; }

        /// <summary>Отклонять патч routing_active (отказ на шаге применения).</summary>
        public bool FailActivePatch { get; set; }

        public string RoutingActive => _routingActive;

        public void AddRoutingProfile(string id, string name) =>
            _profiles[id] = new JsonObject { ["name"] = name, ["rules"] = new JsonArray() };

        public JsonObject Settings() => new()
        {
            ["settings"] = new JsonObject
            {
                ["routing_profiles"] = (JsonObject)_profiles.DeepClone(),
                ["routing_catalog"] = new JsonObject(),
                ["routing_active"] = _routingActive,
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
            PatchesSent.Add(patch);
            if (FailActivePatch && patch.ContainsKey("routing_active"))
                throw FakeGateway.BusyWithMissing("routing_active");
            if (FailPatch)
                throw FakeGateway.BusyWithMissing("settings.patch");
            if (patch["routing_profiles"] is JsonObject profiles)
                _profiles = (JsonObject)profiles.DeepClone();
            if (patch["routing_active"] is JsonValue value && value.TryGetValue(out string? active))
                _routingActive = active;
            _rev++;
            return Task.FromResult<JsonNode?>(new JsonObject());
        }
    }

    /// <summary>Съём четырёх полей до/после: сессионная пара из state.get, маршрутная — из settings.get.</summary>
    private sealed record EntitiesCapture(string SessionProfiles, string ActiveProfile,
        string RoutingProfiles, string RoutingActive);

    private static async Task<EntitiesCapture> CaptureAsync(FakeGateway gateway)
    {
        var state = await gateway.InvokeAsync("state.get", null, CancellationToken.None);
        var data = state?["data"] as JsonObject;
        var settings = await gateway.InvokeAsync("settings.get", null, CancellationToken.None);
        var s = settings?["settings"] as JsonObject;
        var sessionProfiles = string.Join(",", (data?["profiles"] as JsonArray)?.OfType<JsonObject>()
            .Select(p => p["id"]?.GetValue<string>() ?? "?") ?? []);
        var routingProfiles = string.Join(",", s?["routing_profiles"] as JsonObject is { } obj
            ? obj.Select(kv => kv.Key + "=" + (kv.Value?["name"]?.GetValue<string>() ?? "?"))
                .OrderBy(x => x, StringComparer.Ordinal)
            : []);
        return new EntitiesCapture(
            sessionProfiles,
            data?["active_profile"]?.GetValue<string>() ?? string.Empty,
            routingProfiles,
            s?["routing_active"]?.GetValue<string>() ?? string.Empty);
    }

    private static MainViewModel NewVm(FakeGateway gateway, ClientSettings? settings = null) =>
        new(gateway, @"C:\data", @"C:\data", clientSettings: settings);

    private static DashboardProfileTileView Tile(MainViewModel vm) =>
        vm.DashboardTiles.Select(t => t.Profile).Single(t => t is not null)!;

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
                    new DashboardItemDef { InstanceId = instanceId, Kind = kind, Span = "half", Options = options },
                },
            },
        ];
        settings.Dashboard.ActiveLayoutId = "l1";
        return settings;
    }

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
        await WaitUntilAsync(() => vm.ProfilesStatusText.Contains("config_rev", StringComparison.Ordinal));
        return vm;
    }

    // ================= 1. Две независимые сущности: съём до/после =================

    [Fact]
    public async Task Entities_Independent_SaveApplyReconnect_SessionUntouched()
    {
        var core = new Core(); // маршрутных профилей нет; сессионный rabota активен
        var vm = await LoadedVmAsync(core);
        var before = await CaptureAsync(core.Gateway);

        // Сохранение (без активации): черновик «Мой» → settings.patch routing_profiles.
        vm.NewProfileName = "Мой";
        vm.CreateProfileCommand.Execute(null);
        Assert.True(vm.HasUnsavedChanges);
        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 1);
        await WaitUntilAsync(() => vm.Profiles.Any(p => p.Id == "moy"));
        var afterSave = await CaptureAsync(core.Gateway);

        // Применение: патч только routing_active.
        vm.SelectedProfile = vm.Profiles.Single(p => p.Id == "moy");
        vm.ApplyProfileCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 2);
        await WaitUntilAsync(() => vm.Profiles.Single(p => p.Id == "moy").IsActive);
        var afterApply = await CaptureAsync(core.Gateway);

        // Переподключение: кэш сброшен, значения перечитаны из ядра.
        core.Gateway.IsConnected = false;
        vm.ApplySnapshot(core.Gateway.Snapshot);
        core.Gateway.IsConnected = true;
        vm.ApplySnapshot(core.Gateway.Snapshot);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Any(p => p.Id == "moy"));
        var afterReconnect = await CaptureAsync(core.Gateway);

        // Сессионная сущность неизменна на всех этапах: state.profiles=[rabota], active_profile=rabota.
        foreach (var capture in new[] { before, afterSave, afterApply, afterReconnect })
        {
            Assert.Equal("rabota", capture.SessionProfiles);
            Assert.Equal("rabota", capture.ActiveProfile);
        }

        // Маршрутная сущность: профиль появился после сохранения, активен — после применения;
        // сохранение без активации routing_active не трогает.
        Assert.Equal(string.Empty, before.RoutingProfiles);
        Assert.Equal(string.Empty, before.RoutingActive);
        Assert.Equal("moy=Мой", afterSave.RoutingProfiles);
        Assert.Equal(string.Empty, afterSave.RoutingActive);
        Assert.Equal("moy=Мой", afterApply.RoutingProfiles);
        Assert.Equal("moy", afterApply.RoutingActive);
        Assert.Equal(afterApply.RoutingProfiles, afterReconnect.RoutingProfiles);
        Assert.Equal("moy", afterReconnect.RoutingActive);

        // Контракт ядра: создание профиля маршрутизации — settings.patch (routing_profiles/routing_active);
        // profiles.apply выбирает сессионный профиль (data.go), ключ "profiles" пишет state.profiles
        // (settings.go) — поток создания их не вызывает.
        Assert.Equal(0, core.Gateway.InvokeCount("profiles.apply"));
        Assert.All(core.PatchesSent, patch => Assert.All(patch.Select(kv => kv.Key),
            key => Assert.True(key is "routing_profiles" or "routing_active", $"неожиданный ключ патча: {key}")));
    }

    // ================= 2. Отмена: мастер и черновик ничего не создают =================

    private sealed class EmptyLocator : IComponentLocator
    {
        public Task<IReadOnlyList<ComponentHit>> SearchAsync(
            ComponentSearchOptions options, IProgress<ComponentSearchProgress>? progress,
            CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ComponentHit>>([]);

        public Task<ComponentHit> SearchOneAsync(
            string componentId, ComponentSearchOptions options, CancellationToken cancellationToken) =>
            Task.FromResult(ComponentHit.NotFound(componentId));
    }

    [Fact]
    public async Task Wizard_Cancel_CreatesNothing()
    {
        var core = new Core();
        var settings = new ClientSettings();
        var vm = new WizardViewModel(core.Gateway, @"C:\core", @"C:\data", settings, locator: new EmptyLocator());
        vm.NextCommand.Execute(null); // Ядро
        await WaitUntilAsync(() => !vm.IsBusy);
        vm.NextCommand.Execute(null); // Компоненты (поиск — пустой locator)
        await WaitUntilAsync(() => !vm.IsBusy);
        vm.SkipCommand.Execute(null); // Пропустить → Готово + завершение

        Assert.True(settings.OnboardingCompleted);
        // Мастер профиль не создаёт: ноль записей и ноль вызовов создания/выбора профиля.
        Assert.Equal(0, core.Gateway.InvokeCount("settings.patch"));
        Assert.Equal(0, core.Gateway.InvokeCount("profiles.apply"));
        Assert.Empty(core.PatchesSent);
    }

    [Fact]
    public async Task ProfileDraft_WithoutWrite_NothingCreated()
    {
        // Отмена создания профиля (уход без «Записать изменения»): черновик есть — записей ноль.
        var core = new Core();
        var vm = await LoadedVmAsync(core);
        vm.NewProfileName = "Мой";
        vm.CreateProfileCommand.Execute(null);
        Assert.True(vm.HasUnsavedChanges);
        Assert.Equal(0, core.Patches);
        Assert.Empty(core.PatchesSent);
        var capture = await CaptureAsync(core.Gateway);
        Assert.Equal(string.Empty, capture.RoutingProfiles);
    }

    // ================= 3. Отказ ядра: понятная ошибка, повтор без дублей =================

    [Fact]
    public async Task ApplyRejected_ReasonShown_RerunNoDuplicates()
    {
        var core = new Core { FailActivePatch = true }; // отказ на втором шаге (применение)
        var vm = await LoadedVmAsync(core);

        vm.NewProfileName = "Мой";
        vm.CreateProfileCommand.Execute(null);
        vm.WriteProfilesCommand.Execute(null); // первый шаг (сохранение) прошёл
        await WaitUntilAsync(() => core.Patches == 1);
        await WaitUntilAsync(() => vm.Profiles.Any(p => p.Id == "moy"));

        vm.SelectedProfile = vm.Profiles.Single(p => p.Id == "moy");
        vm.ApplyProfileCommand.Execute(null);   // второй шаг (применение) отклонён
        await WaitUntilAsync(() => core.Patches == 2);
        // Текст ошибки ставится в конце RunApplyProfileAsync (после перечитывания) — ждём его.
        await WaitUntilAsync(() => vm.ActionErrorText.Contains("Применение не выполнено", StringComparison.Ordinal));

        // Причина показана; UI не в противоречивом состоянии: профиль есть, не активен.
        Assert.Contains("Применение не выполнено", vm.ActionErrorText, StringComparison.Ordinal);
        Assert.Equal(string.Empty, core.RoutingActive);
        Assert.False(vm.Profiles.Single(p => p.Id == "moy").IsActive);

        // Повтор с тем же названием: дубль не создаётся — профиль с таким именем уже есть.
        var patchesBefore = core.Patches;
        vm.NewProfileName = "Мой";
        vm.CreateProfileCommand.Execute(null);
        Assert.Contains("уже существует", vm.ActionErrorText, StringComparison.Ordinal);
        Assert.False(vm.HasUnsavedChanges); // черновика moy-2 нет
        Assert.Equal(patchesBefore, core.Patches); // новых записей нет
        var capture = await CaptureAsync(core.Gateway);
        Assert.Equal("moy=Мой", capture.RoutingProfiles); // ровно один профиль, без moy-2
        Assert.Equal(string.Empty, capture.RoutingActive);
    }

    [Fact]
    public async Task SaveRejected_DraftKept_RetryWritesOnce_NoDuplicates()
    {
        // Отказ на первом шаге (сохранение): черновик не стёрт, ошибка понятна; повтор — одна запись.
        var core = new Core { FailPatch = true };
        var vm = await LoadedVmAsync(core);
        vm.NewProfileName = "Мой";
        vm.CreateProfileCommand.Execute(null);
        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 1);
        // Текст ошибки ставится в конце RunWriteProfilesAsync (после перечитывания) — ждём его.
        await WaitUntilAsync(() => vm.ActionErrorText.Contains("Сохранение не выполнено", StringComparison.Ordinal));

        Assert.Contains("Сохранение не выполнено", vm.ActionErrorText, StringComparison.Ordinal);
        Assert.True(vm.HasUnsavedChanges); // черновик сохранён
        Assert.Equal(string.Empty, core.RoutingActive);

        core.FailPatch = false;
        vm.WriteProfilesCommand.Execute(null); // повтор: тот же черновик
        await WaitUntilAsync(() => core.Patches == 2);
        await WaitUntilAsync(() => vm.Profiles.Any(p => p.Id == "moy"));
        var capture = await CaptureAsync(core.Gateway);
        Assert.Equal("moy=Мой", capture.RoutingProfiles); // ровно один профиль
        Assert.Equal(string.Empty, capture.RoutingActive); // сохранение не активирует
    }

    [Fact]
    public void Create_SameName_StaleUi_PatchBlockedOnFreshData()
    {
        // Уровень патча: даже если UI-данные устарели (профиль moy записан ранее),
        // повторное создание с тем же названием блокируется на СВЕЖИХ данных ядра.
        var fresh = new RoutingProfilesData(
            new Dictionary<string, RoutingProfileEntry>
            {
                ["moy"] = new RoutingProfileEntry("moy", "Мой", []),
            },
            new Dictionary<string, IReadOnlyList<string>>(), "", 5);
        var ex = Assert.Throws<InvalidOperationException>(
            () => RoutingProfilesEditor.CreateProfilePatch("moy-2", "Мой")(fresh));
        Assert.Contains("уже существует", ex.Message, StringComparison.Ordinal);
    }

    // ================= 4. Плитка «Профиль» и шапка: согласованные подписи =================

    [Fact]
    public async Task Tile_ActiveRoutingProfile_SessionRunning_NotRed_HeaderAgrees()
    {
        var core = new Core("moy");
        core.AddRoutingProfile("moy", "Мой");
        var vm = await LoadedVmAsync(core, SettingsWithItem(DashboardKindCatalog.ProfileKind,
            new JsonObject { ["profileId"] = "moy", ["source"] = @"C:\data" }));

        // Сеанс работает, профиль подключения rabota (шапка — из ответа ядра state.get).
        core.Gateway.Snapshot = core.Gateway.Snapshot with
        {
            SessionState = "running",
            Session = new StatusView("Сеанс", "запущен", StatusKind.Ok),
            Profile = new StatusView("Профиль подключения", "rabota", StatusKind.Ok),
        };
        vm.ApplySnapshot(core.Gateway.Snapshot);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Any(p => p.Id == "moy"));

        var tile = Tile(vm);
        // Плитка — профиль маршрутизации: активен, НЕ красная (причина живого прохода:
        // ResolveState смотрел routing_profiles, а шапка — active_profile; подписи были одинаковые).
        Assert.Equal(DashboardProfileTileState.Active, tile.State);
        Assert.Equal(string.Empty, tile.StateText);

        // Шапка — профиль подключения: то же поле, что в ответе ядра.
        Assert.Equal("Профиль подключения", vm.Badges[3].Name);
        Assert.Equal("rabota", vm.Badges[3].Value);
        Assert.StartsWith("Профиль подключения · rabota", vm.DashboardProfileText, StringComparison.Ordinal);

        // Переподключение: плитка не краснеет — список загружается заново из ядра.
        core.Gateway.IsConnected = false;
        vm.ApplySnapshot(core.Gateway.Snapshot);
        Assert.Equal(DashboardProfileTileState.Loading, Tile(vm).State); // незагруженный ≠ «недоступен»
        core.Gateway.IsConnected = true;
        vm.ApplySnapshot(core.Gateway.Snapshot);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => Tile(vm).State == DashboardProfileTileState.Active);
    }

    [Fact]
    public async Task Tile_MissingRoutingProfile_SpecificText_HeaderUnchanged()
    {
        var core = new Core();
        var vm = await LoadedVmAsync(core, SettingsWithItem(DashboardKindCatalog.ProfileKind,
            new JsonObject { ["profileId"] = "gone", ["source"] = @"C:\data" }));
        core.Gateway.Snapshot = core.Gateway.Snapshot with
        {
            SessionState = "running",
            Session = new StatusView("Сеанс", "запущен", StatusKind.Ok),
            Profile = new StatusView("Профиль подключения", "rabota", StatusKind.Ok),
        };
        vm.ApplySnapshot(core.Gateway.Snapshot);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.ProfilesStatusText.Contains("config_rev", StringComparison.Ordinal));

        var tile = Tile(vm);
        // Реально отсутствующий профиль маршрутизации — конкретный текст: сущность и id.
        Assert.Equal(DashboardProfileTileState.Unavailable, tile.State);
        Assert.Equal("Профиль маршрутизации «gone» недоступен", tile.StateText);
        Assert.Equal("Профиль маршрутизации «gone» недоступен", tile.Label);

        // Шапка не противоречит: профиль подключения — другая сущность, она на месте.
        Assert.Equal("Профиль подключения", vm.Badges[3].Name);
        Assert.Equal("rabota", vm.Badges[3].Value);
    }
}