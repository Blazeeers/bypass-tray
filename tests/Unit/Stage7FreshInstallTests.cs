using System.Net;
using System.Net.Http;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Components;
using BypassTray.Application.Core;
using BypassTray.Application.Onboarding;
using BypassTray.Application.Scenarios;
using BypassTray.Application.Settings;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Мастер первого запуска на свежей установке: найденные пути попадают в настройки
/// (Finish/Skip через WizardSettingsApplier), HTTP 403 при загрузке объясняется по-русски,
/// zapret прежней версии (%LOCALAPPDATA%\bypass-tray\zapret) находится, обновление пути
/// ядра у гейтвея меняет предложение запуска демона.
/// </summary>
public class Stage7FreshInstallTests : IDisposable
{
    private readonly string _root;

    public Stage7FreshInstallTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "BypassTrayFreshInstall", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    // --- (1) Finish/Skip сохраняют пути в settings ---

    [Fact]
    public void Apply_FinishPaths_SavedToSettings()
    {
        var settings = new ClientSettings(); // свежая установка: пути пусты
        var dataDir = Path.Combine(_root, "data");
        var exe = Path.Combine(_root, "bypass-manager.exe");
        var updater = Path.Combine(_root, "components", "bypass-updater", "bypass-updater.exe");

        WizardSettingsApplier.Apply(settings, exe, dataDir, defaultDataDir: Path.Combine(_root, "default"), updater);

        Assert.Equal(exe, settings.CoreExePath);
        Assert.Equal(dataDir, settings.CoreDir);
        Assert.Equal(dataDir, settings.TestDir); // TestDir был пуст — берёт значение CoreDir
        Assert.Equal(updater, settings.UpdaterExePath);
    }

    [Fact]
    public void Apply_EmptyDataDir_UsesDefault()
    {
        var settings = new ClientSettings();
        var defaultDir = Path.Combine(_root, "default");

        WizardSettingsApplier.Apply(settings, null, "  ", defaultDir, null);

        Assert.Equal(defaultDir, settings.CoreDir);
        Assert.Equal(defaultDir, settings.TestDir);
        Assert.Null(settings.CoreExePath); // пустой путь ядра не записан
        Assert.Null(settings.UpdaterExePath);
    }

    // --- (2) пустой CoreExeText не затирает существующий путь ---

    [Fact]
    public void Apply_EmptyCoreExeText_KeepsExisting()
    {
        var settings = new ClientSettings { CoreExePath = @"C:\keep\manager.exe" };

        WizardSettingsApplier.Apply(settings, "", Path.Combine(_root, "d"), @"C:\default", null);

        Assert.Equal(@"C:\keep\manager.exe", settings.CoreExePath);
    }

    [Fact]
    public void Apply_CustomTestDir_Kept()
    {
        // TestDir отличается от старого CoreDir — пользовательская настройка не затирается.
        var settings = new ClientSettings { CoreDir = @"C:\old", TestDir = @"C:\custom-test" };

        WizardSettingsApplier.Apply(settings, null, @"C:\new", @"C:\default", null);

        Assert.Equal(@"C:\new", settings.CoreDir);
        Assert.Equal(@"C:\custom-test", settings.TestDir);
    }

    [Fact]
    public void Apply_TestDirEqualsOldCoreDir_UpdatedWithCoreDir()
    {
        var settings = new ClientSettings { CoreDir = @"C:\old", TestDir = @"C:\old" };

        WizardSettingsApplier.Apply(settings, null, @"C:\new", @"C:\default", null);

        Assert.Equal(@"C:\new", settings.CoreDir);
        Assert.Equal(@"C:\new", settings.TestDir);
    }

    [Fact]
    public void Apply_UpdaterExePathAlreadySet_Kept()
    {
        var settings = new ClientSettings { UpdaterExePath = @"C:\keep\updater.exe" };

        WizardSettingsApplier.Apply(settings, null, @"C:\d", @"C:\default", @"C:\found\updater.exe");

        Assert.Equal(@"C:\keep\updater.exe", settings.UpdaterExePath);
    }

    [Fact]
    public void WizardViewModel_Finish_WritesPathsToSettings()
    {
        var settings = new ClientSettings();
        var exe = Path.Combine(_root, "bypass-manager.exe");
        File.WriteAllText(exe, "stub");
        var dataDir = Path.Combine(_root, "data");
        Directory.CreateDirectory(dataDir);
        var vm = new WizardViewModel(new FakeGateway(), coreDir: string.Empty, dataDir, settings);
        var finished = false;
        vm.Finished += () => finished = true;
        vm.CoreExeText = exe;
        vm.DataDirText = dataDir;

        vm.FinishCommand.Execute(null);

        Assert.True(finished);
        Assert.True(settings.OnboardingCompleted);
        Assert.Equal(exe, settings.CoreExePath);
        Assert.Equal(dataDir, settings.CoreDir);
        Assert.Equal(dataDir, settings.TestDir);
    }

    // --- (3) HTTP 403: понятный русский текст вместо сырого ответа сервера ---

    [Fact]
    public async Task Download_Http403_ClearRussianMessage()
    {
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        var installer = new ComponentInstaller(Path.Combine(_root, "components"), handler);

        var ex = await Assert.ThrowsAsync<ComponentInstallException>(
            () => installer.DownloadAsync(ComponentCatalog.Zapret2, new ClientSettings(), null, CancellationToken.None));

        Assert.Contains("Сервис загрузки отклонил запрос (HTTP 403", ex.Message);
        Assert.Contains("Скачайте вручную", ex.Message);
        Assert.DoesNotContain("Response status code", ex.Message); // сырой текст не показывается
    }

    // --- (4) legacy-каталог zapret прежней версии ---

    [Fact]
    public async Task Locator_FindsWinws2_InLegacyZapretDirectory()
    {
        var legacy = Path.Combine(_root, "legacy", "zapret");
        var bin = Path.Combine(legacy, "bin");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, "winws2.exe"), "stub");
        var locator = new ComponentLocator();

        var hit = await locator.SearchOneAsync(ComponentCatalog.Zapret2, new ComponentSearchOptions
        {
            LegacyDirectories = [legacy, bin],
        }, CancellationToken.None);

        Assert.True(hit.Found);
        Assert.Equal(ComponentSource.LegacyZapret, hit.Source);
        Assert.Equal("установка zapret прежней версии", hit.SourceText);
        Assert.EndsWith("winws2.exe", hit.Path, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Catalog_Zapret2_AcceptsWinws2Name()
    {
        var spec = ComponentCatalog.ById(ComponentCatalog.Zapret2)!;
        Assert.Contains("winws2.exe", spec.FileNames);
        Assert.True(ComponentCatalog.MatchesFileName(spec, "winws2.exe"));
        Assert.True(ComponentCatalog.MatchesFileName(spec, "winws.exe")); // старые имена не потеряны
    }

    // --- (5) обновление пути ядра меняет предложение запуска демона ---

    [Fact]
    public async Task CoreGateway_UpdateCoreExePath_ProposalAfterUpdate()
    {
        var exe = Path.Combine(_root, "bypass-manager.exe");
        File.WriteAllText(exe, "stub");
        var gateway = new CoreGateway(new SystemClock());

        // До обновления путь неизвестен — предложения запуска нет.
        var before = await Assert.ThrowsAsync<CoreDaemonNotRunningException>(
            () => gateway.ConnectAsync(_root, _root, CancellationToken.None));
        Assert.Null(before.Proposal);

        gateway.UpdateCoreExePath(exe);
        var after = await Assert.ThrowsAsync<CoreDaemonNotRunningException>(
            () => gateway.ConnectAsync(_root, _root, CancellationToken.None));

        Assert.NotNull(after.Proposal);
        Assert.Equal(exe, after.Proposal!.ExePath);
        Assert.Contains("serve", after.Proposal.DisplayArguments);
    }

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}