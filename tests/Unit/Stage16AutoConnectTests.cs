using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Onboarding;
using BypassTray.Application.Scenarios;
using BypassTray.Application.Settings;
using BypassTray.App.ViewModels;
using BypassTray.Ipc.Endpoint;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Пакет 5: автоподключение к уже работающему ядру при старте приложения (наблюдение
/// живого прохода 28.12.2026, п.4: «Нет связи с ядром» при живом ядре). Одна фоновая
/// попытка после загрузки настроек и проверки мастера (мастер важнее): штатный
/// endpoint.json + hello — без окна, без UAC, без запуска демона. Кнопка/трей/F2/авто —
/// один проход подключения; ручное отключение — автоповтора нет; смена каталога —
/// отмена прохода, устаревший ответ отбрасывается. Журнал поддельного шлюза: число вызовов.
/// </summary>
public class Stage16AutoConnectTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
            try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    private string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "BypassTrayAuto-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static CoreGateway NewGateway() =>
        new(new SystemClock(), new ReconnectPolicy(() => 0.0), coreExePath: null);

    private static MainViewModel NewVm(ICoreGateway gateway, string coreDir, ClientSettings? settings = null) =>
        new(gateway, coreDir, coreDir, clientSettings: settings ?? new ClientSettings { OnboardingCompleted = true });

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs)
            await Task.Delay(50);
        Assert.True(condition(), $"условие не выполнено за {timeoutMs} мс");
    }

    /// <summary>Порт TCP-листенера, закрытого до подключения: соединение будет отвергнуто.</summary>
    private static int DeadPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void WriteEndpoint(string dataDir, int port)
    {
        Directory.CreateDirectory(dataDir);
        var info = new JsonObject
        {
            ["transport"] = "tcp",
            ["host"] = "127.0.0.1",
            ["port"] = port,
            ["token"] = "auto-test-token",
        };
        File.WriteAllText(Path.Combine(dataDir, EndpointFile.FileName), info.ToJsonString());
    }

    /// <summary>Журнал поддельного шлюза: вызовы connection.start/stop/restart (требование 5 — ноль при недоступном ядре).</summary>
    private static int SessionControlCalls(FakeCoreServer server) =>
        server.Methods.Count(m => m is "connection.start" or "connection.stop" or "connection.restart");

    private static int HelloCalls(FakeCoreServer server) =>
        server.Methods.Count(m => m == "core.hello");

    // --- требования 1 и 6: подключение без клика при старте; сеанс/профиль подтягиваются штатно ---

    [Fact]
    public async Task AutoConnect_LiveDaemon_ConnectsWithoutClick()
    {
        // Старт приложения: мастер не требуется (OnboardingCompleted=true) — App планирует
        // автоподключение (OnboardingRules.ShouldShow == false; мастер важнее).
        var settings = new ClientSettings { OnboardingCompleted = true };
        Assert.False(OnboardingRules.ShouldShow(settings, settingsFileExisted: true));

        using var server = new FakeCoreServer();
        var gateway = NewGateway();
        var vm = NewVm(gateway, server.DataDir, settings);

        await vm.TryAutoConnectAsync(); // ни кнопки, ни трея, ни F2 — только попытка старта

        Assert.True(gateway.IsConnected);
        Assert.Equal(CoreConnectionState.Connected, gateway.State);
        Assert.Contains(vm.Toasts, t => t.Message == "Ядро подключено");
        Assert.Equal(0, SessionControlCalls(server)); // сеанс при подключении не трогают
        await gateway.DisconnectAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AutoConnect_ActiveSession_SessionStateIsPulled()
    {
        using var server = new FakeCoreServer { SessionState = "running" };
        var gateway = NewGateway();
        var vm = NewVm(gateway, server.DataDir);

        await vm.TryAutoConnectAsync();

        Assert.True(gateway.IsConnected);
        Assert.Equal("running", gateway.CurrentSnapshot.SessionState);
        vm.ApplySnapshot(gateway.CurrentSnapshot); // UI получает неизменяемый снимок
        Assert.Equal("запущен", vm.Badges[1].Value);
        Assert.Equal(0, server.StartCalls);
        Assert.Equal(0, SessionControlCalls(server)); // start не вызывается
        await gateway.DisconnectAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AutoConnect_StoppedSession_Connected_SessionStopped_NoStart()
    {
        using var server = new FakeCoreServer { SessionState = "stopped" };
        var gateway = NewGateway();
        var vm = NewVm(gateway, server.DataDir);

        await vm.TryAutoConnectAsync();

        Assert.True(gateway.IsConnected);
        Assert.Equal("stopped", gateway.CurrentSnapshot.SessionState);
        vm.ApplySnapshot(gateway.CurrentSnapshot);
        Assert.Equal("Сеанс остановлен", vm.BuildSessionPresentation().StatusText);
        Assert.Equal(0, server.StartCalls); // подключено ≠ запущено: start не вызывается
        Assert.Equal(0, SessionControlCalls(server));
        await gateway.DisconnectAsync(CancellationToken.None);
    }

    // --- требования 2 и 5: ядро недоступно — «Нет связи», 0 start/stop/restart в журнале ---

    [Fact]
    public async Task AutoConnect_MissingEndpoint_StaysDisconnected_NoJournal()
    {
        var gateway = NewGateway();
        var vm = NewVm(gateway, TempDir()); // endpoint.json отсутствует

        await vm.TryAutoConnectAsync();

        Assert.False(gateway.IsConnected);
        Assert.Equal(CoreConnectionState.Disconnected, gateway.State);
        var presentation = vm.BuildSessionPresentation();
        Assert.Equal("Нет связи с ядром", presentation.StatusText);
        Assert.Equal("Подключиться к ядру", presentation.ActionText); // ручная кнопка остаётся
    }

    [Fact]
    public async Task AutoConnect_StaleEndpoint_StaysDisconnected_NoJournal()
    {
        var dir = TempDir();
        WriteEndpoint(dir, DeadPort()); // устаревший endpoint.json: порт отвергнут
        var gateway = NewGateway();
        var vm = NewVm(gateway, dir);

        await vm.TryAutoConnectAsync();

        Assert.False(gateway.IsConnected);
        Assert.Equal(CoreConnectionState.Disconnected, gateway.State);
        Assert.Equal("Нет связи с ядром", vm.BuildSessionPresentation().StatusText);
    }

    [Fact]
    public async Task AutoConnect_RejectedToken_StaysDisconnected_NoJournal()
    {
        using var server = new FakeCoreServer { RejectToken = true }; // ошибка hello: PERMISSION_DENIED
        var gateway = NewGateway();
        var vm = NewVm(gateway, server.DataDir);

        await vm.TryAutoConnectAsync();

        Assert.False(gateway.IsConnected);
        Assert.Equal(CoreConnectionState.Disconnected, gateway.State); // «подключение…» не виснет
        Assert.Equal("Нет связи с ядром", vm.BuildSessionPresentation().StatusText);
        Assert.Equal(0, SessionControlCalls(server));
    }

    // --- требование 2: ручное отключение — автоповтора нет ---

    [Fact]
    public async Task AutoConnect_AfterManualDisconnect_NoRetry()
    {
        using var server = new FakeCoreServer();
        var gateway = NewGateway();
        var vm = NewVm(gateway, server.DataDir);

        await gateway.ConnectAsync(server.DataDir, server.DataDir, CancellationToken.None); // ручное подключение
        Assert.True(gateway.IsConnected);
        await gateway.DisconnectAsync(CancellationToken.None); // ручное отключение
        Assert.True(gateway.UserDisconnected);

        await vm.TryAutoConnectAsync(); // попытка старта уважает ручное отключение
        Assert.False(gateway.IsConnected);

        await Task.Delay(200); // цикл переподключения тоже не срабатывает
        Assert.False(gateway.IsConnected);
        Assert.Equal(CoreConnectionState.Disconnected, gateway.State);
    }

    // --- требование 3: один проход подключения (трей, повторный старт, двойной F2, клик с авто) ---

    [Fact]
    public async Task AutoConnect_StartMinimizedToTray_StillConnects()
    {
        // Старт в трее: окно скрыто сразу после старта — автоподключение ведёт себя так же.
        var settings = new ClientSettings { OnboardingCompleted = true, StartMinimizedToTray = true };
        using var server = new FakeCoreServer();
        var gateway = NewGateway();
        var vm = NewVm(gateway, server.DataDir, settings);

        await vm.TryAutoConnectAsync();

        Assert.True(gateway.IsConnected);
        await gateway.DisconnectAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AutoConnect_SecondCall_NoSecondPass()
    {
        // Повторный вызов (повторный старт в трее): одна фоновая попытка за сессию.
        using var server = new FakeCoreServer();
        var gateway = NewGateway();
        var vm = NewVm(gateway, server.DataDir);

        await vm.TryAutoConnectAsync();
        await vm.TryAutoConnectAsync(); // второй вызов — попытка не повторяется

        Assert.True(gateway.IsConnected);
        Assert.Equal(2, HelloCalls(server)); // один проход = commands + events
        await gateway.DisconnectAsync(CancellationToken.None);
    }

    [Fact]
    public async Task DoubleF2_OneConnectPass()
    {
        using var server = new FakeCoreServer { HelloDelay = TimeSpan.FromMilliseconds(300) };
        var gateway = NewGateway();
        var vm = NewVm(gateway, server.DataDir);
        vm.ApplySnapshot(gateway.CurrentSnapshot); // отрисовка вида: нет IPC → «Подключиться к ядру»

        vm.ToggleConnectCommand.Execute(null); // F2 дважды подряд (проход ещё идёт)
        vm.ToggleConnectCommand.Execute(null);

        await WaitForAsync(() => gateway.IsConnected);
        Assert.Equal(2, HelloCalls(server)); // один цикл подключения, не два
        await gateway.DisconnectAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AutoConnectPlusManualClick_OnePass()
    {
        // Одновременность: автопопытка идёт (hello «висит») + клик кнопки — один проход,
        // два параллельных цикла подключения не возникают.
        using var server = new FakeCoreServer { HelloDelay = TimeSpan.FromMilliseconds(300) };
        var gateway = NewGateway();
        var vm = NewVm(gateway, server.DataDir);

        var auto = vm.TryAutoConnectAsync(); // фоновая попытка в процессе
        await Task.Delay(100);
        vm.ConnectCoreCommand.Execute(null); // клик во время прохода — присоединяется к нему

        await auto;
        await WaitForAsync(() => gateway.IsConnected);
        Assert.Equal(2, HelloCalls(server)); // один цикл
        await gateway.DisconnectAsync(CancellationToken.None);
    }

    // --- требование 4: смена каталога во время ожидания — старый ответ отброшен ---

    [Fact]
    public async Task AutoConnect_DirChangeDuringWait_StaleResponseDropped()
    {
        using var server = new FakeCoreServer { HelloDelay = TimeSpan.FromMilliseconds(1000) };
        var otherDir = TempDir();
        var gateway = NewGateway();
        var vm = NewVm(gateway, server.DataDir);

        var pass = vm.TryAutoConnectAsync(); // попытка ждёт hello (1 с)
        await Task.Delay(200);
        vm.SetCoreDir(otherDir); // смена каталога: проход отменяется, эпоха растёт
        await pass;

        Assert.False(gateway.IsConnected); // ответ старого каталога не применён
        Assert.Null(gateway.CurrentSnapshot.InstanceId);
        Assert.Equal(CoreConnectionState.Disconnected, gateway.State);
        Assert.Equal("Нет связи с ядром", vm.BuildSessionPresentation().StatusText);
    }

    // --- требование 1: мастер важнее автоподключения ---

    [Fact]
    public void Wizard_TakesPriority_AutoConnectNotScheduled()
    {
        // App планирует автоподключение только когда мастер не требуется.
        var fresh = new ClientSettings(); // OnboardingCompleted != true
        Assert.True(OnboardingRules.ShouldShow(fresh, settingsFileExisted: false));
        Assert.True(OnboardingRules.ShouldShow(fresh, settingsFileExisted: true));
        var completed = new ClientSettings { OnboardingCompleted = true };
        Assert.False(OnboardingRules.ShouldShow(completed, settingsFileExisted: true));
    }
}