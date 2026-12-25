using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using BypassTray.Application.Components;
using BypassTray.Application.Settings;
using Xunit;

namespace BypassTray.Unit;

public class ComponentInstallerTests : IDisposable
{
    private readonly string _root;
    private readonly string _componentsDir;

    public ComponentInstallerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "BypassTrayInstallerTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _componentsDir = Path.Combine(_root, "components");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string MakeSource(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "payload-" + name);
        return path;
    }

    [Fact]
    public async Task Adopt_CopiesToComponentsDirectoryAndRecords()
    {
        var source = MakeSource("xray.exe");
        var settings = new ClientSettings();
        var installer = new ComponentInstaller(_componentsDir);
        var hit = new ComponentHit(ComponentCatalog.Xray, true, source, ComponentSource.Manual, "1.8.24", null, null);

        var record = await installer.AdoptAsync(hit, settings, null, CancellationToken.None);

        var target = Path.Combine(_componentsDir, ComponentCatalog.Xray, "xray.exe");
        Assert.True(File.Exists(target));
        Assert.Equal(File.ReadAllText(source), File.ReadAllText(target));
        Assert.Single(settings.Components.Installed);
        Assert.Equal(ComponentCatalog.Xray, settings.Components.Installed[0].Id);
        Assert.Equal(target, record.Path);
    }

    [Fact]
    public async Task Adopt_HashMismatch_Fails()
    {
        var source = MakeSource("xray.exe");
        var settings = new ClientSettings();
        settings.Components.Hashes[ComponentCatalog.Xray] = new string('0', 64);
        var installer = new ComponentInstaller(_componentsDir);
        var hit = new ComponentHit(ComponentCatalog.Xray, true, source, ComponentSource.Manual, null, null, null);

        await Assert.ThrowsAsync<ComponentInstallException>(
            () => installer.AdoptAsync(hit, settings, null, CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(_componentsDir, ComponentCatalog.Xray, "xray.exe")));
    }

    [Fact]
    public async Task Download_GitHubLatest_UnpacksZipAndRecords()
    {
        var zipBytes = MakeZip(("xray.exe", "payload-xray"));
        var handler = new FakeHttpHandler(request =>
        {
            if (request.RequestUri!.Host == "api.github.com")
                return JsonResponse("""{"assets":[{"name":"xray-windows-64.zip","browser_download_url":"http://fake/xray.zip"}]}""");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
        });
        var settings = new ClientSettings();
        var installer = new ComponentInstaller(_componentsDir, handler);

        var record = await installer.DownloadAsync(ComponentCatalog.Xray, settings, null, CancellationToken.None);

        var target = Path.Combine(_componentsDir, ComponentCatalog.Xray, "xray.exe");
        Assert.True(File.Exists(target));
        Assert.Equal("payload-xray", File.ReadAllText(target));
        Assert.Single(settings.Components.Installed);
        Assert.Contains("загрузка", record.Source);
    }

    [Fact]
    public async Task Download_NetworkError_RussianMessage()
    {
        var handler = new FakeHttpHandler(_ => throw new HttpRequestException("connection refused"));
        var installer = new ComponentInstaller(_componentsDir, handler);
        var ex = await Assert.ThrowsAsync<ComponentInstallException>(
            () => installer.DownloadAsync(ComponentCatalog.Xray, new ClientSettings(), null, CancellationToken.None));
        Assert.Contains("Ошибка сети", ex.Message);
    }

    [Fact]
    public async Task Download_NoSource_SaysManual()
    {
        var installer = new ComponentInstaller(_componentsDir, new FakeHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) }));
        var ex = await Assert.ThrowsAsync<ComponentInstallException>(
            () => installer.DownloadAsync(ComponentCatalog.TgWsProxy, new ClientSettings(), null, CancellationToken.None));
        Assert.Contains("Автозагрузка недоступна", ex.Message);
        Assert.Contains("укажите файл вручную", ex.Message);
    }

    [Fact]
    public async Task Download_ServiceModule_HintModulesScreen()
    {
        var installer = new ComponentInstaller(_componentsDir, new FakeHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) }));
        var ex = await Assert.ThrowsAsync<ComponentInstallException>(
            () => installer.DownloadAsync(ComponentCatalog.Zapret2, new ClientSettings(), null, CancellationToken.None));
        Assert.Contains("«Модули»", ex.Message);
    }

    [Fact]
    public async Task Remove_DeletesOnlyFromComponentsDirectory()
    {
        var source = MakeSource("xray.exe");
        var settings = new ClientSettings();
        var installer = new ComponentInstaller(_componentsDir);
        await installer.AdoptAsync(new ComponentHit(ComponentCatalog.Xray, true, source, ComponentSource.Manual, null, null, null),
                settings, null, CancellationToken.None);
        var foreign = Path.Combine(_root, "foreign", "xray.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
        File.WriteAllText(foreign, "keep");

        installer.Remove(ComponentCatalog.Xray, settings);

        Assert.False(Directory.Exists(Path.Combine(_componentsDir, ComponentCatalog.Xray)));
        Assert.True(File.Exists(foreign)); // чужая установка не затронута
        Assert.Empty(settings.Components.Installed);
    }

    private static byte[] MakeZip((string Name, string Content) entry)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entryRef = archive.CreateEntry(entry.Name);
            using var stream = entryRef.Open();
            stream.Write(Encoding.UTF8.GetBytes(entry.Content));
        }
        return memory.ToArray();
    }

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}