using BypassTray.Application.Components;
using Xunit;

namespace BypassTray.Unit;

public class ComponentLocatorTests : IDisposable
{
    private readonly string _root;

    public ComponentLocatorTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "BypassTrayLocatorTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string MakeFile(string relative, string content = "x")
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task Search_TwoCandidates_PrefersAppComponentsDirectory()
    {
        // Пакет C2 (п.3): два кандидата — каталог компонентов приложения (свежий комплект)
        // и типовой каталог (старое место). Предпочитается комплект приложения.
        MakeFile(Path.Combine("comps", "xray", "xray.exe"));
        MakeFile(Path.Combine("typical", "kit", "bin", "xray.exe"));
        var locator = new ComponentLocator();
        var hit = await locator.SearchOneAsync(ComponentCatalog.Xray, new ComponentSearchOptions
        {
            ComponentsDirectory = Path.Combine(_root, "comps"),
            TypicalDirectories = [Path.Combine(_root, "typical")],
            MaxDepth = 2,
        }, CancellationToken.None);
        Assert.True(hit.Found);
        Assert.Equal(ComponentSource.LocalAppDataComponents, hit.Source);
        Assert.Equal(Path.Combine(_root, "comps", "xray", "xray.exe"), hit.Path);
    }

    [Fact]
    public async Task Search_ComponentsDirectoryAndCoreKit_PrefersComponentsDirectory()
    {
        // Пакет C2 (п.3): каталог компонентов приложения важ «рядом с ядром»
        // (старый bypass-manager\bin не предлагается, пока найден комплект приложения).
        MakeFile(Path.Combine("comps", "sing-box", "sing-box.exe"));
        MakeFile(Path.Combine("kit", "bin", "sing-box.exe"));
        var locator = new ComponentLocator();
        var hit = await locator.SearchOneAsync(ComponentCatalog.SingBox, new ComponentSearchOptions
        {
            ComponentsDirectory = Path.Combine(_root, "comps"),
            CoreExePath = Path.Combine(_root, "kit", "bypass-manager.exe"),
        }, CancellationToken.None);
        Assert.True(hit.Found);
        Assert.Equal(ComponentSource.LocalAppDataComponents, hit.Source);
        Assert.Equal(Path.Combine(_root, "comps", "sing-box", "sing-box.exe"), hit.Path);
    }

    [Fact]
    public async Task Search_FindsInAppComponentsDirectory()
    {
        var appDir = Path.Combine(_root, "app");
        MakeFile(Path.Combine("app", "components", "xray", "xray.exe"));
        var locator = new ComponentLocator();
        var hit = await locator.SearchOneAsync(ComponentCatalog.Xray, new ComponentSearchOptions
        {
            AppDirectories = [appDir],
        }, CancellationToken.None);
        Assert.True(hit.Found);
        Assert.Equal(ComponentSource.AppDirectory, hit.Source);
    }

    [Fact]
    public async Task Search_FindsSiblingCoreKitBin()
    {
        // Комплект ядра: core exe в kitB, соседний kitA\bin\sing-box.exe.
        MakeFile(Path.Combine("kitB", "bypass-manager.exe"));
        MakeFile(Path.Combine("kitA", "bin", "sing-box.exe"));
        var locator = new ComponentLocator();
        var hit = await locator.SearchOneAsync(ComponentCatalog.SingBox, new ComponentSearchOptions
        {
            CoreExePath = Path.Combine(_root, "kitB", "bypass-manager.exe"),
        }, CancellationToken.None);
        Assert.True(hit.Found);
        Assert.Equal(ComponentSource.CoreKitNeighbors, hit.Source);
    }

    [Fact]
    public async Task Search_FindsInPathDirectory()
    {
        var pathDir = Path.Combine(_root, "pathdir");
        MakeFile(Path.Combine("pathdir", "winws.exe"));
        var locator = new ComponentLocator();
        var hit = await locator.SearchOneAsync(ComponentCatalog.Zapret2, new ComponentSearchOptions
        {
            PathDirectories = [pathDir],
        }, CancellationToken.None);
        Assert.True(hit.Found);
        Assert.Equal(ComponentSource.PathDirectory, hit.Source);
    }

    [Fact]
    public async Task Search_FindsInManualDirectory()
    {
        var manualDir = Path.Combine(_root, "manual");
        MakeFile(Path.Combine("manual", "tg-ws-proxy.exe"));
        var locator = new ComponentLocator();
        var hit = await locator.SearchOneAsync(ComponentCatalog.TgWsProxy, new ComponentSearchOptions
        {
            ManualDirectories = [manualDir],
        }, CancellationToken.None);
        Assert.True(hit.Found);
        Assert.Equal(ComponentSource.Manual, hit.Source);
    }

    [Fact]
    public async Task Search_NotFound_ReportsNotFound()
    {
        var locator = new ComponentLocator();
        var hit = await locator.SearchOneAsync(ComponentCatalog.Wintun, new ComponentSearchOptions(), CancellationToken.None);
        Assert.False(hit.Found);
        Assert.Null(hit.Path);
    }

    [Fact]
    public async Task Search_TypicalDepth_Limited()
    {
        var typical = Path.Combine(_root, "typical");
        MakeFile(Path.Combine("typical", "a", "b", "c", "wintun.dll"));
        var locator = new ComponentLocator();
        var shallow = await locator.SearchOneAsync(ComponentCatalog.Wintun, new ComponentSearchOptions
        {
            TypicalDirectories = [typical],
            MaxDepth = 2,
        }, CancellationToken.None);
        Assert.False(shallow.Found);
        var deep = await locator.SearchOneAsync(ComponentCatalog.Wintun, new ComponentSearchOptions
        {
            TypicalDirectories = [typical],
            MaxDepth = 3,
        }, CancellationToken.None);
        Assert.True(deep.Found);
        Assert.Equal(ComponentSource.TypicalDirectory, deep.Source);
    }

    [Fact]
    public async Task Search_TypicalDirectory_DescendsIntoBin()
    {
        // Типовой комплект ядра: <типовый>\kit\bin\xray.exe — обход типовых каталогов
        // не должен пропускать каталог «bin» (регресс: SkipDirectories с «bin» терял установку).
        MakeFile(Path.Combine("typical", "kit", "bin", "xray.exe"));
        var locator = new ComponentLocator();
        var hit = await locator.SearchOneAsync(ComponentCatalog.Xray, new ComponentSearchOptions
        {
            TypicalDirectories = [Path.Combine(_root, "typical")],
            MaxDepth = 2,
        }, CancellationToken.None);
        Assert.True(hit.Found);
        Assert.Equal(ComponentSource.TypicalDirectory, hit.Source);
    }

    [Fact]
    public async Task Search_UsesRegistryUninstallEntries()
    {
        var installDir = Path.Combine(_root, "installed");
        MakeFile(Path.Combine("installed", "xray.exe"));
        var locator = new ComponentLocator(new FakeUninstallReader(
            [new UninstallEntry("Xray for Windows", installDir, "1.8.24", "LocalMachine")]));
        var hit = await locator.SearchOneAsync(ComponentCatalog.Xray, new ComponentSearchOptions(), CancellationToken.None);
        Assert.True(hit.Found);
        Assert.Equal(ComponentSource.Registry, hit.Source);
    }

    [Fact]
    public async Task Search_ProbeVersions_UsesProber()
    {
        MakeFile(Path.Combine("app", "xray.exe"));
        var locator = new ComponentLocator(prober: new FakeVersionProber("1.8.24"));
        var hit = await locator.SearchOneAsync(ComponentCatalog.Xray, new ComponentSearchOptions
        {
            AppDirectories = [Path.Combine(_root, "app")],
            ProbeVersions = true,
        }, CancellationToken.None);
        Assert.True(hit.Found);
        Assert.Equal("1.8.24", hit.Version);
    }

    [Fact]
    public async Task Search_ServiceModulesAndAuxiliary_ProberNeverCalled()
    {
        // tg-ws-proxy/zapret2/wintun/geo: проба версии не вызывается ни разу (0 вызовов) —
        // чужие EXE не запускаются (инцидент: TgWsProxy_windows.exe открывал окно на «--version»).
        MakeFile(Path.Combine("app", "tg-ws-proxy.exe"));
        MakeFile(Path.Combine("app", "winws.exe"));
        MakeFile(Path.Combine("app", "wintun.dll"));
        MakeFile(Path.Combine("app", "geoip.dat"));
        MakeFile(Path.Combine("app", "geosite.dat"));
        var counting = new CountingVersionProber();
        var locator = new ComponentLocator(prober: counting);
        var hits = await locator.SearchAsync(new ComponentSearchOptions
        {
            AppDirectories = [Path.Combine(_root, "app")],
            ProbeVersions = true,
        }, null, CancellationToken.None);
        Assert.Equal(0, counting.Calls);
        Assert.Contains(hits, h => h.ComponentId == ComponentCatalog.TgWsProxy && h.Found);
        Assert.Contains(hits, h => h.ComponentId == ComponentCatalog.Zapret2 && h.Found);
        Assert.All(hits.Where(h => h.ComponentId is ComponentCatalog.TgWsProxy or ComponentCatalog.Zapret2
                    or ComponentCatalog.Wintun or ComponentCatalog.GeoIp or ComponentCatalog.GeoSite),
            h => Assert.Null(h.Version)); // версия «неизвестна» — проба не выполнялась
    }

    [Fact]
    public async Task Search_Engine_ProbesVersion()
    {
        // Движки (xray) пробуемы, но проба безопасна: FakeVersionProber — без процессов.
        MakeFile(Path.Combine("app", "xray.exe"));
        var counting = new CountingVersionProber("1.8.24");
        var locator = new ComponentLocator(prober: counting);
        var hit = await locator.SearchOneAsync(ComponentCatalog.Xray, new ComponentSearchOptions
        {
            AppDirectories = [Path.Combine(_root, "app")],
            ProbeVersions = true,
        }, CancellationToken.None);
        Assert.Equal(1, counting.Calls);
        Assert.Equal("1.8.24", hit.Version);
    }

    [Fact]
    public async Task FileVersionProber_EmptyCorruptMissing_NoThrow_Null()
    {
        var empty = MakeFile("empty.exe", "");
        var corrupt = Path.Combine(_root, "corrupt.exe");
        File.WriteAllBytes(corrupt, [0x4D, 0x5A, 0x90, 0xFF, 0x00, 0x11, 0x22, 0x33]); // фейковый MZ-заголовок
        var missing = Path.Combine(_root, "missing.exe");
        var prober = new FileVersionVersionProber();
        Assert.Null(await prober.ProbeAsync(empty, CancellationToken.None));
        Assert.Null(await prober.ProbeAsync(corrupt, CancellationToken.None));
        Assert.Null(await prober.ProbeAsync(missing, CancellationToken.None));
    }

    [Theory]
    [InlineData("xray-25.1.2.exe", "25.1.2")]
    [InlineData("sing-box-1.11.0.exe", "1.11.0")]
    [InlineData("TgWsProxy_windows.exe", null)] // версия из имени не извлекается — «неизвестна»
    public async Task FileVersionProber_VersionFromFileName(string fileName, string? expected)
    {
        var path = MakeFile(fileName, "fake");
        var prober = new FileVersionVersionProber();
        Assert.Equal(expected, await prober.ProbeAsync(path, CancellationToken.None));
    }

    [Fact]
    public async Task Search_AllComponents_ReportProgressAndComplete()
    {
        MakeFile(Path.Combine("app", "xray.exe"));
        var progress = new List<ComponentSearchProgress>();
        var locator = new ComponentLocator();
        var hits = await locator.SearchAsync(new ComponentSearchOptions
        {
            AppDirectories = [Path.Combine(_root, "app")],
        }, new Progress<ComponentSearchProgress>(p => progress.Add(p)), CancellationToken.None);
        Assert.Equal(ComponentCatalog.All.Count, hits.Count);
        Assert.Contains(hits, h => h.ComponentId == ComponentCatalog.Xray && h.Found);
    }

    private sealed class FakeUninstallReader(IReadOnlyList<UninstallEntry> entries) : IUninstallRegistryReader
    {
        public IReadOnlyList<UninstallEntry> Read() => entries;
    }

    private sealed class FakeVersionProber(string version) : IVersionProber
    {
        public Task<string?> ProbeAsync(string exePath, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(version);
    }

    private sealed class CountingVersionProber(string? version = null) : IVersionProber
    {
        public int Calls { get; private set; }

        public Task<string?> ProbeAsync(string exePath, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(version);
        }
    }
}