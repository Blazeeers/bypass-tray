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

    [Fact]
    public void Prepare_SourceRemovedAfterFirstRun_StaleCopyDeleted()
    {
        var xraySrc = WriteEngine("xray", "xray-content");
        var singboxSrc = WriteEngine("sing-box", "singbox-content");
        var nodesSrc = Path.Combine(_dataDir, "nodes.json");
        File.WriteAllText(nodesSrc, "{}");

        var stage = CoreComponentsStage.Prepare(_dataDir, _componentsDir);
        Assert.NotNull(stage);
        Assert.True(File.Exists(Path.Combine(stage!, "xray.exe")));

        // Исходник пропал (движок удалён, nodes.json убран): устаревшая копия не должна остаться.
        File.Delete(xraySrc);
        File.Delete(singboxSrc);
        File.Delete(nodesSrc);

        var again = CoreComponentsStage.Prepare(_dataDir, _componentsDir);

        Assert.NotNull(again);
        Assert.False(File.Exists(Path.Combine(again!, "xray.exe")));
        Assert.False(File.Exists(Path.Combine(again!, "sing-box.exe")));
        Assert.False(File.Exists(Path.Combine(again!, "nodes.json")));
    }

    [Fact]
    public void Prepare_SameLengthOldTimestamp_ContentRefreshed()
    {
        var xraySrc = WriteEngine("xray", "AAAA");
        var stage = CoreComponentsStage.Prepare(_dataDir, _componentsDir);
        Assert.NotNull(stage);

        // Подмена той же длины с прежней датой: длина + время записи сами по себе не спасают.
        File.WriteAllText(xraySrc, "BBBB");
        var oldTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(xraySrc, oldTime);
        File.SetLastWriteTimeUtc(Path.Combine(stage!, "xray.exe"), oldTime);

        var again = CoreComponentsStage.Prepare(_dataDir, _componentsDir);

        Assert.NotNull(again);
        Assert.Equal("BBBB", File.ReadAllText(Path.Combine(again!, "xray.exe")));
    }

    [Fact]
    public void Prepare_LockedSource_ObservableError()
    {
        var xraySrc = WriteEngine("xray", "content");
        using var lockStream = new FileStream(xraySrc, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var result = CoreComponentsStage.PrepareResult(_dataDir, _componentsDir);

        Assert.False(result.Ready);
        Assert.NotNull(result.Error);
        Assert.Contains("xray.exe", result.Error);
        Assert.DoesNotContain("   at ", result.Error); // причина без стек-трейса
        Assert.Null(CoreComponentsStage.Prepare(_dataDir, _componentsDir)); // набор не готов — путь не выдаём
    }

    [Fact]
    public async Task Prepare_TwoConcurrentCalls_NoCorruptSet()
    {
        WriteEngine("xray", "xray-content");
        WriteEngine("sing-box", "singbox-content");
        File.WriteAllText(Path.Combine(_dataDir, "nodes.json"), "{}");

        var results = await Task.WhenAll(
            Task.Run(() => CoreComponentsStage.PrepareResult(_dataDir, _componentsDir)),
            Task.Run(() => CoreComponentsStage.PrepareResult(_dataDir, _componentsDir)));

        Assert.All(results, r => Assert.True(r.Ready, r.Error));
        foreach (var result in results)
        {
            Assert.Equal("xray-content", File.ReadAllText(Path.Combine(result.StagePath!, "xray.exe")));
            Assert.Equal("singbox-content", File.ReadAllText(Path.Combine(result.StagePath!, "sing-box.exe")));
            Assert.Equal("{}", File.ReadAllText(Path.Combine(result.StagePath!, "nodes.json")));
        }
    }

    [Fact]
    public void Prepare_ForeignFile_StaysAndNoTempFilesLeft()
    {
        WriteEngine("xray", "xray-content");
        var stage = Path.Combine(_dataDir, "core-components");
        Directory.CreateDirectory(stage);
        var foreign = Path.Combine(stage, "foreign.txt");
        File.WriteAllText(foreign, "keep");

        var result = CoreComponentsStage.PrepareResult(_dataDir, _componentsDir);

        Assert.True(result.Ready, result.Error);
        Assert.True(File.Exists(foreign), "посторонний файл в каталоге удалён");
        Assert.Empty(Directory.GetFiles(result.StagePath!, "*.tmp-*"));
    }
}