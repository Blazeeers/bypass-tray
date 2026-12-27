using System.Text.Json.Nodes;
using BypassTray.Application.Scenarios;
using BypassTray.Application.Settings;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// P2-9: параллельный опрос. Один активный цикл — тик во время идущего цикла пропускается,
/// «ещё один прогон» выполняется после текущего. Устаревшие ответы отбрасываются по поколению
/// данных. Плитки пересобираются только при изменении подписи их входных данных.
/// </summary>
public class Stage8PollingTests
{
    private static MainViewModel NewVm(FakeGateway gateway, ClientSettings? clientSettings = null) =>
        new(gateway, @"C:\data", @"C:\data", clientSettings: clientSettings);

    /// <summary>
    /// Управляемое ядро: профили alpha/beta, активный профиль и config_rev меняются по команде.
    /// settings.get задерживается до сигнала теста (TaskCompletionSource), core.health может отказывать.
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
                ["alpha"] = new JsonObject
                {
                    ["name"] = "Альфа",
                    ["rules"] = new JsonArray(new JsonObject
                    {
                        ["path"] = "vpn",
                        ["domains"] = new JsonArray("alpha.example"),
                    }),
                },
                ["beta"] = new JsonObject
                {
                    ["name"] = "Бета",
                    ["rules"] = new JsonArray(new JsonObject
                    {
                        ["path"] = "direct",
                        ["domains"] = new JsonArray("beta.example"),
                    }),
                },
            };
            _active = "alpha";
            Gateway.InvokeHandler = (method, parameters) => method switch
            {
                "core.health" => Health(),
                "settings.get" => SettingsGet(),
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

        /// <summary>Не null — settings.get возвращается отложенной задачей до её сигнала.</summary>
        public TaskCompletionSource? SettingsGate;

        /// <summary>Если true — core.health отказывает (общая ошибка, не CoreCallException).</summary>
        public bool ThrowOnHealth;

        /// <summary>Сменить активный профиль (config_rev растёт).</summary>
        public void SetActive(string active)
        {
            _active = active;
            _rev++;
        }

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

        private Task<JsonNode?> Health()
        {
            if (ThrowOnHealth)
                throw new InvalidOperationException("тестовый отказ ядра");
            return Task.FromResult<JsonNode?>(new JsonObject());
        }

        private Task<JsonNode?> SettingsGet()
        {
            JsonNode? snapshot = Settings(); // снимок фиксируется в момент вызова
            if (SettingsGate is { } gate)
            {
                var tcs = new TaskCompletionSource<JsonNode?>();
                _ = gate.Task.ContinueWith(
                    _ => tcs.TrySetResult(snapshot),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return tcs.Task;
            }
            return Task.FromResult<JsonNode?>(snapshot);
        }
    }

    /// <summary>Раскладка с одной плиткой профиля заданного id (source — текущий каталог).</summary>
    private static ClientSettings ProfileTileLayout(string profileId)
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
                        InstanceId = "tile-" + profileId,
                        Kind = DashboardKindCatalog.ProfileKind,
                        Span = "half",
                        Options = new JsonObject { ["profileId"] = profileId, ["source"] = @"C:\data" },
                    },
                },
            },
        ];
        settings.Dashboard.ActiveLayoutId = "l1";
        return settings;
    }

    private static DashboardProfileTileView ProfileTile(MainViewModel vm, string profileId) =>
        vm.DashboardTiles.Select(t => t.Profile).Single(t => t is not null && t.ProfileId == profileId)!;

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

    // ================= 1. Один активный цикл =================

    [Fact]
    public async Task PollCycle_SecondCallWhileFirstInFlight_Skipped_NoParallelRequest_RerunOnce()
    {
        var core = new Core();
        var vm = NewVm(core.Gateway);
        var gate = new TaskCompletionSource();
        core.SettingsGate = gate;

        _ = vm.RefreshDataAsync(); // опрос A — зависает на settings.get
        await WaitUntilAsync(() => core.Gateway.InvokeCount("settings.get") == 1);

        // Три вызова во время идущего цикла — все пропускаются, параллельных запросов нет.
        _ = vm.RefreshDataAsync();
        _ = vm.RefreshDataAsync();
        _ = vm.RefreshDataAsync();
        await Task.Delay(100);
        Assert.Equal(1, core.Gateway.InvokeCount("settings.get")); // второй запрос не ушёл
        Assert.Equal(0, core.Gateway.InvokeCount("reachability.status")); // до RefreshProfilesAsync не дошли

        gate.SetResult(); // отпускаем A
        // A завершается, затем один прогон отложенного запроса (не три).
        await WaitUntilAsync(() => core.Gateway.InvokeCount("reachability.status") == 2);
        Assert.Equal(2, core.Gateway.InvokeCount("reachability.status"));
    }

    // ================= 2. Устаревший ответ отбрасывается =================

    [Fact]
    public async Task StaleResponse_SlowA_FastB_BApplied_LateA_DoesNotRollback()
    {
        var core = new Core(); // активный профиль alpha
        var vm = NewVm(core.Gateway, ProfileTileLayout("beta"));
        var gate = new TaskCompletionSource();
        core.SettingsGate = gate;

        vm.RefreshProfilesCommand.Execute(null); // медленный опрос A (alpha) — висит на settings.get
        core.SettingsGate = null;
        core.SetActive("beta"); // ядро сменило активный профиль

        vm.RefreshProfilesCommand.Execute(null); // быстрый опрос B (beta) — применяется сразу
        Assert.True(ProfileTile(vm, "beta").IsActive);
        Assert.Contains("beta", vm.ProfilesStatusText);

        gate.SetResult(); // отпускаем A со старыми данными (alpha)
        await Task.Delay(150); // даём A обработаться (оно должно выйти как устаревшее)

        // Состояние остаётся от B: активный профиль и плитка — beta, не откат к alpha.
        Assert.True(ProfileTile(vm, "beta").IsActive);
        Assert.Contains("beta", vm.ProfilesStatusText);
        Assert.DoesNotContain("Активный профиль: alpha", vm.ProfilesStatusText);
    }

    // ================= 3. Без изменений — плитки не пересобираются =================

    [Fact]
    public async Task NoChange_TwoPolls_SameDashboardTilesInstance_NoPropertyChanged()
    {
        var core = new Core();
        var vm = NewVm(core.Gateway, ProfileTileLayout("beta"));

        await vm.RefreshDataAsync(); // опрос 1 — плитки строятся
        var tiles1 = vm.DashboardTiles;
        Assert.NotEmpty(tiles1);

        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        await vm.RefreshDataAsync(); // опрос 2 — данные ядра те же

        Assert.Same(tiles1, vm.DashboardTiles); // коллекция — тот же экземпляр
        Assert.DoesNotContain(nameof(MainViewModel.DashboardTiles), raised);
        Assert.DoesNotContain(nameof(MainViewModel.ProfilesStatusText), raised);
    }

    // ================= 4. Изменение — плитки пересобраны =================

    [Fact]
    public async Task ActiveProfileChangedByCore_Poll_TilesRebuilt_ShowNewActive()
    {
        var core = new Core(); // активный профиль alpha
        var vm = NewVm(core.Gateway, ProfileTileLayout("beta"));

        await vm.RefreshDataAsync(); // опрос 1: beta не активен
        var tiles1 = vm.DashboardTiles;
        Assert.False(ProfileTile(vm, "beta").IsActive);

        core.SetActive("beta"); // ядро сменило активный профиль
        await vm.RefreshDataAsync(); // опрос 2

        Assert.NotSame(tiles1, vm.DashboardTiles); // плитки пересобраны
        Assert.True(ProfileTile(vm, "beta").IsActive); // нужная плитка — активна
    }

    // ================= 5. Ошибка шлюза — флаг цикла сброшен =================

    [Fact]
    public async Task GatewayError_DuringPoll_LastErrorSet_FlagReset_NextPollRecovers()
    {
        var core = new Core { ThrowOnHealth = true };
        var vm = NewVm(core.Gateway);

        await vm.RefreshDataAsync(); // опрос падает на core.health
        Assert.Contains("Опрос состояния не удался", vm.LastError);

        core.ThrowOnHealth = false; // ядро восстановилось
        var settingsBefore = core.Gateway.InvokeCount("settings.get");
        await vm.RefreshDataAsync(); // следующий опрос проходит (флаг сброшен)

        Assert.True(core.Gateway.InvokeCount("settings.get") > settingsBefore);
        Assert.Equal(2, vm.Profiles.Count); // данные применены
    }

    // ================= 6. Регресс: одиночный опрос применяет всё как раньше =================

    [Fact]
    public async Task SinglePoll_NormalGateway_AppliesProfilesAutomationTiles()
    {
        var core = new Core();
        var vm = NewVm(core.Gateway, ProfileTileLayout("beta"));

        await vm.RefreshDataAsync();

        Assert.Equal(2, vm.Profiles.Count);
        Assert.Contains("Активный профиль: alpha", vm.ProfilesStatusText);
        Assert.NotEqual("Нет данных.", vm.AutomationText);
        Assert.NotEmpty(vm.DashboardTiles);
        Assert.NotNull(ProfileTile(vm, "beta"));
    }
}