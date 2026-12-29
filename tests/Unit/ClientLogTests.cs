using System.Net;
using System.Net.Sockets;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Scenarios;
using BypassTray.Diagnostics.Logging;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Пакет C1 ТЗ, п.5: файловый журнал клиента — запись строки, ротация по размеру,
/// обрезка длинного текста (stderr), ошибки подключения без секретов, смены состояния сеанса.
/// </summary>
public class ClientLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "BypassTrayLog-" + Guid.NewGuid().ToString("N"));

    public ClientLogTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string TodayLogPath => Path.Combine(_dir, $"client-{DateTime.Now:yyyyMMdd}.log");

    [Fact]
    public void Write_AppendsUtf8Line_WithTimestampAndLevel()
    {
        var log = new ClientFileLog(_dir);
        log.Info("запуск клиента");
        log.Error("ошибка подключения");

        var lines = File.ReadAllLines(TodayLogPath); // UTF-8
        Assert.Equal(2, lines.Length);
        Assert.Contains("INFO запуск клиента", lines[0], StringComparison.Ordinal);
        Assert.Contains("ERROR ошибка подключения", lines[1], StringComparison.Ordinal);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} ", lines[0]);
    }

    [Fact]
    public void Rotation_BySize_OlderRotatedToDotOne()
    {
        var log = new ClientFileLog(_dir, maxBytes: 200);
        for (var i = 0; i < 30; i++)
            log.Info("строка " + i + " " + new string('x', 20));

        Assert.True(File.Exists(TodayLogPath + ".1")); // ротация по размеру случилась
        Assert.True(new FileInfo(TodayLogPath + ".1").Length >= 200); // ротированный файл достиг порога
        Assert.True(File.Exists(TodayLogPath)); // текущий файл продолжает запись
    }

    [Fact]
    public void Truncate_LongText_CutWithEllipsis()
    {
        var cut = ClientFileLog.Truncate(new string('ы', 5000), 100);
        Assert.Equal(101, cut.Length); // 100 символов + многоточие
        Assert.EndsWith("…", cut, StringComparison.Ordinal);
        Assert.Equal("короткий", ClientFileLog.Truncate("короткий", 100));
    }

    [Fact]
    public async Task GatewayLog_ConnectionError_NoSecrets()
    {
        // Ошибка подключения к мёртвому демону: причина в журнале, токен endpoint.json — нет.
        var dir = Path.Combine(Path.GetTempPath(), "BypassTrayLogGw-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            File.WriteAllText(Path.Combine(dir, "endpoint.json"),
                $"{{\"transport\":\"tcp\",\"host\":\"127.0.0.1\",\"port\":{port},\"token\":\"supersecretvalue123456789\"}}");

            var log = new ClientFileLog(_dir);
            var gateway = new CoreGateway(new SystemClock(), log: log);
            await Assert.ThrowsAsync<CoreDaemonNotRunningException>(
                () => gateway.ConnectAsync(dir, dir, CancellationToken.None));

            var content = File.ReadAllText(TodayLogPath);
            Assert.Contains("подключение к ядру не удалось", content, StringComparison.Ordinal);
            Assert.DoesNotContain("supersecretvalue123456789", content, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task GatewayLog_SessionStateChange_Logged()
    {
        using var server = new FakeCoreServer { SessionState = "stopped" };
        var log = new ClientFileLog(_dir);
        var gateway = new CoreGateway(new SystemClock(), log: log);

        await gateway.ConnectAsync(server.DataDir, server.DataDir, CancellationToken.None);

        var content = File.ReadAllText(TodayLogPath);
        Assert.Contains("сеанс:", content, StringComparison.Ordinal);
        Assert.Contains("stopped", content, StringComparison.Ordinal);
        await gateway.DisconnectAsync(CancellationToken.None);
    }
}