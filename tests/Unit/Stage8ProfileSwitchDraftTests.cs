using System.Text.Json.Nodes;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// P1-1: смена выбранного профиля при несохранённых изменениях — единый механизм
/// (сохранить/отбросить/остаться), опрос с тем же id черновик не трогает,
/// профиль, удалённый другим клиентом, не предлагает «Сохранить» — черновик отброшен.
/// </summary>
public class Stage8ProfileSwitchDraftTests
{
    private static MainViewModel NewVm(FakeGateway gateway) =>
        new(gateway, @"C:\data", @"C:\data", clientSettings: null);

    /// <summary>
    /// Управляемое ядро с двумя ревизиями: профили alpha/beta, config_rev растёт с каждой записью,
    /// ошибка записи и удаление профиля другим клиентом управляемые.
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

        public bool FailPatch { get; set; }

        public JsonObject? LastPatch { get; private set; }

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
            if (FailPatch)
                throw FakeGateway.BusyWithMissing("settings.patch");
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

        /// <summary>Изменение ядра в обход клиента: список изменится при перечитывании.</summary>
        public void ExternalProfileAdded(string id, string name) =>
            _profiles[id] = new JsonObject { ["name"] = name, ["rules"] = new JsonArray() };

        /// <summary>Удаление профиля другим клиентом: выбранного id в списке больше нет.</summary>
        public void ExternalProfileRemoved(string id) => _profiles.Remove(id);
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

    // ================= Смена профиля при несохранённых изменениях =================

    [Fact]
    public async Task SwitchProfile_UnsavedEdit_Cancel_KeepsSelectionAndDraft()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        EditSelectedRule(vm, "alpha.example, extra.example");
        Assert.True(vm.HasUnsavedChanges);

        vm.ProfileSwitchConfirmOverride = () => ProfileSwitchChoice.Cancel;
        vm.SelectedProfile = Profile(vm, "beta");

        Assert.Equal("alpha", vm.SelectedProfile!.Id); // выбор остался на A
        Assert.True(vm.HasUnsavedChanges);
        Assert.Contains("extra.example", vm.RuleTexts[0]); // правка на месте, черновик не затирался
    }

    [Fact]
    public async Task SwitchProfile_UnsavedEdit_Discard_SwitchesToB_DraftAdropped()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        EditSelectedRule(vm, "alpha.example, extra.example");
        Assert.True(vm.HasUnsavedChanges);

        vm.ProfileSwitchConfirmOverride = () => ProfileSwitchChoice.Discard;
        vm.SelectedProfile = Profile(vm, "beta");

        Assert.Equal("beta", vm.SelectedProfile!.Id);
        Assert.False(vm.HasUnsavedChanges); // черновик A отброшен
        Assert.DoesNotContain("extra.example", vm.RuleTexts[0]); // правила B из ядра

        // Возврат к A: правки из ядра, не из отброшенного черновика.
        vm.SelectedProfile = Profile(vm, "alpha");
        Assert.Contains("domains=[alpha.example]", vm.RuleTexts[0]);
        Assert.DoesNotContain("extra.example", vm.RuleTexts[0]);
    }

    [Fact]
    public async Task SwitchProfile_UnsavedEdit_SaveSuccess_WritesA_ThenSwitchesToB()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        EditSelectedRule(vm, "alpha.example, extra.example");
        Assert.True(vm.HasUnsavedChanges);

        vm.ProfileSwitchConfirmOverride = () => ProfileSwitchChoice.Save;
        vm.SelectedProfile = Profile(vm, "beta");
        await WaitUntilAsync(() => vm.SelectedProfile?.Id == "beta");

        Assert.Equal(1, core.Patches); // A записан: патч ушёл в шлюз
        var profiles = Assert.IsType<JsonObject>(core.LastPatch!["routing_profiles"]);
        var rules = Assert.IsType<JsonArray>(profiles["alpha"]!["rules"]);
        var domains = Assert.IsType<JsonArray>(rules[0]!["domains"]);
        Assert.Contains("extra.example", domains.Select(d => d!.GetValue<string>()));
        Assert.Equal("beta", vm.SelectedProfile!.Id);
        Assert.Contains("beta.example", vm.RuleTexts[0]); // черновик B загружен
    }

    [Fact]
    public async Task SwitchProfile_UnsavedEdit_SaveFails_StaysOnA_DraftIntact()
    {
        var core = new Core { FailPatch = true };
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        EditSelectedRule(vm, "alpha.example, extra.example");

        vm.ProfileSwitchConfirmOverride = () => ProfileSwitchChoice.Save;
        vm.SelectedProfile = Profile(vm, "beta");
        await WaitUntilAsync(() => vm.ActionErrorText.Length > 0);

        Assert.Equal("alpha", vm.SelectedProfile!.Id); // остались на A
        Assert.True(vm.HasUnsavedChanges);
        Assert.Contains("extra.example", vm.RuleTexts[0]); // правка в черновике цела
        Assert.Contains("Сохранение не выполнено", vm.ActionErrorText);
    }

    [Fact]
    public async Task SwitchProfile_NoUnsavedChanges_SwitchesImmediately_NoDialog()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        vm.ProfileSwitchConfirmOverride = () =>
            throw new InvalidOperationException("диалог не должен вызываться без несохранённых изменений");

        vm.SelectedProfile = Profile(vm, "beta");

        Assert.Equal("beta", vm.SelectedProfile!.Id);
        Assert.Equal(0, core.Patches);
    }

    // ================= Опрос: тот же id и удаление другим клиентом =================

    [Fact]
    public async Task RefreshProfiles_SameId_DraftKept_NoDialog()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        EditSelectedRule(vm, "alpha.example, extra.example");
        Assert.True(vm.HasUnsavedChanges);
        vm.ProfileSwitchConfirmOverride = () =>
            throw new InvalidOperationException("опрос с тем же id не должен задавать вопросов");

        core.ExternalProfileAdded("gamma", "Гамма"); // ядро изменилось в обход клиента
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 3);

        Assert.Equal("alpha", vm.SelectedProfile!.Id);
        Assert.True(vm.HasUnsavedChanges); // черновик цел
        Assert.Contains("extra.example", vm.RuleTexts[0]);
    }

    [Fact]
    public async Task RefreshProfiles_SelectedDeletedByOtherClient_DraftDiscarded_FirstSelected()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "alpha");
        EditSelectedRule(vm, "alpha.example, extra.example");
        Assert.True(vm.HasUnsavedChanges);
        vm.ProfileSwitchConfirmOverride = () =>
            throw new InvalidOperationException("для удалённого профиля «Сохранить» не предлагаем");

        core.ExternalProfileRemoved("alpha"); // удаление другим клиентом
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 1);

        Assert.Equal("beta", vm.SelectedProfile!.Id); // выбран первый из нового списка
        Assert.False(vm.HasUnsavedChanges); // черновик отброшен
        Assert.Contains("Профиль alpha удалён другим клиентом", vm.ProfilesStatusText);
    }
}