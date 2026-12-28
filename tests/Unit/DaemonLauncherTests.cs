using BypassTray.Application.Core;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// DaemonLauncher.BuildProposal: serve -data-dir; каталог компонентов ядра
/// добавляется флагом -components, если передан.
/// </summary>
public class DaemonLauncherTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "BypassTrayLauncher-" + Guid.NewGuid().ToString("N"));

    public DaemonLauncherTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string CreateExe()
    {
        var exe = Path.Combine(_dir, DaemonLauncher.ExeFileName);
        File.WriteAllText(exe, "stub");
        return exe;
    }

    [Fact]
    public void BuildProposal_WithComponentsDir_AddsComponentsFlagAndPath()
    {
        var exe = CreateExe();
        var components = Path.Combine(_dir, "core-components");

        var proposal = DaemonLauncher.BuildProposal(exe, _dir, components);

        Assert.NotNull(proposal);
        Assert.Equal(exe, proposal!.ExePath);
        Assert.Contains("-data-dir", proposal.Arguments);
        var index = proposal.Arguments.ToList().IndexOf("-components");
        Assert.True(index >= 0, "нет флага -components");
        Assert.Equal(components, proposal.Arguments[index + 1]);
    }

    [Fact]
    public void BuildProposal_WithoutComponentsDir_NoComponentsFlag()
    {
        var exe = CreateExe();

        var proposal = DaemonLauncher.BuildProposal(exe, _dir);

        Assert.NotNull(proposal);
        Assert.DoesNotContain("-components", proposal!.Arguments);
        Assert.Equal(new[] { "serve", "-data-dir", _dir }, proposal.Arguments);
    }

    [Fact]
    public void BuildProposal_EmptyComponentsDir_NoComponentsFlag()
    {
        var exe = CreateExe();

        var proposal = DaemonLauncher.BuildProposal(exe, _dir, string.Empty);

        Assert.NotNull(proposal);
        Assert.DoesNotContain("-components", proposal!.Arguments);
    }

    [Fact]
    public void BuildProposal_MissingExe_ReturnsNull()
    {
        Assert.Null(DaemonLauncher.BuildProposal(Path.Combine(_dir, "no-such.exe"), _dir));
    }
}