using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using BypassTray.Diagnostics.Masking;

namespace BypassTray.Application.Graph;

/// <summary>
/// Экспорт обезличенного снимка графа (JSON/Markdown). Все строковые значения проходят
/// через SecretMasker.Document: без токенов, путей с именем пользователя, доменов/URL и IP —
/// стабильные псевдонимы в пределах файла. Вычисленные значения (скорость из счётчиков)
/// помечаются «вычислено».
/// </summary>
public static class SnapshotExporter
{
    public static string ToJson(GraphModel model, IReadOnlyList<TrafficPoint> traffic, SecretMasker.Document masker)
    {
        var payload = new
        {
            instance_id = masker.Mask(model.InstanceId ?? string.Empty),
            built_at = model.BuiltAt.ToString("O"),
            sources = model.Sources.Select(s => masker.Mask(s)).ToList(),
            vertices = model.Vertices.Select(v => new
            {
                id = masker.Mask(v.Id),
                kind = v.Kind.ToString(),
                title = masker.Mask(v.Title),
                subtitle = masker.Mask(v.Subtitle),
                source = masker.Mask(v.Source),
                observed = v.Observed,
                error_code = v.ErrorCode is null ? null : masker.Mask(v.ErrorCode),
                level = v.Level,
            }).ToList(),
            edges = model.Edges.Select(e => new
            {
                from = masker.Mask(e.From),
                to = masker.Mask(e.To),
                style = e.Style.ToString(),
                observed = e.Observed,
            }).ToList(),
            observations = model.Observations.Select(o => new
            {
                name = masker.Mask(o.Name),
                value = masker.Mask(o.Value),
                source = masker.Mask(o.Source),
                age_ms = (long)o.Age.TotalMilliseconds,
            }).ToList(),
            traffic = traffic.Select(t => new
            {
                time = t.Time.ToString("O"),
                rx_rate = Math.Round(t.RxRate, 1),
                tx_rate = Math.Round(t.TxRate, 1),
                flow_count = t.FlowCount,
                computed = t.Computed ? "вычислено" : null,
            }).ToList(),
        };
        // Юникод не экранируется: русские подписи и псевдонимы читаемы в файле.
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        });
    }

    public static string ToMarkdown(GraphModel model, IReadOnlyList<TrafficPoint> traffic, SecretMasker.Document masker)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Снимок графа (обезличенный)");
        sb.AppendLine();
        sb.AppendLine($"- instance_id: `{masker.Mask(model.InstanceId ?? string.Empty)}`");
        sb.AppendLine($"- построен: {model.BuiltAt:O}");
        sb.AppendLine($"- источники: {string.Join(", ", model.Sources.Select(s => masker.Mask(s)))}");
        sb.AppendLine();
        sb.AppendLine("## Вершины");
        sb.AppendLine();
        sb.AppendLine("| id | вид | заголовок | подпись | источник | наблюдаемо | ошибка |");
        sb.AppendLine("|---|---|---|---|---|---|---|");
        foreach (var v in model.Vertices)
            sb.AppendLine($"| `{masker.Mask(v.Id)}` | {v.Kind} | {masker.Mask(v.Title)} | {masker.Mask(v.Subtitle)} | {masker.Mask(v.Source)} | {(v.Observed ? "да" : "нет")} | {(v.ErrorCode is null ? "" : masker.Mask(v.ErrorCode))} |");
        sb.AppendLine();
        sb.AppendLine("## Связи");
        sb.AppendLine();
        sb.AppendLine("| из | в | стиль | наблюдаемо |");
        sb.AppendLine("|---|---|---|---|");
        foreach (var e in model.Edges)
            sb.AppendLine($"| `{masker.Mask(e.From)}` | `{masker.Mask(e.To)}` | {e.Style} | {(e.Observed ? "да" : "нет")} |");
        sb.AppendLine();
        sb.AppendLine("## Наблюдения");
        sb.AppendLine();
        foreach (var o in model.Observations)
            sb.AppendLine($"- {masker.Mask(o.Name)} = {masker.Mask(o.Value)} (источник: {masker.Mask(o.Source)}, давность: {(long)o.Age.TotalMilliseconds} мс)");
        sb.AppendLine();
        sb.AppendLine("## Трафик (вычислено из счётчиков)");
        sb.AppendLine();
        if (traffic.Count == 0)
            sb.AppendLine("Нет данных.");
        else
        {
            sb.AppendLine("| время | rx Б/с | tx Б/с | потоков | пометка |");
            sb.AppendLine("|---|---|---|---|---|");
            foreach (var t in traffic)
                sb.AppendLine($"| {t.Time:O} | {Math.Round(t.RxRate, 1)} | {Math.Round(t.TxRate, 1)} | {t.FlowCount} | {(t.Computed ? "вычислено" : "")} |");
        }
        return sb.ToString();
    }
}