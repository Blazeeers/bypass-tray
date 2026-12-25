using BypassTray.Application.Scenarios;
using Xunit;

namespace BypassTray.Unit;

/// <summary>Матрица VPN: Не проверено / Ошибка / Не поддерживается; правила классов; снимок до/после.</summary>
public class VpnMatrixTests
{
    private static VpnMatrixContext Context(bool tun = false, bool ipv6 = false) => new(
        TunAvailable: tun, Ipv6OnNode: ipv6, SessionRunning: false,
        Engines: ["sing-box", "xray"], ActiveNode: null, ControlTarget: null);

    [Fact]
    public void Rows_Engines_Modes_Transports_Families()
    {
        var rows = VpnMatrixModel.Build(Context());
        // 2 движка × 3 режима × 2 транспорта × 2 семейства.
        Assert.Equal(24, rows.Count);
        Assert.Contains(rows, r => r.Engine == "sing-box" && r.Mode == "TUN full" && r.Transport == "udp" && r.IpFamily == "IPv6");
        Assert.All(rows, r => Assert.Equal(6, r.Cells.Count)); // пробы: конфиг/запуск/узел/вход/сервер/маршрут
    }

    [Fact]
    public void NoConditions_NotTested()
    {
        var rows = VpnMatrixModel.Build(Context(tun: true, ipv6: true));
        Assert.All(rows, r => Assert.All(r.Cells, c =>
        {
            Assert.Equal(MatrixCellState.NotTested, c.State);
            Assert.Equal("Не проверено", c.Detail);
        }));
    }

    [Fact]
    public void TunWithoutRights_NotSupported()
    {
        var rows = VpnMatrixModel.Build(Context(tun: false));
        var tunRows = rows.Where(r => r.Mode.StartsWith("TUN")).ToList();
        Assert.NotEmpty(tunRows);
        Assert.All(tunRows, r => Assert.All(r.Cells, c =>
        {
            Assert.Equal(MatrixCellState.NotSupported, c.State);
            Assert.Contains("TUN требует прав", c.Detail);
        }));
        // SOCKS-строки IPv4 при недоступном TUN остаются «Не проверено» (IPv6 — «Не поддерживается» отдельно).
        Assert.All(rows.Where(r => !r.Mode.StartsWith("TUN") && r.IpFamily == "IPv4"),
            r => Assert.All(r.Cells, c => Assert.Equal(MatrixCellState.NotTested, c.State)));
    }

    [Fact]
    public void Ipv6WithoutNodeSupport_NotSupported()
    {
        var rows = VpnMatrixModel.Build(Context(tun: true, ipv6: false));
        var ipv6Rows = rows.Where(r => r.IpFamily == "IPv6").ToList();
        Assert.NotEmpty(ipv6Rows);
        Assert.All(ipv6Rows.Where(r => !r.Mode.StartsWith("TUN")), r => Assert.All(r.Cells, c =>
        {
            Assert.Equal(MatrixCellState.NotSupported, c.State);
            Assert.Contains("IPv6 на узле", c.Detail);
        }));
    }

    [Theory]
    [InlineData(true, true, false, MatrixCellState.Ok)]           // успех + доказательство маршрута
    [InlineData(true, false, false, MatrixCellState.Failed)]      // успех без доказательства — недостаточно (смена IP недостаточна)
    [InlineData(false, false, false, MatrixCellState.Failed)]     // цель недоступна
    [InlineData(false, false, true, MatrixCellState.Error)]       // отказ доступной функции
    public void ClassifyAfterProbe_Rules(bool probeOk, bool routeProof, bool featureRefused, MatrixCellState expected)
    {
        Assert.Equal(expected, VpnMatrixModel.ClassifyAfterProbe(probeOk, routeProof, featureRefused));
    }

    [Fact]
    public void CellsSummary_StatesInRussian()
    {
        var rows = VpnMatrixModel.Build(Context());
        var row = rows[0];
        Assert.Contains("Не проверено", row.CellsSummary);
        Assert.Equal("Не поддерживается", MatrixRow.StateText(MatrixCellState.NotSupported));
        Assert.Equal("Ошибка", MatrixRow.StateText(MatrixCellState.Error));
    }

    [Fact]
    public void NetworkDiff_ShowsDifferences_AndRecoveryHint()
    {
        var before = new NetworkSnapshot(["Ethernet"], ["1.1.1.1"], ["0.0.0.0/0|192.168.1.1|Ethernet"], [], [], null);
        var after = new NetworkSnapshot(["Ethernet", "BypassTun"], ["1.1.1.1"], ["0.0.0.0/0|192.168.1.1|BypassTun"], ["10.0.0.0/8|127.0.0.1|BypassTun"], [], null);
        var diff = NetworkSnapshotReader.Diff(before, after);
        Assert.Contains("+ BypassTun", diff);
        Assert.Contains("Адаптеры", diff);
        Assert.Contains("остановите сеанс", diff); // штатное восстановление
        Assert.DoesNotContain("стек Windows", diff.Split('\n')[0]); // стек не сбрасываем — только подсказка
    }

    [Fact]
    public void NetworkDiff_NoDifferences()
    {
        var snap = new NetworkSnapshot(["Ethernet"], ["1.1.1.1"], ["0.0.0.0/0|gw|Ethernet"], [], [], null);
        Assert.Contains("Разницы нет", NetworkSnapshotReader.Diff(snap, snap));
    }

    [Fact]
    public async Task NetworkSnapshot_UsesCommandRunnerSeam_ReadOnly()
    {
        var commands = new List<string>();
        NetworkSnapshotReader.CommandRunner = cmd =>
        {
            commands.Add(cmd);
            return Task.FromResult<string?>("строка");
        };
        try
        {
            var snapshot = await NetworkSnapshotReader.CaptureAsync(CancellationToken.None);
            Assert.Null(snapshot.Error);
            Assert.NotEmpty(snapshot.Adapters);
            // Только чтение: команды Get-NetAdapter/Get-DnsClientServerAddress/Get-NetRoute/Get-NetTCPConnection.
            Assert.Contains(commands, c => c.StartsWith("Get-NetAdapter"));
            Assert.Contains(commands, c => c.StartsWith("Get-DnsClientServerAddress"));
            Assert.Contains(commands, c => c.StartsWith("Get-NetRoute"));
            Assert.Contains(commands, c => c.StartsWith("Get-NetTCPConnection"));
            Assert.DoesNotContain(commands, c => c.Contains("Restart") || c.Contains("Remove") || c.Contains("Set-"));
        }
        finally
        {
            NetworkSnapshotReader.CommandRunner = null;
        }
    }
}