using System.Text.Json.Nodes;
using BypassTray.Application.Testing;
using BypassTray.Diagnostics.Masking;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// T17 — экспорт с контрольными секретами: отчёт прогона (report.md/report.json)
/// не содержит ни одной подстроки контрольных секретов; маркеры и псевдонимы присутствуют;
/// псевдонимы согласованы между md и json; вложенные ошибки маскируются рекурсивно.
/// </summary>
public class RunReportTests
{
    // Контрольные секреты (синтетические, намеренно «узнаваемые»).
    private const string Token32 = "aB3dEfGhIjKlMnOpQrStUvWxYz012345";
    private const string Password = "Sup3rSecretPass!";
    private const string TgLink = "tg://join?invite=aB3dEfGhIjKlMnOp";
    private const string UserPath = @"C:\Users\Egor Egorov\private\settings";
    private const string Domain = "example.com";
    private const string Ip = "198.51.100.7";

    private static RunReportModel SyntheticModel() =>
        new(
            DateTimeOffset.UtcNow,
            "1.0.0",
            "dev",
            "Microsoft Windows 11",
            [
                new ScenarioReportEntry(
                    "T17", $"Экспорт с секретами: токен {Token32}, пароль password={Password}",
                    TestMode.AutoNoNetwork, TestRunStatus.Passed, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(1),
                    $"Ожидаемое: ссылка {TgLink} на хост {Domain} ({Ip})",
                    $"Фактическое: путь {UserPath}, счётчик 42",
                    null,
                    new Dictionary<string, string> { ["session_state"] = "stopped", ["token"] = Token32 },
                    new Dictionary<string, string> { ["session_state"] = "running", ["ip"] = Ip },
                    $"unit-тест {TgLink}",
                    "очистка ok",
                    null),
            ]);

    [Fact]
    public void Report_ContainsNoSecretSubstring_MarkersAndPseudonymsPresent()
    {
        var masker = new SecretMasker.Document();
        var model = SyntheticModel();
        var json = RunReportWriter.ToJson(model, masker);
        var md = RunReportWriter.ToMarkdown(model, masker);

        foreach (var secret in new[] { Token32, Password, TgLink, "Egor Egorov", Domain, Ip })
        {
            Assert.DoesNotContain(secret, json);
            Assert.DoesNotContain(secret, md);
        }
        Assert.DoesNotContain("Egor", json);
        Assert.DoesNotContain("Egor", md);

        // Маркеры (разрешённый список) сохранены.
        Assert.Contains("session_state", json);
        Assert.Contains("session_state", md);
        Assert.Contains("stopped", json);

        // Псевдонимы присутствуют и согласованы между md и json (один Document).
        Assert.Contains("[секрет-", json);
        Assert.Contains("[путь-", md);
        Assert.Contains("[домен-", md);
        Assert.Contains("[ip-", md);
        Assert.Contains("[url-", md);
        var domainPseudonym = ExtractFirst(md, "[домен-");
        Assert.NotNull(domainPseudonym);
        Assert.Contains(domainPseudonym!, json);
    }

    [Fact]
    public void NestedError_RecursivelyMasked_DetailReasonCause()
    {
        var masker = new SecretMasker.Document();
        var error = JsonNode.Parse($$"""
        {
          "code": -32010,
          "message": "проверка не пройдена",
          "data": {
            "kind": "VERIFY_FAILED",
            "detail": { "reason_code": "bad_signature", "reason": "подпись token={{Token32}} неверна" },
            "cause": "ссылка {{TgLink}} отклонена"
          }
        }
        """)!;

        var sanitized = RunReportWriter.Sanitize(error, masker);
        var text = sanitized!.ToJsonString();

        Assert.DoesNotContain(Token32, text);
        Assert.DoesNotContain(TgLink, text);
        Assert.Contains("bad_signature", text); // разрешённый маркер (код ошибки) сохранён
        Assert.Contains("VERIFY_FAILED", text);
    }

    [Fact]
    public void SafeMarkers_OnlyAllowedFields()
    {
        var markers = SafeMarkers.FromJsonCounts(
            nodes: JsonNode.Parse("""["a", "b"]"""),
            rules: JsonNode.Parse("""{"p1": {"rules": [{"path": "vpn"}, {"path": "direct"}]}}"""),
            modules: JsonNode.Parse("""[{"id": "m1"}]"""));

        Assert.Equal("2", markers["nodes"]);
        Assert.Equal("2", markers["rules"]);
        Assert.Equal("1", markers["modules"]);
        Assert.Equal(3, markers.Count); // только разрешённые поля
    }

    private static string? ExtractFirst(string text, string prefix)
    {
        var start = text.IndexOf(prefix, StringComparison.Ordinal);
        if (start < 0)
            return null;
        var end = text.IndexOf(']', start);
        return end < 0 ? null : text[start..(end + 1)];
    }
}