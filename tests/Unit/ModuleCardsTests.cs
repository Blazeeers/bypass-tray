using System.Text.Json.Nodes;
using BypassTray.Application.Core;
using BypassTray.Application.Scenarios;
using BypassTray.Ipc.Transport;
using Xunit;

namespace BypassTray.Unit;

/// <summary>Карточка модуля: разрешение ≠ политика запуска ≠ запущен; ошибки → русские сообщения.</summary>
public class ModuleCardsTests
{
    private static JsonObject ListResult() => JsonNode.Parse("""
    {
      "count": 1,
      "modules": [
        {
          "id": "tg-ws-proxy", "version": "1.0", "kind": "service", "os": "windows", "arch": "amd64",
          "enabled": true, "status": "ready", "revision": 3, "process_status": "idle",
          "restart_required": false
        }
      ]
    }
    """)!.AsObject();

    private static JsonObject RuntimeResult(string observed, string readiness = "ready") => JsonNode.Parse($$"""
    {
      "count": 1,
      "modules": [
        {
          "module_id": "tg-ws-proxy", "installed": true, "enabled": true, "desired": false,
          "observed": "{{observed}}", "owner": "", "version": "1.0", "generation": 1,
          "readiness": "{{readiness}}", "reason": "", "autostart": "off",
          "last_transition": "2026-12-23T10:00:00Z"
        }
      ]
    }
    """)!.AsObject();

    private static JsonObject Settings(string policy) => JsonNode.Parse($$"""
    { "module_id": "tg-ws-proxy", "revision": 1, "settings": { "host": "127.0.0.1", "port": 1443, "launch_policy": "{{policy}}" } }
    """)!.AsObject();

    [Fact]
    public void Card_Enabled_LaunchPolicy_Running_AreSeparate()
    {
        var settings = new Dictionary<string, JsonNode?>
        {
            ["tg-ws-proxy"] = Settings("off"),
        };
        var cards = ModuleCardModel.Build(ListResult(), RuntimeResult("running"), settings, DateTimeOffset.UtcNow);
        var card = Assert.Single(cards);

        // Разрешён (enabled), политика запуска (launch_policy), фактически запущен (observed) — раздельно.
        Assert.True(card.Enabled);
        Assert.Equal("off", card.LaunchPolicy);
        Assert.Equal("running", card.Observed);
        Assert.True(card.IsRunning);
        Assert.Contains("разрешён: да", card.StateSummary);
        Assert.Contains("политика запуска: off", card.StateSummary);
        Assert.Contains("фактически: запущен", card.StateSummary);
    }

    [Fact]
    public void Card_Disabled_NotRunning_NoRuntime_NoAdapter()
    {
        var settings = new Dictionary<string, JsonNode?> { ["tg-ws-proxy"] = Settings("on") };
        var cards = ModuleCardModel.Build(ListResult(), JsonNode.Parse("""{"count":0,"modules":[]}""")!.AsObject(), settings, DateTimeOffset.UtcNow);
        var card = Assert.Single(cards);
        Assert.Equal("нет данных", card.Observed);
        Assert.False(card.IsRunning);
        Assert.False(card.AdapterReady); // рантайм-состояния нет — адаптер не подтверждён
        Assert.Equal("on", card.LaunchPolicy);
    }

    [Fact]
    public void EmptyList_IsEmptyState()
    {
        var empty = JsonNode.Parse("""{"count":0,"modules":[]}""")!.AsObject();
        Assert.True(ModuleCardModel.IsEmpty(empty));
        Assert.False(ModuleCardModel.IsEmpty(ListResult()));
        Assert.True(ModuleCardModel.IsEmpty(null));
    }

    [Theory]
    [InlineData("BUSY", "владение модулем занято другим экземпляром", "Конфликт владения", CoreErrorCategory.Busy)]
    [InlineData("BUSY", "устаревшее поколение модуля", "Устаревшее поколение", CoreErrorCategory.Busy)]
    [InlineData("BUSY", "порт 1443 занят", "Занятый порт", CoreErrorCategory.Busy)]
    [InlineData("VERIFY_FAILED", "точка входа отсутствует: файл не найден", "Недостающий файл", CoreErrorCategory.VerifyFailed)]
    [InlineData("PERMISSION_DENIED", "модуль отключён: включите сначала modules.enable", "Отказ прав", CoreErrorCategory.PermissionDenied)]
    public void ModuleErrors_RussianMessagesWithCode(string kind, string message, string expectedFragment, CoreErrorCategory category)
    {
        var error = new CoreErrorInfo(-32002, kind, message, category, null, null, null);
        var text = ModuleErrorFormatter.Describe("tg-ws-proxy", error);
        Assert.Contains(expectedFragment, text);
        Assert.Contains("tg-ws-proxy", text);
        Assert.Contains(kind, text);
    }

    [Fact]
    public void ModuleError_DoesNotKillForeignProcess_OnlyMessage()
    {
        // Чужой процесс не завершается: ownership-ошибка даёт только сообщение.
        var error = new CoreErrorInfo(-32002, "BUSY", "владелец: другой процесс; владение занято", CoreErrorCategory.Busy, null, null, null);
        var text = ModuleErrorFormatter.Describe("xray", error);
        Assert.Contains("Чужой процесс не завершается", text);
    }
}