using System.Text.Json;

namespace BypassTray.Application.Testing;

/// <summary>Запись журнала незавершённой проверки (файл test-runs/&lt;run-id&gt;.json).</summary>
public sealed record IncompleteRunRecord(
    string RunId,
    string ScenarioId,
    DateTimeOffset StartedAt,
    IReadOnlyDictionary<string, string> Baseline);

/// <summary>
/// Предложение сверки при следующем старте: различия исходного снимка
/// незавершённого журнала с текущим состоянием. Журнал НИКОГДА не перезаписывает
/// свежие изменения пользователя — только чтение и сравнение.
/// </summary>
public sealed record ReconciliationProposal(
    string RunId,
    string ScenarioId,
    IReadOnlyList<string> Changed,
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Removed,
    string Text);

/// <summary>
/// Журнал незавершённой проверки: при старте испытания пишется файл
/// (по умолчанию %LOCALAPPDATA%\BypassTray\test-runs\&lt;run-id&gt;.json),
/// после успешного восстановления помечается завершённым. При следующем старте
/// приложения найденные незавершённые журналы дают предложение сверки
/// (сравнение с текущим состоянием), а не тихую перезапись.
/// </summary>
public sealed class RunJournalStore
{
    private const string CompletedStatus = "completed";

    private readonly string _root;

    public RunJournalStore(string? directory = null) =>
        _root = directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BypassTray", "test-runs");

    public string Directory => _root;

    /// <summary>Записать журнал незавершённой проверки (перед изменениями).</summary>
    public void Begin(string runId, string scenarioId, IReadOnlyDictionary<string, string> baseline)
    {
        System.IO.Directory.CreateDirectory(_root);
        var payload = new Dictionary<string, object>
        {
            ["run_id"] = runId,
            ["scenario_id"] = scenarioId,
            ["started_at"] = DateTimeOffset.UtcNow.ToString("O"),
            ["status"] = "incomplete",
            ["baseline"] = baseline,
        };
        File.WriteAllText(PathFor(runId), JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Пометить журнал завершённым (после успешного восстановления).</summary>
    public void Complete(string runId)
    {
        var path = PathFor(runId);
        if (!File.Exists(path))
            return;
        var payload = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(path))
            ?? new Dictionary<string, JsonElement>();
        payload["status"] = JsonSerializer.SerializeToElement(CompletedStatus);
        payload["completed_at"] = JsonSerializer.SerializeToElement(DateTimeOffset.UtcNow.ToString("O"));
        File.WriteAllText(path, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Незавершённые журналы (для предложения сверки при старте).</summary>
    public IReadOnlyList<IncompleteRunRecord> FindIncomplete()
    {
        if (!System.IO.Directory.Exists(_root))
            return [];
        var result = new List<IncompleteRunRecord>();
        foreach (var file in System.IO.Directory.GetFiles(_root, "*.json"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var root = doc.RootElement;
                if (root.TryGetProperty("status", out var status) &&
                    status.GetString() == CompletedStatus)
                    continue;
                var baseline = new Dictionary<string, string>();
                if (root.TryGetProperty("baseline", out var baselineNode) &&
                    baselineNode.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in baselineNode.EnumerateObject())
                        baseline[prop.Name] = prop.Value.GetString() ?? string.Empty;
                }
                result.Add(new IncompleteRunRecord(
                    root.TryGetProperty("run_id", out var runId) ? runId.GetString() ?? Path.GetFileNameWithoutExtension(file) : Path.GetFileNameWithoutExtension(file),
                    root.TryGetProperty("scenario_id", out var scenarioId) ? scenarioId.GetString() ?? string.Empty : string.Empty,
                    root.TryGetProperty("started_at", out var startedAt) && DateTimeOffset.TryParse(startedAt.GetString(), out var at) ? at : DateTimeOffset.MinValue,
                    baseline));
            }
            catch (JsonException)
            {
                // Повреждённый журнал не блокирует сверку остальных.
            }
        }
        return result;
    }

    /// <summary>
    /// Предложение сверки: сравнить текущее состояние с исходным снимком журнала
    /// и показать различия. Свежие изменения пользователя не перезаписываются.
    /// </summary>
    public static ReconciliationProposal Propose(
        IncompleteRunRecord record, IReadOnlyDictionary<string, string> current)
    {
        var changed = new List<string>();
        var added = new List<string>();
        var removed = new List<string>();
        foreach (var (key, before) in record.Baseline)
        {
            if (!current.TryGetValue(key, out var after))
                removed.Add(key);
            else if (!string.Equals(before, after, StringComparison.Ordinal))
                changed.Add($"{key}: было «{before}», стало «{after}»");
        }
        foreach (var key in current.Keys)
            if (!record.Baseline.ContainsKey(key))
                added.Add(key);

        var text = $"Найден незавершённый журнал испытания {record.ScenarioId} от {record.StartedAt:O}. "
            + "Предлагается сверка: сравните текущее состояние с исходным снимком; "
            + "свежие изменения не перезаписываются.";
        if (changed.Count > 0) text += $" Изменилось: {string.Join("; ", changed)}.";
        if (added.Count > 0) text += $" Появилось: {string.Join(", ", added)}.";
        if (removed.Count > 0) text += $" Пропало: {string.Join(", ", removed)}.";
        return new ReconciliationProposal(record.RunId, record.ScenarioId, changed, added, removed, text);
    }

    private string PathFor(string runId) => Path.Combine(_root, runId + ".json");
}