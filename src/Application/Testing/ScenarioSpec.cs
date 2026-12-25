namespace BypassTray.Application.Testing;

/// <summary>Режим испытания: автоматический без сети / интеграционный с демоном / контролируемый стенд / ручной.</summary>
public enum TestMode
{
    AutoNoNetwork,
    IntegrationDaemon,
    ControlledBench,
    Manual,
}

/// <summary>Результат сценария: пройден / провален / пропущен / не проверен (с причиной).</summary>
public enum TestRunStatus
{
    Passed,
    Failed,
    Skipped,
    NotVerified,
}

/// <summary>
/// Описание испытания T01..T19 (ТЗ этап 8): структура «предусловия → исходный снимок →
/// действие → ожидание с таймаутом → проба → сравнение → восстановление → проверка очистки»,
/// режим и связанные тесты. Исполняемые сценарии реализуются в тестах (tests/Unit, tests/Integration).
/// </summary>
public sealed record ScenarioSpec(
    string Id,
    string Title,
    string Preconditions,
    string Action,
    string Expectation,
    string Probe,
    string Compare,
    string Restore,
    string Cleanup,
    TestMode Mode,
    IReadOnlyList<string> RelatedTests,
    string? NotVerifiedReason);