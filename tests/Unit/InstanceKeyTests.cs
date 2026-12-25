using BypassTray.Application.SingleInstance;
using Xunit;

namespace BypassTray.Unit;

public class InstanceKeyTests
{
    [Fact]
    public void SameDirectory_DifferentSpellings_SameKey()
    {
        var a = InstanceKey.Compute(@"C:\Lab\test01");
        var b = InstanceKey.Compute(@"c:\lab\test01\");
        var c = InstanceKey.Compute(@"C:\Lab\test01\\");
        Assert.Equal(a, b);
        Assert.Equal(a, c);
    }

    [Fact]
    public void DifferentDirectories_DifferentKeys()
    {
        Assert.NotEqual(InstanceKey.Compute(@"C:\Lab\test01"), InstanceKey.Compute(@"C:\Lab\test02"));
    }

    [Fact]
    public void Key_IsLowerHexSha256()
    {
        var key = InstanceKey.Compute(@"C:\Lab\test01");
        Assert.Matches("^[0-9a-f]{64}$", key);
    }

    [Fact]
    public void MutexAndEventNames_ArePerDirectory()
    {
        Assert.StartsWith("BypassTray.", InstanceKey.MutexName(@"C:\Lab\test01"));
        Assert.StartsWith("BypassTray.Activate.", InstanceKey.ActivationEventName(@"C:\Lab\test01"));
        Assert.NotEqual(
            InstanceKey.MutexName(@"C:\Lab\test01"),
            InstanceKey.MutexName(@"C:\Lab\test02"));
    }

    [Fact]
    public void Normalize_KeepsDriveRoot()
    {
        Assert.Equal(@"C:\", InstanceKey.NormalizeDirectoryPath(@"C:\\\\"));
    }
}