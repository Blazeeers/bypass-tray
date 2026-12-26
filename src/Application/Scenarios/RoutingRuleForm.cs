using System.Text;
using System.Text.Json.Nodes;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>Вариант пути в форме правила: значение схемы ядра + подпись + короткое объяснение.</summary>
public sealed record RoutingPathChoice(string Value, string Label, string Explanation)
{
    // ComboBox показывает ToString(): подпись должна быть человеческой, а не именем record.
    public override string ToString() => Label;
}

/// <summary>
/// Доступные пути правила (RoutingRuleValidator.Paths) с человеческими подписями.
/// Состав и порядок берутся из валидатора: отдельного списка путей в UI нет.
/// </summary>
public static class RoutingPathChoices
{
    private static readonly Dictionary<string, RoutingPathChoice> ByValue = new(StringComparer.Ordinal);

    public static IReadOnlyList<RoutingPathChoice> All { get; } =
    [
        new("vpn", "Через VPN", "Трафик идёт через туннель; можно закрепить за узлом (поле «Узел»)."),
        new("direct", "Напрямую", "Без туннеля: как если бы правила не было."),
        new("block", "Блокировать", "Соединение не устанавливается."),
        new("zapret", "Через Zapret", "Обход блокировок DPI; требует цели: домены, процесс или игровой порт."),
        new("tgws", "Через TGWS", "Telegram WebSockets: только сервис из каталога, без процесса и игрового порта."),
        new("auto", "Автоматически", "Ядро выбирает путь по проверкам доступности; требует цели."),
    ];

    static RoutingPathChoices()
    {
        foreach (var choice in All)
            ByValue[choice.Value] = choice;
        if (All.Count != RoutingRuleValidator.Paths.Length
            || !All.Select(c => c.Value).SequenceEqual(RoutingRuleValidator.Paths))
            throw new InvalidOperationException(
                "Список путей формы расходится с RoutingRuleValidator.Paths — подписи устарели.");
    }

    public static RoutingPathChoice? Find(string path) =>
        ByValue.TryGetValue(path, out var choice) ? choice : null;

    public static string Label(string path) => Find(path)?.Label ?? path;
}

/// <summary>
/// Пошаговая форма правила: цель → путь → применимые параметры.
/// Значения и ошибки берутся из RoutingRuleValidator.ValidateRule (второй логики валидации нет);
/// форма только добавляет подписи, примеры и привязку ошибки к полю.
/// </summary>
public sealed class RoutingRuleFormModel
{
    public const string NoTarget = "(нет)";

    private readonly RoutingProfilesData _data;
    private readonly IReadOnlyList<JsonObject> _nodes;
    private readonly bool _reachabilityActive;

    public RoutingRuleFormModel(
        RoutingProfilesData data, IReadOnlyList<JsonObject> nodes, bool reachabilityActive)
    {
        _data = data;
        _nodes = nodes;
        _reachabilityActive = reachabilityActive;
    }

    /// <summary>Цели: каталог сервисов ядра + встроенные группы (не выдуманный список).</summary>
    public IReadOnlyList<string> TargetOptions =>
        [NoTarget, .. _data.Catalog.Keys.Concat(RoutingRuleValidator.BuiltinServices).Distinct().Order(StringComparer.Ordinal)];

    public IReadOnlyList<RoutingPathChoice> PathOptions => RoutingPathChoices.All;

    /// <summary>Поля, применимые к выбранному пути (ограничения — из правил валидатора).</summary>
    public IReadOnlyList<string> ApplicableFields(string path) => ApplicableFieldsFor(path);

    /// <summary>Те же поля без экземпляра модели (блок «Дополнительно» этапа 4А).</summary>
    public static IReadOnlyList<string> ApplicableFieldsFor(string path)
    {
        var fields = new List<string> { "service", "domains" };
        if (path != "tgws")
        {
            fields.Add("process");
            fields.Add("game_port");
        }
        if (path == "vpn")
            fields.Add("server");
        return fields;
    }

    public bool IsFieldApplicable(string path, string field) => ApplicableFields(path).Contains(field);

    /// <summary>Пример ввода для поля (подпись «пример» под полем).</summary>
    public static string Example(string field) => field switch
    {
        "service" => "youtube",
        "domains" => "example.com, cdn.example.com",
        "process" => "game.exe",
        "game_port" => "10830",
        "server" => "имя узла из списка «Узлы VPN»",
        _ => string.Empty,
    };

    /// <summary>Собрать правило из полей формы; нечисловой порт → 0, чтобы показал ошибку валидатора.</summary>
    public RoutingRule BuildRule(
        string? service, string domainsText, string path, string? process, string gamePortText, string? server)
    {
        var domains = domainsText
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int? gamePort = null;
        if (!string.IsNullOrWhiteSpace(gamePortText))
            gamePort = int.TryParse(gamePortText.Trim(), out var gp) ? gp : 0;
        var serviceValue = service is null or NoTarget ? null : service.Trim();
        return new RoutingRule(
            string.IsNullOrEmpty(serviceValue) ? null : serviceValue,
            domains,
            path,
            string.IsNullOrWhiteSpace(process) ? null : process.Trim(),
            gamePort,
            string.IsNullOrWhiteSpace(server) ? null : server.Trim());
    }

    public IReadOnlyList<RoutingRuleIssue> Issues(RoutingRule rule) =>
        RoutingRuleValidator.ValidateRule(rule, _data, _nodes, _reachabilityActive);

    /// <summary>Ошибки валидатора, привязанные к полям формы (первое замечание на поле).</summary>
    public IReadOnlyDictionary<string, string> FieldErrors(RoutingRule rule)
    {
        var map = new Dictionary<string, string>();
        foreach (var issue in Issues(rule))
        {
            if (issue.Severity != RoutingIssueSeverity.Error)
                continue;
            var field = FieldOf(issue.Text);
            if (field is not null && !map.ContainsKey(field))
                map[field] = issue.Text;
        }
        return map;
    }

    private static string? FieldOf(string text)
    {
        if (text.StartsWith("Пустое правило", StringComparison.Ordinal)) return "service";
        if (text.Contains("game_port", StringComparison.Ordinal)) return "game_port";
        if (text.Contains("домен", StringComparison.OrdinalIgnoreCase)) return "domains";
        if (text.Contains("сервис", StringComparison.OrdinalIgnoreCase)) return "service";
        if (text.Contains("процесс", StringComparison.OrdinalIgnoreCase)) return "process";
        if (text.Contains("Узел", StringComparison.Ordinal) || text.Contains("server", StringComparison.Ordinal)) return "server";
        if (text.Contains("path", StringComparison.Ordinal)) return "path";
        return null;
    }

    /// <summary>Почему правило/профиль нельзя править без потерь (null — можно).</summary>
    public string? ReadOnlyReason(RoutingProfileEntry? profile, RoutingRule? rule)
    {
        var profileProblem = profile?.LosslessProblem;
        if (profileProblem is not null)
            return profileProblem;
        if (rule is { Lossless: false })
            return "В правиле есть поле схемы неожиданного типа: запись изменила бы его значение. "
                + "Правка недоступна — исправьте правило в настройках ядра.";
        return null;
    }
}

/// <summary>
/// Резюме правила перед сохранением: только выбранные данные, без приоритетов и без
/// выдуманных названий сервисов. Автоматику профиля и правило показывать отдельно.
/// </summary>
public static class RoutingRuleSummary
{
    /// <summary>Подпись вместо обещания переключения уже открытых потоков.</summary>
    public const string NewConnectionsNote =
        "Изменение действует на новые подключения: уже открытые соединения не переключаются.";

    /// <summary>Разница «Автоматически» в правиле и автоматического выбора профиля.</summary>
    public const string AutoVsProfileHint =
        "«Автоматически» в правиле — ядро выбирает путь по проверкам доступности для этой цели. "
        + "Автоматический выбор профиля — режим автоматики ядра (пресет automatic): он подбирает профиль целиком. "
        + "Это разные настройки.";

    /// <summary>Одно правило по-человечески: «Для youtube использовать VPN».</summary>
    public static string Summarize(RoutingRule rule, RoutingProfilesData data)
    {
        var target = Target(rule, data);
        var path = PathPhrase(rule.Path);
        return target.Length == 0
            ? $"Цель не выбрана: правило «{path}» нельзя сохранить."
            : $"Для {target} использовать {path}.";
    }

    public static IReadOnlyList<string> SummarizeAll(RoutingProfileEntry profile, RoutingProfilesData data) =>
        [.. profile.Rules.Select(r => Summarize(r, data))];

    /// <summary>Цель из выбранных полей: сервис/домены/процесс/порт/узел — как введено, без подстановок.</summary>
    private static string Target(RoutingRule rule, RoutingProfilesData data)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(rule.Service))
            parts.Add(ServiceLabel(rule.Service!, data));
        if (rule.Domains.Count > 0)
            parts.Add("домены " + string.Join(", ", rule.Domains));
        if (!string.IsNullOrEmpty(rule.Process))
            parts.Add("процесс " + rule.Process);
        if (rule.GamePort is { } port)
            parts.Add("игровой порт " + port);
        if (!string.IsNullOrEmpty(rule.Server))
            parts.Add("узел " + rule.Server);
        return string.Join(" + ", parts);
    }

    /// <summary>Название сервиса — как в каталоге/вводе; своего списка имён в UI нет.</summary>
    private static string ServiceLabel(string service, RoutingProfilesData data) =>
        data.Catalog.ContainsKey(service) || RoutingRuleValidator.BuiltinServices.Contains(service)
            ? service
            : service + " (нет в каталоге сервисов)";

    private static string PathPhrase(string path) => path switch
    {
        "vpn" => "VPN",
        "direct" => "напрямую",
        "block" => "блокировать",
        "zapret" => "Zapret",
        "tgws" => "TGWS",
        "auto" => "автоматически",
        _ => path,
    };

    /// <summary>Автоматика профиля — отдельной строкой, не смешиваясь с правилом.</summary>
    public static string ProfileAutomation(JsonNode? settingsResult)
    {
        var settings = settingsResult?["settings"] as JsonObject;
        var auto = settings?["automation"] as JsonObject;
        var preset = JsonNodeHelpers.GetString(auto?["preset"]);
        var defaultPath = JsonNodeHelpers.GetString(auto?["default_path"]);
        return "Автоматика профиля (отдельно от правила): "
            + AutomationModel.PresetLabel(preset)
            + $"; default_path: {defaultPath ?? AutomationModel.NoData}.";
    }
}

/// <summary>
/// Идентификатор нового профиля: из названия (транслит, латиница/цифры, ≤ 64) + суффикс
/// уникальности. Пользователю достаточно названия; проверка — RoutingRuleValidator.IsValidProfileId.
/// </summary>
public static class RoutingProfileIds
{
    private static readonly Dictionary<char, string> Translit = new()
    {
        ['щ'] = "shch", ['ц'] = "ts", ['ч'] = "ch", ['ш'] = "sh", ['ю'] = "yu", ['я'] = "ya",
        ['ё'] = "yo", ['ъ'] = "", ['ы'] = "y", ['ь'] = "", ['э'] = "e", ['а'] = "a", ['б'] = "b",
        ['в'] = "v", ['г'] = "g", ['д'] = "d", ['е'] = "e", ['ж'] = "zh", ['з'] = "z", ['и'] = "i",
        ['й'] = "y", ['к'] = "k", ['л'] = "l", ['м'] = "m", ['н'] = "n", ['о'] = "o", ['п'] = "p",
        ['р'] = "r", ['с'] = "s", ['т'] = "t", ['у'] = "u", ['ф'] = "f", ['х'] = "kh",
    };

    public static string Generate(string name, IEnumerable<string> existing)
    {
        var taken = existing as IReadOnlyCollection<string> ?? [.. existing];
        var baseId = Slug(name);
        if (baseId.Length == 0)
            baseId = "profile";
        if (!taken.Contains(baseId))
            return baseId;
        for (var i = 2; i < 1000; i++)
        {
            var candidate = Truncate(baseId + "-" + i);
            if (!taken.Contains(candidate))
                return candidate;
        }
        return Truncate(baseId + "-" + Guid.NewGuid().ToString("N")[..6]);
    }

    private static string Truncate(string value) => value.Length <= 64 ? value : value[..64].TrimEnd('-');

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name.Trim())
        {
            var lower = char.ToLowerInvariant(c);
            if (Translit.TryGetValue(lower, out var mapped))
                sb.Append(mapped);
            else if (char.IsAsciiLetterOrDigit(lower))
                sb.Append(lower);
            else if (sb.Length > 0 && sb[^1] != '-')
                sb.Append('-');
        }
        var slug = sb.ToString().Trim('-');
        return Truncate(slug);
    }
}