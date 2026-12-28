using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Graph;
using BypassTray.Application.Navigation;
using BypassTray.Application.Onboarding;
using BypassTray.Application.Settings;
using BypassTray.Application.State;
using BypassTray.App.GraphView;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Пакет 9 (итоговая проверка, ТЗ п.2): сценарные тесты, недостающие после пакетов 1–8.
/// 1) цепочка «мастер → подключение → профиль → настройка главной → переключение кнопкой →
/// граф → трей → возврат → перезапуск» на VM-уровне (FakeGateway; реальный сокет и демон —
/// Integration/Stage16, здесь ветвления и переходы);
/// 2) правка автоматики дольше двух тиков опроса — черновик не затирается (существующий тест
/// покрывал один тик);
/// 3) закрытие конструктора без сохранения — настройки и источник привязки кнопки не изменены;
/// 4) узкое окно: пустой граф и одна кнопка — раскладка не падает, тексты читаемы (VM/XAML).
/// </summary>
public class Package9ScenarioChainTests
{
    private static MainViewModel NewVm(FakeGateway gateway, ClientSettings? settings = null) =>
        new(gateway, @"C:\data", @"C:\data", clientSettings: settings);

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

    private static RoutingProfileView Profile(MainViewModel vm, string id) =>
        vm.Profiles.Single(p => p.Id == id);

    private static DashboardProfileTileView Tile(MainViewModel vm) =>
        vm.DashboardTiles.Select(t => t.Profile).Single(t => t is not null)!;

    // ================= 1. Цепочка сценария (ТЗ п.2, сценарий 1) =================

    /// <summary>Управляемое ядро цепочки: профили alpha/beta, активен alpha; connections.list —
    /// пустой (граф виден, данных нет); записи управляемые.</summary>
    private sealed class ChainCore
    {
        private JsonObject _profiles = new();
        private string _active = "alpha";
        private long _rev = 1;

        public ChainCore()
        {
            _profiles = new JsonObject
            {
                ["alpha"] = new JsonObject { ["name"] = "Альфа", ["rules"] = new JsonArray() },
                ["beta"] = new JsonObject { ["name"] = "Бета", ["rules"] = new JsonArray() },
            };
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
                "connections.list" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["connections"] = new JsonArray(),
                    ["next_cursor"] = "",
                }),
                _ => Task.FromResult<JsonNode?>(new JsonObject()),
            };
        }

        public FakeGateway Gateway { get; } = new();
        public int Patches { get; private set; }
        public string Active => _active;

        private JsonObject Settings() => new()
        {
            ["settings"] = new JsonObject
            {
                ["routing_profiles"] = (JsonObject)_profiles.DeepClone(),
                ["routing_catalog"] = new JsonObject(),
                ["routing_active"] = _active,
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
            if (patch["routing_profiles"] is JsonObject profiles)
                _profiles = (JsonObject)profiles.DeepClone();
            if (patch["routing_active"] is JsonValue value && value.TryGetValue(out string? active))
                _active = active;
            _rev++;
            return Task.FromResult<JsonNode?>(new JsonObject());
        }
    }

    [Fact]
    public async Task Chain_Wizard_Connect_Profile_Dashboard_Button_Graph_Tray_Back_Restart()
    {
        // --- мастер: до прохождения показывается, после — нет (решение App; WizardSettingsApplier — Stage7) ---
        var settings = new ClientSettings();
        Assert.True(OnboardingRules.ShouldShow(settings, settingsFileExisted: false));
        settings.OnboardingCompleted = true; // мастер завершён
        Assert.False(OnboardingRules.ShouldShow(settings, settingsFileExisted: true));

        // Раскладка главной: граф + плитка профиля beta с источником текущего подключения.
        settings.Dashboard.Layouts =
        [
            new DashboardLayoutDef
            {
                Id = "l1",
                Name = "Вид",
                Items =
                {
                    new DashboardItemDef { InstanceId = "i1", Kind = "graph", Span = "full" },
                    new DashboardItemDef
                    {
                        InstanceId = "i2",
                        Kind = DashboardKindCatalog.ProfileKind,
                        Span = "half",
                        Options = new JsonObject { ["profileId"] = "beta", ["source"] = @"C:\data" },
                    },
                },
            },
        ];
        settings.Dashboard.ActiveLayoutId = "l1";

        var core = new ChainCore();
        core.Gateway.IsConnected = false; // старт: ядро не подключено
        core.Gateway.ConnectAsyncMarksConnected = true; // шов цепочки: ConnectAsync помечает соединение
        var vm = NewVm(core.Gateway, settings);

        // --- подключение: кнопка «Подключиться к ядру» — один проход, тост успеха ---
        vm.ConnectCoreCommand.Execute(null);
        await WaitUntilAsync(() => vm.Toasts.Any(t => t.Message == "Ядро подключено"));
        Assert.True(core.Gateway.IsConnected);
        Assert.Equal(1, core.Gateway.ConnectAsyncCalls);

        // --- профиль: список загружен, выбор beta без несохранённых правок — без диалога и без записи ---
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 2);
        vm.ProfileSwitchConfirmOverride = () =>
            throw new InvalidOperationException("диалог не должен вызываться без несохранённых изменений");
        vm.SelectedProfile = Profile(vm, "beta");
        Assert.Equal("beta", vm.SelectedProfile!.Id);
        Assert.Equal(0, core.Patches); // выбор — не запись

        // --- настройка главной: конструктор добавляет виджет, Done — запись настроек ---
        vm.OpenDashboardBuilderCommand.Execute(null);
        var builder = vm.DashboardBuilder!;
        builder.SaveRequested += (layouts, activeId, draft) => vm.ApplyBuilderDraft(layouts, activeId, draft);
        builder.AddKind("events");
        builder.Done();
        var layout = DashboardLayoutOps.FindLayout(settings.Dashboard, "l1")!;
        Assert.Contains("events", layout.Items.Select(i => i.Kind));

        // --- переключение кнопкой: плитка beta (свой источник) — одна запись routing_active ---
        vm.DashboardProfileApplyCommand.Execute(Tile(vm));
        await WaitUntilAsync(() => core.Patches == 1);
        await Task.Delay(100);
        Assert.Equal("beta", core.Active);

        // --- граф: главная видна — опрос connections.list идёт ---
        vm.IsWindowVisible = true;
        vm.Navigate(ScreenCatalog.ById(ScreenId.Dashboard));
        Assert.True(vm.TestGraphProvider.IsVisible);
        await WaitUntilAsync(() => core.Gateway.InvokeCount("connections.list") >= 1);

        // --- трей: окно скрыто — опрос графа выключен ---
        vm.IsWindowVisible = false;
        Assert.False(vm.TestGraphProvider.IsVisible);

        // --- возврат: окно видно — опрос снова включён ---
        vm.IsWindowVisible = true;
        Assert.True(vm.TestGraphProvider.IsVisible);

        // --- перезапуск: обрыв и повторное подключение — второй проход, тост, данные перечитаны ---
        core.Gateway.IsConnected = false;
        vm.ApplySnapshot(core.Gateway.CurrentSnapshot); // вид: нет связи
        core.Gateway.IsConnected = false;
        vm.ConnectCoreCommand.Execute(null);
        await WaitUntilAsync(() => vm.Toasts.Count(t => t.Message == "Ядро подключено") == 2);
        Assert.Equal(2, core.Gateway.ConnectAsyncCalls);
        Assert.True(core.Gateway.IsConnected);
    }

    // ================= 2. Правка автоматики дольше двух тиков (ТЗ п.2, сценарий 5) =================

    /// <summary>Управляемое ядро автоматики: preset правится тестом, config_rev растёт.</summary>
    private sealed class AutoCore
    {
        private string _preset = "manual";
        private long _rev = 1;

        public AutoCore()
        {
            Gateway.InvokeHandler = (method, _) => method switch
            {
                "settings.get" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["settings"] = new JsonObject
                    {
                        ["routing_profiles"] = new JsonObject
                        {
                            ["alpha"] = new JsonObject { ["name"] = "Альфа", ["rules"] = new JsonArray() },
                        },
                        ["routing_catalog"] = new JsonObject(),
                        ["routing_active"] = "alpha",
                        ["automation"] = new JsonObject
                        {
                            ["version"] = 1,
                            ["preset"] = _preset,
                            ["default_path"] = "direct",
                            ["budget"] = "balanced",
                            ["capture"] = "existing",
                            ["pool"] = new JsonObject { ["max_ready"] = 2 },
                        },
                    },
                    ["config_rev"] = _rev,
                }),
                "settings.patch" => Task.FromResult<JsonNode?>(new JsonObject()),
                "routing.state" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["routing_active"] = "alpha",
                    ["profile_pending"] = false,
                }),
                "reachability.status" => Task.FromResult<JsonNode?>(new JsonObject { ["mode"] = "off" }),
                "connection.nodes" => Task.FromResult<JsonNode?>(new JsonObject { ["nodes"] = new JsonArray() }),
                _ => Task.FromResult<JsonNode?>(new JsonObject()),
            };
        }

        public FakeGateway Gateway { get; } = new();

        public void ExternalPresetChanged(string preset)
        {
            _preset = preset;
            _rev++;
        }
    }

    [Fact]
    public async Task AutomationEdit_ThreePollTicks_DraftNotOverwritten()
    {
        var core = new AutoCore();
        var vm = NewVm(core.Gateway);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 1);

        vm.AutoPreset = "automatic";
        vm.AutoBudget = "economy";
        Assert.True(vm.HasAutoEdits);

        // Три тика опроса (дольше двух): ядро не менялось — черновик цел на каждом тике.
        for (var tick = 1; tick <= 3; tick++)
        {
            var reads = core.Gateway.InvokeCount("settings.get");
            vm.RefreshProfilesCommand.Execute(null);
            await WaitUntilAsync(() => core.Gateway.InvokeCount("settings.get") > reads);

            Assert.Equal("automatic", vm.AutoPreset);
            Assert.Equal("economy", vm.AutoBudget);
            Assert.True(vm.HasAutoEdits);
            Assert.Equal(string.Empty, vm.AutoConflictText); // конфликта нет — ядро не менялось
        }

        // Чужое изменение после долгой правки: конфликт показан, черновик цел (опрос жив).
        core.ExternalPresetChanged("profile");
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.AutoConflictText.Length > 0);
        Assert.Equal("automatic", vm.AutoPreset);
        Assert.Contains("изменён другим клиентом", vm.AutoConflictText);
    }

    // ================= 3. Закрытие конструктора без сохранения (ТЗ п.2, сценарий 3) =================

    [Fact]
    public void BuilderClose_Cancel_SettingsAndActionSourceUntouched()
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
                        InstanceId = "i1",
                        Kind = DashboardKindCatalog.ActionKind,
                        Span = "half",
                        Options = new JsonObject { ["actionId"] = "apply-profile:beta", ["source"] = @"C:\data" },
                    },
                },
            },
        ];
        settings.Dashboard.ActiveLayoutId = "l1";
        var before = JsonSerializer.Serialize(settings.Dashboard);

        var gateway = new FakeGateway();
        gateway.InvokeHandler = (method, _) => method switch
        {
            "routing.state" => Task.FromResult<JsonNode?>(new JsonObject { ["routing_active"] = "" }),
            "reachability.status" => Task.FromResult<JsonNode?>(new JsonObject()),
            "state.get" => Task.FromResult<JsonNode?>(new JsonObject { ["data"] = new JsonObject() }),
            "quality.nodes" => Task.FromResult<JsonNode?>(new JsonObject { ["nodes"] = new JsonArray() }),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        };
        var vm = NewVm(gateway, settings);
        var saves = 0;
        vm.SettingsChanged += () => saves++;

        var builder = new DashboardBuilderViewModel(vm);
        builder.SaveRequested += (layouts, activeId, draft) => vm.ApplyBuilderDraft(layouts, activeId, draft);
        builder.AddKind("events");
        Assert.True(builder.IsDirty);

        var gate = new DashboardBuilderCloseGate();
        var decision = gate.Decide(builder.IsDirty, builder.ClosingConfirmed, BuilderCloseAnswer.Cancel);
        Assert.True(decision.CancelCurrentClose); // текущее закрытие отменено
        gate.Reset();
        builder.Cancel(); // «Нет» — закрыть без сохранения

        Assert.Equal(before, JsonSerializer.Serialize(settings.Dashboard)); // настройки не изменились
        Assert.Equal(0, saves); // записи не было
        var item = Assert.Single(DashboardLayoutOps.FindLayout(settings.Dashboard, "l1")!.Items);
        Assert.Equal(@"C:\data", DashboardOptions.GetString(item, "source")); // источник привязки не потерян
        Assert.Equal("apply-profile:beta", DashboardOptions.GetString(item, "actionId"));
    }

    // ================= 4. Узкое окно: пустой граф и одна кнопка (ТЗ п.2, сценарий 6) =================

    [Fact]
    public void NarrowWindow_EmptyGraph_SingleButton_NoCrash_LabelsReadable()
    {
        // Пустой граф при узкой ширине: раскладка не падает, позиции пусты, масштаб валиден.
        var empty = new GraphModel([], [], [], [], "inst", DateTimeOffset.UtcNow);
        var layout = GraphLayout.Compute(empty, 289, 200);
        Assert.Empty(layout.Positions);
        Assert.True(layout.Scale > 0 && double.IsFinite(layout.Scale));
        Assert.True(layout.NaturalSize.Width > 0);

        // Пустое состояние — понятный текст (не пустой canvas): XAML показывает DashboardGraphEmptyText.
        Assert.Contains("Сначала запустите сеанс",
            GraphDisplayStateModel.EmptyText(GraphDisplayState.StartSessionFirst, false, null));
        Assert.Contains("нет связи с ядром",
            GraphDisplayStateModel.EmptyText(GraphDisplayState.Unavailable, false, null));
        var source = File.ReadAllText(FindRepoFile(@"src\App\Views\DashboardView.xaml"));
        Assert.Contains(@"Text=""{Binding DataContext.DashboardGraphEmptyText", source);

        // Одна кнопка: без ядра основная кнопка имеет читаемый текст (не пустая).
        var vm = NewVm(new FakeGateway { IsConnected = false, State = CoreConnectionState.Disconnected });
        vm.ApplySnapshot(new AppSnapshot
        {
            Core = new StatusView("Ядро", "отключено", StatusKind.Error),
            Session = new StatusView("Сеанс", "—", StatusKind.Unknown),
            Capture = new StatusView("Захват", "нет данных", StatusKind.Unknown),
            Profile = new StatusView("Профиль подключения", "—", StatusKind.Unknown),
            Mode = new StatusView("Режим", "—", StatusKind.Unknown),
            UpdatedAt = DateTimeOffset.UtcNow,
            SessionState = null,
            Revision = 0,
        });
        Assert.Equal("Подключиться к ядру", vm.ConnectButtonText);
        Assert.False(vm.DashboardPrimaryActionHidden); // «Настроить» — кнопка скрыта; здесь другое действие
    }

    private static string FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BypassTray.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var path = Path.Combine(dir!.FullName, relative);
        Assert.True(File.Exists(path), $"нет файла {path}");
        return path;
    }
}