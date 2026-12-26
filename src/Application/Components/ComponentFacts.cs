using BypassTray.Application.Scenarios;

namespace BypassTray.Application.Components;

/// <summary>Состояние одного факта компонента: да / нет / нет данных (отсутствие данных ≠ «нет»).</summary>
public enum FactState
{
    /// <summary>Факт подтверждён (да).</summary>
    Yes,

    /// <summary>Факт опровергнут (нет) — данные есть и говорят «нет».</summary>
    No,

    /// <summary>Данных нет (проверка не выполнялась / метод недоступен) — не «нет».</summary>
    NoData,
}

/// <summary>Один факт компонента: состояние + человекочитаемый текст + причина (для «нет данных»).</summary>
public sealed record ComponentFact(FactState State, string Text, string? Reason = null)
{
    public static ComponentFact Yes(string text) => new(FactState.Yes, text);
    public static ComponentFact No(string text) => new(FactState.No, text);
    public static ComponentFact NoData(string reason) => new(FactState.NoData, "нет данных", reason);
}

/// <summary>
/// Три РАЗДЕЛЬНЫХ факта компонента (этап 5): наличие файлов, состояние процесса,
/// результат проверки доступности. Каждый — да/нет/нет данных; отсутствие данных
/// не трактуется как «не установлен».
/// </summary>
public sealed record ComponentFacts(ComponentFact Files, ComponentFact Process, ComponentFact Availability)
{
    /// <summary>Короткая сводка трёх фактов одной строкой.</summary>
    public string Summary =>
        $"файлы: {Files.Text} · процесс: {Process.Text} · доступность: {Availability.Text}";

    /// <summary>Есть ли хотя бы один подтверждённый факт (для ранжирования карточек).</summary>
    public bool HasAnyYes => Files.State == FactState.Yes || Process.State == FactState.Yes
        || Availability.State == FactState.Yes;
}

/// <summary>Сборка трёх фактов компонента из доступных источников (чистая логика для Unit-тестов).</summary>
public static class ComponentFactsBuilder
{
    /// <summary>
    /// Файлы: поиск выполнялся → найдено (путь)/не найдено; поиск не выполнялся → нет данных.
    /// found учитывает и найденный при поиском файл, и установленный приложением.
    /// </summary>
    public static ComponentFact BuildFiles(bool found, bool searchPerformed, string? path, string? sourceText)
    {
        if (!searchPerformed && !found)
            return ComponentFact.NoData("поиск компонентов не выполнялся");
        return found
            ? ComponentFact.Yes($"найден: {path}" + (sourceText is null ? string.Empty : $" ({sourceText})"))
            : ComponentFact.No("не найден на этой машине (поиск выполнен)");
    }

    /// <summary>
    /// Процесс: для сервисных модулей — из modules.runtime.status (observed);
    /// для файловых компонентов контракт состояния процесса не даёт → нет данных.
    /// </summary>
    public static ComponentFact BuildProcess(string? observed, bool moduleRuntimeAvailable)
    {
        if (!moduleRuntimeAvailable)
            return ComponentFact.NoData("состояние процесса для этого компонента контракт не предоставляет");
        return observed switch
        {
            "running" or "degraded" => ComponentFact.Yes("запущен"),
            "stopped" => ComponentFact.No("остановлен"),
            "starting" or "stopping" => ComponentFact.Yes($"переходное состояние: {observed}"),
            _ => ComponentFact.NoData("runtime не вернул состояние процесса"),
        };
    }

    /// <summary>
    /// Доступность: результат последней проверки (ok/отказ); проверка не выполнялась → нет данных.
    /// </summary>
    public static ComponentFact BuildAvailability(bool? checkOk, string? checkReason)
    {
        if (checkOk is null)
            return ComponentFact.NoData(checkReason ?? "проверка доступности не выполнялась");
        return checkOk.Value
            ? ComponentFact.Yes("проверка пройдена")
            : ComponentFact.No("проверка не пройдена" + (checkReason is null ? string.Empty : ": " + checkReason));
    }

    /// <summary>Сборка всех трёх фактов сразу.</summary>
    public static ComponentFacts Build(
        bool found, bool searchPerformed, string? path, string? sourceText,
        string? observed, bool moduleRuntimeAvailable,
        bool? checkOk, string? checkReason) =>
        new(
            BuildFiles(found, searchPerformed, path, sourceText),
            BuildProcess(observed, moduleRuntimeAvailable),
            BuildAvailability(checkOk, checkReason));
}