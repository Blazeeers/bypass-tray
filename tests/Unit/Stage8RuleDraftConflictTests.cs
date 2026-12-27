using System.Text.Json.Nodes;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// P1-2: сохранение правил не молча перезаписывает чужие изменения. База черновика фиксируется
/// при загрузке правил из ядра; профиль, изменённый другим клиентом относительно базы, блокирует
/// запись (патч не отправляется), различия — в RuleConflictText; правки соседних профилей
/// объединяются с патчем на свежие данные. Конфликт переживает опросы до явного решения.
/// </summary>
public class Stage8RuleDraftConflictTests
{
    private static MainViewModel NewVm(FakeGateway gateway) =>
        new(gateway, @"C:\data", @"C:\data", clientSettings: null);

    /// <summary>
    /// Управляемое ядро с двумя ревизиями: профили alpha/beta, config_rev растёт с каждой записью
    /// и с каждой внешней правкой, управляемый STALE_REVISION и снимок параметров патча.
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

        /// <summary>Сколько следующих патчей отклонить STALE_REVISION.</summary>
        public int FailNextPatches { get; set; }

        public JsonObject? LastPatch { get; private set; }

        public JsonObject? LastPatchParameters { get; private set; }

        public long Rev => _rev;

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
            if (FailNextPatches > 0)
            {
                FailNextPatches--;
                throw FakeGateway.StaleRevisionError();
            }
            LastPatchParameters = parameters;
            LastPatch = parameters?["patch"] as JsonObject;
            if (LastPatch is null)
                throw new InvalidOperationException("патч без поля patch");
            if (LastPatch["routing_profiles"] is JsonObject profiles)
                _profiles = (JsonObject)profiles.DeepClone();
            if (LastPatch["routing_active"] is JsonValue value && value.TryGetValue(out string? active))
                _active = active;
            _rev++;
            return Task.FromResult<JsonNode?>(new JsonObject());
        }

        /// <summary>Внешняя правка правила профиля (значение внутри правила, число правил то же).</summary>
        public void ExternalRuleDomainsChanged(string profileId, string domains)
        {
            var rule = AssertSingleRule(profileId);
            rule["domains"] = new JsonArray([.. domains.Split(',').Select(d => (JsonNode)d.Trim())]);
            _rev++;
        }

        /// <summary>Внешнее добавление правила в профиль (соседний или свой).</summary>
        public void ExternalRuleAdded(string profileId, JsonObject rule)
        {
            if (_profiles[profileId]?["rules"] is JsonArray rules)
                rules.Add(rule);
            _rev++;
        }

        private JsonObject AssertSingleRule(string profileId)
        {
            var rules = Assert.IsType<JsonArray>(_profiles[profileId]!["rules"]);
            return Assert.IsType<JsonObject>(rules[0]);
        }
    }

    private static async Task<MainViewModel> LoadedVm(Core core)
    {
        var vm = NewVm(core.Gateway);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2);
        return vm;
    }

    private static RoutingProfileView Profile(MainViewModel vm, string id) =>
        vm.Profiles.Single(p => p.Id == id);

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

    /// <summary>Правка правила в черновике: домены выбранного правила заменяются.</summary>
    private static void EditSelectedRule(MainViewModel vm, string domains)
    {
        vm.DomainsText = domains;
        vm.UpdateRuleCommand.Execute(null);
    }

    /// <summary>Создать конфликт: черновик A открыт, другой клиент изменил правило A и сохранил.</summary>
    private static async Task<(MainViewModel Vm, Core Core)> ConflictSetup()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        EditSelectedRule(vm, "alpha.example, extra.example");
        core.ExternalRuleDomainsChanged("alpha", "alpha.example, other.example");
        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.HasRuleConflict);
        return (vm, core);
    }

    // ================= 1. Чужая правка правила A блокирует запись =================

    [Fact]
    public async Task Conflict_ValueEditInProfileA_SaveBlocked_NoPatch_DraftIntact()
    {
        var (vm, core) = await ConflictSetup();

        Assert.Equal(0, core.Gateway.InvokeCount("settings.patch")); // патч в шлюз не ушёл
        Assert.True(vm.HasRuleConflict);
        Assert.Contains("остановлено", vm.ActionErrorText);
        // Различия: что изменил другой клиент и чем отличается черновик.
        Assert.Contains("Другой клиент", vm.RuleConflictText);
        Assert.Contains("other.example", vm.RuleConflictText);
        Assert.Contains("extra.example", vm.RuleConflictText);
        // Черновик A цел: правка пользователя на месте.
        Assert.Contains("extra.example", vm.RuleTexts[0]);
        Assert.True(vm.HasUnsavedChanges);
    }

    // ================= 2. Правка соседнего профиля — объединение =================

    [Fact]
    public async Task NeighborProfileChanged_SaveMerges_FreshRev_NeighborPreserved()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        EditSelectedRule(vm, "alpha.example, extra.example");
        // Другой клиент добавил правило в соседний профиль B (профиль A не тронут).
        core.ExternalRuleAdded("beta", new JsonObject
        {
            ["path"] = "direct",
            ["domains"] = new JsonArray("beta2.example"),
        });

        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 1);

        Assert.Equal(1, core.Patches);
        Assert.False(vm.HasRuleConflict);
        // Ожидание — ревизия свежего чтения (1 + внешняя правка).
        Assert.Equal(2L, core.LastPatchParameters!["expected_config_rev"]!.GetValue<long>());
        var profiles = Assert.IsType<JsonObject>(core.LastPatch!["routing_profiles"]);
        // Черновик A записан, соседний B — свежий (с добавленным правилом), не потерян.
        var alphaRules = Assert.IsType<JsonArray>(profiles["alpha"]!["rules"]);
        var alphaDomains = Assert.IsType<JsonArray>(alphaRules[0]!["domains"]);
        Assert.Contains("extra.example", alphaDomains.Select(d => d!.GetValue<string>()));
        var betaRules = Assert.IsType<JsonArray>(profiles["beta"]!["rules"]);
        Assert.Equal(2, betaRules.Count);
    }

    // ================= 3. Конфликт переживает опрос =================

    [Fact]
    public async Task Conflict_SurvivesRefresh_BlockedAgain_NoPatch()
    {
        var (vm, core) = await ConflictSetup();
        var conflictText = vm.RuleConflictText;

        var reads = core.Gateway.InvokeCount("settings.get");
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core.Gateway.InvokeCount("settings.get") > reads);

        Assert.True(vm.HasRuleConflict); // опрос не затёр состояние конфликта
        Assert.Equal(conflictText, vm.RuleConflictText);
        Assert.Contains("extra.example", vm.RuleTexts[0]); // черновик цел

        // Повторная попытка записи всё ещё заблокирована: патч не отправляется.
        vm.WriteProfilesCommand.Execute(null);
        await Task.Delay(100);
        Assert.Equal(0, core.Gateway.InvokeCount("settings.patch"));
        Assert.Contains("остановлено", vm.ActionErrorText);
    }

    // ================= 4. «Загрузить версию ядра» =================

    [Fact]
    public async Task ResolveReload_DraftReplacedWithCore_SavePasses()
    {
        var (vm, core) = await ConflictSetup();

        vm.ResolveConflictReloadCommand.Execute(null);

        Assert.False(vm.HasRuleConflict);
        Assert.Equal(string.Empty, vm.RuleConflictText);
        Assert.Contains("other.example", vm.RuleTexts[0]); // черновик = версия ядра
        Assert.DoesNotContain("extra.example", vm.RuleTexts[0]);
        Assert.False(vm.HasUnsavedChanges);

        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 1);

        var profiles = Assert.IsType<JsonObject>(core.LastPatch!["routing_profiles"]);
        var rules = Assert.IsType<JsonArray>(profiles["alpha"]!["rules"]);
        var domains = Assert.IsType<JsonArray>(rules[0]!["domains"]);
        Assert.Contains("other.example", domains.Select(d => d!.GetValue<string>()));
        Assert.DoesNotContain("extra.example", domains.Select(d => d!.GetValue<string>()));
    }

    // ================= 5. «Оставить мой черновик» =================

    [Fact]
    public async Task ResolveKeepMine_DraftKept_SaveOverwrites()
    {
        var (vm, core) = await ConflictSetup();

        vm.ResolveConflictKeepMineCommand.Execute(null);

        Assert.False(vm.HasRuleConflict);
        Assert.Equal(string.Empty, vm.RuleConflictText);
        Assert.Contains("extra.example", vm.RuleTexts[0]); // черновик свой, не заменён
        Assert.True(vm.HasUnsavedChanges);

        vm.WriteProfilesCommand.Execute(null); // осознанный выбор: перезапись ядра
        await WaitUntilAsync(() => core.Patches == 1);

        var profiles = Assert.IsType<JsonObject>(core.LastPatch!["routing_profiles"]);
        var rules = Assert.IsType<JsonArray>(profiles["alpha"]!["rules"]);
        var domains = Assert.IsType<JsonArray>(rules[0]!["domains"]);
        Assert.Contains("extra.example", domains.Select(d => d!.GetValue<string>()));
        Assert.DoesNotContain("other.example", domains.Select(d => d!.GetValue<string>()));
    }

    // ================= 6. STALE_REVISION и повтор =================

    [Fact]
    public async Task Stale_ThenReapply_ExternalUnchanged_Success()
    {
        var core = new Core { FailNextPatches = 1 };
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        EditSelectedRule(vm, "alpha.example, extra.example");

        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.ActionErrorText.Length > 0);
        Assert.Contains("ревизия устарела", vm.ActionErrorText);
        Assert.True(vm.ReapplyProfilesCommand.CanExecute(null)); // черновик сохранён в редакторе

        vm.ReapplyProfilesCommand.Execute(null); // A снаружи не менялся — повтор проходит
        await WaitUntilAsync(() => core.Patches == 2);

        Assert.Equal(2, core.Gateway.InvokeCount("settings.patch")); // оба патча дошли до шлюза
        var profiles = Assert.IsType<JsonObject>(core.LastPatch!["routing_profiles"]);
        var rules = Assert.IsType<JsonArray>(profiles["alpha"]!["rules"]);
        var domains = Assert.IsType<JsonArray>(rules[0]!["domains"]);
        Assert.Contains("extra.example", domains.Select(d => d!.GetValue<string>()));
    }

    [Fact]
    public async Task Stale_ThenExternalChangeBeforeReapply_Conflict_NoOverwrite()
    {
        var core = new Core { FailNextPatches = 1 };
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        EditSelectedRule(vm, "alpha.example, extra.example");

        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.ActionErrorText.Length > 0);
        core.ExternalRuleDomainsChanged("alpha", "alpha.example, other.example"); // A изменили до повтора

        vm.ReapplyProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.HasRuleConflict);

        Assert.Equal(1, core.Gateway.InvokeCount("settings.patch")); // повторный патч не ушёл
        Assert.Contains("extra.example", vm.RuleTexts[0]); // черновик цел
        Assert.Contains("остановлено", vm.ActionErrorText);
    }

    // ================= 7. Регресс: обычная правка при неизменном ядре =================

    [Fact]
    public async Task PlainEdit_CoreUnchanged_SaveAsBefore()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        EditSelectedRule(vm, "alpha.example, extra.example");

        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 1);
        await WaitUntilAsync(() => vm.PostSaveHintText.Length > 0); // подсказка ставится только при успехе

        Assert.False(vm.HasRuleConflict);
        Assert.Equal(string.Empty, vm.ActionErrorText);
        Assert.Equal(1L, core.LastPatchParameters!["expected_config_rev"]!.GetValue<long>());
        var profiles = Assert.IsType<JsonObject>(core.LastPatch!["routing_profiles"]);
        var rules = Assert.IsType<JsonArray>(profiles["alpha"]!["rules"]);
        var domains = Assert.IsType<JsonArray>(rules[0]!["domains"]);
        Assert.Contains("extra.example", domains.Select(d => d!.GetValue<string>()));
    }
}