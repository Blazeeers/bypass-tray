namespace BypassTray.Application.Settings;

/// <summary>Размер плитки на сетке главной: компактный / половина / вся строка.</summary>
public enum DashboardSpan
{
    Compact,
    Half,
    Full,
}

/// <summary>Разбор и сериализация размера плитки (в файле — строки compact/half/full).</summary>
public static class DashboardSpanParsing
{
    public const string CompactValue = "compact";
    public const string HalfValue = "half";
    public const string FullValue = "full";

    public static bool TryParse(string? value, out DashboardSpan span)
    {
        switch (value)
        {
            case CompactValue: span = DashboardSpan.Compact; return true;
            case HalfValue: span = DashboardSpan.Half; return true;
            case FullValue: span = DashboardSpan.Full; return true;
            default: span = DashboardSpan.Full; return false;
        }
    }

    public static string ToValue(DashboardSpan span) => span switch
    {
        DashboardSpan.Compact => CompactValue,
        DashboardSpan.Half => HalfValue,
        _ => FullValue,
    };

    public static DashboardSpan ParseOrDefault(string? value) =>
        TryParse(value, out var span) ? span : DashboardSpan.Full;
}

/// <summary>
/// Тип плитки: название, пример, допустимые размеры и допустимость повторов.
/// Прежние восемь типов (status…automation) сохранены; новые — profile, profiles, action,
/// actions, modules (этап 3А). Повторы profile/action не ограничиваются.
/// </summary>
public sealed record DashboardWidgetKind(
    string Id,
    string Title,
    string Example,
    IReadOnlyList<DashboardSpan> AllowedSpans,
    bool Repeatable,
    bool IsLegacy)
{
    public bool AllowsSpan(DashboardSpan span) => AllowedSpans.Contains(span);

    public string SpanExplanation =>
        "Допустимые размеры: " + string.Join(", ", AllowedSpans.Select(s => SpanName(s))) + ".";

    public static string SpanName(DashboardSpan span) => span switch
    {
        DashboardSpan.Compact => "компактный",
        DashboardSpan.Half => "половина",
        _ => "вся строка",
    };
}

/// <summary>Каталог типов плиток главной (13 типов: 8 прежних + 5 новых этапа 3А).</summary>
public static class DashboardKindCatalog
{
    public const string ProfileKind = "profile";
    public const string ProfilesKind = "profiles";
    public const string ActionKind = "action";
    public const string ActionsKind = "actions";
    public const string ModulesKind = "modules";

    public static IReadOnlyList<DashboardWidgetKind> All { get; } =
    [
        new("status", "Статус и подключение", "Готовность, захват и состояние ядра — без дублирования главной кнопки",
            [DashboardSpan.Half, DashboardSpan.Full], false, true),
        new("graph", "Граф сети", "Активные соединения ядра",
            [DashboardSpan.Full], false, true),
        new("readiness", "Готовность", "Готовность сервисов и компонентов",
            [DashboardSpan.Half, DashboardSpan.Full], false, true),
        new("capture", "Что идёт через ядро", "Сводка потоков захвата",
            [DashboardSpan.Half, DashboardSpan.Full], false, true),
        new("nodes", "Узлы и качество", "VPN-узлы и качество связи",
            [DashboardSpan.Half, DashboardSpan.Full], false, true),
        new("events", "Последние события", "Журнал событий ядра",
            [DashboardSpan.Half, DashboardSpan.Full], false, true),
        new("panic", "Паника / аварийное отключение", "Кнопка аварийного отключения с подтверждением",
            [DashboardSpan.Compact, DashboardSpan.Half], false, true),
        new("automation", "Автоматика сейчас", "Текущее состояние автоматики",
            [DashboardSpan.Half, DashboardSpan.Full], false, true),
        new(ProfileKind, "Профиль маршрутизации", "Одна плитка профиля маршрутизации: клик делает профиль активным (routing_active)",
            [DashboardSpan.Compact, DashboardSpan.Half], true, false),
        new(ProfilesKind, "Избранные профили", "Группа закреплённых профилей",
            [DashboardSpan.Half, DashboardSpan.Full], true, false),
        new(ActionKind, "Действие", "Одна кнопка действия из каталога команд",
            [DashboardSpan.Compact], true, false),
        new(ActionsKind, "Панель действий", "Группа кнопок действий",
            [DashboardSpan.Half, DashboardSpan.Full], true, false),
        new(ModulesKind, "Модули", "Компактная сводка модулей",
            [DashboardSpan.Compact, DashboardSpan.Half], false, false),
    ];

    public static DashboardWidgetKind? Find(string id) =>
        All.FirstOrDefault(k => string.Equals(k.Id, id, StringComparison.Ordinal));

    public static bool IsKnown(string id) => Find(id) is not null;
}

/// <summary>Готовый вид главной: идентификатор, имя, описание и состав элементов.</summary>
public sealed record DashboardPreset(string Id, string Name, string Description, Func<DashboardLayoutDef> Build)
{
    public override string ToString() => Name;
}

/// <summary>
/// Готовые виды: «Минимум» (только шапка), «Простой» (шапка, граф, ссылка настройки),
/// «Мои профили» (избранное, граф, проверка доступности), «Диагностика» (граф, узлы, модули,
/// события). Пресеты — шаблоны (виртуальные виды); пользовательские раскладки хранятся в настройках.
/// </summary>
public static class DashboardPresets
{
    public const string MinimumId = "minimum";
    public const string SimpleId = "simple";
    public const string ProfilesId = "profiles";
    public const string DiagnosticsId = "diagnostics";

    public static IReadOnlyList<DashboardPreset> All { get; } =
    [
        new(MinimumId, "Минимум", "Только шапка: состояние, активный профиль, режим, основная кнопка.",
            () => Layout(DashboardPresets.MinimumId, "Минимум", [])),
        new(SimpleId, "Простой", "Шапка, граф на всю строку и ссылка «Настроить главную».",
            () => Layout(SimpleId, "Простой", [Item("graph", DashboardSpan.Full)])),
        new(ProfilesId, "Мои профили", "Избранные профили, граф и проверка доступности.",
            () => Layout(ProfilesId, "Мои профили",
            [
                Item(DashboardKindCatalog.ProfilesKind, DashboardSpan.Full),
                Item("graph", DashboardSpan.Full),
                Item("readiness", DashboardSpan.Full),
            ])),
        new(DiagnosticsId, "Диагностика", "Граф, узлы и качество, компактная сводка модулей, последние события.",
            () => Layout(DiagnosticsId, "Диагностика",
            [
                Item("graph", DashboardSpan.Full),
                Item("nodes", DashboardSpan.Half),
                Item(DashboardKindCatalog.ModulesKind, DashboardSpan.Half),
                Item("events", DashboardSpan.Full),
            ])),
    ];

    public static bool IsPresetId(string id) =>
        All.Any(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    public static DashboardPreset? Find(string id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    public static DashboardLayoutDef Get(string id) =>
        (Find(id) ?? All.First(p => p.Id == SimpleId)).Build();

    private static DashboardLayoutDef Layout(string id, string name, IReadOnlyList<DashboardItemDef> items) =>
        new() { Id = id, Name = name, Items = [.. items] };

    internal static DashboardItemDef Item(string kind, DashboardSpan span) => new()
    {
        InstanceId = Guid.NewGuid().ToString("N"),
        Kind = kind,
        Span = DashboardSpanParsing.ToValue(span),
        Visible = true,
    };
}

/// <summary>
/// Миграция старой схемы (Enabled/Order) в раскладки: один раз развернуть вид «Моя главная»
/// через прежний <see cref="DashboardLayout.Resolve"/> (фактическая видимость и порядок;
/// пустой Enabled — все восемь). Новые типы при миграции не добавляются.
/// </summary>
public static class DashboardMigrator
{
    public const int CurrentSchemaVersion = 2;
    public const string MyHomeLayoutId = "my-home";

    /// <summary>Миграция нужна, если раскладки отсутствуют (старая схема Enabled/Order).</summary>
    public static bool NeedsMigration(DashboardSection section) => section.Layouts is null;

    /// <summary>Развернуть старые Enabled/Order в «Моя главная» (идемпотентно: при наличии раскладок — нет).</summary>
    public static void Migrate(DashboardSection section)
    {
        if (section.Layouts is not null)
            return;
        section.Layouts = [FromLegacy(section)];
        section.ActiveLayoutId ??= MyHomeLayoutId;
        section.SchemaVersion = CurrentSchemaVersion;
    }

    /// <summary>Вид «Моя главная» из старой секции: порядок и видимость — как у прежнего Resolve.</summary>
    public static DashboardLayoutDef FromLegacy(DashboardSection section)
    {
        var layout = new DashboardLayoutDef { Id = MyHomeLayoutId, Name = "Моя главная" };
        foreach (var widget in DashboardLayout.Resolve(section))
        {
            layout.Items.Add(new DashboardItemDef
            {
                InstanceId = "legacy-" + widget.Id,
                Kind = widget.Id,
                Span = DashboardSpanParsing.FullValue,
                Visible = true,
            });
        }
        return layout;
    }
}

/// <summary>Операции над раскладками: добавление/перенос/удаление элементов, копии, переименование, удаление, сброс.</summary>
public static class DashboardLayoutOps
{
    /// <summary>Все виды: готовые пресеты + пользовательские раскладки (порядок: пресеты, затем раскладки).</summary>
    public static IReadOnlyList<DashboardLayoutDef> AllViews(DashboardSection section) =>
        [.. DashboardPresets.All.Select(p => p.Build()), .. (section.Layouts ?? [])];

    public static DashboardLayoutDef? FindLayout(DashboardSection section, string id) =>
        (section.Layouts ?? []).FirstOrDefault(l => string.Equals(l.Id, id, StringComparison.Ordinal));

    /// <summary>
    /// Активный вид: пользовательская раскладка, готовый пресет или резерв. Настройка отсутствует
    /// (Layouts == null) — «Простой»; сохранённый пустой набор (Layouts == []) — пустой вид
    /// (шапка и ссылка настройки); активный id не найден — «Простой».
    /// </summary>
    public static DashboardLayoutDef ResolveActive(DashboardSection section)
    {
        if (section.ActiveLayoutId is { Length: > 0 } id)
        {
            var found = FindLayout(section, id);
            if (found is not null)
                return found;
            return DashboardPresets.Find(id) is { } preset ? preset.Build() : DashboardPresets.Get(DashboardPresets.SimpleId);
        }
        return section.Layouts is null
            ? DashboardPresets.Get(DashboardPresets.SimpleId)
            : new DashboardLayoutDef { Id = "(empty)", Name = "Пустой" };
    }

    /// <summary>Добавить элемент: тип и размер проверяются по каталогу (недопустимый размер — аргумент ошибки).</summary>
    public static DashboardItemDef AddItem(DashboardLayoutDef layout, string kind, DashboardSpan span)
    {
        var kindDef = DashboardKindCatalog.Find(kind)
            ?? throw new InvalidOperationException($"Неизвестный тип плитки «{kind}».");
        if (!kindDef.AllowsSpan(span))
            throw new InvalidOperationException(
                $"Размер «{DashboardWidgetKind.SpanName(span)}» не подходит для «{kindDef.Title}»: {kindDef.SpanExplanation}");
        var item = new DashboardItemDef
        {
            InstanceId = Guid.NewGuid().ToString("N"),
            Kind = kind,
            Span = DashboardSpanParsing.ToValue(span),
            Visible = true,
        };
        layout.Items.Add(item);
        return item;
    }

    public static void RemoveItem(DashboardLayoutDef layout, string instanceId) =>
        layout.Items.RemoveAll(i => i.InstanceId == instanceId);

    public static bool MoveItem(DashboardLayoutDef layout, string instanceId, int delta)
    {
        var index = layout.Items.FindIndex(i => i.InstanceId == instanceId);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= layout.Items.Count)
            return false;
        (layout.Items[index], layout.Items[target]) = (layout.Items[target], layout.Items[index]);
        return true;
    }

    public static void SetSpan(DashboardLayoutDef layout, string instanceId, DashboardSpan span)
    {
        var item = layout.Items.FirstOrDefault(i => i.InstanceId == instanceId);
        if (item is null)
            return;
        var kind = DashboardKindCatalog.Find(item.Kind);
        if (kind is not null && !kind.AllowsSpan(span))
            throw new InvalidOperationException(
                $"Размер «{DashboardWidgetKind.SpanName(span)}» не подходит для «{kind.Title}»: {kind.SpanExplanation}");
        item.Span = DashboardSpanParsing.ToValue(span);
    }

    public static DashboardItemDef? FindItem(DashboardLayoutDef layout, string instanceId) =>
        layout.Items.FirstOrDefault(i => i.InstanceId == instanceId);

    /// <summary>Глубокая копия раскладки под новым идентификатором (копия вида; элементы — новые instanceId).</summary>
    public static DashboardLayoutDef CopyLayout(DashboardLayoutDef source, string id, string name)
    {
        var copy = source.Clone();
        copy.Id = id;
        copy.Name = name;
        foreach (var item in copy.Items)
            item.InstanceId = Guid.NewGuid().ToString("N");
        return copy;
    }

    public static void RenameLayout(DashboardLayoutDef layout, string name) => layout.Name = name;

    /// <summary>
    /// Удалить раскладку. Удаление последней возвращает «Простой»; удаление активной
    /// переключает на первую оставшуюся.
    /// </summary>
    public static void DeleteLayout(DashboardSection section, string id)
    {
        if (section.Layouts is null)
            return;
        section.Layouts.RemoveAll(l => l.Id == id);
        if (section.Layouts.Count == 0)
        {
            section.ActiveLayoutId = DashboardPresets.SimpleId;
            return;
        }
        if (section.ActiveLayoutId == id)
            section.ActiveLayoutId = section.Layouts[0].Id;
    }

    /// <summary>Сброс вида затрагивает только выбранную раскладку: её элементы заменяются составом пресета (если есть) или очищаются.</summary>
    public static void ResetLayout(DashboardSection section, string id)
    {
        var layout = FindLayout(section, id);
        if (layout is null)
            return; // виртуальный пресет — шаблон, сброс к нему не применяется
        layout.Items = DashboardPresets.Find(id) is { } preset ? preset.Build().Items : [];
    }

    /// <summary>
    /// Раскладка, готовая к правке: пользовательская — как есть; готовый вид — материализуется
    /// копией под новым идентификатором и становится активной (правка пресета не ломает шаблон).
    /// </summary>
    public static DashboardLayoutDef EnsureEditable(DashboardSection section, string id)
    {
        var found = FindLayout(section, id);
        if (found is not null)
            return found;
        section.Layouts ??= [];
        var preset = DashboardPresets.Find(id);
        var copy = preset is not null
            ? CopyLayout(preset.Build(), "layout-" + Guid.NewGuid().ToString("N"), preset.Name)
            : throw new InvalidOperationException($"Раскладка «{id}» не найдена.");
        section.Layouts.Add(copy);
        section.ActiveLayoutId = copy.Id;
        return copy;
    }

    /// <summary>Виды, содержащие ссылку на профиль (плитка профиля или группа избранных).</summary>
    public static IReadOnlyList<DashboardLayoutDef> FindLayoutsReferencing(DashboardSection section, string profileId)
    {
        var result = new List<DashboardLayoutDef>();
        foreach (var layout in AllViews(section))
        {
            if (layout.Items.Any(i =>
                    DashboardOptions.GetString(i, "profileId") == profileId
                    || DashboardOptions.GetStringList(i, "profileIds").Contains(profileId)))
                result.Add(layout);
        }
        return result;
    }
}

/// <summary>
/// Группировка плиток в строки сетки из 4 колонок: компактный — 1 колонка, половина — 2,
/// вся строка — 4 (своя строка). Узкое окно — одна колонка (каждая плитка в своей строке);
/// сохранённые размеры при этом не меняются (группировка — только отображение).
/// </summary>
public static class DashboardRowGrouping
{
    public static IReadOnlyList<List<int>> Group(IReadOnlyList<DashboardSpan> spans, bool narrow)
    {
        var rows = new List<List<int>>();
        if (narrow)
        {
            for (var i = 0; i < spans.Count; i++)
                rows.Add([i]);
            return rows;
        }

        List<int> current = [];
        var used = 0;
        for (var i = 0; i < spans.Count; i++)
        {
            var span = spans[i];
            if (span == DashboardSpan.Full)
            {
                if (current.Count > 0)
                    rows.Add(current);
                current = [];
                used = 0;
                rows.Add([i]);
                continue;
            }
            var unit = span == DashboardSpan.Compact ? 1 : 2;
            if (used + unit > 4)
            {
                rows.Add(current);
                current = [];
                used = 0;
            }
            current.Add(i);
            used += unit;
        }
        if (current.Count > 0)
            rows.Add(current);
        return rows;
    }

    /// <summary>Ширина плитки в колонках сетки (1/2/4).</summary>
    public static int ColumnSpan(DashboardSpan span) => span switch
    {
        DashboardSpan.Compact => 1,
        DashboardSpan.Half => 2,
        _ => 4,
    };
}