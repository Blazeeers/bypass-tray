using System.Text.Json.Nodes;
using BypassTray.Application.Navigation;
using BypassTray.Application.Scenarios;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Этап 4 «Маршруты и профили»: список с «Активен» по ответу ядра, создание из названия
/// (идентификатор составляется и проверяется валидатором), копирование/удаление/переименование,
/// разделение «Сохранить» и «Применить», ошибка записи не стирает черновик и не ставит «Активен»,
/// валидация через RoutingRuleValidator, сохранение неизвестных полей JSON, режим «только чтение»,
/// резюме без выдуманных данных, автоматика отдельно, запрос ухода с несохранёнными изменениями.
/// </summary>
public class Stage4Tests
{
    private static MainViewModel NewVm(FakeGateway gateway) =>
        new(gateway, @"C:\data", @"C:\data", clientSettings: null);

    /// <summary>
    /// Фейковое ядро: settings.get отдаёт текущее состояние, settings.patch применяет его
    /// (routing_profiles целиком, routing_active), ошибка записи управляемая.
    /// </summary>
    private sealed class Core
    {
        private JsonObject _profiles;
        private string _active;

        public Core()
        {
            _profiles = new JsonObject
            {
                ["games"] = new JsonObject
                {
                    ["name"] = "Игры",
                    ["rules"] = new JsonArray(new JsonObject
                    {
                        ["path"] = "vpn",
                        ["domains"] = new JsonArray("game.example"),
                        ["extra"] = "неизвестное поле правила",
                    }),
                    ["note"] = "неизвестное поле профиля",
                },
                ["video"] = new JsonObject { ["name"] = "Видео", ["rules"] = new JsonArray() },
            };
            _active = "games";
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

        /// <summary>Подмена routing_profiles для сценария «невозможная запись без потерь».</summary>
        public JsonObject? OverrideProfiles { get; set; }

        public JsonObject Settings() => new()
        {
            ["settings"] = new JsonObject
            {
                ["routing_profiles"] = (JsonObject)(OverrideProfiles ?? _profiles).DeepClone(),
                ["routing_catalog"] = new JsonObject { ["arena"] = new JsonArray("arena.example") },
                ["routing_active"] = _active,
                ["automation"] = new JsonObject { ["preset"] = "manual", ["default_path"] = "direct" },
                ["xray_routes"] = new JsonObject { ["keep.example"] = "direct" },
            },
            ["config_rev"] = 1,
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
            return Task.FromResult<JsonNode?>(new JsonObject());
        }

        /// <summary>Изменение ядра в обход клиента (параллельная правка): список изменится при перечитывании.</summary>
        public void ExternalProfileAdded(string id, string name) =>
            _profiles[id] = new JsonObject { ["name"] = name, ["rules"] = new JsonArray() };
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

    private static RoutingProfilesData FixtureData() => RoutingProfilesData.FromSettings(new JsonObject
    {
        ["settings"] = new JsonObject
        {
            ["routing_profiles"] = new JsonObject
            {
                ["games"] = new JsonObject
                {
                    ["name"] = "Игры",
                    ["rules"] = new JsonArray(new JsonObject { ["path"] = "vpn", ["domains"] = new JsonArray("game.example") }),
                },
            },
            ["routing_catalog"] = new JsonObject { ["arena"] = new JsonArray("arena.example") },
            ["routing_active"] = "games",
        },
        ["config_rev"] = 1,
    });

    // ================= Identификатор и пути =================

    [Fact]
    public void ProfileId_FromName_ValidAndUnique()
    {
        Assert.Equal("igry", RoutingProfileIds.Generate("Игры", []));
        Assert.Equal("igry-2", RoutingProfileIds.Generate("Игры", ["igry"]));
        Assert.Equal("profile", RoutingProfileIds.Generate("   ", []));
        Assert.True(RoutingRuleValidator.IsValidProfileId(RoutingProfileIds.Generate("Видео 2", [])));
        Assert.Equal("profile", RoutingProfileIds.Generate("???", [])); // без латиницы/цифр — резервное имя
    }

    [Fact]
    public void PathChoices_MatchValidatorPaths_WithExplanations()
    {
        Assert.Equal(RoutingRuleValidator.Paths, RoutingPathChoices.All.Select(c => c.Value));
        Assert.All(RoutingPathChoices.All, c => Assert.False(string.IsNullOrWhiteSpace(c.Explanation)));
        Assert.Equal("Через VPN", RoutingPathChoices.Label("vpn"));
        Assert.Null(RoutingPathChoices.Find("nope"));
    }

    // ================= Список: «Активен» по ответу ядра =================

    [Fact]
    public async Task Vm_ProfilesList_ActiveMarkFromCoreAnswer()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        Assert.True(Profile(vm, "games").IsActive);
        Assert.False(Profile(vm, "video").IsActive);
        Assert.Equal("неизвестное поле профиля", ((JsonObject)core.Settings()["settings"]!["routing_profiles"]!["games"]!)["note"]!.GetValue<string>());
    }

    // ================= Создание / копирование / удаление / переименование =================

    [Fact]
    public async Task Vm_CreateProfile_NameForm_GeneratesValidId()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.NewProfileName = "Видео 2";
        Assert.Equal("video-2", vm.NewProfileIdPreview);
        vm.CreateProfileCommand.Execute(null);

        Assert.True(vm.HasUnsavedChanges);
        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 1);

        var profiles = Assert.IsType<JsonObject>(core.LastPatch!["routing_profiles"]);
        Assert.True(profiles.ContainsKey("video-2"));
        Assert.True(RoutingRuleValidator.IsValidProfileId("video-2"));
        Assert.Equal("Видео 2", profiles["video-2"]!["name"]!.GetValue<string>());
        Assert.True(profiles.ContainsKey("games"), "чужой профиль в патче сохранён");
    }

    [Fact]
    public async Task Vm_DuplicateProfile_KeepsRulesAndUnknownFields()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "games");
        vm.DuplicateIdText = "games-copy";
        vm.DuplicateProfileCommand.Execute(null);
        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 1);

        var copy = Assert.IsType<JsonObject>(core.LastPatch!["routing_profiles"])["games-copy"]!.AsObject();
        var rules = Assert.IsType<JsonArray>(copy["rules"]);
        Assert.Single(rules);
        Assert.Equal("неизвестное поле правила", rules[0]!["extra"]!.GetValue<string>());
        Assert.Equal("неизвестное поле профиля", copy["note"]!.GetValue<string>());
    }

    [Fact]
    public async Task Vm_DeleteActiveProfile_SendsReplacement()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "games"); // активный
        vm.DeleteProfileCommand.Execute(null);
        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 1);

        var patch = core.LastPatch!;
        var profiles = Assert.IsType<JsonObject>(patch["routing_profiles"]);
        Assert.False(profiles.ContainsKey("games"));
        Assert.Equal(string.Empty, patch["routing_active"]!.GetValue<string>()); // замена не указана — стандартная политика
        await WaitUntilAsync(() => vm.Profiles.Count == 1);
        Assert.DoesNotContain(vm.Profiles, p => p.Id == "games");
    }

    [Fact]
    public async Task Vm_RenameProfile_KeepsId()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "games");
        vm.RenameNameText = "Игры новые";
        vm.RenameProfileCommand.Execute(null);
        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 1);

        var profiles = Assert.IsType<JsonObject>(core.LastPatch!["routing_profiles"]);
        Assert.Equal("Игры новые", profiles["games"]!["name"]!.GetValue<string>());
        await WaitUntilAsync(() => Profile(vm, "games").Name == "Игры новые");
    }

    [Fact]
    public async Task Vm_RefreshAfterExternalChange_KeepsUnsavedDraft()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "video");
        vm.DomainsText = "new.example";
        vm.AddRuleCommand.Execute(null);
        Assert.True(vm.HasUnsavedChanges);

        core.ExternalProfileAdded("arena", "Арена"); // параллельное изменение ядра
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 3);

        Assert.True(vm.HasUnsavedChanges, "перечитывание не стирает несохранённый черновик");
        Assert.Single(vm.RuleRows);
        Assert.Equal("video", vm.SelectedProfile!.Id);
    }

    // ================= Разделение «Сохранить» и «Применить» =================

    [Fact]
    public async Task Vm_ApplyProfile_BlockedUntilSaved_ThenWritesOnlyRoutingActive()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "video");

        // Несохранённое правило: применить нельзя, записей в ядро нет.
        vm.DomainsText = "new.example";
        vm.AddRuleCommand.Execute(null);
        Assert.True(vm.HasUnsavedChanges);
        var before = core.Patches;
        vm.ApplyProfileCommand.Execute(null);
        await Task.Delay(200);
        Assert.Equal(before, core.Patches);
        Assert.Contains("Сохранить", vm.ActionErrorText);

        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => !vm.HasUnsavedChanges); // список перечитан, черновик совпадает с ядром

        vm.ApplyProfileCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 2);
        var patch = core.LastPatch!;
        Assert.Equal("video", patch["routing_active"]!.GetValue<string>());
        Assert.False(patch.ContainsKey("routing_profiles"), "применение шлёт только routing_active");
        await WaitUntilAsync(() => Profile(vm, "video").IsActive);
        Assert.False(Profile(vm, "games").IsActive);
    }

    [Fact]
    public async Task Vm_ApplyFailure_KeepsActiveMarkFromCore()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "video");
        core.FailPatch = true;
        vm.ApplyProfileCommand.Execute(null);
        await WaitUntilAsync(() => vm.ActionErrorText.Length > 0);

        Assert.Contains("Применение не выполнено", vm.ActionErrorText);
        Assert.False(Profile(vm, "video").IsActive, "ложной метки «Активен» нет");
        Assert.True(Profile(vm, "games").IsActive, "активен профиль из ответа ядра");
    }

    [Fact]
    public async Task Vm_WriteFailure_KeepsDraft_AndNoActiveMark()
    {
        var core = new Core() { FailPatch = true };
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "video");
        vm.DomainsText = "new.example";
        vm.AddRuleCommand.Execute(null);
        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.ActionErrorText.Length > 0);

        Assert.Contains("Сохранение не выполнено", vm.ActionErrorText);
        Assert.True(vm.HasUnsavedChanges, "черновик не стёрт");
        Assert.Single(vm.RuleRows);
        Assert.False(Profile(vm, "video").IsActive);
        Assert.True(Profile(vm, "games").IsActive);
    }

    // ================= Валидация через существующий валидатор =================

    [Fact]
    public void RuleForm_Validation_UsesValidator_EmptyAndRanges()
    {
        var form = new RoutingRuleFormModel(FixtureData(), [], true);

        var empty = form.BuildRule(RoutingRuleFormModel.NoTarget, "", "vpn", "", "", "");
        Assert.Contains(form.Issues(empty), i => i.Severity == RoutingIssueSeverity.Error && i.Text.Contains("Пустое правило"));
        Assert.Equal("service", Assert.Single(form.FieldErrors(empty)).Key);

        var badPort = form.BuildRule(null, "game.example", "auto", null, "500", null);
        Assert.Equal("game_port", Assert.Single(form.FieldErrors(badPort)).Key);

        var okPort = form.BuildRule(null, "game.example", "auto", null, "10830", null);
        Assert.Empty(form.FieldErrors(okPort));

        var badDomain = form.BuildRule(null, "https://example.com", "vpn", "", "", "");
        Assert.Equal("domains", Assert.Single(form.FieldErrors(badDomain)).Key);
    }

    [Fact]
    public void RuleForm_ApplicableFields_FollowPathConstraints()
    {
        var form = new RoutingRuleFormModel(FixtureData(), [], true);
        Assert.Contains("server", form.ApplicableFields("vpn"));
        Assert.DoesNotContain("server", form.ApplicableFields("direct"));
        Assert.DoesNotContain("process", form.ApplicableFields("tgws"));
        Assert.DoesNotContain("game_port", form.ApplicableFields("tgws"));
        Assert.Contains("process", form.ApplicableFields("auto"));
    }

    // ================= Неизвестные поля JSON и режим «только чтение» =================

    [Fact]
    public async Task Vm_EditRule_PreservesUnknownJsonFields()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "games");
        Assert.Equal(0, vm.SelectedRuleIndex);

        vm.DomainsText = "game.example, new.example"; // правка правила с неизвестным полем extra
        vm.UpdateRuleCommand.Execute(null);
        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 1);

        var games = Assert.IsType<JsonObject>(core.Settings()["settings"]!["routing_profiles"])["games"]!.AsObject();
        var rule = Assert.IsType<JsonArray>(games["rules"])[0]!.AsObject();
        Assert.Equal("неизвестное поле правила", rule["extra"]!.GetValue<string>());
        Assert.Equal("неизвестное поле профиля", games["note"]!.GetValue<string>());
        var domains = Assert.IsType<JsonArray>(rule["domains"]);
        Assert.Equal(2, domains.Count);
    }

    [Fact]
    public void ReadOnly_UnexpectedJsonType_BlocksWrite()
    {
        var data = RoutingProfilesData.FromSettings(new JsonObject
        {
            ["settings"] = new JsonObject
            {
                ["routing_profiles"] = new JsonObject
                {
                    ["bad"] = new JsonObject
                    {
                        ["name"] = "Плохой",
                        ["rules"] = new JsonArray(new JsonObject
                        {
                            ["path"] = 123, // ключ схемы неожиданного типа
                            ["domains"] = new JsonArray("a.example"),
                        }),
                    },
                },
            },
        });

        var profile = data.Profiles["bad"];
        Assert.False(profile.Lossless);
        Assert.NotNull(profile.LosslessProblem);
        var form = new RoutingRuleFormModel(data, [], true);
        Assert.NotNull(form.ReadOnlyReason(profile, profile.Rules[0]));
        Assert.Throws<InvalidOperationException>(
            () => RoutingProfilesEditor.SetRulesPatch("bad", profile.Rules)(data));
    }

    [Fact]
    public async Task Vm_ReadOnlyProfile_FormExplainsWhy()
    {
        var core = new Core
        {
            OverrideProfiles = new JsonObject
            {
                ["bad"] = new JsonObject
                {
                    ["name"] = "Плохой",
                    ["rules"] = new JsonArray(new JsonObject { ["path"] = 123, ["domains"] = new JsonArray("a.example") }),
                },
            },
        };
        var vm = NewVm(core.Gateway);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 1);

        vm.SelectedProfile = Profile(vm, "bad");
        Assert.True(vm.IsRuleFormReadOnly);
        Assert.Contains("неожиданного типа", vm.RuleFormReadOnlyReason);
    }

    // ================= Резюме и автоматика =================

    [Fact]
    public void Summary_OnlySelectedData()
    {
        var data = FixtureData();
        Assert.Equal("Для youtube использовать VPN.",
            RoutingRuleSummary.Summarize(new RoutingRule("youtube", [], "vpn", null, null, null), data));
        Assert.Equal("Для домены a.example использовать напрямую.",
            RoutingRuleSummary.Summarize(new RoutingRule(null, ["a.example"], "direct", null, null, null), data));

        var unknown = RoutingRuleSummary.Summarize(new RoutingRule("ghost", [], "vpn", null, null, null), data);
        Assert.Contains("нет в каталоге сервисов", unknown);

        // Никаких выдуманных данных: чужие сервисы/домены каталога в резюме нет.
        Assert.DoesNotContain("arena", RoutingRuleSummary.Summarize(new RoutingRule("youtube", [], "vpn", null, null, null), data));
        Assert.Contains("новые подключения", RoutingRuleSummary.NewConnectionsNote);
    }

    [Fact]
    public void Automation_ShownSeparatelyFromRule()
    {
        var settings = new JsonObject
        {
            ["settings"] = new JsonObject
            {
                ["automation"] = new JsonObject { ["preset"] = "automatic", ["default_path"] = "proxy" },
            },
        };
        var automation = RoutingRuleSummary.ProfileAutomation(settings);
        Assert.Contains("Автоматика профиля", automation);
        Assert.Contains("автоматический", automation);
        Assert.Contains("proxy", automation);

        var rule = RoutingRuleSummary.Summarize(new RoutingRule("youtube", [], "auto", null, null, null), FixtureData());
        Assert.DoesNotContain("Автоматика", rule);
        Assert.Contains("автоматически", rule);
        Assert.Contains("разные настройки", RoutingRuleSummary.AutoVsProfileHint);
    }

    [Fact]
    public async Task Vm_Summary_AndAutomation_AreSeparate()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "games");
        Assert.Contains("Для домены game.example использовать VPN.", vm.SummaryText);
        Assert.Contains("Автоматика профиля", vm.AutomationSeparateText);
        Assert.DoesNotContain("Автоматика", vm.SummaryText);
    }

    // ================= Уход с несохранёнными изменениями =================

    [Fact]
    public async Task Vm_LeaveProfiles_Unsaved_AskedSaveDiscardStay()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.Navigate(ScreenCatalog.ById(ScreenId.Profiles));
        vm.SelectedProfile = Profile(vm, "games");
        vm.DomainsText = "game.example, extra.example";
        vm.UpdateRuleCommand.Execute(null);
        Assert.True(vm.HasUnsavedChanges);

        // «Отмена» — остаться на экране.
        vm.ConfirmDraftLeaveOverride = () => false;
        vm.Navigate(ScreenCatalog.ById(ScreenId.Automation));
        Assert.Equal(ScreenId.Profiles, vm.CurrentScreen.Id);

        // «Нет» — отбросить и уйти: черновик заменён данными ядра.
        vm.ConfirmDraftLeaveOverride = () => true;
        vm.DiscardDraftCommand.Execute(null);
        Assert.False(vm.HasUnsavedChanges);
        vm.Navigate(ScreenCatalog.ById(ScreenId.Automation));
        Assert.Equal(ScreenId.Automation, vm.CurrentScreen.Id);
    }
}