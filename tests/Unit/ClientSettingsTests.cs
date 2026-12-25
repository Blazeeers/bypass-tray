using BypassTray.Application.Settings;
using Xunit;

namespace BypassTray.Unit;

public class ClientSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "BypassTrayTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Store_WritesJsonNextToItself_NotInsideCoreDir()
    {
        var store = new JsonClientSettingsStore(_dir);
        var settings = new ClientSettings { CoreDir = @"C:\SomeCore\test01", TestDir = @"D:\Tests" };
        store.Save(settings);

        Assert.Equal(Path.Combine(_dir, "client-settings.json"), store.FilePath);
        Assert.True(File.Exists(store.FilePath));
        Assert.False(store.FilePath.StartsWith(settings.CoreDir!, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RoundTrip_PreservesValues()
    {
        var store = new JsonClientSettingsStore(_dir);
        store.Save(new ClientSettings { CoreDir = @"C:\Core", TestDir = @"D:\Test", WindowWidth = 1200, WindowHeight = 800 });
        var loaded = store.Load();
        Assert.Equal(@"C:\Core", loaded.CoreDir);
        Assert.Equal(@"D:\Test", loaded.TestDir);
        Assert.Equal(1200, loaded.WindowWidth);
        Assert.Equal(800, loaded.WindowHeight);
    }

    [Fact]
    public void MissingOrBrokenFile_FallsBackToDefaults()
    {
        var store = new JsonClientSettingsStore(Path.Combine(_dir, "empty"));
        Assert.Equal(1000, store.Load().WindowWidth);

        Directory.CreateDirectory(Path.Combine(_dir, "empty"));
        File.WriteAllText(store.FilePath, "{ не json");
        Assert.Equal(680, store.Load().WindowHeight);
    }

    [Fact]
    public void DefaultDirectory_IsAppDataBypassTray()
    {
        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BypassTray");
        Assert.Equal(expected, JsonClientSettingsStore.DefaultDirectory);
    }

    [Fact]
    public void DashboardAndNavigation_DefaultsAreEmpty()
    {
        var settings = new ClientSettings();
        Assert.Empty(settings.Dashboard.Enabled);
        Assert.Empty(settings.Dashboard.Order);
        Assert.Empty(settings.Navigation.Hidden);
        Assert.True(settings.MinimizeToTrayOnClose);
        Assert.False(settings.StartMinimizedToTray);
    }

    [Fact]
    public void DashboardAndNavigation_RoundTripThroughFile()
    {
        var store = new JsonClientSettingsStore(_dir);
        var settings = new ClientSettings
        {
            CoreDir = @"C:\Core",
            TestDir = @"D:\Test",
        };
        settings.Dashboard.Enabled.AddRange(["status", "graph"]);
        settings.Dashboard.Order.AddRange(["graph", "status"]);
        settings.Navigation.Hidden.Add("Transfer");
        settings.MinimizeToTrayOnClose = false;
        settings.StartMinimizedToTray = true;
        store.Save(settings);

        var loaded = store.Load();
        Assert.Equal(["status", "graph"], loaded.Dashboard.Enabled);
        Assert.Equal(["graph", "status"], loaded.Dashboard.Order);
        Assert.Equal(["Transfer"], loaded.Navigation.Hidden);
        Assert.False(loaded.MinimizeToTrayOnClose);
        Assert.True(loaded.StartMinimizedToTray);
    }

    [Fact]
    public void JsonFile_ContainsDashboardAndNavigationSections()
    {
        var store = new JsonClientSettingsStore(_dir);
        store.Save(new ClientSettings());
        var json = File.ReadAllText(store.FilePath);
        Assert.Contains("\"Dashboard\"", json);
        Assert.Contains("\"Navigation\"", json);
        Assert.Contains("\"Hidden\"", json);
    }

    [Fact]
    public void OnboardingCompleted_DefaultFalse_RoundTrip()
    {
        Assert.False(new ClientSettings().OnboardingCompleted);
        var store = new JsonClientSettingsStore(_dir);
        var settings = new ClientSettings { OnboardingCompleted = true };
        store.Save(settings);
        Assert.True(store.Load().OnboardingCompleted);
    }

    [Fact]
    public void ComponentsSection_RoundTrip()
    {
        var store = new JsonClientSettingsStore(_dir);
        var settings = new ClientSettings();
        settings.Components.Installed.Add(new ComponentRecord("xray", @"C:\components\xray\xray.exe", "1.8.24", "PATH", DateTimeOffset.UtcNow));
        settings.Components.Sources["sing-box"] = ["https://example.invalid/sing-box.zip"];
        settings.Components.Hashes["xray"] = new string('a', 64);
        store.Save(settings);

        var loaded = store.Load();
        Assert.Single(loaded.Components.Installed);
        Assert.Equal("xray", loaded.Components.Installed[0].Id);
        Assert.Equal(["https://example.invalid/sing-box.zip"], loaded.Components.Sources["sing-box"]);
        Assert.Equal(new string('a', 64), loaded.Components.Hashes["xray"]);
    }
}