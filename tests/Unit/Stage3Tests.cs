using System.Text.Json.Nodes;
using BypassTray.App.ViewModels;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Graph;
using BypassTray.Application.Navigation;
using BypassTray.Application.Onboarding;
using BypassTray.Application.Settings;
using BypassTray.Application.State;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Этап 3: макет главной (заголовок, баннер проблемы, состояния графа, таблица/подробности),
/// условия опроса графа (видимость, интервал, устаревание), Esc-приоритет панели подробностей,
/// проверка каталога данных и UAC-пояснение визарда. Чистые функции + флаги видимости VM.
/// </summary>
public class Stage3Tests
{
    private static JsonObject Connections(params string[] flowIds) =>
        new()
        {
            ["connections"] = new JsonArray([.. flowIds.Select(id => (JsonNode)new JsonObject
            {
                ["flow_id"] = id,
                ["target"] = "masked.example",
                ["port"] = 443,
                ["protocol"] = "tcp",
                ["upstream"] = "direct",
                ["rx_bytes"] = 100,
                ["tx_bytes"] = 50,
                ["age_ms"] = 1000,
                ["first_reply"] = true,
            })]),
            ["next_cursor"] = "",
        };

    private static FakeGateway ScriptedGateway()
    {
        var gateway = new FakeGateway();
        gateway.InvokeHandler = (method, _) => method switch
        {
            "connections.list" => Task.FromResult<JsonNode?>(Connections("f1")),
            "routing.state" => Task.FromResult<JsonNode?>(new JsonObject { ["routing_active"] = "" }),
            "reachability.status" => Task.FromResult<JsonNode?>(new JsonObject()),
            "state.get" => Task.FromResult<JsonNode?>(new JsonObject { ["data"] = new JsonObject() }),
            "quality.nodes" => Task.FromResult<JsonNode?>(new JsonObject { ["nodes"] = new JsonArray() }),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        };
        return gateway;
    }

    private static MainViewModel NewVm(FakeGateway gateway, ClientSettings? settings = null) =>
        new(gateway, @"C:\data", @"C:\data", clientSettings: settings);

    // ================= Макет главной: заголовок и баннер =================

    [Theory]
    [InlineData("running", "Сеанс работает")]
    [InlineData("stopped", "Сеанс остановлен")]
    [InlineData("degraded", "Сеанс работает с ограничениями")]
    public void Headline_FromSessionState(string sessionState, string expected)
    {
        var gateway = ScriptedGateway();
        gateway.Snapshot = gateway.Snapshot with { SessionState = sessionState };
        var vm = NewVm(gateway);
        vm.ApplySnapshot(gateway.Snapshot);
        Assert.Equal(expected, vm.DashboardHeadlineText);
    }

    [Fact]
    public async Task Headline_TransitionalOperations()
    {
        var gateway = ScriptedGateway();
        gateway.Snapshot = gateway.Snapshot with { SessionState = "stopped" };
        var release = new TaskCompletionSource<JsonNode?>();
        var inner = gateway.InvokeHandler;
        gateway.InvokeHandler = (method, parameters) =>
            method == "connection.start" ? (Task<JsonNode?>)release.Task : inner!(method, parameters);
        var vm = NewVm(gateway);
        vm.ApplySnapshot(gateway.Snapshot);
        vm.StartSessionCommand.Execute(null); // операция идёт — переходная строка
        Assert.Equal("Запускаем…", vm.DashboardHeadlineText);
        release.SetResult(new JsonObject { ["ok"] = true });
        await WaitUntilAsync(() => !vm.IsBusy);
    }

    [Fact]
    public void ProblemBanner_NoCore_OneReasonOneAction()
    {
        var gateway = ScriptedGateway();
        gateway.IsConnected = false;
        gateway.State = CoreConnectionState.Disconnected;
        var vm = NewVm(gateway);
        vm.ApplySnapshot(gateway.Snapshot);
        Assert.NotNull(vm.DashboardProblemBanner);
        Assert.Equal("Нет связи с ядром. Состояние сеанса неизвестно.", vm.DashboardProblemBanner!.Text);
        Assert.Equal("Повторить подключение", vm.DashboardProblemBanner.ActionText);
    }

    [Fact]
    public void ProblemBanner_LostConnection_RefreshAction()
    {
        var gateway = ScriptedGateway();
        gateway.State = CoreConnectionState.Stale;
        var vm = NewVm(gateway);
        vm.ApplySnapshot(gateway.Snapshot);
        Assert.NotNull(vm.DashboardProblemBanner);
        Assert.Contains("Связь потеряна", vm.DashboardProblemBanner!.Text, StringComparison.Ordinal);
        Assert.Equal("Обновить связь", vm.DashboardProblemBanner.ActionText);
    }

    [Fact]
    public void ProblemBanner_Running_NoBanner()
    {
        var gateway = ScriptedGateway();
        gateway.Snapshot = gateway.Snapshot with { SessionState = "running" };
        var vm = NewVm(gateway);
        vm.ApplySnapshot(gateway.Snapshot);
        Assert.Null(vm.DashboardProblemBanner);
    }

    [Fact]
    public void ProfileAndMode_Format()
    {
        var gateway = ScriptedGateway();
        var vm = NewVm(gateway);
        vm.ApplySnapshot(gateway.Snapshot);
        Assert.StartsWith("Профиль подключения · ", vm.DashboardProfileText, StringComparison.Ordinal);
        Assert.StartsWith("Режим · ", vm.DashboardModeText, StringComparison.Ordinal);
    }

    // ================= Состояния графа =================

    [Theory]
    [InlineData(false, false, 0, false, GraphDisplayState.Unavailable)]
    [InlineData(true, false, 0, false, GraphDisplayState.StartSessionFirst)]
    [InlineData(true, true, 0, false, GraphDisplayState.NoConnections)]
    [InlineData(true, true, 2, false, GraphDisplayState.Live)]
    [InlineData(true, true, 0, true, GraphDisplayState.Paused)]
    [InlineData(false, true, 3, true, GraphDisplayState.Paused)] // пауза важнее связи
    public void GraphState_Resolve(bool connected, bool running, int flows, bool paused, GraphDisplayState expected) =>
        Assert.Equal(expected, GraphDisplayStateModel.Resolve(connected, running, flows, paused));

    [Fact]
    public void GraphState_EmptyTexts_Distinct()
    {
        Assert.Equal("Сначала запустите сеанс — граф покажет соединения, которые передаёт ядро.",
            GraphDisplayStateModel.EmptyText(GraphDisplayState.StartSessionFirst, false, null));
        Assert.Equal("Активных соединений пока нет.",
            GraphDisplayStateModel.EmptyText(GraphDisplayState.NoConnections, false, null));
        Assert.StartsWith("Данные недоступны: нет связи с ядром.",
            GraphDisplayStateModel.EmptyText(GraphDisplayState.Unavailable, false, null), StringComparison.Ordinal);
        Assert.StartsWith("Отображение приостановлено.",
            GraphDisplayStateModel.EmptyText(GraphDisplayState.Paused, false, null), StringComparison.Ordinal);
        Assert.Equal(string.Empty, GraphDisplayStateModel.EmptyText(GraphDisplayState.Live, false, null));
    }

    [Fact]
    public void GraphState_StaleSnapshot_Marked()
    {
        var at = new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
        var text = GraphDisplayStateModel.EmptyText(GraphDisplayState.NoConnections, true, at);
        Assert.Contains("устарел", text, StringComparison.Ordinal);
        Assert.Contains(at.ToLocalTime().ToString("HH:mm:ss"), text, StringComparison.Ordinal);
    }

    [Fact]
    public void GraphCaption_OnlyCoreFlows() =>
        Assert.Equal("Показаны только соединения, которые передаёт ядро", GraphDisplayStateModel.Caption);

    [Fact]
    public void VmGraphStateText_DistinctCases()
    {
        var gateway = ScriptedGateway();
        var vm = NewVm(gateway);
        vm.ApplySnapshot(gateway.Snapshot); // stopped, без опроса — потоков нет
        Assert.Contains("Сначала запустите сеанс", vm.DashboardGraphEmptyText, StringComparison.Ordinal);

        gateway.Snapshot = gateway.Snapshot with { SessionState = "running" };
        vm.ApplySnapshot(gateway.Snapshot);
        Assert.Contains("Активных соединений пока нет", vm.DashboardGraphEmptyText, StringComparison.Ordinal);

        vm.PauseViewCommand.Execute(null);
        Assert.Contains("Отображение приостановлено", vm.DashboardGraphEmptyText, StringComparison.Ordinal);
        vm.PauseViewCommand.Execute(null);

        gateway.IsConnected = false;
        gateway.State = CoreConnectionState.Disconnected;
        vm.ApplySnapshot(gateway.Snapshot);
        Assert.Contains("Данные недоступны", vm.DashboardGraphEmptyText, StringComparison.Ordinal);
    }

    [Fact]
    public void FlowDetails_UnknownPath_ShowsOriginalTag()
    {
        var row = new MainViewModel.DashboardFlowRow("f1", "masked.example", 443, "tcp",
            "неизвестно (тег: custom)", "custom", "↓ 0 Б/с ↑ 0 Б/с", "150 Б", "1 с", 1000);
        var text = MainViewModel.BuildFlowDetails(row);
        Assert.DoesNotContain("Путь неизвестен", text, StringComparison.Ordinal); // тег есть — путь по тегу
        Assert.Contains("тег relay: custom", text, StringComparison.Ordinal);
        Assert.Contains("connections.list", text, StringComparison.Ordinal);
        Assert.Contains("1000 мс", text, StringComparison.Ordinal);

        var empty = new MainViewModel.DashboardFlowRow("f2", "masked.example", 80, "tcp",
            "неизвестно", "", "↓ 0 Б/с ↑ 0 Б/с", "0 Б", "—", 0);
        var emptyText = MainViewModel.BuildFlowDetails(empty);
        Assert.Contains("Путь неизвестен", emptyText, StringComparison.Ordinal);
    }

    // ================= Условия опроса графа =================

    [Fact]
    public void Provider_Interval_NotBelowTwoSeconds()
    {
        var provider = new GraphProvider(ScriptedGateway(), new SystemClock(), TimeSpan.FromMilliseconds(500));
        Assert.Equal(TimeSpan.FromSeconds(2), provider.Interval);
    }

    [Fact]
    public async Task Provider_Hidden_NoPolling()
    {
        var gateway = ScriptedGateway();
        var provider = new GraphProvider(gateway, new SystemClock());
        provider.SetVisible(true);
        await WaitUntilAsync(() => gateway.InvokeCount("connections.list") > 0); // немедленный первый опрос
        provider.SetVisible(false);
        var calls = gateway.InvokeCount("connections.list");
        await Task.Delay(TimeSpan.FromSeconds(2.4)); // цикл скрыт — опроса нет даже через интервал
        Assert.False(provider.IsVisible);
        Assert.Equal(calls, gateway.InvokeCount("connections.list"));
    }

    [Fact]
    public async Task Provider_Restored_StaleDataRefreshedImmediately()
    {
        var gateway = ScriptedGateway();
        var provider = new GraphProvider(gateway, new SystemClock());
        provider.SetVisible(true);
        await WaitUntilAsync(() => gateway.InvokeCount("connections.list") > 0);
        provider.SetVisible(false);
        var calls = gateway.InvokeCount("connections.list");
        await Task.Delay(TimeSpan.FromSeconds(2.2)); // данные устаревают (интервал 2 с прошёл)
        provider.SetVisible(true); // восстановление: устаревшие данные — сразу, не через тик цикла
        await WaitUntilAsync(() => gateway.InvokeCount("connections.list") > calls, TimeSpan.FromMilliseconds(800));
        Assert.True(provider.IsVisible);
    }

    [Fact]
    public async Task Provider_Disconnect_MarksStale_SuccessClears()
    {
        var gateway = ScriptedGateway();
        var provider = new GraphProvider(gateway, new SystemClock());
        await provider.RefreshAsync(CancellationToken.None);
        Assert.False(provider.IsStale);
        Assert.NotNull(provider.Current);

        gateway.IsConnected = false;
        await provider.RefreshAsync(CancellationToken.None);
        Assert.True(provider.IsStale);
        Assert.True(provider.Current!.IsStale); // последний успешный снимок помечен устаревшим

        gateway.IsConnected = true;
        await provider.RefreshAsync(CancellationToken.None);
        Assert.False(provider.IsStale);
        Assert.False(provider.Current!.IsStale);
    }

    [Theory]
    [InlineData(true, true, true)]   // окно видно + граф главной включён (по умолчанию)
    [InlineData(false, true, false)] // окно свёрнуто/трей — опроса нет
    public void VmGraphVisibility_WindowFlag(bool windowVisible, bool _, bool expected)
    {
        var gateway = ScriptedGateway();
        var vm = NewVm(gateway);
        vm.IsWindowVisible = windowVisible;
        Assert.Equal(expected, vm.TestGraphProvider.IsVisible);
    }

    [Fact]
    public void VmGraphVisibility_WidgetSettingAndScreen()
    {
        var settings = new ClientSettings();
        settings.Dashboard.Enabled = ["status"]; // граф выключен настройкой
        var gateway = ScriptedGateway();
        var vm = NewVm(gateway, settings);
        vm.IsWindowVisible = true;
        Assert.False(vm.TestGraphProvider.IsVisible); // главная без графа — не опрашиваем

        vm.Navigate(ScreenCatalog.ById(ScreenId.Session)); // экран «Сеанс» — граф виден
        Assert.True(vm.TestGraphProvider.IsVisible);

        vm.IsWindowVisible = false; // трей — останавливаем даже на экране «Сеанс»
        Assert.False(vm.TestGraphProvider.IsVisible);
    }

    [Fact]
    public void VmGraphVisibility_NewInstall_GraphEnabledByDefault()
    {
        // Новая установка: Enabled пусто — граф включён по умолчанию (существующие настройки не трогаем).
        var vm = NewVm(ScriptedGateway());
        vm.IsWindowVisible = true;
        Assert.True(vm.TestGraphProvider.IsVisible);
        Assert.True(DashboardLayout.IsWidgetEnabled(new DashboardSection(), "graph"));
    }

    // ================= Esc и панель подробностей =================

    [Theory]
    [InlineData(true, false, false, false, EscOutcome.CloseNav)]
    [InlineData(false, true, false, false, EscOutcome.CloseCard)]
    [InlineData(false, false, true, true, EscOutcome.CloseGraphDetails)]
    [InlineData(false, false, false, true, EscOutcome.Deselect)]
    [InlineData(false, false, false, false, null)]
    public void ResolveEsc_Priority(bool nav, bool card, bool details, bool selection, EscOutcome? expected) =>
        Assert.Equal(expected, ShellLayout.ResolveEsc(nav, card, details, selection));

    [Fact]
    public void GraphDetails_OpenClose_FocusEvent()
    {
        var vm = NewVm(ScriptedGateway());
        var closed = 0;
        vm.GraphDetailsClosed += () => closed++;
        vm.OnGraphVertexClicked("target/inst-1/f1");
        Assert.True(vm.IsGraphDetailsOpen);
        vm.CloseGraphDetails();
        Assert.False(vm.IsGraphDetailsOpen);
        Assert.Equal(1, closed);
        vm.CloseGraphDetails(); // повторное закрытие — без события
        Assert.Equal(1, closed);
    }

    // ================= Визард: каталог данных и UAC =================

    [Fact]
    public void DataDirProbe_ExistingDirectory_Writable()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bypasstray-stage3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var result = DataDirProbe.Probe(dir);
            Assert.True(result.Exists);
            Assert.False(result.Created);
            Assert.True(result.Writable);
            Assert.Null(result.Error);
            Assert.Equal("Каталог данных доступен для записи.", DataDirProbe.Describe(result));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void DataDirProbe_MissingDirectory_Created()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bypasstray-stage3-" + Guid.NewGuid().ToString("N"), "nested");
        try
        {
            var result = DataDirProbe.Probe(dir);
            Assert.False(result.Exists);
            Assert.True(result.Created);
            Assert.True(result.Writable);
            Assert.Contains("создан", DataDirProbe.Describe(result), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(Path.GetDirectoryName(dir)!, true);
        }
    }

    [Fact]
    public void UacNotice_ExplainsUnavailableAndFallback()
    {
        Assert.Contains("tun_split/tun_full", UacNotice.TunUnavailable, StringComparison.Ordinal);
        Assert.Contains("существующий прокси", UacNotice.TunUnavailable, StringComparison.Ordinal);
    }

    [Fact]
    public void Onboarding_Cancel_KeepsSettingsAccessible()
    {
        // Отмена (закрытие визарда без «Готово»/«Пропустить»): OnboardingCompleted не ставится —
        // настройки остаются доступными, мастер повторится при следующем запуске (не падение).
        var settings = new ClientSettings();
        var controller = new OnboardingController();
        controller.Next();
        controller.Next(); // Components
        Assert.False(settings.OnboardingCompleted);
        Assert.True(OnboardingRules.ShouldShow(settings, false));
        controller.Finish(settings, () => { });
        Assert.True(settings.OnboardingCompleted);
        Assert.False(OnboardingRules.ShouldShow(settings, false));
    }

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
}