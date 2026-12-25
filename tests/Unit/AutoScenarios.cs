using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Graph;
using BypassTray.Application.Scenarios;
using BypassTray.Application.State;
using BypassTray.Application.Testing;
using BypassTray.Ipc.Frames;
using BypassTray.Ipc.Transport;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Исполняемые без сети сценарии испытаний T02..T07, T15, T16, T19:
/// фейковый сервер (FakeCoreServer) и фейковый шлюз (FakeGateway).
/// Тела сценариев возвращают ScenarioRunRequest для TestRunner.
/// </summary>
internal static class AutoScenarios
{
    private static CoreGateway NewGateway() =>
        new(new SystemClock(), new ReconnectPolicy(() => 0.0), coreExePath: null);

    private static ScenarioSpec Spec(string id) => ScenarioCatalog.Find(id)!;

    private static CoreCallException VerifyFailed(string reasonCode) =>
        new(CoreErrorClassifier.Classify(new RpcErrorInfo(-32010, "VERIFY_FAILED",
            new JsonObject
            {
                ["kind"] = "VERIFY_FAILED",
                ["detail"] = new JsonObject { ["reason_code"] = reasonCode },
            })));

    /// <summary>Хранилище settings в памяти: settings.get/settings.patch/routing.state.</summary>
    private sealed class FakeSettingsStore
    {
        public JsonObject Settings { get; } = new();
        public long ConfigRev { get; set; } = 1;
        public bool StaleNextPatch { get; set; }
        public List<JsonObject> Patches { get; } = [];

        public JsonNode SettingsResult() => new JsonObject
        {
            ["settings"] = Settings.DeepClone(),
            ["config_rev"] = ConfigRev,
        };

        public Task<JsonNode?> Handle(string method, JsonObject? parameters)
        {
            if (method == "settings.get")
                return Task.FromResult<JsonNode?>(SettingsResult());

            if (method == "settings.patch")
            {
                if (StaleNextPatch)
                {
                    StaleNextPatch = false;
                    throw FakeGateway.StaleRevisionError();
                }
                var patch = parameters!["patch"] as JsonObject ?? new JsonObject();
                Patches.Add(patch.DeepClone() as JsonObject ?? new JsonObject());
                foreach (var kv in patch)
                    Settings[kv.Key] = kv.Value?.DeepClone();
                ConfigRev++;
                return Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });
            }

            if (method == "routing.state")
            {
                return Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["routing_active"] = Settings["routing_active"]?.DeepClone() ?? string.Empty,
                    ["profile_pending"] = false,
                    ["profile_routes"] = new JsonObject(),
                    ["game_routes"] = new JsonObject(),
                    ["effective"] = new JsonObject(),
                });
            }

            if (method == "reachability.status")
                return Task.FromResult<JsonNode?>(new JsonObject { ["effective_mode"] = "auto" });

            return Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });
        }
    }

    // --- T02: дроблёные кадры / неверный токен / несовместимая версия ---

    public static ScenarioRunRequest T02()
    {
        FakeCoreServer? server = null;
        var results = new List<string>();
        return new ScenarioRunRequest(
            Spec("T02"),
            CheckPreconditions: _ => Task.CompletedTask,
            CaptureBaseline: _ => Task.FromResult<IReadOnlyDictionary<string, string>>(
                new Dictionary<string, string> { ["refusals"] = results.Count.ToString() }),
            Act: async _ =>
            {
                server = new FakeCoreServer();

                // 1. Дроблёный кадр: склеивается, ответ приходит, зависания нет.
                await FragmentedFrameAsync(server);
                results.Add("дроблёный кадр: ok");

                // 2. Неверный токен: понятный отказ, токен не в сообщении.
                using (var badToken = new FakeCoreServer { RejectToken = true })
                {
                    var gateway = NewGateway();
                    var ex = await Assert.ThrowsAsync<CoreCallException>(
                        () => gateway.ConnectAsync(badToken.DataDir, badToken.DataDir, CancellationToken.None));
                    Assert.Equal(CoreErrorCategory.PermissionDenied, ex.Error.Category);
                    Assert.DoesNotContain(badToken.Token, ex.Error.Message);
                    results.Add("неверный токен: PERMISSION_DENIED");
                }

                // 3. Несовместимая версия API: supported_versions видны.
                using (var incompatible = new FakeCoreServer { IncompatibleApi = true })
                {
                    var gateway = NewGateway();
                    var ex = await Assert.ThrowsAsync<CoreCallException>(
                        () => gateway.ConnectAsync(incompatible.DataDir, incompatible.DataDir, CancellationToken.None));
                    Assert.Equal(CoreErrorCategory.ApiIncompatible, ex.Error.Category);
                    Assert.Contains(2, ex.Error.SupportedVersions);
                    results.Add("несовместимая версия: API_INCOMPATIBLE");
                }
            },
            WaitForCondition: _ => Task.CompletedTask,
            Probe: _ => Task.FromResult(string.Join("; ", results)),
            Compare: (_, _) => (results.Count == 3, $"отказов разобрано: {results.Count} из 3"),
            Restore: async _ =>
            {
                server?.Dispose();
                await Task.CompletedTask;
            },
            VerifyCleanup: _ =>
            {
                if (server is { } s && Directory.Exists(s.DataDir))
                    throw new InvalidOperationException("каталог endpoint не удалён");
                return Task.CompletedTask;
            });
    }

    private static async Task FragmentedFrameAsync(FakeCoreServer server)
    {
        var frame = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 42,
            ["method"] = "core.hello",
            ["params"] = new JsonObject { ["client"] = "BypassTray" },
        };
        var bytes = JsonRpcFrame.Serialize(frame);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        var stream = client.GetStream();
        await stream.WriteAsync(bytes.AsMemory(0, bytes.Length / 2));
        await Task.Delay(100); // кадр разорван на два сегмента
        await stream.WriteAsync(bytes.AsMemory(bytes.Length / 2));

        var decoder = new FrameDecoder();
        var buffer = new byte[8192];
        var read = await stream.ReadAsync(buffer);
        var frames = decoder.Feed(buffer.AsSpan(0, read)).ToList();
        var response = Assert.Single(frames);
        Assert.Equal(42, response.Body["id"]?.GetValue<int>());
        Assert.NotNull(response.Body["result"]);
    }

    // --- T03: пропуск событий и перезапуск ---

    public static ScenarioRunRequest T03()
    {
        FakeCoreServer? server = null;
        CoreGateway? gateway = null;
        var initial = new Dictionary<string, string>();
        return new ScenarioRunRequest(
            Spec("T03"),
            CheckPreconditions: _ => Task.CompletedTask,
            CaptureBaseline: _ => Task.FromResult<IReadOnlyDictionary<string, string>>(initial),
            Act: async _ =>
            {
                server = new FakeCoreServer();
                gateway = NewGateway();
                await gateway.ConnectAsync(server.DataDir, server.DataDir, CancellationToken.None);
                initial["event_seq"] = gateway.CurrentSnapshot.EventSeq?.ToString() ?? "?";
                initial["instance_id"] = gateway.CurrentSnapshot.InstanceId ?? "?";

                // Пропуск seq (5 → 7): GapDetected → переснимок и переподписка.
                var stateCallsBefore = server.StateGetCalls;
                server.SendEvent("inst-1", 7);
                await WaitForAsync(() => server.StateGetCalls > stateCallsBefore);

                // Перезапуск демона: другой instance_id → старые события не смешиваются.
                server.InstanceId = "inst-2";
                server.SendEvent("inst-2", 7);
                await WaitForAsync(() => gateway.CurrentSnapshot.InstanceId == "inst-2");
            },
            WaitForCondition: _ => Task.CompletedTask,
            Probe: _ => Task.FromResult(
                $"instance={gateway?.CurrentSnapshot.InstanceId}, seq={gateway?.CurrentSnapshot.EventSeq}"),
            Compare: (_, _) =>
            {
                var ok = gateway?.CurrentSnapshot.InstanceId == "inst-2"
                    && gateway?.IsConnected == true
                    && initial.GetValueOrDefault("instance_id") == "inst-1";
                return (ok, "снимок согласован после пропуска и смены instance_id");
            },
            Restore: async _ =>
            {
                if (gateway is not null)
                    await gateway.DisconnectAsync(CancellationToken.None);
                server?.Dispose();
            },
            VerifyCleanup: _ =>
            {
                if (server is { } s && Directory.Exists(s.DataDir))
                    throw new InvalidOperationException("каталог endpoint не удалён");
                return Task.CompletedTask;
            });
    }

    // --- T04: двойной start и потеря ответа ---

    public static ScenarioRunRequest T04()
    {
        var gateway = new FakeGateway { Snapshot = WithState("stopped") };
        var startCalls = 0;
        var operationsGetCalls = 0;
        var outcomes = new List<SessionCommandResult>();
        gateway.InvokeHandler = async (method, parameters) =>
        {
            if (method == "connection.start")
            {
                startCalls++;
                if (startCalls == 1)
                {
                    // Первый start «висит»: второй вызов двойного клика должен быть отклонён,
                    // а не отправить второй connection.start.
                    await Task.Delay(200);
                    throw FakeGateway.OutcomeUnknownError(); // потеря ответа на первом start
                }
                return new JsonObject { ["accepted"] = true };
            }
            if (method == "operations.get")
            {
                operationsGetCalls++;
                return new JsonObject { ["status"] = "failed" };
            }
            return new JsonObject { ["ok"] = true };
        };
        // Снимки для ожидания конечного состояния и сверки.
        gateway.SnapshotSequence.Enqueue(WithState("running"));
        gateway.SnapshotSequence.Enqueue(WithState("running"));

        return new ScenarioRunRequest(
            Spec("T04"),
            CheckPreconditions: _ => Task.CompletedTask,
            CaptureBaseline: _ => Task.FromResult<IReadOnlyDictionary<string, string>>(
                new Dictionary<string, string> { ["start_calls"] = startCalls.ToString() }),
            Act: async _ =>
            {
                var controller = new SessionController(gateway, new SystemClock(),
                    TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(50));

                // Двойной start: одна операция (Interlocked), второй вызов отклонён.
                var first = controller.StartAsync(CancellationToken.None);
                var second = controller.StartAsync(CancellationToken.None);
                outcomes.AddRange(await Task.WhenAll(first, second));

                // Потеря ответа уже случилась на первом start: результат восстановлен сверкой.
                Assert.Single(outcomes, o => o.Outcome == SessionCommandOutcome.OutcomeUnknown);
                Assert.Single(outcomes, o => o.Outcome == SessionCommandOutcome.Rejected);
            },
            WaitForCondition: _ => Task.CompletedTask,
            Probe: _ => Task.FromResult($"connection.start={startCalls}, operations.get={operationsGetCalls}"),
            Compare: (_, _) =>
            {
                var ok = startCalls == 1 && operationsGetCalls >= 1;
                return (ok, "одна операция; результат восстановлен сверкой operations.get");
            },
            Restore: _ => Task.CompletedTask,
            VerifyCleanup: _ => Task.CompletedTask);

        static AppSnapshot WithState(string state) => new()
        {
            Core = new StatusView("Ядро", "подключено", StatusKind.Ok),
            Session = new StatusView("Сеанс", state, StatusKind.Ok),
            Capture = new StatusView("Захват", "нет данных", StatusKind.Unknown),
            Profile = new StatusView("Профиль", "—", StatusKind.Unknown),
            Mode = new StatusView("Режим", "—", StatusKind.Unknown),
            UpdatedAt = DateTimeOffset.UtcNow,
            SessionState = state,
            Revision = 1,
        };
    }

    // --- T05: создать A и B, изменить A, перезапустить ---

    public static ScenarioRunRequest T05()
    {
        var gateway = new FakeGateway();
        var store = new FakeSettingsStore();
        store.Settings["routing_profiles"] = new JsonObject();
        store.Settings["routing_active"] = string.Empty;
        store.Settings["xray_routes"] = new JsonObject { ["legacy"] = true }; // неизвестный ключ — должен сохраниться
        gateway.InvokeHandler = store.Handle;
        var editor = new RoutingProfilesEditor(gateway);
        var profilesAfter = new Dictionary<string, RoutingProfileEntry>();

        return new ScenarioRunRequest(
            Spec("T05"),
            CheckPreconditions: _ => Task.CompletedTask,
            CaptureBaseline: _ => Task.FromResult<IReadOnlyDictionary<string, string>>(
                new Dictionary<string, string> { ["profiles"] = profilesAfter.Count.ToString() }),
            Act: async _ =>
            {
                var a = await editor.WriteAsync(RoutingProfilesEditor.CreateProfilePatch("a", "Профиль A"), "создать A", CancellationToken.None);
                Assert.True(a.Success, a.Message);
                var b = await editor.WriteAsync(RoutingProfilesEditor.CreateProfilePatch("b", "Профиль B"), "создать B", CancellationToken.None);
                Assert.True(b.Success, b.Message);
                var changed = await editor.WriteAsync(
                    RoutingProfilesEditor.SetRulesPatch("a", [new RoutingRule("youtube", ["youtube.com"], "vpn", null, null, null)]),
                    "изменить A", CancellationToken.None);
                Assert.True(changed.Success, changed.Message);

                // «Перезапуск»: перечитать settings.get.
                var data = await editor.LoadAsync(CancellationToken.None);
                foreach (var kv in data.Profiles)
                    profilesAfter[kv.Key] = kv.Value;
            },
            WaitForCondition: _ => Task.CompletedTask,
            Probe: _ => Task.FromResult($"профилей: {profilesAfter.Count}"),
            Compare: (_, _) =>
            {
                var ok = profilesAfter.ContainsKey("b")
                    && profilesAfter["a"].Rules.Count == 1
                    && store.Settings["xray_routes"] is JsonObject;
                return (ok, "B и неизвестные поля сохранены, A изменён");
            },
            Restore: _ => Task.CompletedTask,
            VerifyCleanup: _ => Task.CompletedTask);
    }

    // --- T06: конкурентная правка ---

    public static ScenarioRunRequest T06()
    {
        var gateway = new FakeGateway();
        var store = new FakeSettingsStore();
        store.Settings["routing_profiles"] = new JsonObject();
        store.Settings["routing_active"] = string.Empty;
        gateway.InvokeHandler = store.Handle;
        var editor = new RoutingProfilesEditor(gateway);
        var staleShown = false;
        var externalKept = false;

        return new ScenarioRunRequest(
            Spec("T06"),
            CheckPreconditions: _ => Task.CompletedTask,
            CaptureBaseline: _ => Task.FromResult<IReadOnlyDictionary<string, string>>(
                new Dictionary<string, string> { ["draft"] = editor.HasDraft ? "есть" : "нет" }),
            Act: async _ =>
            {
                var first = await editor.WriteAsync(
                    RoutingProfilesEditor.CreateProfilePatch("a", "Профиль A"), "создать A", CancellationToken.None);
                Assert.True(first.Success, first.Message);

                // Конкурентная правка: внешнее изменение + устаревшая ревизия.
                store.Settings["routing_active"] = "external";
                store.StaleNextPatch = true;
                var second = await editor.WriteAsync(
                    RoutingProfilesEditor.SetRulesPatch("a", [new RoutingRule("discord", ["discord.com"], "vpn", null, null, null)]),
                    "изменить A (конкурирующая)", CancellationToken.None);
                Assert.True(second.Stale, "конфликт ревизии должен быть показан до перезаписи");
                Assert.True(editor.HasDraft, "черновик сохранён");
                staleShown = true;

                var reapply = await editor.ReapplyDraftAsync(CancellationToken.None);
                Assert.True(reapply.Success, reapply.Message);
                externalKept = JsonNodeHelpers.GetString(store.Settings["routing_active"]) == "external";
            },
            WaitForCondition: _ => Task.CompletedTask,
            Probe: _ => Task.FromResult($"черновик: {(editor.HasDraft ? "есть" : "применён")}"),
            Compare: (_, _) => (staleShown && externalKept, "конфликт показан до перезаписи; чужая правка сохранена"),
            Restore: _ => Task.CompletedTask,
            VerifyCleanup: _ => Task.CompletedTask);
    }

    // --- T07: Manual → Profile → Automatic ---

    public static ScenarioRunRequest T07()
    {
        var gateway = new FakeGateway();
        var store = new FakeSettingsStore();
        store.Settings["automation"] = new JsonObject { ["version"] = 1, ["preset"] = "automatic" };
        store.Settings["routing_profiles"] = new JsonObject();
        store.Settings["routing_active"] = string.Empty;
        gateway.InvokeHandler = store.Handle;
        var automation = new RoutingAutomationEditor(gateway);
        var profiles = new RoutingProfilesEditor(gateway);
        var presets = new List<string>();

        return new ScenarioRunRequest(
            Spec("T07"),
            CheckPreconditions: _ => Task.CompletedTask,
            CaptureBaseline: _ => Task.FromResult<IReadOnlyDictionary<string, string>>(
                new Dictionary<string, string> { ["preset"] = CurrentPreset() }),
            Act: async _ =>
            {
                var manual = await automation.PatchAsync("manual", null, null, null, null, null, null, false, CancellationToken.None);
                Assert.True(manual.Success, manual.Message);
                presets.Add(CurrentPreset());

                var switched = await profiles.WriteAsync(RoutingProfilesEditor.SwitchActivePatch("p1"), "выбрать профиль", CancellationToken.None);
                Assert.True(switched.Success, switched.Message);

                var automatic = await automation.PatchAsync("automatic", null, null, null, null, null, null, false, CancellationToken.None);
                Assert.True(automatic.Success, automatic.Message);
                presets.Add(CurrentPreset());
            },
            WaitForCondition: _ => Task.CompletedTask,
            Probe: _ => Task.FromResult($"пресеты: {string.Join(" → ", presets)}; routing_active={JsonNodeHelpers.GetString(store.Settings["routing_active"])}"),
            Compare: (_, _) =>
            {
                var ok = presets.Count == 2 && presets[0] == "manual" && presets[1] == "automatic"
                    && JsonNodeHelpers.GetString(store.Settings["routing_active"]) == "p1";
                return (ok, "запрошенное и применённое состояния совпали");
            },
            Restore: _ => Task.CompletedTask,
            VerifyCleanup: _ => Task.CompletedTask);

        string CurrentPreset() =>
            JsonNodeHelpers.GetString(store.Settings["automation"]?["preset"]) ?? "?";
    }

    // --- T15: перенос, неправильная подпись и откат ---

    public static ScenarioRunRequest T15()
    {
        var gateway = new FakeGateway();
        var store = new FakeSettingsStore();
        store.Settings["routing_profiles"] = new JsonObject();
        store.Settings["routing_active"] = string.Empty;
        var settingsBefore = string.Empty;
        var analyzeError = string.Empty;
        var importError = string.Empty;
        var catalogError = string.Empty;
        string? badFile = null;
        string? packageFile = null;

        gateway.InvokeHandler = (method, parameters) =>
        {
            if (method == "transfer.analyze")
                throw new CoreCallException(CoreErrorClassifier.Classify(
                    new RpcErrorInfo(-32602, "INVALID_PARAMS", new JsonObject { ["kind"] = "INVALID_PARAMS" })));
            if (method == "transfer.import")
                throw VerifyFailed("bad_signature");
            if (method == "service_catalog.import")
                throw VerifyFailed("bad_signature");
            return store.Handle(method, parameters);
        };

        return new ScenarioRunRequest(
            Spec("T15"),
            CheckPreconditions: _ =>
            {
                badFile = Path.Combine(Path.GetTempPath(), "BypassTrayT15-" + Guid.NewGuid().ToString("N") + ".json");
                packageFile = Path.Combine(Path.GetTempPath(), "BypassTrayT15Pkg-" + Guid.NewGuid().ToString("N") + ".json");
                File.WriteAllText(badFile, "{ не JSON переноса");
                File.WriteAllText(packageFile, """{"version": 1, "services": {}}""");
                return Task.CompletedTask;
            },
            CaptureBaseline: _ =>
            {
                if (settingsBefore.Length == 0)
                    settingsBefore = store.Settings.ToJsonString();
                var state = store.Settings.ToJsonString() == settingsBefore ? "не изменены" : "ИЗМЕНЕНЫ";
                return Task.FromResult<IReadOnlyDictionary<string, string>>(
                    new Dictionary<string, string> { ["settings"] = state });
            },
            Act: async _ =>
            {
                var migration = new MigrationModel(gateway, new CallJournal());
                var analyze = await migration.AnalyzeAsync(badFile!, CancellationToken.None);
                Assert.False(analyze.Success);
                analyzeError = analyze.Error ?? string.Empty;

                var import = await migration.ImportAsync(badFile!, null, store.ConfigRev, CancellationToken.None);
                Assert.False(import.Success);
                importError = import.Error ?? string.Empty;

                var catalog = new ServiceCatalogImporter(gateway);
                var catalogResult = await catalog.ImportAsync(packageFile!, store.ConfigRev, CancellationToken.None);
                Assert.False(catalogResult.Success);
                catalogError = catalogResult.Message;
            },
            WaitForCondition: _ => Task.CompletedTask,
            Probe: _ => Task.FromResult($"analyze: {analyzeError}; import: {importError}; catalog: {catalogError}"),
            Compare: (_, _) =>
            {
                var unchanged = store.Settings.ToJsonString() == settingsBefore;
                var understood = analyzeError.Length > 0
                    && (importError.Contains("подпис", StringComparison.OrdinalIgnoreCase) || importError.Contains("bad_signature"))
                    && catalogError.Contains("Подпись", StringComparison.OrdinalIgnoreCase);
                return (unchanged && understood, "ошибочные пакеты не изменили рабочие данные; тексты понятны");
            },
            Restore: _ => Task.CompletedTask,
            VerifyCleanup: _ =>
            {
                if (badFile is not null) File.Delete(badFile);
                if (packageFile is not null) File.Delete(packageFile);
                return Task.CompletedTask;
            });
    }

    // --- T16: отмена задания и выход в трей (нет фонового опроса графа) ---

    public static ScenarioRunRequest T16()
    {
        var gateway = new FakeGateway();
        var cancelCalls = 0;
        gateway.InvokeHandler = (method, parameters) =>
        {
            if (method == "jobs.cancel")
                cancelCalls++;
            return Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });
        };
        var provider = new GraphProvider(gateway, new SystemClock(), TimeSpan.FromSeconds(2));
        var pollsAfterHide = -1;
        var pollsBeforeHide = -1;

        return new ScenarioRunRequest(
            Spec("T16"),
            CheckPreconditions: _ => Task.CompletedTask,
            CaptureBaseline: _ => Task.FromResult<IReadOnlyDictionary<string, string>>(
                new Dictionary<string, string> { ["polls"] = (pollsAfterHide >= 0 ? pollsAfterHide : pollsBeforeHide).ToString() }),
            Act: async _ =>
            {
                // Отмена задания подтверждается.
                await gateway.CancelJobAsync("job-1", CancellationToken.None);
                Assert.Equal(1, cancelCalls);

                // Выход в трей: опрос графа идёт только при видимости.
                provider.SetVisible(true);
                await Task.Delay(2300); // интервал опроса 2 с — хотя бы один цикл
                pollsBeforeHide = gateway.Calls.Count(c => c.Method == "connections.list");
                Assert.True(pollsBeforeHide >= 1, "при видимом окне опрос графа идёт");

                provider.SetVisible(false);
                await Task.Delay(2300);
                pollsAfterHide = gateway.Calls.Count(c => c.Method == "connections.list");
            },
            WaitForCondition: _ => Task.CompletedTask,
            Probe: _ => Task.FromResult($"опросов до скрытия: {pollsBeforeHide}, после: {pollsAfterHide}"),
            Compare: (_, _) => (pollsAfterHide == pollsBeforeHide, "фоновый опрос графа остановлен при скрытом окне"),
            Restore: _ => Task.CompletedTask,
            VerifyCleanup: _ => Task.CompletedTask);
    }

    // --- T19: короткая нагрузка — 200 вызовов через фейковый сервер ---

    public static ScenarioRunRequest T19()
    {
        FakeCoreServer? server = null;
        CoreGateway? gateway = null;
        var successes = 0;
        return new ScenarioRunRequest(
            Spec("T19"),
            CheckPreconditions: _ => Task.CompletedTask,
            CaptureBaseline: _ => Task.FromResult<IReadOnlyDictionary<string, string>>(
                new Dictionary<string, string> { ["calls"] = successes.ToString() }),
            Act: async _ =>
            {
                server = new FakeCoreServer();
                gateway = NewGateway();
                await gateway.ConnectAsync(server.DataDir, server.DataDir, CancellationToken.None);
                for (var i = 0; i < 200; i++)
                {
                    var result = await gateway.InvokeAsync("connection.nodes", null, CancellationToken.None);
                    if (result is not null)
                        successes++;
                }
            },
            WaitForCondition: _ => Task.CompletedTask,
            Probe: _ => Task.FromResult($"успешных вызовов: {successes}/200; вызовов серверу: {server?.Methods.Count}"),
            Compare: (_, _) =>
            {
                var ok = successes == 200
                    && server!.Methods.Count(c => c == "connection.nodes") == 200
                    && gateway!.CurrentSnapshot.InstanceId == "inst-1";
                return (ok, "200 вызовов без накопления ожидания (лимит 16) и без смены instance");
            },
            Restore: async _ =>
            {
                if (gateway is not null)
                    await gateway.DisconnectAsync(CancellationToken.None);
                server?.Dispose();
            },
            VerifyCleanup: _ =>
            {
                if (server is { } s && Directory.Exists(s.DataDir))
                    throw new InvalidOperationException("каталог endpoint не удалён");
                return Task.CompletedTask;
            });
    }

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs)
            await Task.Delay(50);
        if (!condition())
            throw new TimeoutException($"условие не выполнено за {timeoutMs} мс");
    }
}