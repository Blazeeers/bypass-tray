using BypassTray.Application.Components;
using BypassTray.Application.Settings;

namespace BypassTray.Application.Onboarding;

/// <summary>Шаги мастера первого запуска.</summary>
public enum OnboardingStep
{
    Welcome,
    Core,
    Components,
    Check,
    Done,
}

/// <summary>
/// Правила показа мастера: пока OnboardingCompleted != true — показывать при каждом
/// запуске (независимо от заполненности путей: старые настройки с путями тоже должны
/// один раз увидеть мастер); после завершения/пропуска — не показывать.
/// </summary>
public static class OnboardingRules
{
    public static bool ShouldShow(ClientSettings settings, bool settingsFileExisted) =>
        !settings.OnboardingCompleted;
}

/// <summary>Пункт индикатора шагов мастера.</summary>
public sealed record OnboardingStepInfo(OnboardingStep Step, string Title, int Number);

/// <summary>
/// Запись результатов мастера в настройки (общая логика Finish/Skip, тестируема без UI):
/// найденные пути становятся CoreExePath/CoreDir/TestDir/UpdaterExePath. Пустые значения
/// не затирают существующие; TestDir обновляется, если был пуст или совпадал со старым CoreDir.
/// </summary>
public static class WizardSettingsApplier
{
    public static void Apply(
        ClientSettings settings,
        string? coreExeText,
        string? dataDirText,
        string defaultDataDir,
        string? updaterExePath)
    {
        if (!string.IsNullOrWhiteSpace(coreExeText))
            settings.CoreExePath = coreExeText.Trim();
        var coreDir = string.IsNullOrWhiteSpace(dataDirText) ? defaultDataDir : dataDirText.Trim();
        var previousCoreDir = settings.CoreDir;
        var previousTestDir = settings.TestDir;
        settings.CoreDir = coreDir;
        if (string.IsNullOrWhiteSpace(previousTestDir) || previousTestDir == previousCoreDir)
            settings.TestDir = coreDir;
        if (string.IsNullOrWhiteSpace(settings.UpdaterExePath) && !string.IsNullOrWhiteSpace(updaterExePath))
            settings.UpdaterExePath = updaterExePath.Trim();
    }
}

/// <summary>Логика шагов мастера: переходы, пропуск, завершение (тестируемо без UI).</summary>
public sealed class OnboardingController
{
    public static IReadOnlyList<OnboardingStepInfo> Steps { get; } =
    [
        new(OnboardingStep.Welcome, "Добро пожаловать", 1),
        new(OnboardingStep.Core, "Ядро", 2),
        new(OnboardingStep.Components, "Компоненты", 3),
        new(OnboardingStep.Check, "Проверка", 4),
        new(OnboardingStep.Done, "Готово", 5),
    ];

    public OnboardingStep Current { get; private set; } = OnboardingStep.Welcome;

    public bool CanGoBack => Current != OnboardingStep.Welcome;

    /// <summary>«Далее» доступен на всех шагах кроме последнего: ошибка проверки не блокирует переход.</summary>
    public bool CanGoNext => Current != OnboardingStep.Done;

    /// <summary>«Пропустить» — на шагах, которые не обязательны (компоненты, проверка).</summary>
    public bool CanSkip => Current is OnboardingStep.Components or OnboardingStep.Check;

    public void Next()
    {
        if (Current == OnboardingStep.Done)
            return;
        Current++;
    }

    public void Back()
    {
        if (Current == OnboardingStep.Welcome)
            return;
        Current--;
    }

    public void Skip()
    {
        if (CanSkip)
            Current = OnboardingStep.Done;
    }

    /// <summary>Завершение мастера: OnboardingCompleted=true и сохранение (колбэк в UI-слое).</summary>
    public void Finish(ClientSettings settings, Action onFinished)
    {
        settings.OnboardingCompleted = true;
        Current = OnboardingStep.Done;
        onFinished();
    }
}

/// <summary>Строка компонента в мастере/на экране: состояние, путь, источник, версия, действия.</summary>
public sealed record WizardComponentRow(
    string ComponentId,
    string Title,
    bool Found,
    string? Path,
    string SourceText,
    string? Version,
    bool IsServiceModule,
    bool HasDownloadSource,
    bool IsInstalled,
    // Пакет C2 (п.3): источник поиска сохраняется — «Использовать» записывает честный источник,
    // а не «ручной выбор» (ручной — только кнопка «Указать файл…»); значение по умолчанию —
    // для строк без поиска (не найден/установлен).
    ComponentSource Source = ComponentSource.AppDirectory)
{
    public string StateText => Found
        ? (IsInstalled ? "установлен" : "найден")
        : "не найден";

    public string DetailText => Found
        ? $"{Path} ({SourceText}{(Version is null ? string.Empty : ", версия " + Version)})"
        : HasDownloadSource
            ? "не найден — можно загрузить или указать файл"
            : "не найден — автозагрузка недоступна, укажите файл вручную" + ServiceHint;

    private string ServiceHint => IsServiceModule
        ? "; после установки включается на экране «Модули»"
        : string.Empty;
}

/// <summary>Важность строки проверки: успех / нейтральное «необязательно» / ошибка.</summary>
public enum WizardCheckSeverity
{
    Ok,
    Warn,
    Error,
}

/// <summary>Строка проверки подключения (с пояснением и значком по важности).</summary>
public sealed record WizardCheckRow(string Name, WizardCheckSeverity Severity, string Detail)
{
    public WizardCheckRow(string Name, bool Ok, string Detail)
        : this(Name, Ok ? WizardCheckSeverity.Ok : WizardCheckSeverity.Error, Detail)
    {
    }
}

/// <summary>Итоговый текст мастера: ядро, каталог данных, компоненты, подсказка следующего шага.</summary>
public sealed record WizardSummary(string CoreText, string DataDirText, string ComponentsText, string HintText);

/// <summary>Сборка строк компонента из результатов поиска (общая логика мастера и экрана «Компоненты»).</summary>
public static class WizardComponentRows
{
    public static WizardComponentRow FromHit(
        ComponentSpec spec,
        ComponentHit hit,
        ClientSettings settings,
        Func<ComponentSpec, bool>? hasDownloadSource = null)
    {
        var installed = settings.Components.Installed.FirstOrDefault(r => r.Id == spec.Id);
        var found = hit.Found || installed is not null;
        return new WizardComponentRow(
            spec.Id,
            spec.DisplayName,
            found,
            installed?.Path ?? hit.Path,
            installed is not null ? "установлен приложением" : hit.SourceText,
            installed?.Version ?? hit.Version,
            spec.IsServiceModule,
            hasDownloadSource?.Invoke(spec) ?? ComponentInstaller.ResolveSources(spec.Id, settings).Count > 0,
            installed is not null,
            hit.Source);
    }

    public static string BuildSummaryText(IReadOnlyList<WizardComponentRow> rows)
    {
        var missing = rows.Where(r => !r.Found).Select(r => r.Title).ToList();
        return missing.Count == 0
            ? "Комплект готов."
            : "Не хватает: " + string.Join(", ", missing) + ".";
    }
}