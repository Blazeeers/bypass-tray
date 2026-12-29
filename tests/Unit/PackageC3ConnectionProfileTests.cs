using System.Text.Json.Nodes;
using BypassTray.App.ViewModels;
using BypassTray.Application.Navigation;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Пакет C3: профиль подключения (сессии) и режим подключения (mode) в UI —
/// создание через settings.patch полным списком profiles, применение profiles.apply,
/// сохранение mode, STALE_REVISION → один повтор, пустой список → подсказка,
/// «Настроить» при нехватке mode/active_profile → «Профили» (или «Узлы VPN» при пустом каталоге),
/// routing-профиль после «Сохранить» → «Применить» активна без перевыбора строки.
/// </summary>
public class PackageC3ConnectionProfileTests
{
    private static MainViewModel NewVm(FakeGateway gateway) =>
        new(gateway, @"C:\data", @"C:\data", clientSettings: null);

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

    /// <summary>
    /// Управляемое ядро профиля подключения: profiles.list/settings.get/settings.patch/profiles.apply;
    /// ревизия растёт с каждой успешной записью; STALE_REVISION управляемый (один раз или всегда).
    /// </summary>
    private sealed class Core
    {
        private JsonArray _profiles = [];
        private string _active = string.Empty;
        private long _rev = 1;

        public Core(string? mode = null, long rev = 1)
        {
            Mode = mode;
            _rev = rev;
            Gateway.InvokeHandler = (method, parameters) => method switch
            {
                "profiles.list" => Task.FromResult<JsonNode?>(List()),
                "settings.get" => Task.FromResult<JsonNode?>(Settings()),
                "settings.patch" => Patch(parameters),
                "profiles.apply" => Apply(parameters),
                "routing.state" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["routing_active"] = string.Empty,
                    ["profile_pending"] = false,
                }),
                "reachability.status" => Task.FromResult<JsonNode?>(new JsonObject { ["mode"] = "off" }),
                "connection.nodes" => Task.FromResult<JsonNode?>(new JsonObject { ["nodes"] = new JsonArray() }),
                _ => Task.FromResult<JsonNode?>(new JsonObject()),
            };
        }

        public FakeGateway Gateway { get; } = new();

        public string? Mode { get; set; }

        public int Patches { get; private set; }

        public int Applies { get; private set; }

        public JsonObject? LastPatch { get; private set; }

        public long? LastExpectedRev { get; private set; }

        public string? LastOperationId { get; private set; }

        public string? LastApplyProfileId { get; private set; }

        public long? LastApplyRev { get; private set; }

        /// <summary>Первая запись — STALE_REVISION (ревизия не растёт), вторая проходит.</summary>
        public bool StaleOnce { get; set; }

        /// <summary>Все записи — STALE_REVISION.</summary>
        public bool StaleAlways { get; set; }

        public void AddProfile(string id, string name) =>
            _profiles.Add(new JsonObject { ["id"] = id, ["name"] = name });

        private JsonObject List() => new()
        {
            ["profiles"] = (JsonArray)_profiles.DeepClone(),
            ["config_rev"] = _rev,
            ["active_profile"] = _active,
        };

        private JsonObject Settings() => new()
        {
            ["settings"] = new JsonObject
            {
                ["mode"] = Mode,
                ["profiles"] = (JsonArray)_profiles.DeepClone(),
            },
            ["config_rev"] = _rev,
        };

        private Task<JsonNode?> Patch(JsonObject? parameters)
        {
            Patches++;
            if (StaleAlways || (StaleOnce && Patches == 1))
                throw FakeGateway.StaleRevisionError();
            LastOperationId = parameters?["operation_id"]?.GetValue<string>();
            LastExpectedRev = parameters?["expected_config_rev"]?.GetValue<long>();
            LastPatch = parameters?["patch"] as JsonObject;
            if (LastPatch is null)
                throw new InvalidOperationException("патч без поля patch");
            if (LastPatch["profiles"] is JsonArray profiles)
                _profiles = (JsonArray)profiles.DeepClone();
            if (LastPatch["mode"] is JsonValue modeValue && modeValue.TryGetValue(out string? mode))
                Mode = mode;
            _rev++;
            return Task.FromResult<JsonNode?>(new JsonObject());
        }

        private Task<JsonNode?> Apply(JsonObject? parameters)
        {
            Applies++;
            if (StaleAlways || (StaleOnce && Applies == 1))
                throw FakeGateway.StaleRevisionError();
            LastApplyProfileId = parameters?["profile_id"]?.GetValue<string>();
            LastApplyRev = parameters?["expected_config_rev"]?.GetValue<long>();
            _active = LastApplyProfileId ?? string.Empty;
            _rev++;
            return Task.FromResult<JsonNode?>(new JsonObject());
        }
    }

    private static async Task<MainViewModel> LoadedVm(Core core)
    {
        var vm = NewVm(core.Gateway);
        vm.RefreshConnectionProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.ConnectionProfilesStatusText.Contains("config_rev", StringComparison.Ordinal));
        return vm;
    }

    // ================= 1. Создание профиля подключения =================

    [Fact]
    public async Task CreateProfile_SendsFullListAndFreshRev()
    {
        var core = new Core(rev: 5);
        core.AddProfile("old", "Старый");
        var vm = await LoadedVm(core);

        vm.NewConnectionProfileName = "Работа";
        Assert.Equal("rabota", vm.NewConnectionProfileIdPreview);
        vm.CreateConnectionProfileCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 1);

        var patch = core.LastPatch!;
        var list = Assert.IsType<JsonArray>(patch["profiles"]);
        Assert.Equal(2, list.Count); // полный список: текущие + новый
        Assert.Equal("old", list[0]!["id"]!.GetValue<string>());
        Assert.Equal("Старый", list[0]!["name"]!.GetValue<string>());
        Assert.Equal("rabota", list[1]!["id"]!.GetValue<string>());
        Assert.Equal("Работа", list[1]!["name"]!.GetValue<string>());
        Assert.Equal(5, core.LastExpectedRev); // expected_config_rev из свежего чтения
        Assert.False(string.IsNullOrEmpty(core.LastOperationId), "operation_id уникален и передан");
        Assert.Equal(string.Empty, vm.ConnectionProfilesErrorText);
        await WaitUntilAsync(() => vm.ConnectionProfiles.Any(p => p.Id == "rabota"));
    }

    [Fact]
    public async Task CreateProfile_SameName_Rejected_WithoutPatch()
    {
        var core = new Core();
        core.AddProfile("rabota", "Работа");
        var vm = await LoadedVm(core);

        vm.NewConnectionProfileName = "работа"; // регистр не важен — дубль названия
        vm.CreateConnectionProfileCommand.Execute(null);
        await WaitUntilAsync(() => vm.ConnectionProfilesErrorText.Length > 0);
        Assert.Contains("уже существует", vm.ConnectionProfilesErrorText);
        Assert.Equal(0, core.Patches); // данные не меняются при ошибке
    }

    // ================= 2. Применение профиля подключения =================

    [Fact]
    public async Task ApplyProfile_SendsProfilesApply_WithFreshRev()
    {
        var core = new Core(rev: 7);
        core.AddProfile("rabota", "Работа");
        core.AddProfile("ucheba", "Учёба");
        var vm = await LoadedVm(core);

        vm.SelectedConnectionProfile = vm.ConnectionProfiles.Single(p => p.Id == "ucheba");
        vm.ApplyConnectionProfileCommand.Execute(null);
        await WaitUntilAsync(() => core.Applies == 1);

        Assert.Equal("ucheba", core.LastApplyProfileId);
        Assert.Equal(7, core.LastApplyRev);
        await WaitUntilAsync(() => vm.ConnectionProfiles.Single(p => p.Id == "ucheba").IsActive);
        Assert.Equal(string.Empty, vm.ConnectionProfilesErrorText);
    }

    [Fact]
    public void ApplyProfile_ActiveSelection_ButtonDisabled()
    {
        var vm = NewVm(new FakeGateway());
        vm.SelectedConnectionProfile = new ConnectionProfileView("rabota", "Работа", IsActive: true);
        Assert.False(vm.ApplyConnectionProfileCommand.CanExecute(null));

        vm.SelectedConnectionProfile = new ConnectionProfileView("ucheba", "Учёба", IsActive: false);
        Assert.True(vm.ApplyConnectionProfileCommand.CanExecute(null));
    }

    // ================= 3. Режим подключения (mode) =================

    [Fact]
    public async Task Mode_BlockedToAll_SendsModePatch()
    {
        var core = new Core(mode: "blocked", rev: 3);
        var vm = await LoadedVm(core);
        Assert.Equal("blocked", vm.SelectedConnectionModeId);
        Assert.Contains("blocked", vm.ConnectionModeCurrentText);

        vm.SelectedConnectionModeId = "all";
        vm.SaveConnectionModeCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 1);

        Assert.Equal("all", core.LastPatch!["mode"]!.GetValue<string>());
        Assert.Equal(3, core.LastExpectedRev);
        Assert.Equal(string.Empty, vm.ConnectionProfilesErrorText);
        await WaitUntilAsync(() => vm.ConnectionModeCurrentText.Contains("all", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Mode_Missing_ShowsNotSet_AndSaveDisabled()
    {
        var core = new Core(); // mode отсутствует (свежий data-dir)
        var vm = await LoadedVm(core);
        Assert.Contains("не задан", vm.ConnectionModeCurrentText);
        Assert.Null(vm.SelectedConnectionModeId);
        Assert.False(vm.SaveConnectionModeCommand.CanExecute(null));

        vm.SelectedConnectionModeId = "blocked";
        Assert.True(vm.SaveConnectionModeCommand.CanExecute(null));
    }

    // ================= 4. STALE_REVISION: один повтор =================

    [Fact]
    public async Task StaleRevision_RetriesOnce_WithFreshRev()
    {
        var core = new Core { StaleOnce = true };
        var vm = await LoadedVm(core);

        vm.NewConnectionProfileName = "Работа";
        vm.CreateConnectionProfileCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 2);

        Assert.Equal(string.Empty, vm.ConnectionProfilesErrorText); // повтор прошёл — ошибки нет
        Assert.Equal(1, core.LastExpectedRev); // повтор со свежей ревизией (первая запись ревизию не подняла)
        await WaitUntilAsync(() => vm.ConnectionProfiles.Any(p => p.Id == "rabota"));
    }

    [Fact]
    public async Task StaleRevision_Twice_ShowsError_WithoutDataChange()
    {
        var core = new Core { StaleAlways = true };
        var vm = await LoadedVm(core);

        vm.NewConnectionProfileName = "Работа";
        vm.CreateConnectionProfileCommand.Execute(null);
        await WaitUntilAsync(() => vm.ConnectionProfilesErrorText.Length > 0);

        Assert.Contains("Ревизия устарела", vm.ConnectionProfilesErrorText);
        Assert.Equal(2, core.Patches); // повтор ровно один
        Assert.Empty(vm.ConnectionProfiles); // данные не меняются при ошибке
    }

    // ================= 5. Пустой список: подсказка и активная кнопка =================

    [Fact]
    public async Task EmptyProfiles_HintShown_CreateButtonEnabled()
    {
        var core = new Core(); // profiles: [] — свежая установка
        var vm = await LoadedVm(core);

        Assert.Empty(vm.ConnectionProfiles);
        Assert.Contains("не создан", vm.ConnectionProfilesEmptyHint);
        Assert.Contains("сеанс не запустится", vm.ConnectionProfilesEmptyHint);
        Assert.True(vm.CreateConnectionProfileCommand.CanExecute(null));
    }

    // ================= 6. «Настроить» ведёт к недостающему =================

    private static Task<JsonNode?> Health(bool configReady) => Task.FromResult<JsonNode?>(new JsonObject
    {
        ["status"] = "ok",
        ["readiness"] = new JsonObject { ["config"] = configReady },
        ["session"] = new JsonObject { ["state"] = "stopped" },
        ["platform"] = new JsonObject { ["resources"] = new JsonArray() },
    });

    private static FakeGateway ConfigureGateway(bool nodesEmpty) => new()
    {
        InvokeHandler = (method, _) => method switch
        {
            "core.health" => Health(configReady: false),
            "connection.nodes" => Task.FromResult<JsonNode?>(new JsonObject
            {
                ["nodes"] = nodesEmpty
                    ? new JsonArray()
                    : new JsonArray(new JsonObject { ["id"] = "node-1", ["name"] = "Узел" }),
            }),
            _ => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        },
    };

    [Fact]
    public async Task Configure_WithNodes_GoesToProfiles()
    {
        var gateway = ConfigureGateway(nodesEmpty: false);
        var vm = NewVm(gateway);
        await vm.RefreshDataAsync();
        vm.ApplySnapshot(gateway.Snapshot);
        Assert.Equal("Настроить", vm.ConnectButtonText);

        vm.ToggleConnectCommand.Execute(null);
        await WaitUntilAsync(() => vm.CurrentScreen.Id == ScreenId.Profiles);
    }

    [Fact]
    public async Task Configure_WithEmptyCatalog_GoesToVpnNodes()
    {
        var gateway = ConfigureGateway(nodesEmpty: true);
        var vm = NewVm(gateway);
        await vm.RefreshDataAsync();
        vm.ApplySnapshot(gateway.Snapshot);
        Assert.Equal("Настроить", vm.ConnectButtonText);

        vm.ToggleConnectCommand.Execute(null);
        await WaitUntilAsync(() => vm.CurrentScreen.Id == ScreenId.VpnNodes);
    }

    // ================= 7. Routing-профиль: «Применить» после сохранения =================

    /// <summary>Ядро routing-профилей (этап 4): alpha (активен), beta; патчи и ревизия управляемые.</summary>
    private sealed class RoutingCore
    {
        private JsonObject _profiles;
        private string _active;
        private long _rev = 1;

        public RoutingCore()
        {
            _profiles = new JsonObject
            {
                ["alpha"] = new JsonObject
                {
                    ["name"] = "Альфа",
                    ["rules"] = new JsonArray(new JsonObject { ["path"] = "vpn", ["domains"] = new JsonArray("alpha.example") }),
                },
                ["beta"] = new JsonObject
                {
                    ["name"] = "Бета",
                    ["rules"] = new JsonArray(new JsonObject { ["path"] = "direct", ["domains"] = new JsonArray("beta.example") }),
                },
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
                ["routing_catalog"] = new JsonObject { ["arena"] = new JsonArray("arena.example") },
                ["routing_active"] = _active,
                ["automation"] = new JsonObject { ["preset"] = "manual", ["default_path"] = "direct" },
            },
            ["config_rev"] = _rev,
        };

        private Task<JsonNode?> Patch(JsonObject? parameters)
        {
            Patches++;
            if (parameters?["patch"] is JsonObject patch)
            {
                if (patch["routing_profiles"] is JsonObject profiles)
                    _profiles = (JsonObject)profiles.DeepClone();
                if (patch["routing_active"] is JsonValue value && value.TryGetValue(out string? active))
                    _active = active;
            }
            _rev++;
            return Task.FromResult<JsonNode?>(new JsonObject());
        }
    }

    [Fact]
    public async Task RoutingProfile_AfterSave_ApplyEnabled_WithoutReSelect()
    {
        var core = new RoutingCore();
        var vm = NewVm(core.Gateway);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2);
        vm.SelectedProfile = vm.Profiles.Single(p => p.Id == "alpha");

        // Черновик нового профиля и «Сохранить»: профиль появляется в списке.
        vm.NewProfileName = "Тест";
        vm.CreateProfileCommand.Execute(null);
        Assert.True(vm.HasUnsavedChanges);
        vm.WriteProfilesCommand.Execute(null);
        // Пакет C3 (п.4): сохранённый профиль выбран автоматически — «Применить» активна
        // без перевыбора строки. Ждём и список, и выбор (иначе гонка опроса).
        await WaitUntilAsync(() => vm.Profiles.Any(p => p.Id == "test") && vm.SelectedProfile?.Id == "test");
        Assert.True(vm.ApplyProfileCommand.CanExecute(null));

        // Активный профиль не применяется повторно: «Применить» неактивна.
        vm.SelectedProfile = vm.Profiles.Single(p => p.Id == "alpha");
        Assert.False(vm.ApplyProfileCommand.CanExecute(null));
    }
}