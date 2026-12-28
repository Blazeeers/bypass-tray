using System.Text.Json.Nodes;
using BypassTray.App.ViewModels;
using BypassTray.Application.Scenarios;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// P1-2 (пакет 2): машинное сравнение базы черновика — структурное (канонический JSON правила):
/// порядок массива и дубликаты значимы, неизвестные поля (в т.ч. вложенные) значимы,
/// порядок ключей объекта и форматирование JSON — не значимы. Профиль, изменённый или удалённый
/// извне, блокирует запись (0 settings.patch), черновик цел, решение — за пользователем.
/// Правка соседнего профиля сохранение не блокирует; отказ API (не StaleRevision) — без автоповтора.
/// </summary>
public class Stage8RuleDraftStructuralTests
{
    private static MainViewModel NewVm(FakeGateway gateway) =>
        new(gateway, @"C:\data", @"C:\data", clientSettings: null);

    /// <summary>
    /// Управляемое ядро: профили alpha/beta, config_rev растёт с каждой записью и внешней правкой,
    /// управляемые STALE_REVISION и ошибка записи; снимок параметров патча и счётчик вызовов.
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
                    ["custom_tag"] = "keep-me",
                    ["rules"] = new JsonArray(new JsonObject
                    {
                        ["path"] = "vpn",
                        ["domains"] = new JsonArray("alpha.example"),
                        ["note"] = "unknown-field",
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

        public int FailNextPatches { get; set; }

        public bool FailPatch { get; set; }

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
            if (FailPatch)
                throw FakeGateway.BusyWithMissing("settings.patch");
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

        /// <summary>Внешняя правка доменов единственного правила профиля (значение внутри правила).</summary>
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

        /// <summary>Внешнее удаление профиля другим клиентом.</summary>
        public void ExternalProfileRemoved(string profileId)
        {
            _profiles.Remove(profileId);
            _rev++;
        }

        /// <summary>Внешняя замена массива правил профиля (перестановка/удаление дубликата).</summary>
        public void ExternalRulesReplaced(string profileId, params JsonObject[] rules)
        {
            _profiles[profileId]!["rules"] = new JsonArray([.. rules]);
            _rev++;
        }

        /// <summary>Внешняя правка неизвестного поля правила (поле сверх схемы ядра).</summary>
        public void ExternalUnknownFieldChanged(string profileId, string field, string value)
        {
            AssertSingleRule(profileId)[field] = value;
            _rev++;
        }

        /// <summary>Внешняя перестановка ключей правила (содержимое то же, порядок ключей другой).</summary>
        public void ExternalRuleKeyOrderChanged(string profileId)
        {
            var rule = AssertSingleRule(profileId);
            var reordered = new JsonObject();
            foreach (var key in rule.Select(kv => kv.Key).Order().Reverse())
                reordered[key] = rule[key]?.DeepClone();
            _profiles[profileId]!["rules"] = new JsonArray(reordered);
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

    /// <summary>Профиль alpha с двумя правилами A и B (для перестановки и дубликата).</summary>
    private static JsonObject Rule(string path, params string[] domains) => new()
    {
        ["path"] = path,
        ["domains"] = new JsonArray([.. domains.Select(d => (JsonNode)d)]),
    };

    // ================= 0. Структурное сравнение и глубокая копия базы =================

    private static JsonObject Obj(params (string Key, JsonNode Value)[] pairs)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in pairs) obj[key] = value;
        return obj;
    }

    [Fact]
    public void RuleStructure_KeyOrderIrrelevant_ArrayOrderDuplicatesAndUnknownFieldsMatter()
    {
        var a = RoutingRule.FromJson(Obj(("path", JsonValue.Create("vpn")!), ("domains", new JsonArray("a.example"))));
        var b = RoutingRule.FromJson(Obj(("domains", new JsonArray("b.example")), ("path", JsonValue.Create("vpn")!)));

        // Порядок ключей объекта не значим.
        Assert.True(RuleStructure.RulesEqual(
            [a],
            [RoutingRule.FromJson(Obj(("path", JsonValue.Create("vpn")!), ("domains", new JsonArray("a.example"))))]));
        // Порядок массива значим: A,B → B,A — изменение.
        Assert.False(RuleStructure.RulesEqual([a, b], [b, a]));
        // Дубликаты значимы: удаление дубля — изменение.
        Assert.False(RuleStructure.RulesEqual([a, a], [a]));
        // Неизвестное (в т.ч. вложенное) поле значимо.
        Assert.False(RuleStructure.RulesEqual(
            [a],
            [RoutingRule.FromJson(Obj(
                ("path", JsonValue.Create("vpn")!),
                ("domains", new JsonArray("a.example")),
                ("meta", new JsonObject { ["x"] = JsonValue.Create("1") })))]));
    }

    [Fact]
    public void Baseline_DeepCopy_SourceMutationDoesNotChangeBaseline()
    {
        var rule = RoutingRule.FromJson(Obj(("path", JsonValue.Create("vpn")!), ("domains", new JsonArray("a.example"))));
        var baseline = new RuleDraftBaseline("p", [rule]);
        rule.Raw!["note"] = "changed-after-open"; // мутация исходного объекта после открытия черновика

        Assert.False(RuleStructure.RulesEqual(baseline.Rules, [rule])); // база — независимая копия
        Assert.True(RuleStructure.RulesEqual(
            baseline.Rules,
            [RoutingRule.FromJson(Obj(("path", JsonValue.Create("vpn")!), ("domains", new JsonArray("a.example"))))]));
    }

    // ================= 1. Перестановка правил A,B → B,A — конфликт =================

    [Fact]
    public async Task ExternalReorder_RulesSwapped_Conflict_NoPatch_DraftIntact()
    {
        var core = new Core();
        core.ExternalRulesReplaced("alpha", Rule("vpn", "alpha.example"), Rule("direct", "beta.example")); // порядок A,B зафиксирован в базе при открытии
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        EditSelectedRule(vm, "alpha.example, extra.example");

        core.ExternalRulesReplaced("alpha", Rule("direct", "beta.example"), Rule("vpn", "alpha.example")); // другой клиент переставил: B,A
        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.HasRuleConflict);

        Assert.Equal(0, core.Gateway.InvokeCount("settings.patch")); // патч не отправлен
        Assert.Contains("extra.example", vm.RuleTexts[0]); // черновик цел
        Assert.Contains("остановлено", vm.ActionErrorText);
    }

    // ================= 2. Удаление дубликата правила — конфликт =================

    [Fact]
    public async Task ExternalDuplicateRemoved_Conflict_NoPatch()
    {
        var core = new Core();
        core.ExternalRulesReplaced("alpha", Rule("vpn", "alpha.example"), Rule("vpn", "alpha.example")); // два одинаковых правила — база
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        EditSelectedRule(vm, "alpha.example, extra.example");

        core.ExternalRulesReplaced("alpha", Rule("vpn", "alpha.example")); // другой клиент убрал дубликат
        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.HasRuleConflict);

        Assert.Equal(0, core.Gateway.InvokeCount("settings.patch"));
        Assert.Contains("extra.example", vm.RuleTexts[0]);
    }

    // ================= 3. Изменение неизвестного поля правила — конфликт =================

    [Fact]
    public async Task ExternalUnknownFieldChanged_Conflict_NoPatch()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        EditSelectedRule(vm, "alpha.example, extra.example");

        core.ExternalUnknownFieldChanged("alpha", "note", "changed-by-other");
        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.HasRuleConflict);

        Assert.Equal(0, core.Gateway.InvokeCount("settings.patch"));
        Assert.Contains("extra.example", vm.RuleTexts[0]);
    }

    // ================= 4. Перестановка ключей объекта правила — НЕ конфликт =================

    [Fact]
    public async Task ExternalKeyReorder_NoConflict_SavePasses()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        EditSelectedRule(vm, "alpha.example, extra.example");

        core.ExternalRuleKeyOrderChanged("alpha"); // то же содержимое, другой порядок ключей
        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 1);

        Assert.False(vm.HasRuleConflict);
        Assert.Equal(1, core.Gateway.InvokeCount("settings.patch"));
        var profiles = Assert.IsType<JsonObject>(core.LastPatch!["routing_profiles"]);
        var domains = Assert.IsType<JsonArray>(
            Assert.IsType<JsonArray>(profiles["alpha"]!["rules"])[0]!["domains"]);
        Assert.Contains("extra.example", domains.Select(d => d!.GetValue<string>()));
    }

    // ================= 5. Профиль удалён извне — конфликт, 0 патчей =================

    [Fact]
    public async Task ExternalProfileDeleted_Conflict_ZeroPatches_DraftIntact()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        EditSelectedRule(vm, "alpha.example, extra.example");

        core.ExternalProfileRemoved("alpha");
        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.HasRuleConflict);

        Assert.Equal(0, core.Gateway.InvokeCount("settings.patch")); // ни одной записи
        Assert.Contains("удалён извне", vm.RuleConflictText);
        Assert.Contains("extra.example", vm.RuleTexts[0]); // черновик сохранён в редакторе
    }

    // ================= 6. Правка соседнего профиля — сохранение проходит =================

    [Fact]
    public async Task NeighborProfileEdited_SavePasses_FreshRev()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        EditSelectedRule(vm, "alpha.example, extra.example");

        core.ExternalRuleAdded("beta", Rule("direct", "beta2.example"));
        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 1);

        Assert.False(vm.HasRuleConflict);
        Assert.Equal(2L, core.LastPatchParameters!["expected_config_rev"]!.GetValue<long>());
        var profiles = Assert.IsType<JsonObject>(core.LastPatch!["routing_profiles"]);
        var betaRules = Assert.IsType<JsonArray>(profiles["beta"]!["rules"]);
        Assert.Equal(2, betaRules.Count); // правка соседа сохранена в патче
    }

    // ================= 7. Повтор после StaleRevision: правила снова изменились — 0 новых патчей =================

    [Fact]
    public async Task StaleThenRulesChangedAgain_ReapplyConflict_NoSecondPatch()
    {
        var core = new Core { FailNextPatches = 1 };
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        EditSelectedRule(vm, "alpha.example, extra.example");

        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.ActionErrorText.Length > 0);
        Assert.Contains("ревизия устарела", vm.ActionErrorText);

        core.ExternalRuleDomainsChanged("alpha", "alpha.example, other.example");
        vm.ReapplyProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.HasRuleConflict);

        Assert.Equal(1, core.Gateway.InvokeCount("settings.patch")); // только первый (отклонённый ядром) патч
        // Повторный вызов после конфликта — снова без записи: автоматического затирания нет.
        vm.ReapplyProfilesCommand.Execute(null);
        await Task.Delay(100);
        Assert.Equal(1, core.Gateway.InvokeCount("settings.patch"));
        Assert.True(vm.HasRuleConflict);
        Assert.Contains("extra.example", vm.RuleTexts[0]);
    }

    // ================= 8. Отказ API (не StaleRevision) — один патч, автоповтора нет =================

    [Fact]
    public async Task ApiReject_NotStale_SinglePatch_NoAutoRetry_DraftIntact()
    {
        var core = new Core { FailPatch = true };
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        EditSelectedRule(vm, "alpha.example, extra.example");

        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.ActionErrorText.Length > 0);
        await Task.Delay(100); // автоповтор не должен появиться

        Assert.Equal(1, core.Gateway.InvokeCount("settings.patch")); // ровно один вызов, без повтора
        Assert.False(vm.ReapplyProfilesCommand.CanExecute(null)); // черновик не сохранён в редакторе для автоповтора
        Assert.Contains("extra.example", vm.RuleTexts[0]); // черновик цел
        Assert.Contains("Сохранение не выполнено", vm.ActionErrorText);
    }

    // ================= 9. Успех: чужие поля и профили в итоговом JSON сохранены =================

    [Fact]
    public async Task Success_FinalJson_PreservesForeignFieldsAndProfiles()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        EditSelectedRule(vm, "alpha.example, extra.example");

        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 1);

        Assert.False(vm.HasRuleConflict);
        var patch = core.LastPatch!;
        // Чужие ключи settings не тронуты: патч содержит только routing_profiles.
        Assert.Equal(["routing_profiles"], patch.Select(kv => kv.Key).ToList());
        var profiles = Assert.IsType<JsonObject>(patch["routing_profiles"]);
        // Неизвестные поля профиля и правила сохранены, правила редактируемого профиля — обновлены.
        var alpha = Assert.IsType<JsonObject>(profiles["alpha"]);
        Assert.Equal("keep-me", alpha["custom_tag"]?.GetValue<string>());
        var alphaRules = Assert.IsType<JsonArray>(alpha["rules"]);
        var alphaRule = Assert.IsType<JsonObject>(alphaRules[0]);
        Assert.Equal("unknown-field", alphaRule["note"]?.GetValue<string>());
        var domains = Assert.IsType<JsonArray>(alphaRule["domains"]);
        Assert.Contains("extra.example", domains.Select(d => d!.GetValue<string>()));
        // Соседний профиль — как в ядре.
        var beta = Assert.IsType<JsonObject>(profiles["beta"]);
        Assert.Equal("Бета", beta["name"]?.GetValue<string>());
        var betaDomains = Assert.IsType<JsonArray>(
            Assert.IsType<JsonArray>(beta["rules"])[0]!["domains"]);
        Assert.Equal("beta.example", betaDomains[0]!.GetValue<string>());
    }
}