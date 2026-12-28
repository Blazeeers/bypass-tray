using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>Важность замечания валидатора правила.</summary>
public enum RoutingIssueSeverity
{
    Error,
    Warning,
}

/// <summary>Замечание валидации правила профиля.</summary>
public sealed record RoutingRuleIssue(RoutingIssueSeverity Severity, string Text);

/// <summary>
/// Правило пользовательского профиля маршрутизации (схема ядра:
/// internal/domain/routing/profiles.go ProfileRule). Полей сверх схемы нет:
/// service, domains, path, process, game_port, server.
/// </summary>
public sealed record RoutingRule(
    string? Service,
    IReadOnlyList<string> Domains,
    string Path,
    string? Process,
    int? GamePort,
    string? Server)
{
    /// <summary>Ключи схемы ядра (ProfileRule). Всё остальное в исходном JSON — неизвестное клиенту.</summary>
    private static readonly string[] KnownKeys = ["service", "domains", "path", "process", "game_port", "server"];

    /// <summary>Исходный JSON правила: неизвестные поля сохраняются при записи (ToJson).</summary>
    public JsonObject? Raw { get; init; }

    /// <summary>
    /// Ложь — в правиле есть ключ схемы неожиданного типа (например path числом):
    /// запись без потери исходных данных невозможна, форма открывается только на чтение.
    /// </summary>
    public bool Lossless { get; init; } = true;

    public static RoutingRule Empty { get; } = new(null, [], "vpn", null, null, null);

    public static RoutingRule FromJson(JsonObject rule) => new(
        JsonNodeHelpers.GetString(rule["service"]),
        (rule["domains"] as JsonArray)?.OfType<JsonValue>()
            .Select(d => d.TryGetValue(out string? s) ? s : string.Empty)
            .Where(s => s.Length > 0).ToList() ?? [],
        JsonNodeHelpers.GetString(rule["path"]) ?? string.Empty,
        JsonNodeHelpers.GetString(rule["process"]),
        JsonNodeHelpers.TryGetInt32(rule["game_port"], out var gp) ? gp : null,
        JsonNodeHelpers.GetString(rule["server"]))
    {
        Raw = rule,
        Lossless = IsLossless(rule),
    };

    /// <summary>Все ли ключи схемы имеют ожидаемый тип (иначе запись изменила бы их тип/значение).</summary>
    public static bool IsLossless(JsonObject rule)
    {
        foreach (var key in KnownKeys)
        {
            if (!rule.TryGetPropertyValue(key, out var node) || node is null)
                continue;
            var ok = key switch
            {
                "domains" => node is JsonArray arr && arr.All(d => d is null || (d is JsonValue dv && dv.TryGetValue(out string? _))),
                "game_port" => node is JsonValue gv && (gv.TryGetValue(out int _) || gv.TryGetValue(out long _)),
                _ => node is JsonValue sv && sv.TryGetValue(out string? _),
            };
            if (!ok)
                return false;
        }
        return true;
    }

    public JsonObject ToJson()
    {
        // Неизвестные поля исходного JSON сохраняются: ключи схемы перезаписываются, остальное остаётся.
        var json = Raw?.DeepClone() as JsonObject ?? new JsonObject();
        foreach (var key in KnownKeys)
            json.Remove(key);
        if (!string.IsNullOrEmpty(Service)) json["service"] = Service;
        if (Domains.Count > 0) json["domains"] = new JsonArray([.. Domains.Select(d => (JsonNode)d)]);
        json["path"] = Path;
        if (!string.IsNullOrEmpty(Process)) json["process"] = Process;
        if (GamePort is { } port) json["game_port"] = port;
        if (!string.IsNullOrEmpty(Server)) json["server"] = Server;
        return json;
    }

    /// <summary>Человекочитаемое описание правила (для списка и диффа).</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(Service)) parts.Add($"service={Service}");
        if (Domains.Count > 0) parts.Add($"domains=[{string.Join(", ", Domains)}]");
        if (!string.IsNullOrEmpty(Process)) parts.Add($"process={Process}");
        if (GamePort is { } port) parts.Add($"game_port={port}");
        if (!string.IsNullOrEmpty(Server)) parts.Add($"server={Server}");
        parts.Add($"path={Path}");
        return string.Join(" ", parts);
    }

    /// <summary>Матчер правила для поиска конфликтов (домены/процесс/порт).</summary>
    public string MatcherKey()
    {
        if (Domains.Count > 0) return "domains:" + string.Join(",", Domains.OrderBy(d => d));
        if (!string.IsNullOrEmpty(Process)) return "process:" + Process.ToLowerInvariant();
        if (GamePort is { } port) return "port:" + port;
        return "service:" + (Service ?? string.Empty);
    }
}

/// <summary>Профиль маршрутизации: стабильный id (латиница/цифры) + отображаемое имя + правила.</summary>
public sealed record RoutingProfileEntry(string Id, string Name, IReadOnlyList<RoutingRule> Rules)
{
    /// <summary>Исходный JSON профиля: ключи сверх name/rules сохраняются при записи.</summary>
    public JsonObject? Raw { get; init; }

    /// <summary>Ложь — правила/имя имеют неожиданный тип: запись без потери данных невозможна.</summary>
    public bool Lossless { get; init; } = true;

    /// <summary>Почему профиль нельзя редактировать без потерь (null — можно).</summary>
    public string? LosslessProblem => Lossless
        ? null
        : $"Профиль «{Name}» содержит поля схемы неожиданного типа: запись изменила бы их. "
            + "Правка недоступна — исправьте профиль в настройках ядра.";
}

/// <summary>Данные профилей из settings.get: профили, каталог сервисов, активный, ревизия.</summary>
public sealed record RoutingProfilesData(
    IReadOnlyDictionary<string, RoutingProfileEntry> Profiles,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Catalog,
    string Active,
    long ConfigRev)
{
    public static RoutingProfilesData Empty { get; } =
        new(new Dictionary<string, RoutingProfileEntry>(), new Dictionary<string, IReadOnlyList<string>>(), string.Empty, 0);

    public static RoutingProfilesData FromSettings(JsonNode? settingsResult)
    {
        var settings = settingsResult?["settings"] as JsonObject;
        var configRev = JsonNodeHelpers.TryGetInt64(settingsResult?["config_rev"], out var rev) ? rev : 0;

        var profiles = new Dictionary<string, RoutingProfileEntry>();
        if (settings?["routing_profiles"] is JsonObject profilesObj)
        {
            foreach (var (id, raw) in profilesObj)
            {
                if (raw is not JsonObject profileObj) continue;
                var name = JsonNodeHelpers.GetString(profileObj["name"]) ?? id;
                var rules = (profileObj["rules"] as JsonArray)?.OfType<JsonObject>()
                    .Select(RoutingRule.FromJson).ToList() ?? [];
                profiles[id] = new RoutingProfileEntry(id, name, rules)
                {
                    Raw = profileObj,
                    Lossless = IsLosslessProfile(profileObj),
                };
            }
        }

        var catalog = new Dictionary<string, IReadOnlyList<string>>();
        if (settings?["routing_catalog"] is JsonObject catalogObj)
        {
            foreach (var (id, raw) in catalogObj)
            {
                var domains = (raw as JsonArray)?.OfType<JsonValue>()
                    .Select(d => d.TryGetValue(out string? s) ? s : string.Empty)
                    .Where(s => s.Length > 0).ToList() ?? [];
                catalog[id] = domains;
            }
        }

        var active = JsonNodeHelpers.GetString(settings?["routing_active"]) ?? string.Empty;
        return new RoutingProfilesData(profiles, catalog, active, configRev);
    }

    /// <summary>Имя — строка (или отсутствует), rules — массив объектов (или отсутствует).</summary>
    private static bool IsLosslessProfile(JsonObject profileObj)
    {
        if (profileObj.TryGetPropertyValue("name", out var nameNode) && nameNode is not null)
        {
            if (nameNode is not JsonValue nameValue || !nameValue.TryGetValue(out string? _))
                return false;
        }
        if (profileObj["rules"] is not { } rulesNode || rulesNode is null)
            return true;
        return rulesNode is JsonArray rules
            && rules.All(r => r is JsonObject ruleObj && RoutingRule.IsLossless(ruleObj));
    }
}

/// <summary>
/// Валидация правил профиля на стороне клиента (зеркало ядра profiles.go ResolveProfiles):
/// пустое правило, неизвестный сервис, формат доменов, диапазоны портов, server только для
/// vpn и только существующий узел, конфликты одинакового матчера с разным path.
/// Приоритет правил не выдумывается: порядок определяет ядро (docs/routing-profiles.md).
/// </summary>
public static class RoutingRuleValidator
{
    public static readonly string[] Paths = ["vpn", "direct", "block", "zapret", "tgws", "auto"];

    /// <summary>Встроенные группы каталога сервисов (internal/domain/routing catalog).</summary>
    public static readonly string[] BuiltinServices = ["youtube", "discord", "telegram", "proxy", "audit", "demo_media"];

    public static bool IsValidProfileId(string id) =>
        id.Length is > 0 and <= 64
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
        && char.IsAsciiLetterOrDigit(id[0]);

    public static IReadOnlyList<RoutingRuleIssue> ValidateRule(
        RoutingRule rule, RoutingProfilesData data, IReadOnlyList<JsonObject> nodes, bool reachabilityActive)
    {
        var issues = new List<RoutingRuleIssue>();

        if (string.IsNullOrEmpty(rule.Path) || !Paths.Contains(rule.Path))
            issues.Add(new(RoutingIssueSeverity.Error,
                $"Недопустимый path «{rule.Path}»: допустимы vpn, direct, block, zapret, tgws, auto."));

        var hasDomains = rule.Domains.Count > 0;
        var hasProcess = !string.IsNullOrWhiteSpace(rule.Process);
        var hasGamePort = rule.GamePort is { } gp && gp > 0;
        var hasService = !string.IsNullOrWhiteSpace(rule.Service);
        if (!hasDomains && !hasProcess && !hasGamePort && !hasService)
            issues.Add(new(RoutingIssueSeverity.Error,
                "Пустое правило: нужен хотя бы один селектор — service, domains, process или game_port."));

        if (hasService && !string.IsNullOrWhiteSpace(rule.Service))
        {
            var service = rule.Service!;
            if (!IsValidProfileId(service))
                issues.Add(new(RoutingIssueSeverity.Error, $"Недопустимый идентификатор сервиса «{service}»."));
            else if (!data.Catalog.ContainsKey(service) && !BuiltinServices.Contains(service))
                issues.Add(new(RoutingIssueSeverity.Error,
                    $"Неизвестный сервис «{service}»: нет в routing_catalog и среди встроенных "
                    + $"({string.Join(", ", BuiltinServices)}). Добавьте сервис в routing_catalog."));
        }

        foreach (var domain in rule.Domains)
        {
            if (!IsValidTarget(domain))
                issues.Add(new(RoutingIssueSeverity.Error,
                    $"Недопустимый домен/адрес «{domain}»: без схемы и пути, имя с точкой, IP или CIDR; "
                    + "IP/CIDR в правиле профиля допустимы (ядро принимает и их)."));
        }

        if (rule.GamePort is { } port)
        {
            if (port < 1 || port > 65535)
                issues.Add(new(RoutingIssueSeverity.Error, $"game_port={port} вне 1..65535."));
            else if (port < 1024)
                issues.Add(new(RoutingIssueSeverity.Error,
                    $"game_port={port}: ядро принимает игровые порты только 1024..65535 "
                    + "(порты ниже 1024 и занятые служебные порты отклоняются)."));
        }

        if (!string.IsNullOrEmpty(rule.Server))
        {
            if (rule.Path != "vpn")
                issues.Add(new(RoutingIssueSeverity.Error,
                    "server допустим только для path=vpn (закрепление за туннелем)."));
            else
            {
                var node = FindNode(nodes, rule.Server!);
                if (node is null)
                    issues.Add(new(RoutingIssueSeverity.Error,
                        $"Узел «{rule.Server}» не найден в каталоге узлов (connection.nodes): "
                        + "исчезнувший или неизвестный узел нельзя использовать в правиле. "
                        + "Проверьте nodes.json ядра (экран «Узлы VPN»)."));
                else
                {
                    var engine = JsonNodeHelpers.GetString(node["engine"]);
                    issues.Add(new(RoutingIssueSeverity.Warning,
                        $"Узел «{rule.Server}» найден (движок: {engine ?? "не указан"}); "
                        + "ядро сверяет движок при компиляции правил."));
                }
            }
        }

        if ((rule.Path == "auto" || rule.Path == "zapret") && !hasDomains && !hasProcess && !hasGamePort)
            issues.Add(new(RoutingIssueSeverity.Error,
                $"path={rule.Path} требует цели: домены, процесс или игровой порт."));
        if (rule.Path == "auto" && !hasDomains && (hasProcess || hasGamePort) && !reachabilityActive)
            issues.Add(new(RoutingIssueSeverity.Warning,
                "auto с процессом/портом ядро примет только при включённой адаптивной маршрутизации "
                + "(reachability.mode ≠ off); иначе нужен домен."));

        if (rule.Path == "tgws")
        {
            if (hasProcess || hasGamePort)
                issues.Add(new(RoutingIssueSeverity.Error,
                    "path=tgws не сочетается с process/game_port (только сервис из каталога с tgws)."));
            if (!hasService)
                issues.Add(new(RoutingIssueSeverity.Error,
                    "path=tgws требует сервис из каталога (группа с механизмом tgws)."));
        }

        return issues;
    }

    /// <summary>Конфликты правил внутри профиля: одинаковый матчер.</summary>
    public static IReadOnlyList<RoutingRuleIssue> ValidateProfileConflicts(RoutingProfileEntry profile)
    {
        var issues = new List<RoutingRuleIssue>();
        var groups = profile.Rules.GroupBy(r => r.MatcherKey()).Where(g => g.Count() > 1);
        foreach (var group in groups)
        {
            var paths = group.Select(r => r.Path).Distinct().ToList();
            if (paths.Count > 1)
                issues.Add(new(RoutingIssueSeverity.Error,
                    $"Конфликт правил с одинаковым матчером ({group.Key}) и разным path: "
                    + $"{string.Join(" / ", paths)}. Ядро не разрешает конфликт молча — "
                    + "оставьте одно правило или разные цели."));
            else
                issues.Add(new(RoutingIssueSeverity.Error,
                    $"Дубликат цели ({group.Key}) в профиле: ядро отклонит повторный target/процесс/порт."));
        }
        return issues;
    }

    public static JsonObject? FindNode(IReadOnlyList<JsonObject> nodes, string server) =>
        nodes.FirstOrDefault(n =>
            JsonNodeHelpers.GetString(n["name"]) == server || JsonNodeHelpers.GetString(n["id"]) == server);

    private static bool IsValidTarget(string value)
    {
        if (value.Length == 0 || value.Length > 253 || value.Any(char.IsWhiteSpace) || value.Any(char.IsControl))
            return false;
        if (value.Contains("://"))
            return false; // схема не поддерживается
        if (value.Contains('/'))
            return IsCidr(value); // путь не поддерживается; CIDR — да
        if (value.Contains(':'))
            return true; // IPv6-литерал
        if (value.All(c => char.IsAsciiDigit(c) || c is '.'))
            return value.Count(c => c == '.') == 3; // IPv4-литерал
        if (!value.Contains('.'))
            return false;
        if (!value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            return false;
        foreach (var part in value.Split('.'))
        {
            if (part.Length is 0 or > 63 || part[0] == '-' || part[^1] == '-')
                return false;
        }
        return true;
    }

    private static bool IsCidr(string value)
    {
        var slash = value.IndexOf('/');
        if (slash <= 0 || slash == value.Length - 1) return false;
        var prefix = value[(slash + 1)..];
        return prefix.All(char.IsAsciiDigit) && int.TryParse(prefix, out var bits) && bits is >= 0 and <= 128;
    }
}

/// <summary>Итог записи настроек профиля (с проверкой после записи).</summary>
public sealed record RoutingWriteOutcome(
    bool Success,
    string Message,
    string? VerifyText = null,
    bool Pending = false,
    bool Stale = false,
    bool Conflict = false)
{
    public static RoutingWriteOutcome Fail(string message) => new(false, message);

    /// <summary>Конфликт с базой черновика: профиль изменён другим клиентом, запись не отправлена.</summary>
    public static RoutingWriteOutcome ConflictResult(string message) => new(false, message, Conflict: true);
}

/// <summary>
/// Структурное сравнение правил (P1-2): канонический JSON правила — ключи объектов отсортированы
/// (их порядок не значим), порядок массива и дубликаты значимы, неизвестные поля (в т.ч. вложенные)
/// входят в сравнение: их изменение или удаление — конфликт; пробелы и форматирование JSON
/// не значимы (узлы прочитаны парсером). Машинное сравнение отделено от текста для показа.
/// </summary>
public static class RuleStructure
{
    /// <summary>Канонический ключ правила: исходный JSON (с неизвестными полями), без Raw — результат ToJson.</summary>
    public static string StructuralKey(RoutingRule rule) =>
        CanonicalJson(rule.Raw ?? rule.ToJson());

    public static IReadOnlyList<string> StructuralKeys(IReadOnlyList<RoutingRule> rules) =>
        [.. rules.Select(StructuralKey)];

    /// <summary>Машинное сравнение: равны ли списки правил структурно (порядок и дубликаты значимы).</summary>
    public static bool RulesEqual(IReadOnlyList<RoutingRule> baseline, IReadOnlyList<RoutingRule> current) =>
        StructuralKeys(baseline).SequenceEqual(StructuralKeys(current));

    /// <summary>Текст различий (для показа пользователю): порядок и дубликаты значимы.</summary>
    public static IReadOnlyList<string> DiffText(IReadOnlyList<RoutingRule> baseline, IReadOnlyList<RoutingRule> current)
    {
        var baselineKeys = StructuralKeys(baseline);
        var currentKeys = StructuralKeys(current);
        var shared = Math.Min(baselineKeys.Count, currentKeys.Count);
        var lines = new List<string>();
        for (var i = 0; i < shared; i++)
        {
            if (baselineKeys[i] == currentKeys[i]) continue;
            var before = baseline[i].Describe();
            var after = current[i].Describe();
            lines.Add(before == after
                ? $"правило {i + 1}: изменены поля, неизвестные клиенту"
                : $"правило {i + 1}: «{before}» → «{after}»");
        }
        for (var i = shared; i < currentKeys.Count; i++)
            lines.Add($"добавлено правило {i + 1}: {current[i].Describe()}");
        for (var i = shared; i < baselineKeys.Count; i++)
            lines.Add($"удалено правило {i + 1}: {baseline[i].Describe()}");
        return lines;
    }

    private static string CanonicalJson(JsonNode node) => node switch
    {
        JsonObject obj => "{" + string.Join(",", obj
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => CanonicalText(kv.Key) + ":" + CanonicalJson(kv.Value!))) + "}",
        JsonArray arr => "[" + string.Join(",", arr.Select(v => CanonicalJson(v!))) + "]",
        JsonValue val => CanonicalValue(val),
        _ => "null",
    };

    private static string CanonicalValue(JsonValue value)
    {
        if (value.TryGetValue(out string? s)) return CanonicalText(s);
        if (value.TryGetValue(out bool b)) return b ? "true" : "false";
        if (value.TryGetValue(out long l)) return l.ToString(CultureInfo.InvariantCulture);
        if (value.TryGetValue(out double d)) return d.ToString("R", CultureInfo.InvariantCulture);
        return CanonicalText(value.ToString() ?? string.Empty);
    }

    private static string CanonicalText(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}

/// <summary>
/// База черновика правил: профиль и его правила ядра на момент открытия черновика.
/// Сравнение структурное (RuleStructure): порядок массива, дубликаты и неизвестные поля значимы.
/// Черновик, открытый до чужой правки, не затирает её молча.
/// </summary>
public sealed record RuleDraftBaseline
{
    public string ProfileId { get; }

    public IReadOnlyList<RoutingRule> Rules { get; }

    // Независимая глубокая копия Raw: правки модели черновика не меняют базу сравнения (P1-2).
    public RuleDraftBaseline(string profileId, IReadOnlyList<RoutingRule> rules)
    {
        ProfileId = profileId;
        Rules = [.. rules.Select(r => r with { Raw = r.Raw?.DeepClone() as JsonObject })];
    }

    /// <summary>Описания правил базы (текст конфликта, не машинное сравнение).</summary>
    public IReadOnlyList<string> Descriptions => [.. Rules.Select(r => r.Describe())];
}

/// <summary>
/// Редактор пользовательских профилей маршрутизации: CRUD через settings.patch
/// (только routing_profiles/routing_active), предпросмотр «было → станет»,
/// запись на СВЕЖУЮ копию settings.get (перечитать перед patch, сохранить
/// неизвестные поля), STALE_REVISION → черновик и повтор поверх свежих данных.
/// Состояние после перезапуска клиента читается из ядра — своих копий нет.
/// </summary>
public sealed class RoutingProfilesEditor
{
    private readonly ICoreGateway _gateway;
    private Func<RoutingProfilesData, JsonObject>? _draftBuilder;
    private string? _draftDescription;
    private RuleDraftBaseline? _draftBaseline;

    public RoutingProfilesEditor(ICoreGateway gateway) => _gateway = gateway;

    /// <summary>Черновик после STALE_REVISION: повторное применение поверх свежих данных.</summary>
    public bool HasDraft => _draftBuilder is not null;

    public string? DraftDescription => _draftDescription;

    /// <summary>База черновика после STALE_REVISION (null — запись шла без базы, например CRUD-патч).</summary>
    public RuleDraftBaseline? DraftBaseline => _draftBaseline;

    /// <summary>Чтение профилей из settings.get (свежая копия).</summary>
    public async Task<RoutingProfilesData> LoadAsync(CancellationToken cancellationToken)
    {
        var result = await _gateway.InvokeAsync("settings.get", null, cancellationToken).ConfigureAwait(false);
        return RoutingProfilesData.FromSettings(result);
    }

    /// <summary>
    /// Запись: перечитать settings.get непосредственно перед patch, наложить изменение
    /// на свежую копию, отправить settings.patch {operation_id, expected_config_rev, patch}.
    /// Baseline — база черновика правил: профиль, изменённый другим клиентом относительно неё,
    /// блокирует запись (патч не отправляется), правки соседних профилей объединяются.
    /// STALE_REVISION → сохранить черновик (функцию изменения), не перетирая чужие правки.
    /// После записи — проверка settings.get и routing.state.
    /// </summary>
    public async Task<RoutingWriteOutcome> WriteAsync(
        Func<RoutingProfilesData, JsonObject> buildPatch, string description, CancellationToken cancellationToken,
        RuleDraftBaseline? baseline = null)
    {
        if (!_gateway.IsConnected)
            return RoutingWriteOutcome.Fail("Ядро не подключено.");

        RoutingProfilesData fresh;
        try
        {
            fresh = await LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (CoreCallException ex)
        {
            return RoutingWriteOutcome.Fail("Не удалось прочитать настройки: " + ex.Error.Message);
        }

        // Конфликт с базой черновика: чужая правка сделана ДО свежего чтения — STALE_REVISION её не ловит.
        if (baseline is not null && CheckRuleConflict(fresh, baseline) is { } conflict)
            return RoutingWriteOutcome.ConflictResult(conflict);

        // settings.patch: {operation_id, expected_config_rev, patch: {...}} —
        // изменения вкладываются в поле patch (ядро требует его явно).
        var parameters = new JsonObject
        {
            ["operation_id"] = OperationIds.New(),
            ["expected_config_rev"] = fresh.ConfigRev,
            ["patch"] = buildPatch(fresh),
        };

        try
        {
            await _gateway.InvokeAsync("settings.patch", parameters, cancellationToken).ConfigureAwait(false);
        }
        catch (CoreCallException ex) when (ex.Error.Category == CoreErrorCategory.StaleRevision)
        {
            _draftBuilder = buildPatch;
            _draftDescription = description;
            _draftBaseline = baseline;
            return new RoutingWriteOutcome(false,
                "Настройки изменены извне: ревизия устарела. Черновик сохранён — "
                + "примените его повторно поверх свежих данных (кнопка «Повторить»); "
                + "чужие изменения не перетираются.",
                Stale: true);
        }
        catch (CoreCallException ex)
        {
            return RoutingWriteOutcome.Fail("Ядро отклонило запись: " + ex.Error.Message);
        }

        _draftBuilder = null;
        _draftDescription = null;
        _draftBaseline = null;
        return await VerifyAsync(description, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Повторное применение черновика поверх свежих данных (новый operation_id).</summary>
    public async Task<RoutingWriteOutcome> ReapplyDraftAsync(CancellationToken cancellationToken)
    {
        if (_draftBuilder is not { } builder)
            return RoutingWriteOutcome.Fail("Черновик отсутствует.");
        var description = _draftDescription ?? "черновик";
        // База черновика сохраняется вместе с ним: если профиль изменился снаружи до повтора — конфликт.
        return await WriteAsync(builder, description, cancellationToken, _draftBaseline).ConfigureAwait(false);
    }

    /// <summary>
    /// Конфликт черновика с базой: машинное структурное сравнение правил (RuleStructure) —
    /// порядок массива, дубликаты и неизвестные поля значимы. Профиль изменён относительно базы —
    /// текст различий; профиль удалён извне — тоже конфликт (черновик сохраняется, патч не
    /// отправляется, решение за пользователем); null — конфликт не обнаружен (профиль не изменился
    /// либо правки соседних профилей объединяются).
    /// </summary>
    private static string? CheckRuleConflict(RoutingProfilesData fresh, RuleDraftBaseline baseline)
    {
        if (!fresh.Profiles.TryGetValue(baseline.ProfileId, out var profile))
        {
            // Профиль удалён извне: черновик сохраняется в редакторе, запись не отправляется.
            return $"Профиль {baseline.ProfileId} удалён извне после открытия черновика.\n"
                + "Запись остановлена: черновик не отправлен. Перечитайте профиль "
                + "(«Загрузить версию ядра») или решите судьбу черновика — молча не решаем.";
        }
        if (RuleStructure.RulesEqual(baseline.Rules, profile.Rules))
            return null; // профиль не изменился: правки соседних профилей объединяются
        var lines = new List<string>
        {
            $"Профиль {baseline.ProfileId} изменён другим клиентом после открытия черновика:",
        };
        lines.AddRange(RuleStructure.DiffText(baseline.Rules, profile.Rules).Select(d => "Другой клиент — " + d));
        lines.Add("Запись остановлена: черновик не отправлен, чужие изменения не перетираются. "
            + "Выберите: «Загрузить версию ядра» или «Оставить мой черновик».");
        return string.Join("\n", lines);
    }

    /// <summary>
    /// Строки различий описаний правил для текста конфликта (показ пользователю):
    /// порядок и дубликаты значимы — сравнение последовательное, не по множеству.
    /// </summary>
    public static IReadOnlyList<string> RuleDiffLines(IReadOnlyList<string> baseline, IReadOnlyList<string> current)
    {
        var shared = Math.Min(baseline.Count, current.Count);
        var lines = new List<string>();
        for (var i = 0; i < shared; i++)
            if (baseline[i] != current[i])
                lines.Add($"изменено правило {i + 1}: «{baseline[i]}» → «{current[i]}»");
        for (var i = shared; i < current.Count; i++) lines.Add($"добавлено правило {i + 1}: {current[i]}");
        for (var i = shared; i < baseline.Count; i++) lines.Add($"удалено правило {i + 1}: {baseline[i]}");
        return lines;
    }

    /// <summary>Проверка после записи: settings.get (что сохранилось) + routing.state.</summary>
    private async Task<RoutingWriteOutcome> VerifyAsync(string description, CancellationToken cancellationToken)
    {
        var message = new StringBuilder(description + ": записано.");
        string? verify = null;
        bool pending = false;
        try
        {
            var settings = await _gateway.InvokeAsync("settings.get", null, cancellationToken).ConfigureAwait(false);
            var data = RoutingProfilesData.FromSettings(settings);
            message.Append($" Активный профиль: {(data.Active.Length > 0 ? data.Active : "не выбран (стандартная политика)")}.");

            var routing = await _gateway.InvokeAsync("routing.state", null, cancellationToken).ConfigureAwait(false);
            var routingActive = JsonNodeHelpers.GetString(routing?["routing_active"]) ?? "нет данных";
            if (routing?["profile_pending"] is JsonValue pv && pv.TryGetValue(out bool isPending))
                pending = isPending;
            var profileRoutes = FormatMap(routing?["profile_routes"]);
            var gameRoutes = FormatMap(routing?["game_routes"]);
            var effective = FormatMap(routing?["effective"]);
            verify = $"routing_active: {routingActive}; profile_pending: {(pending ? "да" : "нет")}; "
                + $"profile_routes: {profileRoutes}; game_routes: {gameRoutes}; effective: {effective}.";
            if (pending)
                message.Append(" Изменения применятся после перезапуска сеанса/нового подключения; "
                    + "активные соединения не прерываются.");
        }
        catch (CoreCallException ex)
        {
            message.Append(" Проверка состояния не удалась: " + ex.Error.Message);
        }
        return new RoutingWriteOutcome(true, message.ToString(), verify, pending);
    }

    private static string FormatMap(JsonNode? node) =>
        node is JsonObject obj && obj.Count > 0
            ? string.Join(", ", obj.Select(kv => $"{kv.Key}→{kv.Value?.ToString() ?? "?"}"))
            : "пусто";

    // --- построение патчей (все словари передаются полные, чужие записи сохраняются) ---

    private static JsonObject ProfilesPatch(RoutingProfilesData data, IReadOnlyDictionary<string, RoutingProfileEntry> profiles)
    {
        // Запись без потерь невозможна — блокируем с объяснением, а не переписываем чужие поля молча.
        foreach (var profile in profiles.Values)
        {
            if (!profile.Lossless)
                throw new InvalidOperationException(profile.LosslessProblem ?? "Профиль нельзя записать без потери полей.");
        }

        var patch = new JsonObject();
        var profilesJson = new JsonObject();
        foreach (var (id, profile) in profiles)
        {
            // Исходный JSON профиля — основа: неизвестные ключи (сверх name/rules) сохраняются.
            var entry = profile.Raw?.DeepClone() as JsonObject ?? new JsonObject();
            entry["name"] = profile.Name;
            entry["rules"] = new JsonArray([.. profile.Rules.Select(r => (JsonNode)r.ToJson())]);
            profilesJson[id] = entry;
        }
        patch["routing_profiles"] = profilesJson;
        return patch;
    }

    public static RoutingProfileEntry WithRules(RoutingProfileEntry profile, IReadOnlyList<RoutingRule> rules) =>
        profile with { Rules = rules };

    /// <summary>Создать профиль: полный routing_profiles с новым id (id не меняется при переименовании).</summary>
    public static Func<RoutingProfilesData, JsonObject> CreateProfilePatch(string id, string name) =>
        data =>
        {
            // Пакет 4: защита от дубля при повторе — профиль с таким названием уже записан
            // (UI-данные устарели, проверка RunCreateProfile прошла по ним): второй не создаём.
            if (data.Profiles.Values.Any(p =>
                    string.Equals(p.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(
                    $"Профиль с названием «{name}» уже существует — повторное создание заблокировано; "
                    + "выберите существующий профиль.");
            var profiles = new Dictionary<string, RoutingProfileEntry>(data.Profiles) { [id] = new(id, name, []) };
            return ProfilesPatch(data, profiles);
        };

    /// <summary>Переименовать: полный routing_profiles, id остаётся прежним.</summary>
    public static Func<RoutingProfilesData, JsonObject> RenameProfilePatch(string id, string newName) =>
        data =>
        {
            if (!data.Profiles.TryGetValue(id, out var profile))
                throw new InvalidOperationException($"Профиль {id} не найден.");
            var profiles = new Dictionary<string, RoutingProfileEntry>(data.Profiles)
            {
                [id] = profile with { Name = newName },
            };
            return ProfilesPatch(data, profiles);
        };

    /// <summary>Дублировать: полный routing_profiles + копия под новым id.</summary>
    public static Func<RoutingProfilesData, JsonObject> DuplicateProfilePatch(string id, string newId) =>
        data =>
        {
            if (!data.Profiles.TryGetValue(id, out var profile))
                throw new InvalidOperationException($"Профиль {id} не найден.");
            var profiles = new Dictionary<string, RoutingProfileEntry>(data.Profiles)
            {
                [newId] = profile with { Id = newId },
            };
            return ProfilesPatch(data, profiles);
        };

    /// <summary>
    /// Удалить профиль: полный routing_profiles без него; если удаляется активный —
    /// routing_active = replacement (или "" — стандартная политика), чтобы не осталось
    /// ссылки на несуществующий профиль.
    /// </summary>
    public static Func<RoutingProfilesData, JsonObject> DeleteProfilePatch(string id, string? replacement) =>
        data =>
        {
            var profiles = new Dictionary<string, RoutingProfileEntry>(data.Profiles);
            profiles.Remove(id);
            var patch = ProfilesPatch(data, profiles);
            if (data.Active == id)
                patch["routing_active"] = replacement ?? string.Empty;
            return patch;
        };

    /// <summary>Заменить правила профиля: полный routing_profiles.</summary>
    public static Func<RoutingProfilesData, JsonObject> SetRulesPatch(string id, IReadOnlyList<RoutingRule> rules) =>
        data =>
        {
            if (!data.Profiles.TryGetValue(id, out var profile))
                throw new InvalidOperationException($"Профиль {id} не найден.");
            var profiles = new Dictionary<string, RoutingProfileEntry>(data.Profiles)
            {
                [id] = profile with { Rules = rules },
            };
            return ProfilesPatch(data, profiles);
        };

    /// <summary>Переключить активный профиль: в patch ТОЛЬКО routing_active.</summary>
    public static Func<RoutingProfilesData, JsonObject> SwitchActivePatch(string id) =>
        _ => new JsonObject { ["routing_active"] = id };

    /// <summary>Сбросить активный профиль (стандартная политика): routing_active = "".</summary>
    public static Func<RoutingProfilesData, JsonObject> ClearActivePatch() =>
        _ => new JsonObject { ["routing_active"] = string.Empty };

    // --- предпросмотр «было → станет» (не пишет) ---

    public static string BuildPreview(RoutingProfilesData before, JsonObject patch)
    {
        var lines = new List<string>();
        var keys = patch.Select(kv => kv.Key).Where(k => k is "routing_profiles" or "routing_active").ToList();
        lines.Add($"Ключи settings: {string.Join(", ", keys)}.");

        if (patch["routing_active"] is JsonValue activeValue && activeValue.TryGetValue(out string? active))
        {
            lines.Add($"routing_active: «{before.Active}» → «{(active.Length > 0 ? active : "(стандартная политика)")}».");
        }

        if (patch["routing_profiles"] is JsonObject afterObj)
        {
            var after = new Dictionary<string, RoutingProfileEntry>();
            foreach (var (id, raw) in afterObj)
            {
                if (raw is not JsonObject profileObj) continue;
                var name = JsonNodeHelpers.GetString(profileObj["name"]) ?? id;
                var rules = (profileObj["rules"] as JsonArray)?.OfType<JsonObject>()
                    .Select(RoutingRule.FromJson).ToList() ?? [];
                after[id] = new RoutingProfileEntry(id, name, rules);
            }

            foreach (var id in after.Keys.Except(before.Profiles.Keys))
                lines.Add($"Добавлен профиль {id} «{after[id].Name}» ({after[id].Rules.Count} правил).");
            foreach (var id in before.Profiles.Keys.Except(after.Keys))
                lines.Add($"Удалён профиль {id} «{before.Profiles[id].Name}».");
            foreach (var id in before.Profiles.Keys.Intersect(after.Keys))
            {
                var oldProfile = before.Profiles[id];
                var newProfile = after[id];
                if (oldProfile.Name != newProfile.Name)
                    lines.Add($"Профиль {id}: имя «{oldProfile.Name}» → «{newProfile.Name}» (id не меняется).");
                var oldRules = oldProfile.Rules.Select(r => r.Describe()).ToHashSet();
                var newRules = newProfile.Rules.Select(r => r.Describe()).ToHashSet();
                foreach (var rule in newRules.Except(oldRules))
                    lines.Add($"Профиль {id}: правило добавлено: {rule}.");
                foreach (var rule in oldRules.Except(newRules))
                    lines.Add($"Профиль {id}: правило удалено: {rule}.");
            }
        }

        if (lines.Count == 1)
            lines.Add("Изменений не обнаружено.");
        return string.Join("\n", lines);
    }
}