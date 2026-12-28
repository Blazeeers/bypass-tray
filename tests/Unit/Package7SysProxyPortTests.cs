using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using BypassTray.App;
using BypassTray.App.ViewModels;
using BypassTray.Ipc.Transport;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Пакет 7 ТЗ (bypass-stand/logs/tz-p7.md): смена системного прокси-порта при рестарте xray.
/// Изолированный стенд: фейковый реестр (файл + счётчик записей) вместо HKCU, фейковый
/// исполнитель (TcpListener на порту 0 — случайный порт при каждом старте, как ядро с
/// ListenAddr "127.0.0.1:0" в internal/daemon/executor.go). Реальный HKCU и демон не
/// используются. Логика Apply/Restore/владения — по образцу ядра:
/// internal/daemon/routing_loop.go (applySystemProxy/removeSystemProxy),
/// internal/platform/windows/sysproxy.go (Apply/Restore), backend.go (ProxySet, MarkerTag).
/// Тесты «эталонной модели» (стабильный фронт-порт, выбор свободного) — спецификация
/// для правки ядра (docs/core-followups.md п.6): правка ядра в этом пакете не делается.
/// </summary>
public class Package7SysProxyPortTests
{
    // Метка владельца ядра (internal/platform/windows/adapter.go MarkerTag).
    private const string MarkerTag = "bypass-tray";

    // --- 1. Причина: случайный порт при каждом старте; прокси переписывается на новый ---

    [Fact]
    public void ThreeRestarts_ProxyServerTracksCurrentListen_RandomPortChanges()
    {
        using var registry = new FakeProxyRegistry();
        using var stand = new Stand(registry);
        var ports = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            stand.RestartXray();
            stand.Tick();
            ports.Add(stand.ListenAddr!);
            // Прокси обновлён до актуального listen ядра (Server=x.ListenAddr на каждом рестарте).
            Assert.Equal(stand.ListenAddr, registry.ProxyServer);
            Assert.Equal(1, registry.ProxyEnable);
            Assert.Equal(MarkerTag, registry.Marker);
        }
        // Причина: публичный адрес меняется — случайный порт при каждом старте.
        Assert.Equal(3, ports.Distinct().Count());
        // Трафик проходит через тестовый клиент по актуальному адресу из прокси.
        Assert.True(TrafficFlows(registry.ProxyServer!));
        // Приложение, запомнившее старый порт, теряет связь (туннель работает, прокси сменился).
        Assert.False(TrafficFlows(ports[0]));
    }

    [Fact]
    public void DaemonRestarts_EndpointJsonChanges_ClientRecovers_ProxyTracksXray()
    {
        using var registry = new FakeProxyRegistry();
        using var stand = new Stand(registry);
        var rpcPorts = new List<int>();
        for (var i = 0; i < 3; i++)
        {
            stand.RestartDaemon(); // endpoint.json: новый RPC-порт (образец transport.WriteEndpointFile)
            stand.RestartXray();
            stand.Tick();
            var endpoint = stand.ReadEndpointJson();
            Assert.NotNull(endpoint);
            var portNode = JsonNode.Parse(endpoint!)!["port"];
            Assert.True(JsonNodeHelpers.TryGetInt32(portNode, out var port));
            rpcPorts.Add(port);
            // Клиент перечитывает endpoint.json и восстанавливает связь с демоном.
            Assert.True(TrafficFlows($"127.0.0.1:{port}"));
            // Системный прокси — за xray (порт исполнителя), не за RPC-порт демона.
            Assert.Equal(stand.ListenAddr, registry.ProxyServer);
        }
        // Оба адреса случайны при каждом старте: клиент восстанавливается (endpoint.json),
        // приложения, запомнившие прокси, — нет (порт xray меняется).
        Assert.Equal(3, rpcPorts.Distinct().Count());
        Assert.Equal(3, stand.XrayPorts.Distinct().Count());
    }

    // --- 2. Эталонная модель (спецификация правки ядра): стабильный фронт-порт ---

    [Fact]
    public void StableFrontPort_ReferenceFix_ProxyStableAcrossRestarts()
    {
        using var registry = new FakeProxyRegistry();
        using var front = new FrontStand();
        // Фронт-порт выбирается один раз за сеанс и не меняется при рестартах xray.
        var frontAddr = front.ListenAddr;
        for (var i = 0; i < 3; i++)
        {
            front.RestartXrayBehind(); // xray за фронтом: новый случайный порт
            registry.ProxySet(1, frontAddr, null, MarkerTag); // прокси = фронт
            Assert.Equal(frontAddr, registry.ProxyServer);
            Assert.True(TrafficFlows(frontAddr)); // трафик через фронт проходит
        }
        // Порт, видимый приложениям, стабилен — приложения не теряют связь при рестарте;
        // xray за фронтом трижды перезапущен (порты за фронтом разные, фронт — тот же).
        Assert.Equal(3, front.XrayRestarts);
        Assert.Equal(3, front.XrayBehindPorts.Distinct().Count());
    }

    [Fact]
    public void OccupiedFrontPort_PicksNext_Free_OrError_NoOverwrite()
    {
        using var registry = new FakeProxyRegistry();
        // Кандидат-1 занят реальным слушателем.
        using var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var occupiedPort = ((IPEndPoint)blocker.LocalEndpoint).Port;

        // Занятый порт → следующий свободный из кандидатов; чужие настройки не перезаписываются.
        var chosen = FrontPortPicker.Pick(occupiedPort, FreePort(), FreePort());
        Assert.NotEqual(occupiedPort, chosen);
        Assert.True(IsFree(chosen));
        Assert.Equal(0, registry.Writes); // выбор порта — не запись в прокси

        // Все кандидаты заняты → понятная ошибка; реестр не тронут (0 записей).
        var error = Record.Exception(() => FrontPortPicker.Pick(occupiedPort, occupiedPort, occupiedPort));
        Assert.NotNull(error);
        Assert.Contains("занят", error!.Message);
        Assert.Equal(0, registry.Writes);
    }

    // --- 3. Остановка: восстанавливается только своё; чужие изменения не затираются ---

    [Fact]
    public void Stop_RestoresOnlyOurs_ForeignNotOverwritten()
    {
        // Случай А: пользователь сменил прокси после нашего включения — Stop не затирает.
        using (var registryA = new FakeProxyRegistry())
        {
            using var stand = new Stand(registryA);
            stand.RestartXray();
            stand.Tick(); // наш прокси включён, previous сохранено
            var writesAfterApply = registryA.Writes;
            // Пользователь сменил прокси сам (чужая метка, другой адрес).
            registryA.ProxySet(1, "127.0.0.1:9999", null, "other-app");
            var writesAfterUser = registryA.Writes;

            stand.SessionRunning = false;
            stand.Tick(); // removeSystemProxy: чужой — не трогаем

            Assert.Equal("127.0.0.1:9999", registryA.ProxyServer);
            Assert.Equal("other-app", registryA.Marker);
            Assert.Equal(writesAfterUser, registryA.Writes); // лишних записей нет
            Assert.True(writesAfterApply < writesAfterUser); // применяли мы — да
        }

        // Случай Б: внешних изменений нет — Stop восстанавливает previous (до нашего включения).
        using (var registryB = new FakeProxyRegistry())
        {
            using var stand = new Stand(registryB);
            stand.RestartXray();
            stand.Tick(); // previous = выключено (состояние до нашего включения)

            stand.SessionRunning = false;
            stand.Tick();

            Assert.Equal(0, registryB.ProxyEnable);
            Assert.Equal("", registryB.Marker); // our previous был выключен — восстановлено
        }
    }

    // --- 4. Счётчик записей: нет лишних ---

    [Fact]
    public void IdempotentTicks_NoExtraRegistryWrites()
    {
        using var registry = new FakeProxyRegistry();
        using var stand = new Stand(registry);
        stand.RestartXray();
        stand.Tick(); // одна запись применения
        var writes = registry.Writes;
        Assert.True(writes > 0);

        // Повторные такты без изменений состояния — повторного Apply нет (образец:
        // obs.Server == ListenAddr && owned → пропуск).
        stand.Tick();
        stand.Tick();
        Assert.Equal(writes, registry.Writes);

        // Рестарт xray → новый порт → новая запись (адрес сменился), метка владельца та же.
        var oldServer = registry.ProxyServer;
        stand.RestartXray();
        stand.Tick();
        Assert.NotEqual(oldServer, registry.ProxyServer); // адрес новый (случайный порт)
        Assert.Equal(MarkerTag, registry.Marker);
        Assert.True(registry.Writes > writes);
    }

    // --- 5. Клиент: факт прокси перечитывается при рестарте сеанса (смена generation) ---

    [Fact]
    public async Task ProxyFact_RereadOnSessionRestart_StableWithinGeneration()
    {
        var reads = 0;
        // Читатель — через конструктор VM (экземплярный шов): статический SystemProxyReader.ReadFact
        // перезаписывается параллельными тестами других классов, и счётчик ловил чужие чтения.
        Func<string?> readFact = () => { reads++; return "системный прокси включён (ProxyServer=127.0.0.1:8080)"; };
        var generation = 5L;
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method == "core.health"
                ? Task.FromResult<JsonNode?>(new JsonObject
                    {
                        ["session"] = new JsonObject { ["state"] = "running", ["generation"] = generation },
                    })
                : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data", systemProxyFactReader: readFact);

        await vm.RefreshDataAsync(); // опрос 1: generation=5
        vm.ApplySnapshot(gateway.Snapshot); // пилюли: факт прочитан один раз
        Assert.Equal(1, reads);

        await vm.RefreshDataAsync(); // опрос 2: generation тот же — перечитывания нет
        vm.ApplySnapshot(gateway.Snapshot);
        Assert.Equal(1, reads);

        generation = 6; // рестарт сеанса: generation изменился — ядро переназначило порт
        await vm.RefreshDataAsync();
        vm.ApplySnapshot(gateway.Snapshot);
        Assert.Equal(2, reads); // факт перечитан (чтение HKCU, не управление)
    }

    [Fact]
    public async Task ProxyFact_Disconnect_ResetsCache_ReconnectRereads()
    {
        var reads = 0;
        Func<string?> readFact = () => { reads++; return "системный прокси включён (ProxyServer=127.0.0.1:8080)"; };
        var gateway = new FakeGateway(); // generation неизвестен (health не отдаёт)
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data", systemProxyFactReader: readFact);

        vm.ApplySnapshot(gateway.Snapshot); // чтение 1 (кэш за подключение)
        Assert.Equal(1, reads);
        vm.ApplySnapshot(gateway.Snapshot); // без смены generation — кэш держится
        Assert.Equal(1, reads);

        gateway.IsConnected = false; // обрыв: кэш сбрасывается (пакет 6)
        vm.ApplySnapshot(gateway.Snapshot);
        gateway.IsConnected = true; // переподключение: факт перечитывается
        vm.ApplySnapshot(gateway.Snapshot);
        Assert.Equal(2, reads);
    }

    // --- стенд ---

    /// <summary>Фейковый реестр HKCU Internet Settings: файл + счётчик записей значений.
    /// ProxySet — по образцу backend.go: enable+server+marker; override — только если непустой;
    /// при выключении server/override/marker очищаются.</summary>
    private sealed class FakeProxyRegistry : IDisposable
    {
        private readonly string _path;

        public int Writes { get; private set; }
        public int ProxyEnable { get; private set; }
        public string? ProxyServer { get; private set; }
        public string? ProxyOverride { get; private set; }
        public string? Marker { get; private set; }

        public FakeProxyRegistry()
        {
            _path = Path.Combine(Path.GetTempPath(), $"bypass-p7-registry-{Guid.NewGuid():N}.json");
        }

        public void ProxySet(int enable, string? server, string? bypass, string? marker)
        {
            ProxyEnable = enable;
            Writes++;
            if (enable == 1)
            {
                ProxyServer = server;
                Writes++;
                if (!string.IsNullOrEmpty(bypass))
                {
                    ProxyOverride = bypass;
                    Writes++;
                }
                Marker = marker;
                Writes++;
            }
            else
            {
                ProxyServer = "";
                ProxyOverride = "";
                Marker = "";
                Writes += 3;
            }
            File.WriteAllText(_path, $"{{\"enable\":{ProxyEnable},\"server\":\"{ProxyServer}\",\"marker\":\"{Marker}\"}}");
        }

        public void Dispose()
        {
            if (File.Exists(_path))
                File.Delete(_path);
        }
    }

    /// <summary>Стенд: исполнитель (случайный порт при старте, как ядро 127.0.0.1:0) +
    /// оркестратор по образцу routing_loop.go (desired → Apply, иначе Remove; владение по метке).</summary>
    private sealed class Stand : IDisposable
    {
        private readonly FakeProxyRegistry _registry;
        private readonly string _endpointPath;
        private TcpListener? _xray;
        private TcpListener? _rpc;
        private string? _previous; // proxy_previous (routing-хранилище ядра)
        private bool _owned; // включали ли мы прокси

        public bool SessionRunning { get; set; } = true;
        public string? ListenAddr { get; private set; }
        public List<int> XrayPorts { get; } = [];

        public Stand(FakeProxyRegistry registry)
        {
            _registry = registry;
            _endpointPath = Path.Combine(Path.GetTempPath(), $"bypass-p7-endpoint-{Guid.NewGuid():N}.json");
        }

        /// <summary>Рестарт xray: новый слушатель на порту 0 (случайный порт). Старый освобождается
        /// после привязки нового — ОС не переиспользует порт, смена порта детерминирована.</summary>
        public void RestartXray()
        {
            var old = _xray;
            var next = new TcpListener(IPAddress.Loopback, 0);
            next.Start();
            old?.Stop();
            _xray = next;
            ListenAddr = $"127.0.0.1:{((IPEndPoint)next.LocalEndpoint).Port}";
            XrayPorts.Add(((IPEndPoint)next.LocalEndpoint).Port);
        }

        /// <summary>Рестарт демона: endpoint.json с новым RPC-портом (образец transport.WriteEndpointFile).</summary>
        public void RestartDaemon()
        {
            var old = _rpc;
            var next = new TcpListener(IPAddress.Loopback, 0);
            next.Start();
            old?.Stop();
            _rpc = next;
            var port = ((IPEndPoint)next.LocalEndpoint).Port;
            File.WriteAllText(_endpointPath, $"{{\"host\":\"127.0.0.1\",\"port\":{port},\"token\":\"test\"}}");
        }

        public string? ReadEndpointJson() => File.Exists(_endpointPath) ? File.ReadAllText(_endpointPath) : null;

        /// <summary>Такт оркестратора (образец routingTickProxy): desired → Apply, иначе Remove.</summary>
        public void Tick()
        {
            var desired = SessionRunning && ListenAddr is not null; // сеанс running && исполнитель running/verified
            if (!desired && _registry.ProxyEnable != 1)
                return; // уже в желаемом состоянии: повторный Apply не нужен
            if (desired)
                ApplyDesired();
            else
                RemoveDesired();
        }

        // ApplyDesired — образец applySystemProxy + sysproxy.Apply:
        // obs.Server == ListenAddr && owned → пропуск; чужой прокси (метка != наша) — не трогаем.
        private void ApplyDesired()
        {
            if (_registry.ProxyEnable == 1 && _registry.ProxyServer == ListenAddr && _owned)
                return;
            if (IsForeign())
                return;
            if (!_owned)
            {
                _previous = Snapshot();
                _owned = true;
            }
            _registry.ProxySet(1, ListenAddr, null, MarkerTag);
        }

        // RemoveDesired — образец removeSystemProxy/systemProxySafeOff:
        // не включали нами — чужой не трогаем; пользователь сменил прокси — не затираем.
        private void RemoveDesired()
        {
            if (!_owned)
                return;
            if (IsForeign())
                return;
            Restore(_previous);
            _owned = false;
            _previous = null;
        }

        private bool IsForeign() =>
            _registry.ProxyEnable == 1
            && !string.IsNullOrEmpty(_registry.Marker)
            && _registry.Marker != MarkerTag;

        private string Snapshot() =>
            _registry.ProxyEnable == 1 ? $"{_registry.ProxyServer}" : "";

        // Restore — образец sysproxy.Restore: previous целиком (в тесте previous — адрес или "").
        private void Restore(string? previous)
        {
            if (string.IsNullOrEmpty(previous))
                _registry.ProxySet(0, "", "", "");
            else
                _registry.ProxySet(1, previous, null, MarkerTag);
        }

        public void Dispose()
        {
            _xray?.Stop();
            _rpc?.Stop();
            if (File.Exists(_endpointPath))
                File.Delete(_endpointPath);
        }
    }

    /// <summary>Эталонная модель правки ядра (спецификация core-followups п.6): стабильный
    /// фронт-порт на сеанс; xray рестартует за фронтом, порт-фронт не меняется.</summary>
    private sealed class FrontStand : IDisposable
    {
        private readonly TcpListener _front = new(IPAddress.Loopback, 0);
        private TcpListener? _xray;

        public string ListenAddr { get; }
        public int XrayRestarts { get; private set; }
        public List<int> XrayBehindPorts { get; } = [];

        public FrontStand()
        {
            _front.Start(); // фронт-порт фиксируется один раз за сеанс
            ListenAddr = $"127.0.0.1:{((IPEndPoint)_front.LocalEndpoint).Port}";
        }

        public void RestartXrayBehind()
        {
            var old = _xray;
            var next = new TcpListener(IPAddress.Loopback, 0);
            next.Start();
            old?.Stop();
            _xray = next;
            XrayBehindPorts.Add(((IPEndPoint)next.LocalEndpoint).Port);
            XrayRestarts++;
        }

        public void Dispose()
        {
            _front.Stop();
            _xray?.Stop();
        }
    }

    /// <summary>Эталонный выбор фронт-порта (спецификация): первый свободный из кандидатов;
    /// все заняты — понятная ошибка (без перезаписи чужих настроек).</summary>
    private static class FrontPortPicker
    {
        public static int Pick(params int[] candidates)
        {
            foreach (var port in candidates)
            {
                if (IsFree(port))
                    return port;
            }
            throw new InvalidOperationException(
                $"порт-фронт занят (кандидаты: {string.Join(", ", candidates)}); чужие настройки не перезаписываются");
        }
    }

    // --- helpers ---

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private static bool IsFree(int port)
    {
        try
        {
            var probe = new TcpListener(IPAddress.Loopback, port);
            probe.Start();
            probe.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>Тестовый клиент (эмуляция): подключение к адресу host:port; успех — трафик проходит.</summary>
    private static bool TrafficFlows(string addr)
    {
        var parts = addr.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[1], out var port))
            return false;
        try
        {
            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, port); // синхронно: отказ — SocketException сразу
            return client.Connected;
        }
        catch (SocketException)
        {
            return false; // старый порт: слушателя нет — приложение теряет связь
        }
    }
}