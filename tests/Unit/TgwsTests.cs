using System.Text.Json.Nodes;
using BypassTray.Application.Scenarios;
using Xunit;

namespace BypassTray.Unit;

/// <summary>tg-ws-proxy: поиск по фактическому id, «Telegram не проверен» без подтверждения, маскирование ссылки.</summary>
public class TgwsTests
{
    private static JsonObject ListWith(params string[] ids) => JsonNode.Parse("""
    {
      "count": 2,
      "modules": [
        { "id": "sing-box", "enabled": true },
        { "id": "tg-ws-proxy", "enabled": true }
      ]
    }
    """)!.AsObject();

    [Fact]
    public void Candidates_FoundByActualId_NotGuessed()
    {
        var candidates = TgwsModel.FindCandidates(ListWith());
        var candidate = Assert.Single(candidates);
        Assert.Equal("tg-ws-proxy", candidate["id"]?.GetValue<string>());
    }

    [Fact]
    public void Candidates_None_ReturnsEmpty()
    {
        var list = JsonNode.Parse("""{"count":1,"modules":[{"id":"sing-box","enabled":true}]}""")!.AsObject();
        Assert.Empty(TgwsModel.FindCandidates(list));
    }

    [Fact]
    public void Verification_WithoutConfirmation_NotChecked()
    {
        var card = new TgwsCard("tg-ws-proxy", "127.0.0.1", "1443", "off", false,
            "адаптер", "runtime: stopped", TgwsVerification.NotChecked);
        Assert.Contains("Telegram не проверен", card.TelegramStatus);
        Assert.Contains("контрольное действие", card.TelegramStatus);
    }

    [Fact]
    public void Verification_UserConfirmed_ShowsConfirmed()
    {
        var card = new TgwsCard("tg-ws-proxy", "127.0.0.1", "1443", "off", true,
            "адаптер", "runtime: running", TgwsVerification.UserConfirmed);
        Assert.Contains("подтверждён пользователем", card.TelegramStatus);
        // Открытый порт — только слушатель, не доказательство.
        Assert.Contains("не доказательство", card.PortStatus);
    }

    [Fact]
    public void LinkGuard_RevealedOnce_NotInToString_HiddenAfterReset()
    {
        var guard = new TgwsLinkGuard();
        var link = "tg://proxy?server=127.0.0.1&port=1443&secret=0123456789abcdef0123456789abcdef";

        var first = guard.RevealOnce(link);
        Assert.Equal(link, first);
        // Повторная выдача — без раскрытия (ссылка показывается один раз).
        Assert.Null(guard.RevealOnce(link));
        // ToString не содержит ссылку/секрет.
        Assert.DoesNotContain("tg://", guard.ToString());
        Assert.DoesNotContain("secret", guard.ToString());
        // После сброса (остановка модуля) — снова скрыта.
        guard.Reset();
        Assert.Null(guard.LinkForDisplay);
        Assert.False(guard.IsRevealed);
    }

    [Fact]
    public void LinkGuard_LinkNotInHistoryLikeOutputs()
    {
        var guard = new TgwsLinkGuard();
        guard.RevealOnce("tg://proxy?server=127.0.0.1&port=1443&secret=deadbeef");
        // Ни один текстовый вывод guard не содержит секрет.
        var allText = guard.ToString() + (guard.LinkForDisplay ?? string.Empty);
        Assert.Contains("deadbeef", guard.LinkForDisplay!); // только в явном отображении
        Assert.DoesNotContain("deadbeef", guard.ToString());
    }

    [Fact]
    public void Notes_ExplainMtProtoAndPort()
    {
        var card = new TgwsCard("tg-ws-proxy", "127.0.0.1", "1443", "off", false,
            "адаптер", "runtime: stopped", TgwsVerification.NotChecked);
        Assert.Contains("MTProto", card.Notes);
        Assert.Contains("HTTP", card.Notes);
        Assert.Contains("НЕ доказательство", card.Notes);
    }
}