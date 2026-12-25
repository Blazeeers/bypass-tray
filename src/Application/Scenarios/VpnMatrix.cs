using System.Text.Json.Nodes;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>Состояние ячейки матрицы.</summary>
public enum MatrixCellState
{
    /// <summary>Условия нет — проба не выполнялась.</summary>
    NotTested,
    /// <summary>Отказ доступной функции (ядро/ОС ответили ошибкой).</summary>
    Error,
    /// <summary>Неприменимость (TUN без прав, IPv6 на узле).</summary>
    NotSupported,
    /// <summary>Проба успешна (с доказательством маршрута).</summary>
    Ok,
    /// <summary>Проба выполнена, цель недоступна.</summary>
    Failed,
}

/// <summary>Ячейка матрицы: проба × состояние.</summary>
public sealed record MatrixCell(string Probe, MatrixCellState State, string Detail);

/// <summary>Строка матрицы: сценарий (движок × режим × транспорт × семейство IP).</summary>
public sealed record MatrixRow(
    string Id,
    string Engine,
    string Mode,
    string Transport,
    string IpFamily,
    string Scenario,
    IReadOnlyList<MatrixCell> Cells)
{
    /// <summary>Короткая сводка состояний ячеек для списка.</summary>
    public string CellsSummary => string.Join(" · ", Cells.Select(c => $"{c.Probe}: {StateText(c.State)}"));

    public static string StateText(MatrixCellState state) => state switch
    {
        MatrixCellState.NotTested => "Не проверено",
        MatrixCellState.Error => "Ошибка",
        MatrixCellState.NotSupported => "Не поддерживается",
        MatrixCellState.Ok => "ОК",
        MatrixCellState.Failed => "Отказ",
        _ => state.ToString(),
    };
}

/// <summary>Контекст построения матрицы (что доступно на машине/в сессии).</summary>
public sealed record VpnMatrixContext(
    bool TunAvailable,
    bool Ipv6OnNode,
    bool SessionRunning,
    IReadOnlyList<string> Engines,
    string? ActiveNode,
    string? ControlTarget);

/// <summary>Пробы для строки матрицы (колонки).</summary>
public static class VpnMatrixProbes
{
    public const string Config = "конфигурация";
    public const string Launch = "запуск";
    public const string Node = "узел";
    public const string LocalEntry = "локальный вход";
    public const string ControlServer = "контрольный сервер";
    public const string RouteProof = "доказательство маршрута";
}

/// <summary>
/// Матрица TCP/UDP × IPv4/IPv6 × движки/режимы. Строки = сценарии, столбцы = пробы.
/// Без условий — «Не проверено»; отказ доступной функции — «Ошибка»;
/// неприменимость (TUN без прав, IPv6 на узле) — «Не поддерживается».
/// Результат привязан к доказательству маршрута (смена IP недостаточна).
/// </summary>
public static class VpnMatrixModel
{
    public const string NotTestedText = "Не проверено";
    public const string ErrorText = "Ошибка";
    public const string NotSupportedText = "Не поддерживается";

    public static IReadOnlyList<MatrixRow> Build(VpnMatrixContext context)
    {
        var rows = new List<MatrixRow>();
        foreach (var engine in context.Engines)
        {
            foreach (var mode in new[] { "SOCKS/local proxy", "TUN split", "TUN full" })
            {
                foreach (var transport in new[] { "tcp", "udp" })
                {
                    foreach (var family in new[] { "IPv4", "IPv6" })
                    {
                        rows.Add(BuildRow(engine, mode, transport, family, context));
                    }
                }
            }
        }
        return rows;
    }

    private static MatrixRow BuildRow(string engine, string mode, string transport, string family, VpnMatrixContext context)
    {
        var isTun = mode.StartsWith("TUN", StringComparison.Ordinal);
        var probes = new[]
        {
            VpnMatrixProbes.Config, VpnMatrixProbes.Launch, VpnMatrixProbes.Node,
            VpnMatrixProbes.LocalEntry, VpnMatrixProbes.ControlServer, VpnMatrixProbes.RouteProof,
        };

        // Неприменимость: TUN без прав; IPv6 на узле без IPv6.
        if (isTun && !context.TunAvailable)
            return Row(engine, mode, transport, family, context,
                probes.Select(p => new MatrixCell(p, MatrixCellState.NotSupported,
                    "TUN требует прав (wintun/администратор); на этой машине TUN недоступен")));
        if (family == "IPv6" && !context.Ipv6OnNode)
            return Row(engine, mode, transport, family, context,
                probes.Select(p => new MatrixCell(p, MatrixCellState.NotSupported,
                    "IPv6 на узле отсутствует (узел не поддерживает IPv6)")));

        // Без условий — «Не проверено»: проба не выполнялась.
        return Row(engine, mode, transport, family, context,
            probes.Select(p => new MatrixCell(p, MatrixCellState.NotTested, NotTestedText)));
    }

    private static MatrixRow Row(string engine, string mode, string transport, string family,
        VpnMatrixContext context, IEnumerable<MatrixCell> cells)
    {
        var scenario = $"{engine} · {mode} · {transport.ToUpperInvariant()} · {family}";
        return new MatrixRow(
            $"{engine}|{mode}|{transport}|{family}",
            engine, mode, transport, family, scenario, [.. cells]);
    }

    /// <summary>
    /// Правило класса ячейки после пробы: отказ доступной функции — «Ошибка»,
    /// успех только с доказательством маршрута (смена IP недостаточна).
    /// </summary>
    public static MatrixCellState ClassifyAfterProbe(bool probeOk, bool routeProofPresent, bool featureRefused)
    {
        if (featureRefused)
            return MatrixCellState.Error;
        if (!probeOk)
            return MatrixCellState.Failed;
        return routeProofPresent ? MatrixCellState.Ok : MatrixCellState.Failed;
    }
}

/// <summary>Сетевой снимок до/после TUN (только чтение).</summary>
public sealed record NetworkSnapshot(
    IReadOnlyList<string> Adapters,
    IReadOnlyList<string> DnsServers,
    IReadOnlyList<string> DefaultRoutes,
    IReadOnlyList<string> EphemeralRoutes,
    IReadOnlyList<string> TcpConnections,
    string? Error);

/// <summary>
/// Чтение сетевого состояния до/после TUN: Get-NetAdapter, Get-DnsClientServerAddress,
/// Get-NetRoute (маршруты по умолчанию и временные), Get-NetTCPConnection. Только чтение;
/// при несоответствии — показать разницу и штатное восстановление (стоп сеанса);
/// стек Windows целиком не сбрасывается.
/// </summary>
public static class NetworkSnapshotReader
{
    /// <summary>Шов тестов: выполнение команды (по умолчанию — pwsh).</summary>
    public static Func<string, Task<string?>>? CommandRunner { get; set; }

    public static async Task<NetworkSnapshot> CaptureAsync(CancellationToken cancellationToken)
    {
        try
        {
            var adapters = await RunAsync(
                "Get-NetAdapter | Where-Object Status -eq 'Up' | ForEach-Object { $_.Name + '|' + $_.InterfaceDescription }",
                cancellationToken);
            var dns = await RunAsync(
                "Get-DnsClientServerAddress | Where-Object { $_.ServerAddresses } | ForEach-Object { $_.InterfaceAlias + '=' + ($_.ServerAddresses -join ',') }",
                cancellationToken);
            var defaultRoutes = await RunAsync(
                "Get-NetRoute -PolicyStore ActiveStore | Where-Object { $_.DestinationPrefix -in '0.0.0.0/0','::/0' } | ForEach-Object { $_.DestinationPrefix + '|' + $_.NextHop + '|' + $_.InterfaceAlias + '|' + $_.RouteStore }",
                cancellationToken);
            var ephemeral = await RunAsync(
                "Get-NetRoute -PolicyStore ActiveStore | Where-Object { $_.RouteStore -ne 'PersistentStore' -and $_.DestinationPrefix -notin '0.0.0.0/0','::/0' -and $_.DestinationPrefix -notmatch '^(127\\.|::1|255\\.)' } | Select-Object -First 40 | ForEach-Object { $_.DestinationPrefix + '|' + $_.NextHop + '|' + $_.InterfaceAlias }",
                cancellationToken);
            var tcp = await RunAsync(
                "Get-NetTCPConnection | Where-Object State -eq 'Established' | Select-Object -First 40 | ForEach-Object { $_.LocalAddress + ':' + $_.LocalPort + '->' + $_.RemoteAddress + ':' + $_.RemotePort }",
                cancellationToken);
            return new NetworkSnapshot(
                SplitLines(adapters), SplitLines(dns), SplitLines(defaultRoutes),
                SplitLines(ephemeral), SplitLines(tcp), null);
        }
        catch (Exception ex)
        {
            return new NetworkSnapshot([], [], [], [], [], "сетевой снимок не снят: " + ex.Message);
        }
    }

    /// <summary>Разница до/после: адаптеры, DNS, маршруты по умолчанию, временные маршруты, соединения.</summary>
    public static string Diff(NetworkSnapshot before, NetworkSnapshot after)
    {
        if (before.Error is not null || after.Error is not null)
            return "Сравнение невозможно: " + (before.Error ?? after.Error);

        var lines = new List<string>();
        AppendDiff(lines, "Адаптеры", before.Adapters, after.Adapters);
        AppendDiff(lines, "DNS", before.DnsServers, after.DnsServers);
        AppendDiff(lines, "Маршруты по умолчанию", before.DefaultRoutes, after.DefaultRoutes);
        AppendDiff(lines, "Временные маршруты", before.EphemeralRoutes, after.EphemeralRoutes);
        AppendDiff(lines, "TCP-соединения", before.TcpConnections, after.TcpConnections);

        if (lines.Count == 0)
            return "Разницы нет: адаптеры, DNS, маршруты и соединения совпадают до/после.";
        return string.Join("\n", lines)
            + "\nПри несоответствии — штатное восстановление: остановите сеанс (connection.stop); "
            + "стек Windows целиком не сбрасывается.";
    }

    private static void AppendDiff(List<string> lines, string name, IReadOnlyList<string> before, IReadOnlyList<string> after)
    {
        var added = after.Except(before).ToList();
        var removed = before.Except(after).ToList();
        if (added.Count == 0 && removed.Count == 0)
            return;
        lines.Add(name + ":");
        foreach (var item in added)
            lines.Add("  + " + item);
        foreach (var item in removed)
            lines.Add("  − " + item);
    }

    private static IReadOnlyList<string> SplitLines(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    private static async Task<string?> RunAsync(string command, CancellationToken cancellationToken)
    {
        if (CommandRunner is not null)
            return await CommandRunner(command);
        var psi = new System.Diagnostics.ProcessStartInfo("pwsh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(command);
        using var process = System.Diagnostics.Process.Start(psi);
        if (process is null)
            throw new InvalidOperationException("pwsh недоступен");
        var output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return process.ExitCode == 0 ? output : null;
    }
}