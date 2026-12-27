using System.Text.Json.Nodes;
using BypassTray.Application.Scenarios;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Этап 4А «Простые и расширенные правила в одном профиле»: быстрый путь (название → валидный
/// уникальный ID, пустой профиль или копия), простой вид и «Дополнительно» — один черновик,
/// совместимость полей с путём, сервис из каталога без правки клиента, отсутствие каталога
/// не заменяет правило, конфликты возле обеих строк (warning/error), поиск/фильтр/дублирование,
/// diff перед записью, предупреждение активного профиля, параллельное изменение,
/// ProfilesPatch без потери соседних профилей, блокировка lossless-записи с объяснением.
/// </summary>
public class Stage4aTests
{
    private static MainViewModel NewVm(FakeGateway gateway) =>
        new(gateway, @"C:\data", @"C:\data", clientSettings: null);

    /// <summary>Фейковое ядро (как в Stage4Tests): routing_profiles целиком, routing_active, каталог «arena».</summary>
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
            },
            ["config_rev"] = 1,
        };

        private Task<JsonNode?> Patch(JsonObject? parameters)
        {
            Patches++;
            LastPatch = parameters?["patch"] as JsonObject;
            if (LastPatch is null)
                throw new InvalidOperationException("патч без поля patch");
            if (LastPatch["routing_profiles"] is JsonObject profiles)
                _profiles = (JsonObject)profiles.DeepClone();
            if (LastPatch["routing_active"] is JsonValue value && value.TryGetValue(out string? active))
                _active = active;
            return Task.FromResult<JsonNode?>(new JsonObject());
        }

        /// <summary>Изменение ядра в обход клиента (параллельная правка).</summary>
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

    // ================= Быстрый путь: название → валидный уникальный ID =================

    [Fact]
    public void QuickPath_IdFromName_ValidAndUnique_CyrillicAndLatin()
    {
        Assert.Equal("igry", RoutingProfileIds.Generate("Игры", []));
        Assert.Equal("igry-2", RoutingProfileIds.Generate("Игры", ["igry"]));
        Assert.Equal("video", RoutingProfileIds.Generate("Video", []));
        Assert.Equal("video-2", RoutingProfileIds.Generate("Video", ["video"]));
        Assert.True(RoutingRuleValidator.IsValidProfileId(RoutingProfileIds.Generate("Видео 2", [])));
    }

    [Fact]
    public async Task QuickPath_CreateFromName_GeneratesValidId()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        // «Видео» в фикстуре уже есть (id video) — берём свободное имя.
        vm.NewProfileName = "Музыка";
        Assert.Equal("muzyka", vm.NewProfileIdPreview);
        vm.CreateProfileCommand.Execute(null);
        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 1);

        var profiles = Assert.IsType<JsonObject>(core.LastPatch!["routing_profiles"]);
        Assert.True(profiles.ContainsKey("muzyka"));
        Assert.True(RoutingRuleValidator.IsValidProfileId("muzyka"));
        Assert.Equal("Музыка", profiles["muzyka"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task QuickPath_EmptyProfileVsCopyOfCurrent()
    {
        // Копия текущего: правила (с неизвестными полями) переезжают под новый id.
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "games");
        vm.CreateProfileAsCopy = true;
        vm.NewProfileName = "Игры 2";
        vm.CreateProfileCommand.Execute(null);
        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 1);

        var copy = Assert.IsType<JsonObject>(core.LastPatch!["routing_profiles"])["igry-2"]!.AsObject();
        var rules = Assert.IsType<JsonArray>(copy["rules"]);
        Assert.Single(rules);
        Assert.Equal("неизвестное поле правила", rules[0]!["extra"]!.GetValue<string>());
        Assert.False(vm.CreateProfileAsCopy, "флаг копии сбрасывается после создания");

        // Пустой профиль: без флага копии — rules пустой массив.
        var core2 = new Core();
        var vm2 = await LoadedVm(core2);
        vm2.SelectedProfile = Profile(vm2, "games");
        vm2.NewProfileName = "Игры 3";
        vm2.CreateProfileCommand.Execute(null);
        vm2.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core2.Patches == 1);

        var empty = Assert.IsType<JsonObject>(core2.LastPatch!["routing_profiles"])["igry-3"]!.AsObject();
        Assert.Empty(Assert.IsType<JsonArray>(empty["rules"]));
    }

    // ================= Простой вид и «Дополнительно» — один черновик =================

    [Fact]
    public async Task SimpleAndAdvancedViews_SameDraft_NoFieldLossOnToggle()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "video");
        vm.SelectedService = "arena"; // сервис из каталога, не из BuiltinServices
        vm.DomainsText = "a.example, b.example";
        vm.ProcessText = "game.exe";
        vm.GamePortText = "10830";
        vm.AddRuleCommand.Execute(null);
        var before = vm.RuleRows.Single().What;

        // Сворачивание/разворачивание «Дополнительно» не меняет правило и не теряет поля редактора.
        vm.AdvancedExpanded = true;
        vm.AdvancedExpanded = false;
        Assert.Equal("a.example, b.example", vm.DomainsText);
        Assert.Equal("game.exe", vm.ProcessText);
        Assert.Equal("10830", vm.GamePortText);
        vm.UpdateRuleCommand.Execute(null);
        Assert.Equal(before, vm.RuleRows.Single().What);
        Assert.Contains("arena", vm.RuleRows.Single().What);

        // Заголовок свёрнутого блока: количество заданных параметров и краткое резюме.
        Assert.Contains("Дополнительно (3:", vm.AdvancedHeaderText);
        Assert.Contains("домены: a.example, b.example", vm.AdvancedHeaderText);
        Assert.Contains("порт: 10830", vm.AdvancedHeaderText);
    }

    [Fact]
    public void AdvancedFields_FollowPathCompatibility()
    {
        Assert.Equal(["domains", "process", "game_port", "server"],
            RoutingAdvancedSummary.ApplicableAdvancedFields("vpn"));
        Assert.Equal(["domains", "process", "game_port"],
            RoutingAdvancedSummary.ApplicableAdvancedFields("direct"));
        Assert.Equal(["domains"], RoutingAdvancedSummary.ApplicableAdvancedFields("tgws"));
        // Те же ограничения, что у формы: расхождение невозможно.
        var form = new RoutingRuleFormModel(RoutingProfilesData.Empty, [], true);
        foreach (var path in RoutingRuleValidator.Paths)
            Assert.Equal(form.ApplicableFields(path).Where(f => f != "service"),
                RoutingAdvancedSummary.ApplicableAdvancedFields(path));
    }

    // ================= Каталог сервисов =================

    [Fact]
    public void CatalogService_Works_WithoutClientChange()
    {
        var data = RoutingProfilesData.FromSettings(new JsonObject
        {
            ["settings"] = new JsonObject
            {
                ["routing_catalog"] = new JsonObject { ["arena"] = new JsonArray("arena.example") },
            },
        });
        var form = new RoutingRuleFormModel(data, [], true);
        // Сервис добавлен через каталог: валидатор принимает его без правки списка BuiltinServices.
        Assert.DoesNotContain("arena", RoutingRuleValidator.BuiltinServices);
        var rule = form.BuildRule("arena", "", "vpn", "", "", "");
        Assert.DoesNotContain(form.Issues(rule), i => i.Severity == RoutingIssueSeverity.Error);
        // Поиск по каталогу: подстрока находит сервис, пустой запрос — все цели.
        Assert.Equal(["arena"], RoutingServiceSearch.Filter(form.TargetOptions, "are"));
        Assert.Contains("youtube", RoutingServiceSearch.Filter(form.TargetOptions, string.Empty));
    }

    [Fact]
    public void MissingCatalog_KeepsExistingRule_NotReplacedByKnownValue()
    {
        // Каталог отсутствует: правило с неизвестным сервисом сохраняется как есть, не заменяется.
        var rule = RoutingRule.FromJson(new JsonObject
        {
            ["service"] = "ghost",
            ["path"] = "vpn",
            ["note"] = "поле правила",
        });
        var json = rule.ToJson();
        Assert.Equal("ghost", json["service"]!.GetValue<string>());
        Assert.Equal("поле правила", json["note"]!.GetValue<string>());

        var data = RoutingProfilesData.FromSettings(new JsonObject { ["settings"] = new JsonObject() });
        Assert.Empty(data.Catalog);
        // Валидатор сообщает об неизвестном сервисе, но значение правила не подменяет.
        var form = new RoutingRuleFormModel(data, [], true);
        Assert.Contains(form.Issues(rule), i => i.Severity == RoutingIssueSeverity.Error
            && i.Text.Contains("Неизвестный сервис"));
        Assert.Equal("ghost", rule.Service);
    }

    // ================= Конфликты: возле обеих строк, warning vs error =================

    [Fact]
    public void Conflicts_AttachedToBothRows_ErrorAndDuplicate()
    {
        var profile = new RoutingProfileEntry("p", "Профиль",
        [
            new RoutingRule(null, ["game.example"], "vpn", null, null, null),
            new RoutingRule(null, ["game.example"], "direct", null, null, null),
        ]);
        var perRow = RoutingRuleConflicts.ForRules(profile);
        Assert.Equal(2, perRow.Count);
        Assert.All(perRow, issues =>
        {
            Assert.Single(issues);
            Assert.Equal(RoutingIssueSeverity.Error, issues[0].Severity);
            Assert.Contains("Конфликт правил", issues[0].Text);
        });
        Assert.Equal(RoutingIssueSeverity.Error, RoutingRuleConflicts.SeverityOf(perRow[0]));

        // Дубликат цели — тоже ошибка, обе строки.
        var duplicate = new RoutingProfileEntry("p", "Профиль",
        [
            new RoutingRule(null, ["game.example"], "vpn", null, null, null),
            new RoutingRule(null, ["game.example"], "vpn", null, null, null),
        ]);
        var dupRows = RoutingRuleConflicts.ForRules(duplicate);
        Assert.All(dupRows, issues => Assert.Contains("Дубликат цели", Assert.Single(issues).Text));

        // Нет конфликтов — пусто; предупреждение отличается от запрета.
        var clean = new RoutingProfileEntry("p", "Профиль",
        [new RoutingRule(null, ["a.example"], "vpn", null, null, null)]);
        Assert.Empty(RoutingRuleConflicts.ForRules(clean)[0]);
        Assert.Null(RoutingRuleConflicts.SeverityOf([]));
        Assert.Equal(RoutingIssueSeverity.Warning,
            RoutingRuleConflicts.SeverityOf([new(RoutingIssueSeverity.Warning, "предупреждение")]));
    }

    [Fact]
    public async Task Conflicts_ShownNearBothRowsInList()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "video");
        vm.DomainsText = "game.example";
        vm.SelectedPath = "vpn";
        vm.AddRuleCommand.Execute(null);
        vm.DomainsText = "game.example";
        vm.SelectedPath = "direct";
        vm.AddRuleCommand.Execute(null);

        Assert.Equal(2, vm.RuleRows.Count);
        Assert.All(vm.RuleRows, row =>
        {
            Assert.Contains("Конфликт правил", row.Issues);
            Assert.Equal(RoutingIssueSeverity.Error, row.IssueSeverity);
        });
    }

    // ================= Поиск, фильтр по пути, дублирование =================

    [Fact]
    public void RuleListFilter_SearchAndPath()
    {
        Assert.True(RoutingRuleListFilter.Matches("game", null, "vpn", "game.example", "VPN", "—"));
        Assert.False(RoutingRuleListFilter.Matches("game", null, "vpn", "other.example", "VPN", "—"));
        Assert.True(RoutingRuleListFilter.Matches(null, "vpn", "vpn", "a.example", "VPN", "—"));
        Assert.False(RoutingRuleListFilter.Matches(null, "direct", "vpn", "a.example", "VPN", "—"));
        Assert.True(RoutingRuleListFilter.Matches("процесс", null, "vpn", "a.example", "VPN", "процесс: game.exe"));
    }

    [Fact]
    public async Task RuleList_SearchFilterDuplicate_InVm()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "video");
        vm.DomainsText = "first.example";
        vm.SelectedPath = "vpn";
        vm.AddRuleCommand.Execute(null);
        vm.DomainsText = "second.example";
        vm.SelectedPath = "direct";
        vm.AddRuleCommand.Execute(null);
        Assert.Equal(2, vm.RuleRows.Count);

        vm.RuleSearchText = "second";
        Assert.Single(vm.RuleRows);
        Assert.Equal("second.example", vm.RuleRows[0].What);
        vm.RuleSearchText = string.Empty;
        Assert.Equal(2, vm.RuleRows.Count);

        vm.RulePathFilter = "direct";
        Assert.Single(vm.RuleRows);
        vm.RulePathFilter = string.Empty;

        // Дублирование: копия за выбранной строкой, тот же состав полей.
        vm.SelectedRuleRow = vm.RuleRows[0];
        var what = vm.RuleRows[0].What;
        vm.DuplicateRuleCommand.Execute(null);
        Assert.Equal(3, vm.RuleRows.Count);
        Assert.Equal(what, vm.RuleRows[1].What);
    }

    // ================= Diff перед записью и активный профиль =================

    [Fact]
    public async Task DiffBeforeWrite_ShownInPreview()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "video");
        vm.DomainsText = "new.example";
        vm.AddRuleCommand.Execute(null);

        Assert.Contains("правило добавлено: domains=[new.example] path=vpn", vm.PreviewText);
        Assert.True(core.Patches == 0, "до «Сохранить» в ядро ничего не уходит");
    }

    [Fact]
    public async Task ActiveProfile_SaveImpactWarnedSeparately()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        // games — активный (ответ ядра).
        vm.SelectedProfile = Profile(vm, "games");
        vm.DomainsText = "game.example, extra.example";
        vm.UpdateRuleCommand.Execute(null);
        Assert.True(vm.HasUnsavedChanges);
        Assert.Contains("активный профиль", vm.ActiveProfileImpactText);
        Assert.Contains("новым соединениям", vm.ActiveProfileImpactText);

        // Неактивный профиль — предупреждения нет (смена с несохранёнными — через отбрасывание).
        vm.ProfileSwitchConfirmOverride = () => ProfileSwitchChoice.Discard;
        vm.SelectedProfile = Profile(vm, "video");
        Assert.Equal(string.Empty, vm.ActiveProfileImpactText);
    }

    // ================= Параллельное изменение =================

    [Fact]
    public async Task ParallelChange_OfferReloadCompare_KeepsDraft()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "video");
        vm.DomainsText = "new.example";
        vm.AddRuleCommand.Execute(null);
        Assert.True(vm.HasUnsavedChanges);

        core.ExternalProfileAdded("newprof", "Новый"); // изменение ядра в обход клиента
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 3);

        Assert.True(vm.HasUnsavedChanges, "черновик не стёрт");
        Assert.Single(vm.RuleRows);
        Assert.Contains("изменились с последнего чтения", vm.ParallelChangeText);
        // Текст предлагает сравнить «было → станет» перед записью.
        Assert.Contains("сравните", vm.ParallelChangeText);
    }

    // ================= ProfilesPatch: соседние профили не теряются =================

    [Fact]
    public async Task ProfilesPatch_KeepsNeighbourProfilesAndUnknownFields()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.SelectedProfile = Profile(vm, "games");
        vm.DomainsText = "game.example, new.example";
        vm.UpdateRuleCommand.Execute(null);
        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core.Patches == 1);

        var profiles = Assert.IsType<JsonObject>(core.LastPatch!["routing_profiles"]);
        Assert.True(new[] { "games", "video" }
            .SequenceEqual(profiles.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal)),
            "в патче ровно два профиля: правленый и соседний");
        // Соседний профиль цел: имя и правила.
        var video = profiles["video"]!.AsObject();
        Assert.Equal("Видео", video["name"]!.GetValue<string>());
        Assert.Empty(Assert.IsType<JsonArray>(video["rules"]));
        // Правленый профиль: неизвестные поля survival.
        var games = profiles["games"]!.AsObject();
        Assert.Equal("неизвестное поле профиля", games["note"]!.GetValue<string>());
        var rule = Assert.IsType<JsonArray>(games["rules"])[0]!.AsObject();
        Assert.Equal("неизвестное поле правила", rule["extra"]!.GetValue<string>());
        Assert.Equal(2, Assert.IsType<JsonArray>(rule["domains"]).Count);
    }

    // ================= Lossless: блокировка записи с объяснением =================

    [Fact]
    public async Task LosslessProfile_WriteBlockedWithExplanation()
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
        Assert.Contains("Запись заблокирована", vm.PreviewText); // предпросмотр блокируется с объяснением
        vm.WriteProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.ActionErrorText.Length > 0);

        Assert.Contains("Запись заблокирована", vm.ActionErrorText);
        Assert.Contains("неожиданного типа", vm.ActionErrorText);
        Assert.True(core.Patches == 0, "патч в ядро не уходит");
        Assert.True(vm.IsRuleFormReadOnly, "форма остаётся только для чтения");
    }
}