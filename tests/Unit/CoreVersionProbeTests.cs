using BypassTray.Application.Core;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Пакет C2 (п.1): честная версия ядра — проба «exe version» с разбором вывода.
/// Раннер — шов конструктора (фейковый процесс): версия из stdout, причина отказа из stderr,
/// запасной bypass-ctl.exe рядом; ParseVersion — разбор без процессов.
/// </summary>
public class CoreVersionProbeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "BypassTrayProbe-" + Guid.NewGuid().ToString("N"));

    public CoreVersionProbeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string CreateExe(string name = "bypass-manager.exe")
    {
        var exe = Path.Combine(_dir, name);
        File.WriteAllText(exe, "stub");
        return exe;
    }

    [Fact]
    public async Task Probe_StdOutVersion_ReturnsVersion()
    {
        var exe = CreateExe();
        var probe = new CoreVersionProbe((_, _) =>
            Task.FromResult(("bypass-manager version 1.2.3", string.Empty, true)));

        var result = await probe.ProbeAsync(exe, CancellationToken.None);

        Assert.Equal("1.2.3", result.Version);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task Probe_FailedExe_ErrorTextIsHonest()
    {
        var exe = CreateExe();
        var probe = new CoreVersionProbe((_, _) =>
            Task.FromResult((string.Empty, "error: unknown command \"version\"", false)));

        var result = await probe.ProbeAsync(exe, CancellationToken.None);

        Assert.Null(result.Version);
        Assert.Contains("unknown command", result.Error);
    }

    [Fact]
    public async Task Probe_RunnerThrows_ErrorTextIsHonest()
    {
        var exe = CreateExe();
        var probe = new CoreVersionProbe((_, _) =>
            Task.FromException<(string, string, bool)>(new InvalidOperationException("отказано в доступе")));

        var result = await probe.ProbeAsync(exe, CancellationToken.None);

        Assert.Null(result.Version);
        Assert.Contains("отказано в доступе", result.Error);
    }

    [Fact]
    public async Task Probe_MainExeSilent_FallsBackToBypassCtl()
    {
        var exe = CreateExe();
        File.WriteAllText(Path.Combine(_dir, "bypass-ctl.exe"), "stub");
        var calls = new List<string>();
        var probe = new CoreVersionProbe((exePath, args) =>
        {
            calls.Add(Path.GetFileName(exePath) + " " + string.Join(' ', args));
            return Path.GetFileName(exePath) == "bypass-manager.exe"
                ? Task.FromResult((string.Empty, string.Empty, true)) // ядро промолчало
                : Task.FromResult(("bypass-ctl 0.9.1", string.Empty, true));
        });

        var result = await probe.ProbeAsync(exe, CancellationToken.None);

        Assert.Equal("0.9.1", result.Version);
        Assert.Equal(["bypass-manager.exe version", "bypass-ctl.exe version"], calls);
    }

    [Fact]
    public async Task Probe_MissingExe_NoProcess_HonestError()
    {
        var probe = new CoreVersionProbe((_, _) =>
            throw new InvalidOperationException("раннер не должен вызываться"));

        var result = await probe.ProbeAsync(Path.Combine(_dir, "no-such.exe"), CancellationToken.None);

        Assert.Null(result.Version);
        Assert.Contains("не найден", result.Error);
    }

    [Theory]
    [InlineData("bypass-manager version 1.2.3", "1.2.3")]
    [InlineData("xray 25.1.2 (abcdef)", "25.1.2")]
    [InlineData("sing-box v1.11.0", "1.11.0")]
    [InlineData("нет версии здесь", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ParseVersion_ExtractsVersionToken(string? output, string? expected)
    {
        Assert.Equal(expected, CoreVersionProbe.ParseVersion(output));
    }
}