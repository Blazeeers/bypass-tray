using System.Diagnostics;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Scenarios;
using BypassTray.Ipc.Endpoint;
using Xunit;
using Xunit.Sdk;

namespace BypassTray.Integration;

/// <summary>
/// Интеграционный тест модулей на настоящем демоне: modules.list, modules.get по первому модулю,
/// modules.plan, modules.profiles.list (без опасных действий), построение состояния экрана без исключений.
/// Если бинарь не найден — Skip (не «молча зелёный»). Свой демон останавливается в finally.
/// </summary>
public class RealDaemonModuleTests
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
    public async Task Modules_Screen_BuildsWithoutExceptions()
    {
        if (!File.Exists(DaemonExe))
            throw Skip($"Бинарь демона не найден: {DaemonExe}");

        var dataDir = Path.Combine(Path.GetTempPath(), "BypassTrayModules-" + Guid.NewGuid().ToString("N"));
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

            Assert.NotNull(await DaemonLauncher.WaitForEndpointAsync(dataDir, null, TimeSpan.FromSeconds(10), CancellationToken.None));
            await gateway.ConnectAsync(dataDir, dataDir, CancellationToken.None);

            // modules.list — каталог (на свежем профиле может быть пуст: это честное состояние).
            var list = await gateway.InvokeAsync("modules.list", null, CancellationToken.None);
            Assert.NotNull(list);
            Assert.NotNull(list!["modules"] as JsonArray);

            // modules.plan — предпросмотр без эффектов (только чтение).
            var plan = await gateway.InvokeAsync("modules.plan", null, CancellationToken.None);
            Assert.NotNull(plan);
            // Пустой набор модулей → plan может быть null (честное состояние, не ошибка).
            Assert.True(plan!["plan"] is null or JsonArray);
            Assert.True(plan!["effects"] is JsonValue ev && ev.TryGetValue(out bool effectsFalse) && !effectsFalse);

            var modules = (list!["modules"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            if (modules.Count > 0)
            {
                // modules.get по первому модулю.
                var firstId = modules[0]["id"]?.GetValue<string>();
                Assert.False(string.IsNullOrEmpty(firstId));
                var get = await gateway.InvokeAsync("modules.get",
                    new JsonObject { ["module_id"] = firstId }, CancellationToken.None);
                Assert.NotNull(get);

                // modules.profiles.list (только чтение; FEATURE_UNAVAILABLE — допустимый честный ответ).
                try
                {
                    var profiles = await gateway.InvokeAsync("modules.profiles.list",
                        new JsonObject { ["module_id"] = firstId }, CancellationToken.None);
                    Assert.NotNull(profiles);
                }
                catch (Application.Core.CoreCallException ex)
                {
                    Assert.Equal(Application.Core.CoreErrorCategory.FeatureUnavailable, ex.Error.Category);
                }
            }

            // Состояние экрана строится из реальных ответов без исключений.
            var runtime = await gateway.InvokeAsync("modules.runtime.status", null, CancellationToken.None);
            var settingsByModule = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
            foreach (var module in modules)
            {
                var id = module["id"]?.GetValue<string>() ?? string.Empty;
                try
                {
                    settingsByModule[id] = await gateway.InvokeAsync("modules.settings.get",
                        new JsonObject { ["module_id"] = id }, CancellationToken.None);
                }
                catch (Application.Core.CoreCallException)
                {
                    settingsByModule[id] = null; // у сервисов без адаптера настроек нет
                }
            }
            var cards = ModuleCardModel.Build(list, runtime, settingsByModule, DateTimeOffset.UtcNow);
            Assert.Equal(modules.Count, cards.Count);
            if (cards.Count > 0)
            {
                var card = cards[0];
                // Раздельные понятия карточки заполнены (не смешаны).
                Assert.NotNull(card.StateSummary);
                Assert.Contains("разрешён", card.StateSummary);
            }

            // Кандидаты tg-ws-proxy и секция zapret2 — из реальных данных.
            var tgwsCandidates = TgwsModel.FindCandidates(list);
            Assert.All(tgwsCandidates, c =>
            {
                var id = c["id"]?.GetValue<string>() ?? string.Empty;
                Assert.True(id.Contains("tg-ws", StringComparison.OrdinalIgnoreCase) || id.Contains("tgws", StringComparison.OrdinalIgnoreCase));
            });
            JsonNode? zapretModule = null;
            try
            {
                zapretModule = await gateway.InvokeAsync("modules.get",
                    new JsonObject { ["module_id"] = ZapretModel.PackageId }, CancellationToken.None);
            }
            catch (Application.Core.CoreCallException)
            {
                zapretModule = null; // модуль не установлен — секция неактивна с причиной
            }
            var zapretState = ZapretModel.Build(zapretModule, runtime, null, null);
            Assert.False(zapretState.IsActive || zapretState.InactiveReason is null);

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