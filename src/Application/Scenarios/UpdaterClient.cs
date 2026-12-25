using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json.Nodes;
using BypassTray.Application.Core;
using BypassTray.Ipc.Endpoint;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>Состояние подключения к апдейтеру (bypass-updater serve).</summary>
public sealed record UpdaterConnectionState(
    bool Connected,
    string? EndpointText,
    string? ApiVersion,
    string? CoreVersion,
    string? Error,
    DaemonLaunchProposal? LaunchProposal)
{
    public static UpdaterConnectionState Unavailable(string error, DaemonLaunchProposal? proposal) =>
        new(false, null, null, null, error, proposal);
}

/// <summary>
/// Подключение к апдейтеру: endpoint.json в каталоге &lt;data-dir&gt;/updater (host/port/token,
/// только локальный адрес), одно TCP-соединение для команд, updater.hello с каналом commands.
/// Токен не логируется. Апдейтер не отвечает — состояние «не запущен» + предложение запуска.
/// </summary>
public sealed class UpdaterClient : IDisposable
{
    public const string UpdaterExeFileName = "bypass-updater.exe";
    public const string HelloClient = "BypassTray";
    public const string HelloChannel = "commands";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly string _updaterDataDir;
    private readonly string? _updaterExePath;
    private RpcConnection? _connection;
    private EndpointInfo? _endpoint;
    private string? _apiVersion;
    private string? _coreVersion;

    public UpdaterClient(string coreDir, string? updaterExePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(coreDir);
        _updaterDataDir = Path.Combine(coreDir, "updater");
        _updaterExePath = updaterExePath;
    }

    public bool IsConnected => _connection is not null;

    public static string ClientVersion =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString()
        ?? "1.0.0";

    /// <summary>Предложение запуска апдейтера: serve -data-dir &lt;coreDir&gt;/updater; бинарь из настроек.</summary>
    public DaemonLaunchProposal? BuildLaunchProposal()
    {
        if (string.IsNullOrEmpty(_updaterExePath) || !File.Exists(_updaterExePath))
            return null;
        return new DaemonLaunchProposal(_updaterExePath, ["serve", "-data-dir", _updaterDataDir]);
    }

    /// <summary>Запускает процесс апдейтера (ArgumentList; путь с пробелом не склеивается).</summary>
    public Process LaunchUpdater()
    {
        var proposal = BuildLaunchProposal()
            ?? throw new InvalidOperationException("Бинарь апдейтера не найден: укажите путь в настройках.");
        var psi = new ProcessStartInfo
        {
            FileName = proposal.ExePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in proposal.Arguments)
            psi.ArgumentList.Add(argument);
        return Process.Start(psi)
            ?? throw new InvalidOperationException("Не удалось запустить апдейтер.");
    }

    /// <summary>
    /// Подключение (повторное — переиспользуется соединение): чтение updater/endpoint.json,
    /// TCP, updater.hello. Не отвечает — UpdaterConnectionState.Unavailable с предложением запуска.
    /// </summary>
    public async Task<UpdaterConnectionState> EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        if (IsConnected)
            return State();

        var proposal = BuildLaunchProposal();
        var info = EndpointFile.TryRead(_updaterDataDir, out var endpointError);
        if (info is null)
            return UpdaterConnectionState.Unavailable(
                "Апдейтер не запущен: " + (endpointError ?? "endpoint.json недоступен."),
                proposal);

        TcpClient? client = null;
        try
        {
            client = new TcpClient();
            await client.ConnectAsync(info.Host, info.Port, cancellationToken).ConfigureAwait(false);
            var connection = new RpcConnection(client);
            connection.Closed += _ => { _connection = null; };
            var outcome = await connection.CallAsync("updater.hello", new JsonObject
            {
                ["client"] = HelloClient,
                ["client_version"] = ClientVersion,
                ["api_versions"] = new JsonArray(1),
                ["required"] = new JsonArray(),
                ["channel"] = HelloChannel,
                ["token"] = info.Token,
            }, RequestTimeout, cancellationToken).ConfigureAwait(false);
            if (outcome.IsTimeout)
            {
                connection.Dispose();
                return UpdaterConnectionState.Unavailable(
                    "Апдейтер не отвечает: таймаут updater.hello.", proposal);
            }
            if (outcome.Error is { } error)
            {
                connection.Dispose();
                return UpdaterConnectionState.Unavailable(
                    "Апдейтер не отвечает: " + CoreErrorClassifier.Classify(error).Message, proposal);
            }

            _connection?.Dispose();
            _connection = connection;
            _endpoint = info;
            _apiVersion = outcome.Result?["api_version"]?.ToString();
            _coreVersion = JsonNodeHelpers.GetString(outcome.Result?["core_version"]);
            return State();
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException
            or InvalidOperationException or BypassTray.Ipc.Transport.ProtocolException)
        {
            // Отказ соединения с dev-портом — штатная ситуация «апдейтер не отвечает», не падение.
            client?.Dispose();
            return UpdaterConnectionState.Unavailable(
                "Апдейтер не отвечает: " + ex.Message + ". " +
                (proposal is null ? "Бинарь апдейтера не найден — укажите путь в настройках." : "Запустите апдейтер кнопкой."),
                proposal);
        }
    }

    private UpdaterConnectionState State() =>
        new(true, _endpoint?.ToString(), _apiVersion, _coreVersion, null, BuildLaunchProposal());

    /// <summary>
    /// Вызов RPC апдейтера (commands-соединение). Требует предварительного EnsureConnectedAsync.
    /// Ошибка ядра — CoreCallException; таймаут — OUTCOME_UNKNOWN-классификация.
    /// </summary>
    public async Task<JsonNode?> CallAsync(string method, JsonObject? parameters, CancellationToken cancellationToken)
    {
        if (_connection is not { } connection)
            throw new CoreNotConnectedException("Апдейтер не подключён.");
        var outcome = await connection.CallAsync(method, parameters, RequestTimeout, cancellationToken).ConfigureAwait(false);
        if (outcome.IsTimeout)
            throw new CoreCallException(CoreErrorClassifier.FromTimeout(method));
        if (outcome.Error is { } error)
            throw new CoreCallException(CoreErrorClassifier.Classify(error));
        return outcome.Result;
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _connection = null;
    }
}