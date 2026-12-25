using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Scenarios;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Unit-тесты этапа 4: модель/валидация правил профиля, CRUD с сохранением
/// чужих полей settings, удаление активного с заменой, переключение только
/// routing_active, предпросмотр без записи, STALE_REVISION → черновик.
/// </summary>
public class RoutingProfilesTests
{
    private static RoutingProfilesData FixtureData() => RoutingProfilesData.FromSettings(new JsonObject
    {
        ["settings"] = new JsonObject
        {
            ["routing_profiles"] = new JsonObject
            {
                ["other"] = new JsonObject
                {
                    ["name"] = "Чужой",
                    ["rules"] = new JsonArray(new JsonObject
                    {
                        ["path"] = "vpn",
                        ["domains"] = new JsonArray("other.example"),
                    }),
                },
            },
            ["routing_catalog"] = new JsonObject
            {
                ["arena"] = new JsonArray("arena.example", "203.0.113.0/24"),
            },
            ["routing_active"] = "other",
            ["xray_routes"] = new JsonObject { ["keep.example"] = "direct" },
        },
        ["config_rev"] = 7,
    });

    private static JsonObject Node(string name, string id, string engine = "xray") => new()
    {
        ["name"] = name,
        ["id"] = id,
        ["engine"] = engine,
    };

    // --- валидация правил ---

    [Fact]
    public void EmptyRule_IsError()
    {
        var issues = RoutingRuleValidator.ValidateRule(RoutingRule.Empty, FixtureData(), [], true);
        Assert.Contains(issues, i => i.Severity == RoutingIssueSeverity.Error && i.Text.Contains("Пустое правило"));
    }

    [Fact]
    public void UnknownService_IsError()
    {
        var rule = new RoutingRule("ghost", [], "vpn", null, null, null);
        var issues = RoutingRuleValidator.ValidateRule(rule, FixtureData(), [], true);
        Assert.Contains(issues, i => i.Severity == RoutingIssueSeverity.Error && i.Text.Contains("Неизвестный сервис"));
    }

    [Fact]
    public void KnownService_CatalogAndBuiltin_Accepted()
    {
        var catalogRule = new RoutingRule("arena", [], "vpn", null, null, null);
        var builtinRule = new RoutingRule("youtube", [], "vpn", null, null, null);
        Assert.DoesNotContain(RoutingRuleValidator.ValidateRule(catalogRule, FixtureData(), [], true),
            i => i.Severity == RoutingIssueSeverity.Error);
        Assert.DoesNotContain(RoutingRuleValidator.ValidateRule(builtinRule, FixtureData(), [], true),
            i => i.Severity == RoutingIssueSeverity.Error);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    [InlineData(70000)]
    public void GamePort_Range_IsError(int port)
    {
        var rule = new RoutingRule(null, ["game.example"], "auto", null, port, null);
        var issues = RoutingRuleValidator.ValidateRule(rule, FixtureData(), [], true);
        Assert.Contains(issues, i => i.Severity == RoutingIssueSeverity.Error);
    }

    [Fact]
    public void GamePort_1024_65535_Accepted()
    {
        var rule = new RoutingRule(null, ["game.example"], "auto", null, 10830, null);
        Assert.DoesNotContain(RoutingRuleValidator.ValidateRule(rule, FixtureData(), [], true),
            i => i.Severity == RoutingIssueSeverity.Error);
    }

    [Fact]
    public void Server_NonVpnPath_IsError()
    {
        var rule = new RoutingRule(null, ["a.example"], "direct", null, null, "srv");
        var issues = RoutingRuleValidator.ValidateRule(rule, FixtureData(), [Node("srv", "srv")], true);
        Assert.Contains(issues, i => i.Severity == RoutingIssueSeverity.Error && i.Text.Contains("server допустим только для path=vpn"));
    }

    [Fact]
    public void Server_Vpn_GoneNode_IsErrorWithHint()
    {
        var rule = new RoutingRule(null, ["a.example"], "vpn", null, null, "gone");
        var issues = RoutingRuleValidator.ValidateRule(rule, FixtureData(), [Node("srv", "srv")], true);
        var error = Assert.Single(issues, i => i.Severity == RoutingIssueSeverity.Error);
        Assert.Contains("не найден в каталоге узлов", error.Text);
        Assert.Contains("connection.nodes", error.Text);
    }

    [Fact]
    public void Server_Vpn_ExistingNode_NoError()
    {
        var rule = new RoutingRule(null, ["a.example"], "vpn", null, null, "srv");
        var issues = RoutingRuleValidator.ValidateRule(rule, FixtureData(), [Node("srv", "srv")], true);
        Assert.DoesNotContain(issues, i => i.Severity == RoutingIssueSeverity.Error);
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("zapret")]
    public void AutoZapret_NoTarget_IsError(string path)
    {
        var rule = new RoutingRule(null, [], path, null, null, null);
        var issues = RoutingRuleValidator.ValidateRule(rule, FixtureData(), [], true);
        Assert.Contains(issues, i => i.Severity == RoutingIssueSeverity.Error && i.Text.Contains("требует цели"));
    }

    [Fact]
    public void Tgws_WithProcessOrNoService_IsError()
    {
        var withProcess = new RoutingRule("telegram", ["telegram.example"], "tgws", "tg.exe", null, null);
        Assert.Contains(RoutingRuleValidator.ValidateRule(withProcess, FixtureData(), [], true),
            i => i.Severity == RoutingIssueSeverity.Error);
        var noService = new RoutingRule(null, ["tg.example"], "tgws", null, null, null);
        Assert.Contains(RoutingRuleValidator.ValidateRule(noService, FixtureData(), [], true),
            i => i.Severity == RoutingIssueSeverity.Error);
    }

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("example.com/path")]
    [InlineData("")]
    public void Domains_BadFormat_IsError(string domain)
    {
        var rule = new RoutingRule(null, [domain], "vpn", null, null, null);
        var issues = RoutingRuleValidator.ValidateRule(rule, FixtureData(), [], true);
        Assert.Contains(issues, i => i.Severity == RoutingIssueSeverity.Error);
    }

    [Fact]
    public void Domains_GoodFormat_NoError()
    {
        var rule = new RoutingRule(null, ["example.com", "cdn.example.com", "203.0.113.0/24"], "vpn", null, null, null);
        var errors = RoutingRuleValidator.ValidateRule(rule, FixtureData(), [], true)
            .Where(i => i.Severity == RoutingIssueSeverity.Error);
        Assert.Empty(errors);
    }

    [Fact]
    public void Conflict_SameMatcherDifferentPath_IsError()
    {
        var profile = new RoutingProfileEntry("p", "P",
        [
            new RoutingRule(null, ["dup.example"], "vpn", null, null, null),
            new RoutingRule(null, ["dup.example"], "direct", null, null, null),
        ]);
        var issues = RoutingRuleValidator.ValidateProfileConflicts(profile);
        Assert.Contains(issues, i => i.Severity == RoutingIssueSeverity.Error && i.Text.Contains("Конфликт правил"));
    }

    [Fact]
    public void Conflict_SameMatcherSamePath_DuplicateIsError()
    {
        var profile = new RoutingProfileEntry("p", "P",
        [
            new RoutingRule(null, ["dup.example"], "vpn", null, null, null),
            new RoutingRule(null, ["dup.example"], "vpn", null, null, null),
        ]);
        var issues = RoutingRuleValidator.ValidateProfileConflicts(profile);
        Assert.Contains(issues, i => i.Severity == RoutingIssueSeverity.Error && i.Text.Contains("Дубликат"));
    }

    [Fact]
    public void ProfileId_LatinDigits_Stable()
    {
        Assert.True(RoutingRuleValidator.IsValidProfileId("my-profile_1.2"));
        Assert.False(RoutingRuleValidator.IsValidProfileId(""));
        Assert.False(RoutingRuleValidator.IsValidProfileId("-lead"));
        Assert.False(RoutingRuleValidator.IsValidProfileId("имя"));
    }

    // --- CRUD через settings.patch ---

    [Fact]
    public async Task CreateProfile_PreservesForeignProfileAndUnknownKeys()
    {
        var gateway = new FakeGateway();
        JsonObject? capturedPatch = null;
        gateway.InvokeHandler = (method, parameters) =>
        {
            if (method == "settings.get")
                return Task.FromResult<JsonNode?>(FixtureSettings());
            if (method == "settings.patch")
            {
                capturedPatch = parameters;
                return Task.FromResult<JsonNode?>(new JsonObject { ["config_rev"] = 8 });
            }
            if (method == "routing.state")
                return Task.FromResult<JsonNode?>(new JsonObject { ["routing_active"] = "other", ["profile_pending"] = false });
            throw new InvalidOperationException(method);
        };

        var editor = new RoutingProfilesEditor(gateway);
        var outcome = await editor.WriteAsync(
            RoutingProfilesEditor.CreateProfilePatch("mine", "Мой"), "создание", CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.NotNull(capturedPatch);
        var parameters = capturedPatch!;
        var patch = Assert.IsType<JsonObject>(parameters["patch"]);
        var profiles = Assert.IsType<JsonObject>(patch["routing_profiles"]);
        Assert.True(profiles.ContainsKey("other"), "чужой профиль сохранён");
        Assert.True(profiles.ContainsKey("mine"), "новый профиль добавлен");
        Assert.Equal(7L, parameters["expected_config_rev"]!.GetValue<long>());
        Assert.False(patch.ContainsKey("xray_routes"), "патч не трогает чужие ключи settings");
    }

    [Fact]
    public async Task DeleteActive_WithReplacement_SendsRoutingActive()
    {
        var gateway = new FakeGateway();
        JsonObject? capturedPatch = null;
        gateway.InvokeHandler = (method, parameters) =>
        {
            if (method == "settings.get") return Task.FromResult<JsonNode?>(FixtureSettings());
            if (method == "settings.patch") { capturedPatch = parameters; return Task.FromResult<JsonNode?>(new JsonObject()); }
            if (method == "routing.state") return Task.FromResult<JsonNode?>(new JsonObject());
            throw new InvalidOperationException(method);
        };

        var editor = new RoutingProfilesEditor(gateway);
        var data = await editor.LoadAsync(CancellationToken.None);
        Assert.Equal("other", data.Active);

        var outcome = await editor.WriteAsync(
            RoutingProfilesEditor.DeleteProfilePatch("other", "mine"), "удаление активного", CancellationToken.None);
        Assert.True(outcome.Success);
        var patch = Assert.IsType<JsonObject>(capturedPatch!["patch"]);
        Assert.Equal("mine", patch["routing_active"]?.GetValue<string>());
        var profiles = Assert.IsType<JsonObject>(patch["routing_profiles"]);
        Assert.False(profiles.ContainsKey("other"));
    }

    [Fact]
    public async Task DeleteActive_NoReplacement_DefaultPolicy()
    {
        var gateway = new FakeGateway();
        JsonObject? capturedPatch = null;
        gateway.InvokeHandler = (method, parameters) =>
        {
            if (method == "settings.get") return Task.FromResult<JsonNode?>(FixtureSettings());
            if (method == "settings.patch") { capturedPatch = parameters; return Task.FromResult<JsonNode?>(new JsonObject()); }
            if (method == "routing.state") return Task.FromResult<JsonNode?>(new JsonObject());
            throw new InvalidOperationException(method);
        };

        var editor = new RoutingProfilesEditor(gateway);
        var outcome = await editor.WriteAsync(
            RoutingProfilesEditor.DeleteProfilePatch("other", null), "удаление активного", CancellationToken.None);
        Assert.True(outcome.Success);
        var patch = Assert.IsType<JsonObject>(capturedPatch!["patch"]);
        Assert.Equal(string.Empty, patch["routing_active"]?.GetValue<string>());
    }

    [Fact]
    public async Task SwitchActive_SendsOnlyRoutingActive()
    {
        var gateway = new FakeGateway();
        JsonObject? capturedPatch = null;
        gateway.InvokeHandler = (method, parameters) =>
        {
            if (method == "settings.get") return Task.FromResult<JsonNode?>(FixtureSettings());
            if (method == "settings.patch") { capturedPatch = parameters; return Task.FromResult<JsonNode?>(new JsonObject()); }
            if (method == "routing.state") return Task.FromResult<JsonNode?>(new JsonObject());
            throw new InvalidOperationException(method);
        };

        var editor = new RoutingProfilesEditor(gateway);
        var outcome = await editor.WriteAsync(
            RoutingProfilesEditor.SwitchActivePatch("mine"), "переключение", CancellationToken.None);
        Assert.True(outcome.Success);
        var patch = Assert.IsType<JsonObject>(capturedPatch!["patch"]);
        var keys = patch.Select(kv => kv.Key).ToList();
        Assert.Contains("routing_active", keys);
        Assert.False(keys.Contains("routing_profiles"), "переключение шлёт только routing_active");
        Assert.Equal("mine", patch["routing_active"]?.GetValue<string>());
    }

    [Fact]
    public void Preview_DoesNotWrite()
    {
        var before = FixtureData();
        var patch = RoutingProfilesEditor.CreateProfilePatch("mine", "Мой")(before);
        var text = RoutingProfilesEditor.BuildPreview(before, patch);
        Assert.Contains("Добавлен профиль mine", text);
        Assert.Contains("routing_profiles", text);
        // предпросмотр — чистая функция: никаких вызовов шлюза (FakeGateway бросил бы исключение)
    }

    [Fact]
    public async Task StaleRevision_KeepsDraft_ReappliesOnFreshData()
    {
        var gateway = new FakeGateway();
        var patchCount = 0;
        gateway.InvokeHandler = (method, parameters) =>
        {
            switch (method)
            {
                case "settings.get":
                    var rev = patchCount == 0 ? 7 : 9;
                    return Task.FromResult<JsonNode?>(FixtureSettings(rev));
                case "settings.patch":
                    patchCount++;
                    if (patchCount == 1) throw FakeGateway.StaleRevisionError();
                    return Task.FromResult<JsonNode?>(new JsonObject());
                case "routing.state":
                    return Task.FromResult<JsonNode?>(new JsonObject());
                default:
                    throw new InvalidOperationException(method);
            }
        };

        var editor = new RoutingProfilesEditor(gateway);
        var first = await editor.WriteAsync(
            RoutingProfilesEditor.CreateProfilePatch("mine", "Мой"), "создание", CancellationToken.None);
        Assert.True(first.Stale);
        Assert.False(first.Success);
        Assert.True(editor.HasDraft);

        var second = await editor.ReapplyDraftAsync(CancellationToken.None);
        Assert.True(second.Success, second.Message);
        Assert.False(editor.HasDraft);
        Assert.Equal(2, patchCount);
    }

    [Fact]
    public async Task PendingProfile_WarnsRestartNotImmediate()
    {
        var gateway = new FakeGateway();
        gateway.InvokeHandler = (method, parameters) => method switch
        {
            "settings.get" => Task.FromResult<JsonNode?>(FixtureSettings()),
            "settings.patch" => Task.FromResult<JsonNode?>(new JsonObject()),
            "routing.state" => Task.FromResult<JsonNode?>(new JsonObject
            {
                ["routing_active"] = "mine",
                ["profile_pending"] = true,
                ["profile_routes"] = new JsonObject { ["arena.example"] = "proxy" },
                ["effective"] = new JsonObject { ["youtube_via_vpn"] = false },
            }),
            _ => throw new InvalidOperationException(method),
        };

        var editor = new RoutingProfilesEditor(gateway);
        var outcome = await editor.WriteAsync(
            RoutingProfilesEditor.CreateProfilePatch("mine", "Мой"), "создание", CancellationToken.None);
        Assert.True(outcome.Pending);
        Assert.Contains("после перезапуска сеанса", outcome.Message);
        Assert.Contains("profile_pending", outcome.VerifyText);
        Assert.Contains("profile_routes", outcome.VerifyText);
    }

    private static JsonObject FixtureSettings(long configRev = 7) => new()
    {
        ["settings"] = new JsonObject
        {
            ["routing_profiles"] = new JsonObject
            {
                ["other"] = new JsonObject
                {
                    ["name"] = "Чужой",
                    ["rules"] = new JsonArray(new JsonObject
                    {
                        ["path"] = "vpn",
                        ["domains"] = new JsonArray("other.example"),
                    }),
                },
            },
            ["routing_catalog"] = new JsonObject
            {
                ["arena"] = new JsonArray("arena.example", "203.0.113.0/24"),
            },
            ["routing_active"] = "other",
            ["xray_routes"] = new JsonObject { ["keep.example"] = "direct" },
        },
        ["config_rev"] = configRev,
    };
}