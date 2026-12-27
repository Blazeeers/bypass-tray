namespace BypassTray.Application.Components;

/// <summary>Откуда найден компонент (источник поиска).</summary>
public enum ComponentSource
{
    AppDirectory,
    LocalAppDataComponents,
    LegacyZapret,
    CoreKitNeighbors,
    PathDirectory,
    TypicalDirectory,
    Registry,
    Manual,
    Installed,
}

/// <summary>Результат поиска одного компонента: найдено/не найдено, путь, источник, версия, размер, дата.</summary>
public sealed record ComponentHit(
    string ComponentId,
    bool Found,
    string? Path,
    ComponentSource Source,
    string? Version,
    long? SizeBytes,
    DateTimeOffset? ModifiedUtc)
{
    public static ComponentHit NotFound(string componentId) =>
        new(componentId, false, null, ComponentSource.AppDirectory, null, null, null);

    /// <summary>Человекочитаемый источник («рядом с приложением», «PATH», «реестр» и т.п.).</summary>
    public string SourceText => Source switch
    {
        ComponentSource.AppDirectory => "рядом с приложением",
        ComponentSource.LocalAppDataComponents => "каталог компонентов приложения",
        ComponentSource.LegacyZapret => "установка zapret прежней версии",
        ComponentSource.CoreKitNeighbors => "комплект ядра / bin",
        ComponentSource.PathDirectory => "PATH",
        ComponentSource.TypicalDirectory => "типовые каталоги установки",
        ComponentSource.Registry => "реестр (Uninstall)",
        ComponentSource.Manual => "ручной выбор",
        ComponentSource.Installed => "установлен приложением",
        _ => "неизвестно",
    };
}

/// <summary>Прогресс поиска (для фона с индикатором, без блокировки UI).</summary>
public sealed record ComponentSearchProgress(string ComponentId, string Stage);

/// <summary>Параметры поиска: корни, глубина, таймаут, проба версий, ручной каталог.</summary>
public sealed class ComponentSearchOptions
{
    /// <summary>Каталоги приложения (рядом с EXE и в подпапке components\).</summary>
    public IReadOnlyList<string> AppDirectories { get; init; } = [];

    /// <summary>%LOCALAPPDATA%\BypassTray\components — каталог компонентов приложения.</summary>
    public string? ComponentsDirectory { get; init; }

    /// <summary>Каталоги установки zapret прежней версии приложения (строчный %LOCALAPPDATA%\bypass-tray\zapret).
    /// Пусто — локатор использует каталог по умолчанию; тесты подставляют свой.</summary>
    public IReadOnlyList<string> LegacyDirectories { get; init; } = [];

    /// <summary>Путь к bypass-manager.exe: соседние папки комплекта и bin рядом.</summary>
    public string? CoreExePath { get; init; }

    /// <summary>Каталоги из PATH.</summary>
    public IReadOnlyList<string> PathDirectories { get; init; } = [];

    /// <summary>Типовые каталоги установки (ProgramFiles и т.п., без путей конкретной машины).</summary>
    public IReadOnlyList<string> TypicalDirectories { get; init; } = [];

    /// <summary>Каталоги ручного выбора пользователя.</summary>
    public IReadOnlyList<string> ManualDirectories { get; init; } = [];

    /// <summary>Глубина рекурсии в типовых каталогах (не глубже 2–3 уровней).</summary>
    public int MaxDepth { get; init; } = 2;

    /// <summary>Общий таймаут поиска (асимптотически быстрый поиск).</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Проба версии (FileVersionInfo/имя файла, без запуска процессов): выключено по умолчанию.</summary>
    public bool ProbeVersions { get; init; }
}

/// <summary>Типовые каталоги поиска (generic, без хардкода путей конкретной машины).</summary>
public static class ComponentSearchRoots
{
    public static IReadOnlyList<string> PathDirectories() =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static IReadOnlyList<string> TypicalDirectories()
    {
        var list = new List<string>();
        void Add(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                list.Add(path!);
        }
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { } local
            ? Path.Combine(local, "Programs")
            : null);
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        return list;
    }
}

/// <summary>Запись реестра Uninstall (HKLM/HKCU ...CurrentVersion\Uninstall\*).</summary>
public sealed record UninstallEntry(string DisplayName, string? InstallLocation, string? DisplayVersion, string Hive);

/// <summary>Чтение ключей Uninstall (реализация — в App, интерфейс — в Application для тестов).</summary>
public interface IUninstallRegistryReader
{
    IReadOnlyList<UninstallEntry> Read();
}

/// <summary>Пустой читалка реестра (тесты и среды без реестра).</summary>
public sealed class EmptyUninstallRegistryReader : IUninstallRegistryReader
{
    public IReadOnlyList<UninstallEntry> Read() => [];
}

/// <summary>Проба версии исполняемого файла без запуска процессов (FileVersionInfo/имя файла).</summary>
public interface IVersionProber
{
    Task<string?> ProbeAsync(string exePath, CancellationToken cancellationToken);
}

/// <summary>Проба версии без данных (тесты и среда без информации о версии).</summary>
public sealed class NullVersionProber : IVersionProber
{
    public Task<string?> ProbeAsync(string exePath, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(null);
}