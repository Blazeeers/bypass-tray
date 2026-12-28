using BypassTray.Application.Core;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// CoreComponentsStage: плоский каталог &lt;data&gt;\core-components для ядра (-components):
/// движки из подпапок components\&lt;name&gt;\&lt;name&gt;.exe и nodes.json из data-dir.
/// </summary>
public class CoreComponentsStageTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "BypassTrayStage-" + Guid.NewGuid().ToString("N"));
    private readonly string _componentsDir = Path.Combine(Path.GetTempPath(), "BypassTrayStageComp-" + Guid.NewGuid().ToString("N"));

    public CoreComponentsStageTests()
    {
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(Path.Combine(_componentsDir, "xray"));
        Directory.CreateDirectory(Path.Combine(_componentsDir, "sing-box"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dataDir, true); } catch (IOException) { }
        try { Directory.Delete(_componentsDir, true); } catch (IOException) { }
    }

    private string WriteEngine(string name, string content)
    {
        var path = Path.Combine(_componentsDir, name, name + ".exe");
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void Prepare_CopiesEnginesFromSubfoldersAndNodesJson()
    {
        WriteEngine("xray", "xray-content");
        WriteEngine("sing-box", "singbox-content");
        File.WriteAllText(Path.Combine(_dataDir, "nodes.json"), "{}");

        var stage = CoreComponentsStage.Prepare(_dataDir, _componentsDir);

        Assert.Equal(Path.Combine(_dataDir, "core-components"), stage);
        Assert.Equal("xray-content", File.ReadAllText(Path.Combine(stage!, "xray.exe")));
        Assert.Equal("singbox-content", File.ReadAllText(Path.Combine(stage!, "sing-box.exe")));
        Assert.Equal("{}", File.ReadAllText(Path.Combine(stage!, "nodes.json")));
    }

    [Fact]
    public void Prepare_NoEnginesAndNoNodesJson_ReturnsPathWithoutThrow()
    {
        var stage = CoreComponentsStage.Prepare(_dataDir, _componentsDir);

        Assert.NotNull(stage);
        Assert.True(Directory.Exists(stage));
        Assert.Empty(Directory.GetFiles(stage!));
    }

    [Fact]
    public void Prepare_EmptyInputs_ReturnsNull()
    {
        Assert.Null(CoreComponentsStage.Prepare(string.Empty, _componentsDir));
        Assert.Null(CoreComponentsStage.Prepare(_dataDir, string.Empty));
    }

    [Fact]
    public void Prepare_RepeatedCall_DoesNotThrowAndUpdatesChangedFile()
    {
        var xraySrc = WriteEngine("xray", "first");
        File.WriteAllText(Path.Combine(_dataDir, "nodes.json"), "{\"v\":1}");

        var stage = CoreComponentsStage.Prepare(_dataDir, _componentsDir);
        Assert.NotNull(stage);
        Assert.Equal("first", File.ReadAllText(Path.Combine(stage!, "xray.exe")));

        // Исходник изменился (другая длина) — повторная сборка обновляет копию и не падает.
        File.WriteAllText(xraySrc, "second-version-longer");
        var again = CoreComponentsStage.Prepare(_dataDir, _componentsDir);

        Assert.Equal(stage, again);
        Assert.Equal("second-version-longer", File.ReadAllText(Path.Combine(stage!, "xray.exe")));
    }
}