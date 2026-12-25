using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Diagnostics.Masking;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>Группы инспектора маркеров (ТЗ, раздел D).</summary>
public enum MarkerGroup
{
    Ipc,
    Readiness,
    Session,
    Policy,
    Reachability,
    Modules,
    Operations,
    Quality,
}

/// <summary>Описание поля: путь JSON, группа, тип, русское пояснение, источник (метод/событие).</summary>
public sealed record MarkerFieldDef(string Path, MarkerGroup Group, string TypeName, string DescriptionRu, string Source);

/// <summary>
/// Значение маркера. Различает: «поля нет» (ключ отсутствует), JSON null,
/// false, 0, строку/объект и «нет прав» (значение скрыто маскированием ядра).
/// </summary>
public sealed record MarkerValue(bool Present, bool IsJsonNull, string? Raw, bool NoRights)
{
    public static MarkerValue Missing { get; } = new(false, false, null, false);

    public static MarkerValue Null { get; } = new(true, true, null, false);

    /// <summary>Разбор значения; found=false — ключ отсутствует в ответе.</summary>
    public static MarkerValue Of(bool found, JsonNode? node)
    {
        if (!found)
            return Missing;
        if (node is null)
            return Null; // JSON null отличается от «поля нет»
        if (node is JsonValue value)
        {
            if (value.TryGetValue(out bool b))
                return new MarkerValue(true, false, b ? "true" : "false", false);
            if (value.TryGetValue(out long l))
                return new MarkerValue(true, false, l.ToString(), false);
            if (value.TryGetValue(out double d))
                return new MarkerValue(true, false, d.ToString("0.#####"), false);
            if (value.TryGetValue(out string? s))
                return new MarkerValue(true, false, s ?? "null", false);
            return new MarkerValue(true, false, value.ToString(), false);
        }
        return new MarkerValue(true, false, node.ToJsonString(), false);
    }

    /// <summary>Подпись для UI: «поля нет» / «null» / «нет прав» / значение (маскируется в инспекторе).</summary>
    public string Display => !Present
        ? "поля нет"
        : IsJsonNull
            ? "null"
            : NoRights
                ? "нет прав (значение скрыто)"
                : Raw ?? "null";
}

/// <summary>Запись инспектора: поле, текущее и предыдущее значение, время изменения, источник, устаревание.</summary>
public sealed record MarkerEntry(
    MarkerFieldDef Def,
    MarkerValue Current,
    MarkerValue Previous,
    DateTimeOffset? ChangedAt,
    string Source,
    bool Stale,
    DateTimeOffset? ObservedAt,
    bool Computed)
{
    public string DisplayValue => Computed
        ? MarkerInspector.MaskDisplay(Current.Display) + " (вычислено)"
        : MarkerInspector.MaskDisplay(Current.Display);
}

/// <summary>
/// Словарь кодов контракта (contracts/ipc/v1/registry.json ядра 466daef):
/// error_codes — 17 кодов, job_states — 8, job_terminal — 3.
/// Покрытие: «есть обработчик» — код встречается в коде клиента (CoreErrorClassifier
/// разбирает все 17 кодов реестра); «наблюдалось на этой машине» — флаг из реального
/// прогона/журнала (MarkerInspector.ObserveError, журнал observed-codes.json).
/// </summary>
public static class MarkerCodeDictionary
{
    public static IReadOnlyList<(string Name, int Code, string DescriptionRu)> ErrorCodes { get; } =
    [
        ("PARSE_ERROR", -32700, "Ошибка разбора кадра запроса."),
        ("INVALID_REQUEST", -32600, "Запрос не соответствует схеме."),
        ("METHOD_NOT_FOUND", -32601, "Метод отсутствует в контракте."),
        ("INVALID_PARAMS", -32602, "Неверные параметры запроса."),
        ("INTERNAL_ERROR", -32603, "Внутренняя ошибка ядра."),
        ("API_INCOMPATIBLE", -32001, "Несовместимая версия API."),
        ("BUSY", -32002, "Ядро занято другой операцией (в т.ч. не хватает элементов профиля)."),
        ("STALE_REVISION", -32003, "Ревизия настроек устарела."),
        ("PERMISSION_DENIED", -32004, "Отказ прав."),
        ("RESYNC_REQUIRED", -32005, "Требуется пересинхронизация (переснимок + переподписка)."),
        ("OPERATION_CONFLICT", -32006, "Тот же operation_id с другими параметрами."),
        ("OUTCOME_UNKNOWN", -32007, "Итог операции неизвестен; повтор с новым ID запрещён."),
        ("UPDATE_IN_PROGRESS", -32008, "Идёт транзакция обновления."),
        ("DATA_INCOMPATIBLE", -32009, "Данные несовместимы с текущей версией."),
        ("VERIFY_FAILED", -32010, "Проверка пакета/подписи не пройдена."),
        ("FEATURE_UNAVAILABLE", -32011, "Возможность недоступна в текущей сборке/режиме."),
        ("RESPONSE_TOO_LARGE", -32012, "Ответ превышает лимит протокола."),
    ];

    public static IReadOnlyList<string> JobStates { get; } =
    [
        "queued", "running", "waiting_user", "committing",
        "succeeded", "failed", "cancelled", "reconciling",
    ];

    public static IReadOnlyList<string> JobTerminal { get; } = ["succeeded", "failed", "cancelled"];

    /// <summary>Коды, которые клиент разбирает в коде (CoreErrorClassifier.KindByCode — все 17).</summary>
    public static IReadOnlySet<string> HandledErrorCodes { get; } =
        ErrorCodes.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
}

/// <summary>
/// Инспектор маркеров: поля ядра с путями JSON, русскими пояснениями, текущим и предыдущим
/// значением, временем изменения, источником и устареванием. Различает false / 0 / null /
/// «поля нет» / «нет прав». Неизвестные поля регистрируются автоматически по имени и типу.
/// Значения показываются только после маскирования (SecretMasker). Фильтр «изменилось после
/// действия» — по отметке времени последней операции. Синтетические значения помечаются
/// «вычислено».
/// </summary>
public sealed class MarkerInspector
{
    private readonly Dictionary<string, MarkerEntry> _entries = new(StringComparer.Ordinal);
    private readonly List<MarkerFieldDef> _definitions;
    private readonly Dictionary<string, int> _lastSeqByInstance = [];
    private string? _instanceId;
    private DateTimeOffset? _lastActionAt;
    private bool _stale;
    private string _search = string.Empty;

    public MarkerInspector()
    {
        _definitions =
        [
            // 1) IPC
            new("core.hello.api_version", MarkerGroup.Ipc, "int", "Версия API канала.", "core.hello"),
            new("core.hello.core_version", MarkerGroup.Ipc, "string", "Версия ядра.", "core.hello"),
            new("core.hello.instance_id", MarkerGroup.Ipc, "string", "Идентификатор экземпляра ядра.", "core.hello"),
            new("state.get.revision", MarkerGroup.Ipc, "int", "Ревизия состояния.", "state.get"),
            new("state.get.instance_id", MarkerGroup.Ipc, "string", "instance_id снимка.", "state.get"),
            new("state.get.event_seq", MarkerGroup.Ipc, "int", "Курсор событий (event_seq).", "state.get"),
            // 2) Готовность
            new("core.health.readiness.storage", MarkerGroup.Readiness, "bool", "Хранилище готово.", "core.health"),
            new("core.health.readiness.worker", MarkerGroup.Readiness, "bool", "Worker готов.", "core.health"),
            new("core.health.readiness.config", MarkerGroup.Readiness, "bool", "Профиль настроен (mode, профиль, каталог, узел).", "core.health"),
            new("core.health.readiness.session", MarkerGroup.Readiness, "bool", "Сеанс подтверждён живым worker.", "core.health"),
            new("core.health.readiness.api", MarkerGroup.Readiness, "bool", "Демон отвечает IPC.", "core.health"),
            new("core.health.config_missing", MarkerGroup.Readiness, "array", "Чего не хватает для готовности.", "core.health"),
            new("core.health.executor.path", MarkerGroup.Readiness, "string", "Состояние пути исполнителя (unknown/verified/suspect/unavailable).", "core.health"),
            new("core.health.executor.path_stale", MarkerGroup.Readiness, "bool", "Измерение пути устарело (срок 15 с).", "core.health"),
            new("core.health.executor.path_measured_at", MarkerGroup.Readiness, "string", "Время последнего измерения пути.", "core.health"),
            new("core.health.network", MarkerGroup.Readiness, "object", "Оценка сетевого качества.", "core.health"),
            // 3) Сеанс
            new("state.get.session.state", MarkerGroup.Session, "string", "Состояние сеанса.", "state.get"),
            new("state.get.session.generation", MarkerGroup.Session, "int", "Поколение сеанса.", "state.get"),
            new("state.get.session.observation", MarkerGroup.Session, "string", "Источник факта состояния.", "state.get"),
            new("state.get.panic_disabled", MarkerGroup.Session, "bool", "Аварийный режим отключения всего.", "state.get"),
            new("settings.get.capture_mode", MarkerGroup.Session, "string", "Режим захвата (existing_proxy/system_proxy/tun).", "settings.get"),
            new("reachability.status.effective_mode", MarkerGroup.Session, "string", "Фактический режим.", "reachability.status"),
            // 4) Политика
            new("routing.state.routing_active", MarkerGroup.Policy, "string", "Активный профиль маршрутизации.", "routing.state"),
            new("routing.state.profile_pending", MarkerGroup.Policy, "bool", "Профиль в ожидании применения.", "routing.state"),
            new("routing.state.effective", MarkerGroup.Policy, "object", "Фактическая политика.", "routing.state"),
            new("event.routing.action_required", MarkerGroup.Policy, "object", "Запрос подтверждения (blocked_by, allowed_actions).", "событие routing.action_required"),
            // 5) Достижимость
            new("reachability.status.reason", MarkerGroup.Reachability, "string", "Причина решения.", "reachability.status"),
            new("reachability.status.proof", MarkerGroup.Reachability, "object", "Доказательство решения.", "reachability.status"),
            new("reachability.status.budget_bytes", MarkerGroup.Reachability, "int", "Бюджет трафика.", "reachability.status"),
            new("reachability.status.reserve", MarkerGroup.Reachability, "object", "Резерв.", "reachability.status"),
            // 6) Модули
            new("modules.list.modules", MarkerGroup.Modules, "array", "Модули: установка, разрешение, запуск, готовность, поколение, lease, ошибка.", "modules.list"),
            // 7) Операции
            new("jobs.list.jobs", MarkerGroup.Operations, "array", "Задания: ID, ресурс, прогресс, терминальный статус, результат.", "jobs.list"),
            new("operations.get.status", MarkerGroup.Operations, "string", "Статус операции по operation_id.", "operations.get"),
            // 8) Качество
            new("quality.nodes.nodes", MarkerGroup.Quality, "array", "Узлы: источник, rx_bps/tx_bps, история, возраст выборки.", "quality.nodes"),
        ];
        foreach (var def in _definitions)
            _entries[def.Path] = new MarkerEntry(def, MarkerValue.Missing, MarkerValue.Missing,
                null, def.Source, false, null, false);
    }

    public event Action? Updated;

    public bool IsStale
    {
        get => _stale;
        set { if (_stale != value) { _stale = value; Updated?.Invoke(); } }
    }

    /// <summary>Поиск по имени поля, коду ошибки, событию.</summary>
    public string Search
    {
        get => _search;
        set { if (_search != value) { _search = value; Updated?.Invoke(); } }
    }

    /// <summary>Отметка времени последней операции (фильтр «изменилось после действия»).</summary>
    public DateTimeOffset? LastActionAt => _lastActionAt;

    public void MarkAction(DateTimeOffset at)
    {
        _lastActionAt = at;
        Updated?.Invoke();
    }

    /// <summary>Журнал кодов, наблюдалшихся на этой машине (реальный прогон).</summary>
    public IReadOnlySet<string> ObservedCodes { get; } = new HashSet<string>(StringComparer.Ordinal);

    public void ObserveErrorCode(string code)
    {
        if (ObservedCodes is HashSet<string> set)
            set.Add(code);
    }

    /// <summary>Обновить маркеры из ответа метода (путь JSON — имя метода, например core.health).</summary>
    public void Update(string method, JsonNode? data)
    {
        if (data is null)
            return;
        foreach (var def in _definitions.Where(d => d.Source == method))
        {
            // Путь поля относительно корня ответа: "core.health.readiness.storage" → "readiness.storage".
            var (found, node) = TryGetByPath(data, def.Path[(method.Length + 1)..]);
            ApplyValue(def.Path, found, node, method, computed: false);
        }
        RegisterUnknownFields(method, data, method);
        Updated?.Invoke();
    }

    /// <summary>Обновить маркеры из события (тема — как в контракте).</summary>
    public void OnCoreEvent(CoreEvent coreEvent)
    {
        // Разрывы последовательности событий (IPC-группа).
        if (!string.Equals(_instanceId, coreEvent.InstanceId, StringComparison.Ordinal))
        {
            _instanceId = coreEvent.InstanceId;
            _lastSeqByInstance.Clear();
        }
        if (_lastSeqByInstance.TryGetValue(coreEvent.InstanceId, out var lastSeq))
        {
            if (coreEvent.Seq > lastSeq + 1)
                ApplySynthetic("ipc.event_gap", $"пропуск seq: {lastSeq + 1}..{coreEvent.Seq - 1}",
                    "события", computed: false);
        }
        _lastSeqByInstance[coreEvent.InstanceId] = (int)Math.Max(coreEvent.Seq, 0);

        if (coreEvent.Topic == "routing.action_required")
            ApplyValue("event.routing.action_required", coreEvent.Data is not null, coreEvent.Data,
                "событие routing.action_required", computed: false);
        Updated?.Invoke();
    }

    /// <summary>Синтетический маркер (вычисленная скорость и т.п.) — помечается «вычислено».</summary>
    public void AddComputedMarker(string name, string value) =>
        ApplySynthetic(name, value, "вычислено клиентом", computed: true);

    /// <summary>Записи с учётом фильтра «изменилось после действия» и поиска.</summary>
    public IReadOnlyList<MarkerEntry> Entries()
    {
        IEnumerable<MarkerEntry> query = _entries.Values;
        if (_lastActionAt is { } actionAt)
            query = query.Where(e => e.ChangedAt is null || e.ChangedAt >= actionAt);
        if (!string.IsNullOrWhiteSpace(_search))
        {
            var s = _search.Trim();
            query = query.Where(e =>
                e.Def.Path.Contains(s, StringComparison.OrdinalIgnoreCase)
                || e.Def.DescriptionRu.Contains(s, StringComparison.OrdinalIgnoreCase)
                || e.Current.Display.Contains(s, StringComparison.OrdinalIgnoreCase)
                || (e.Current.Present && e.Current.Raw is { } raw && raw.Contains(s, StringComparison.OrdinalIgnoreCase)));
        }
        return [.. query.OrderBy(e => e.Def.Group).ThenBy(e => e.Def.Path)];
    }

    internal static string MaskDisplay(string display) => SecretMasker.Mask(display);

    private void ApplyValue(string path, bool found, JsonNode? node, string source, bool computed)
    {
        var def = _entries.TryGetValue(path, out var existing)
            ? existing.Def
            : new MarkerFieldDef(path, GuessGroup(path), "unknown", "неизвестное поле", source);
        var value = MarkerValue.Of(found, node);
        if (_entries.TryGetValue(path, out var current))
        {
            var changed = current.Current != value;
            _entries[path] = current with
            {
                Previous = changed ? current.Current : current.Previous,
                Current = value,
                ChangedAt = changed ? DateTimeOffset.UtcNow : current.ChangedAt,
                Stale = _stale,
                ObservedAt = DateTimeOffset.UtcNow,
            };
        }
        else
        {
            _entries[path] = new MarkerEntry(def, value, MarkerValue.Missing,
                DateTimeOffset.UtcNow, source, _stale, DateTimeOffset.UtcNow, computed);
        }
    }

    private void ApplySynthetic(string path, string value, string source, bool computed)
    {
        var node = JsonValue.Create(value);
        ApplyValue(path, true, node, source, computed);
    }

    /// <summary>
    /// Неизвестные поля регистрируются автоматически по имени и типу (включая объекты и массивы);
    /// значения неизвестных полей заполняются и обновляются как у известных.
    /// </summary>
    private void RegisterUnknownFields(string root, JsonNode node, string source)
    {
        if (node is not JsonObject obj)
            return;
        foreach (var (name, child) in obj)
        {
            var path = root + "." + name;
            if (!_entries.ContainsKey(path)
                && !_definitions.Any(d => d.Path == path || (d.Source == source && d.Path.EndsWith("." + name, StringComparison.Ordinal))))
            {
                var typeName = child switch
                {
                    JsonObject => "object",
                    JsonArray => "array",
                    JsonValue v => v.TryGetValue(out bool _) ? "bool"
                        : v.TryGetValue(out long _) ? "int"
                        : v.TryGetValue(out double _) ? "number"
                        : v.TryGetValue(out string? _) ? "string"
                        : "null",
                    _ => "unknown",
                };
                _entries[path] = new MarkerEntry(
                    new MarkerFieldDef(path, MarkerGroup.Ipc, typeName, "неизвестное поле", source),
                    MarkerValue.Missing, MarkerValue.Missing, null, source, _stale, null, false);
            }
            ApplyValue(path, true, child, source, computed: false);
            if (child is JsonObject childObj)
                RegisterUnknownFields(path, childObj, source);
        }
    }

    private static MarkerGroup GuessGroup(string path) => path switch
    {
        var p when p.StartsWith("core.health") => MarkerGroup.Readiness,
        var p when p.StartsWith("routing") => MarkerGroup.Policy,
        var p when p.StartsWith("reachability") => MarkerGroup.Reachability,
        var p when p.StartsWith("modules") => MarkerGroup.Modules,
        var p when p.StartsWith("jobs") || p.StartsWith("operations") => MarkerGroup.Operations,
        var p when p.StartsWith("quality") => MarkerGroup.Quality,
        var p when p.StartsWith("session") || p.Contains("capture") => MarkerGroup.Session,
        _ => MarkerGroup.Ipc,
    };

    /// <summary>Разбор пути: (found — ключ существует, node — значение; JSON null даёт found=true, node=null).</summary>
    private static (bool Found, JsonNode? Node) TryGetByPath(JsonNode root, string path)
    {
        JsonNode? current = root;
        var segments = path.Split('.');
        for (var i = 0; i < segments.Length; i++)
        {
            if (current is not JsonObject obj)
                return (false, null);
            if (!obj.TryGetPropertyValue(segments[i], out var next))
                return (false, null);
            current = next;
        }
        return (true, current);
    }
}