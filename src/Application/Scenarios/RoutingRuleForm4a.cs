namespace BypassTray.Application.Scenarios;

/// <summary>
/// Этап 4А: помощники формы правила — поиск по каталогу сервисов, блок «Дополнительно»,
/// конфликты по строкам списка, предупреждения перед записью. Логика валидации и путей
/// остаётся в RoutingRuleValidator / RoutingPathChoices; здесь только представление.
/// </summary>
public static class RoutingServiceSearch
{
    /// <summary>Поиск подстрокой без учёта регистра; пустой запрос — все цели.</summary>
    public static IReadOnlyList<string> Filter(IReadOnlyList<string> targets, string? query)
    {
        var q = query?.Trim();
        if (string.IsNullOrEmpty(q))
            return targets;
        return [.. targets.Where(t => t.Contains(q, StringComparison.OrdinalIgnoreCase))];
    }
}

/// <summary>
/// Блок «Дополнительно»: домены, процесс, игровой порт и узел — по правилам совместимости
/// пути (RoutingRuleFormModel.ApplicableFieldsFor). Простой вид и «Дополнительно»
/// редактируют один черновик: сворачивание не меняет правило.
/// </summary>
public static class RoutingAdvancedSummary
{
    /// <summary>Поля «Дополнительно», применимые к пути (без «service» — он в простом виде).</summary>
    public static IReadOnlyList<string> ApplicableAdvancedFields(string path) =>
        [.. RoutingRuleFormModel.ApplicableFieldsFor(path).Where(f => f != "service")];

    /// <summary>Число заданных дополнительных параметров правила.</summary>
    public static int Count(RoutingRule rule)
    {
        var count = 0;
        if (rule.Domains.Count > 0) count++;
        if (!string.IsNullOrWhiteSpace(rule.Process)) count++;
        if (rule.GamePort is { } port && port > 0) count++;
        if (!string.IsNullOrWhiteSpace(rule.Server)) count++;
        return count;
    }

    /// <summary>Краткое резюме заданных параметров (для заголовка свёрнутого блока).</summary>
    public static string CollapsedSummary(RoutingRule rule)
    {
        var parts = new List<string>();
        if (rule.Domains.Count > 0) parts.Add("домены: " + string.Join(", ", rule.Domains));
        if (!string.IsNullOrWhiteSpace(rule.Process)) parts.Add("процесс: " + rule.Process);
        if (rule.GamePort is { } port && port > 0) parts.Add("порт: " + port);
        if (!string.IsNullOrWhiteSpace(rule.Server)) parts.Add("узел: " + rule.Server);
        return string.Join("; ", parts);
    }

    /// <summary>Заголовок блока: количество и краткое резюме, если что-то задано.</summary>
    public static string Header(RoutingRule rule)
    {
        var count = Count(rule);
        if (count == 0)
            return "Дополнительно";
        var summary = CollapsedSummary(rule);
        return $"Дополнительно ({count}: {summary})";
    }
}

/// <summary>
/// Конфликты правил возле обеих строк списка: замечание валидатора привязывается к каждой
/// строке группы с одинаковым матчером. Предупреждение и запрет различаются важностью
/// (RoutingIssueSeverity) — текст и цвет строки.
/// </summary>
public static class RoutingRuleConflicts
{
    /// <summary>Замечания для каждой строки правил профиля (пустые списки — конфликтов нет).</summary>
    public static IReadOnlyList<IReadOnlyList<RoutingRuleIssue>> ForRules(RoutingProfileEntry profile)
    {
        var issues = RoutingRuleValidator.ValidateProfileConflicts(profile);
        var result = new List<IReadOnlyList<RoutingRuleIssue>>();
        foreach (var rule in profile.Rules)
        {
            // Текст замечания валидатора содержит ключ матчера группы — привязка без второй логики.
            var marker = "(" + rule.MatcherKey() + ")";
            result.Add([.. issues.Where(i => i.Text.Contains(marker, StringComparison.Ordinal))]);
        }
        return result;
    }

    /// <summary>Максимальная важность замечаний строки (null — замечаний нет).</summary>
    public static RoutingIssueSeverity? SeverityOf(IReadOnlyList<RoutingRuleIssue> issues)
    {
        if (issues.Count == 0)
            return null;
        return issues.Any(i => i.Severity == RoutingIssueSeverity.Error)
            ? RoutingIssueSeverity.Error
            : RoutingIssueSeverity.Warning;
    }

    /// <summary>Текст замечаний строки для списка правил.</summary>
    public static string TextOf(IReadOnlyList<RoutingRuleIssue> issues) =>
        issues.Count == 0
            ? string.Empty
            : string.Join("\n", issues.Select(i =>
                (i.Severity == RoutingIssueSeverity.Error ? "⛔ " : "⚠ ") + i.Text));
}

/// <summary>
/// Предупреждения перед записью: влияние на активный профиль и параллельное изменение
/// данных ядра. Черновик при параллельном изменении не стирается — предложение
/// перечитать и сравнить.
/// </summary>
public static class RoutingSaveImpact
{
    /// <summary>Отдельное предупреждение о влиянии сохранения активного профиля (null — не активный).</summary>
    public static string? ActiveProfileWarning(string profileName, string activeId) =>
        string.IsNullOrEmpty(activeId)
            ? null
            : $"Внимание: сохраняется активный профиль «{profileName}» — ядро начнёт применять "
                + "изменённые правила к новым соединениям сразу после записи. "
                + "«Применить» и «Закрепить на главной» — независимые действия, запись их не заменяет.";

    /// <summary>Замечание после успешной записи: независимые действия.</summary>
    public const string PostSaveHint =
        "Сохранено. Независимые действия: «Применить» — сделать профиль активным; "
        + "«Закрепить на главной» — добавить плитку профиля в выбранный вид.";
}

/// <summary>Параллельное изменение: данные ядра изменились с последнего чтения при черновике.</summary>
public static class RoutingParallelChange
{
    /// <summary>
    /// Текст предложения перечитать и сравнить (null — изменения не обнаружены или черновика нет).
    /// Сравнение: config_rev и состав профилей (id, имя, число правил, активный).
    /// </summary>
    public static string? Notice(RoutingProfilesData before, RoutingProfilesData after, bool hasUnsavedDraft)
    {
        if (!hasUnsavedDraft)
            return null;
        if (before.ConfigRev == after.ConfigRev && Signature(before) == Signature(after))
            return null;
        return $"Данные ядра изменились с последнего чтения (config_rev: {before.ConfigRev} → {after.ConfigRev}). "
            + "Черновик сохранён и не стёрт: сравните предпросмотр «было → станет» и сохраните; "
            + "«Отбросить изменения» вернёт данные ядра.";
    }

    private static string Signature(RoutingProfilesData data) =>
        string.Join("|", data.Profiles.Values.OrderBy(p => p.Id)
            .Select(p => p.Id + "=" + p.Name + "#" + p.Rules.Count))
        + "#" + data.Active;
}

/// <summary>Поиск и фильтр по пути в списке правил (длинные списки).</summary>
public static class RoutingRuleListFilter
{
    /// <summary>Строка проходит фильтр: значение пути и подстрока в «Что/Куда/Условия» (без учёта регистра).</summary>
    public static bool Matches(string? text, string? pathFilter, string rulePath, string what, string where, string conditions)
    {
        if (!string.IsNullOrEmpty(pathFilter) && rulePath != pathFilter)
            return false;
        var q = text?.Trim();
        if (string.IsNullOrEmpty(q))
            return true;
        return what.Contains(q, StringComparison.OrdinalIgnoreCase)
            || where.Contains(q, StringComparison.OrdinalIgnoreCase)
            || conditions.Contains(q, StringComparison.OrdinalIgnoreCase);
    }
}