using System.Diagnostics;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Scenarios;
using BypassTray.Ipc.Transport;
using Xunit;
using Xunit.Sdk;

namespace BypassTray.Integration;

/// <summary>
/// Интеграционный тест этапа 4 на настоящем демоне: settings.get → settings.patch
/// с созданием тестового профиля → settings.get подтверждает создание; неизвестное
/// верхнеуровневое поле патча (факт: ядро отвергает — фиксируется в тесте);
/// переключение шлёт только routing_active → routing.state (routing_active,
/// profile_pending, effective); profiles.list ядра не сломан.
/// Демон останавливается в finally; чужие PID не затрагиваются.
/// Если бинарь не найден — Skip (не «молча зелёный»).
/// </summary>
public class RealDaemonRoutingTests
{
    private const string DaemonExe = @"C:\Users\Egor Egorov\bypass-manager-deepseek\bin\bypass-manager.exe";

    private static SkipException Skip(string reason) =>
        (SkipException)Activator.CreateInstance(
            typeof(SkipException),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            null,
            new object[] { reason },
            null)!;

    [Fact]
    public async Task RoutingProfiles_WithRealDaemon()
    {
        if (!File.Exists(DaemonExe))
            throw Skip($"Бинарь демона не найден: {DaemonExe}");

        var dataDir = Path.Combine(Path.GetTempPath(), "BypassTrayStage4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        Process? daemon = null;
        var gateway = new CoreGateway(new SystemClock(), new ReconnectPolicy(() => 0.0), coreExePath: DaemonExe);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = DaemonExe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("serve");
            psi.ArgumentList.Add("-data-dir");
            psi.ArgumentList.Add(dataDir);
            daemon = Process.Start(psi)!;

            var endpoint = await DaemonLauncher.WaitForEndpointAsync(dataDir, null, TimeSpan.FromSeconds(10), CancellationToken.None);
            Assert.NotNull(endpoint);
            await gateway.ConnectAsync(dataDir, dataDir, CancellationToken.None);
            Assert.True(gateway.IsConnected);

            // --- settings.get: исходное состояние ---
            var settings = await gateway.InvokeAsync("settings.get", null, CancellationToken.None);
            Assert.NotNull(settings);
            var configRev = JsonNodeHelpers.TryGetInt64(settings!["config_rev"], out var rev) ? rev : -1;
            Assert.True(configRev >= 0, "config_rev есть в settings.get");

            // --- неизвестный ключ в патче: ядро отвергает весь патч (факт зафиксирован) ---
            // Проверено на реальном демоне (466daef): settings.patch принимает только
            // ключи справочника routing; неизвестный ключ → INVALID_PARAMS «недопустимое
            // поле настроек: …», состояние и ревизия не меняются. Неизвестное поле НЕ
            // сохраняется — клиентский редактор шлёт только известные ключи.
            var unknownPatch = new JsonObject
            {
                ["operation_id"] = OperationIds.New(),
                ["expected_config_rev"] = configRev,
                ["patch"] = new JsonObject
                {
                    ["routing_profiles"] = new JsonObject(),
                    ["totally_unknown_key"] = "value",
                },
            };
            var unknownError = await Assert.ThrowsAsync<CoreCallException>(
                () => gateway.InvokeAsync("settings.patch", unknownPatch, CancellationToken.None));
            Assert.Equal(CoreErrorCategory.InvalidParams, unknownError.Error.Category);

            // --- создание тестового профиля ---
            var profilesPatch = new JsonObject
            {
                ["operation_id"] = OperationIds.New(),
                ["expected_config_rev"] = configRev,
                ["patch"] = new JsonObject
                {
                    ["routing_profiles"] = new JsonObject
                    {
                        ["stage4test"] = new JsonObject
                        {
                            ["name"] = "Тест этапа 4",
                            ["rules"] = new JsonArray(new JsonObject
                            {
                                ["service"] = "youtube",
                                ["path"] = "vpn",
                            }),
                        },
                    },
                },
            };
            await gateway.InvokeAsync("settings.patch", profilesPatch, CancellationToken.None);

            var afterCreate = await gateway.InvokeAsync("settings.get", null, CancellationToken.None);
            var data = RoutingProfilesData.FromSettings(afterCreate);
            Assert.True(data.Profiles.ContainsKey("stage4test"), "профиль создан");
            Assert.Equal("Тест этапа 4", data.Profiles["stage4test"].Name);
            Assert.Single(data.Profiles["stage4test"].Rules);

            // --- переключение: только routing_active внутри patch ---
            var switchPatch = new JsonObject
            {
                ["operation_id"] = OperationIds.New(),
                ["expected_config_rev"] = data.ConfigRev,
                ["patch"] = new JsonObject { ["routing_active"] = "stage4test" },
            };
            await gateway.InvokeAsync("settings.patch", switchPatch, CancellationToken.None);

            var afterSwitch = await gateway.InvokeAsync("settings.get", null, CancellationToken.None);
            var switched = RoutingProfilesData.FromSettings(afterSwitch);
            Assert.Equal("stage4test", switched.Active);

            // --- routing.state: routing_active, profile_pending, effective ---
            var routing = await gateway.InvokeAsync("routing.state", null, CancellationToken.None);
            Assert.NotNull(routing);
            Assert.Equal("stage4test", JsonNodeHelpers.GetString(routing!["routing_active"]));
            Assert.NotNull(routing["profile_pending"]);
            Assert.NotNull(routing["profile_routes"]);
            Assert.NotNull(routing["game_routes"]);
            Assert.NotNull(routing["effective"]);

            // --- profiles.list ядра не сломан ---
            var profilesList = await gateway.InvokeAsync("profiles.list", null, CancellationToken.None);
            Assert.NotNull(profilesList);

            await gateway.DisconnectAsync(CancellationToken.None);
        }
        finally
        {
            await gateway.DisconnectAsync(CancellationToken.None);
            if (daemon is not null)
            {
                if (!daemon.HasExited)
                {
                    daemon.Kill();
                    daemon.WaitForExit(5000);
                }
                Assert.True(daemon.HasExited, "свой демон остановлен");
            }
            try { Directory.Delete(dataDir, recursive: true); } catch (IOException) { }
        }
    }
}