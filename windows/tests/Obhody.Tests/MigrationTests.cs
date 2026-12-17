using System.Text.Json;
using Obhody.Application;
using Obhody.Domain;
using Obhody.Migration;
using Xunit;

namespace Obhody.Tests;

public class MigrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "obhody-mig-" + Guid.NewGuid().ToString("N"));

    public MigrationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }

        GC.SuppressFinalize(this);
    }

    private void WriteLegacyConfig(string json) =>
        File.WriteAllText(Path.Combine(_dir, LegacyConfigReader.ConfigFileName), json);

    [Fact]
    public void LegacyConfigIsRead()
    {
        WriteLegacyConfig("""
        {
          "routing_mode": "all",
          "scenario_id": "games",
          "profiles": [{"id": "p1", "name": "Игры", "snapshot": {"mode": "all"}}],
          "xray_links": ["vless://example"],
          "xray_subscription": "https://sub.example/list",
          "health_items": [{"id": "youtube", "title": "YouTube", "kind": "builtin", "level": "critical"}]
        }
        """);

        var config = LegacyConfigReader.Read(_dir);

        Assert.Equal("all", config.Mode);
        Assert.Equal("games", config.ScenarioId);
        Assert.Single(config.Profiles);
        Assert.Equal("Игры", config.Profiles[0].Name);
        Assert.Equal(2, config.SubscriptionLinks.Count);
        Assert.Single(config.HealthItems);
        Assert.Empty(config.Warnings);
    }

    [Fact]
    public void CorruptConfigYieldsWarningWithoutCrash()
    {
        WriteLegacyConfig("{broken");
        var config = LegacyConfigReader.Read(_dir);
        Assert.Single(config.Warnings);
    }

    [Fact]
    public void MissingConfigYieldsEmpty()
    {
        var config = LegacyConfigReader.Read(Path.Combine(Path.GetTempPath(), "obhody-nope-" + Guid.NewGuid().ToString("N")));
        Assert.Null(config.Mode);
        Assert.Empty(config.Profiles);
        Assert.Empty(config.SubscriptionLinks);
    }

    [Fact]
    public void PlannerSeparatesSecretsFromSafeFields()
    {
        var config = new LegacyConfig("all", "games", [new LegacyProfile("p1", "Игры", null)],
            ["vless://example"], [], []);
        var plan = MigrationPlanner.Plan(config);

        Assert.Contains(plan.Migrate, i => i.Field == "mode");
        Assert.Contains(plan.NeedsConfirmation, i => i.Field == "links");
        Assert.Contains(plan.Discarded, i => i.Field == "zapret_dir");
    }

    [Fact]
    public async Task MigrationAppliesModeAndProfilesViaCore()
    {
        WriteLegacyConfig("""
        {
          "routing_mode": "all",
          "profiles": [{"id": "p1", "name": "Игры"}],
          "xray_links": ["vless://example"]
        }
        """);

        var gateway = new RecordingGateway();
        var service = new MigrationService(gateway);
        var report = await service.ExecuteAsync(_dir, "mig-1", CancellationToken.None);

        Assert.Contains(report.Applied, a => a.StartsWith("режим", StringComparison.Ordinal));
        Assert.Contains(report.Applied, a => a.StartsWith("профили", StringComparison.Ordinal));
        Assert.Contains(report.Skipped, s => s.StartsWith("ссылки", StringComparison.Ordinal));
        Assert.Empty(report.Errors);

        var patches = gateway.Calls.Where(c => c.Method == "settings.patch").ToList();
        Assert.Equal(2, patches.Count);
        Assert.Contains(patches, c => c.PatchJson!.Contains("\"mode\":\"all\""));
        Assert.Contains(patches, c => c.PatchJson!.Contains("\"id\":\"p1\""));
    }

    private sealed class RecordingGateway : ICoreGateway
    {
        public List<(string Method, string? PatchJson)> Calls { get; } = [];

        public Task<CoreSnapshot> GetSnapshotAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<MutationResult> SelectNodeAsync(string operationId, string nodeId, int expectedConfigRev, int catalogRev, CancellationToken ct) => throw new NotSupportedException();

        public Task<MutationResult> RestartAsync(string operationId, int expectedConfigRev, CancellationToken ct) => throw new NotSupportedException();

        public Task<MutationResult> StartAsync(string operationId, int expectedConfigRev, CancellationToken ct) => throw new NotSupportedException();

        public Task<MutationResult> StopAsync(string operationId, int expectedConfigRev, CancellationToken ct) => throw new NotSupportedException();

        public Task<MutationResult> PanicDisableAsync(string operationId, CancellationToken ct) => throw new NotSupportedException();

        public Task<JsonElement> RawCallAsync(string method, JsonElement? parameters, CancellationToken ct)
        {
            string? patchJson = null;
            if (parameters is { } p && p.ValueKind == JsonValueKind.Object && p.TryGetProperty("patch", out var patch))
            {
                patchJson = patch.GetString();
            }

            Calls.Add((method, patchJson));

            if (method == "settings.get")
            {
                return Task.FromResult(JsonSerializer.SerializeToElement(new { config_rev = 3 }));
            }

            return Task.FromResult(JsonSerializer.SerializeToElement(new { config_rev = 4 }));
        }
    }
}