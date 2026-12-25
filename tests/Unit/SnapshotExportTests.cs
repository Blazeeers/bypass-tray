using System.Text.Json.Nodes;
using BypassTray.Application.Graph;
using BypassTray.Diagnostics.Masking;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Экспорт обезличенного снимка: контрольные секреты (токен, путь с именем пользователя,
/// домен, IP) не должны утекать в файл; псевдонимы стабильны в пределах документа.
/// </summary>
public class SnapshotExportTests
{
    private const string ControlToken = "token=SUPERSECRETVALUE1234567890abcdef";
    private const string ControlPath = @"C:\Users\Egor Egorov\private\config.json";
    private const string ControlDomain = "private-example.org";
    private const string ControlIp = "192.168.42.7";

    private static GraphModel ModelWithSecrets() =>
        GraphBuilder.Build(
            "inst-1",
            [new FlowInfo("f1", ControlDomain, 443, "tcp", "direct", 10, 20, 0, 0, false, 100, 0, 0, true)],
            null,
            new JsonObject
            {
                ["effective_mode"] = ControlIp,
                ["budget_bytes"] = 1024,
                ["reason"] = ControlToken + " " + ControlPath,
            },
            null,
            null,
            null,
            DateTimeOffset.UtcNow);

    [Fact]
    public void ExportJson_NoSecretsLeak()
    {
        var model = ModelWithSecrets();
        var masker = new SecretMasker.Document();
        var json = SnapshotExporter.ToJson(model, [new TrafficPoint(DateTimeOffset.UtcNow, 10, 20, 1, true)], masker);

        Assert.DoesNotContain("SUPERSECRETVALUE", json);
        Assert.DoesNotContain("Egor Egorov", json);
        Assert.DoesNotContain(ControlDomain, json);
        Assert.DoesNotContain(ControlIp, json);
        // Псевдонимы на месте.
        Assert.Contains("[секрет-", json);
        Assert.Contains("[путь-", json);
        Assert.Contains("[домен-", json);
        Assert.Contains("[ip-", json);
    }

    [Fact]
    public void ExportMarkdown_NoSecretsLeak()
    {
        var model = ModelWithSecrets();
        var masker = new SecretMasker.Document();
        var md = SnapshotExporter.ToMarkdown(model, [new TrafficPoint(DateTimeOffset.UtcNow, 10, 20, 1, true)], masker);

        Assert.DoesNotContain("SUPERSECRETVALUE", md);
        Assert.DoesNotContain("Egor Egorov", md);
        Assert.DoesNotContain(ControlDomain, md);
        Assert.DoesNotContain(ControlIp, md);
        Assert.Contains("вычислено", md); // помеченный вычисленный ряд
    }

    [Fact]
    public void Masker_StablePseudonymsWithinDocument()
    {
        var masker = new SecretMasker.Document();
        var first = masker.Mask(ControlDomain);
        Assert.Equal("[домен-1]", first);
        // Тот же исходник в том же документе — тот же псевдоним.
        Assert.Contains("[домен-1]", masker.Mask(ControlIp + " " + ControlDomain));
        Assert.DoesNotContain(ControlDomain, first);
    }

    [Fact]
    public void Masker_DocumentsAreIndependent()
    {
        var a = new SecretMasker.Document();
        var b = new SecretMasker.Document();
        // Каждый документ нумерует псевдонимы сам; связи между документами нет.
        Assert.Equal("[домен-1]", a.Mask(ControlDomain));
        Assert.Equal("[домен-1]", b.Mask(ControlDomain));
        Assert.Equal("[ip-1]", a.Mask(ControlIp)); // первый ip в документе a
    }

    [Fact]
    public void ExportTraffic_MarkedComputed()
    {
        var model = GraphBuilder.Build("inst-1", [], null, null, null, null, null, DateTimeOffset.UtcNow);
        var masker = new SecretMasker.Document();
        var json = SnapshotExporter.ToJson(model,
            [new TrafficPoint(DateTimeOffset.UtcNow, 5, 6, 1, true), new TrafficPoint(DateTimeOffset.UtcNow, 0, 0, 0, false)],
            masker);
        Assert.Contains("вычислено", json);
    }
}