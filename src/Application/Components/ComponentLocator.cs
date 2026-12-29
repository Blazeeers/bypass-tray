using System.Diagnostics;
using System.Text.RegularExpressions;

namespace BypassTray.Application.Components;

/// <summary>Поиск компонентов обходов на машине: без хардкода путей, в фоне, с прогрессом.</summary>
public interface IComponentLocator
{
    Task<IReadOnlyList<ComponentHit>> SearchAsync(
        ComponentSearchOptions options,
        IProgress<ComponentSearchProgress>? progress,
        CancellationToken cancellationToken);

    Task<ComponentHit> SearchOneAsync(
        string componentId,
        ComponentSearchOptions options,
        CancellationToken cancellationToken);
}

/// <summary>
/// Реализация поиска: источники — каталог приложения и components\, каталог компонентов
/// (%LOCALAPPDATA%\BypassTray\components), соседние папки комплекта ядра и bin рядом
/// с bypass-manager.exe, PATH, типовые каталоги установки (глубина ограничена),
/// ключи реестра Uninstall, каталоги ручного выбора. Каждый источник обёрнут в таймаут;
/// поиск выполняется асинхронно (вызывается из Task.Run в UI-слое), UI не блокируется.
/// </summary>
public sealed class ComponentLocator : IComponentLocator
{
    // «bin» в списке нет: типовой комплект ядра лежит в <каталог>\bin (UserProfile\kit\bin),
    // и пропуск bin терял реальные установки при обходе типовых каталогов.
    private static readonly string[] SkipDirectories =
        [".git", ".svn", ".hg", "node_modules", "$RECYCLE.BIN", "System Volume Information", "Windows", "obj"];

    private readonly IUninstallRegistryReader _registry;
    private readonly IVersionProber _prober;

    public ComponentLocator(IUninstallRegistryReader? registry = null, IVersionProber? prober = null)
    {
        _registry = registry ?? new EmptyUninstallRegistryReader();
        _prober = prober ?? new NullVersionProber();
    }

    public async Task<IReadOnlyList<ComponentHit>> SearchAsync(
        ComponentSearchOptions options,
        IProgress<ComponentSearchProgress>? progress,
        CancellationToken cancellationToken)
    {
        var results = new List<ComponentHit>();
        foreach (var spec in ComponentCatalog.All)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new ComponentSearchProgress(spec.Id, "поиск"));
            results.Add(await SearchCoreAsync(spec, options, cancellationToken));
        }
        return results;
    }

    public async Task<ComponentHit> SearchOneAsync(
        string componentId,
        ComponentSearchOptions options,
        CancellationToken cancellationToken)
    {
        var spec = ComponentCatalog.ById(componentId)
            ?? throw new ArgumentException($"Неизвестный компонент: {componentId}", nameof(componentId));
        return await SearchCoreAsync(spec, options, cancellationToken);
    }

    private async Task<ComponentHit> SearchCoreAsync(
        ComponentSpec spec,
        ComponentSearchOptions options,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(options.Timeout);
        var token = timeoutCts.Token;

        // Порядок источников — по приоритету (пакет C2, п.3): ручной выбор, каталог компонентов
        // приложения (%LOCALAPPDATA%\BypassTray\components — свежие бинарники), приложение,
        // комплект ядра, PATH, типовые, legacy-zapret (установка прежней версии — резерв), реестр.
        // Каталог компонентов первым: старые места (bypass-manager\bin, Program Files, Desktop)
        // не должны предлагаться, пока найден более подходящий комплект.
        var stages = new (ComponentSource Source, Func<Task<ComponentHit?>> Search)[]
        {
            (ComponentSource.Manual, () => SearchDirectoriesAsync(spec, options.ManualDirectories, depth: 1, options, token)),
            (ComponentSource.LocalAppDataComponents, () => SearchComponentsDirectoryAsync(spec, options, token)),
            (ComponentSource.AppDirectory, () => SearchAppDirectoriesAsync(spec, options, token)),
            (ComponentSource.CoreKitNeighbors, () => SearchCoreKitAsync(spec, options, token)),
            (ComponentSource.PathDirectory, () => SearchDirectoriesAsync(spec, options.PathDirectories, depth: 0, options, token)),
            (ComponentSource.TypicalDirectory, () => SearchTypicalAsync(spec, options, token)),
            (ComponentSource.LegacyZapret, () => spec.Id == ComponentCatalog.Zapret2
                ? SearchDirectoriesAsync(spec, LegacyZapretDirectories(options), depth: 1, options, token)
                : Task.FromResult<ComponentHit?>(null)),
            (ComponentSource.Registry, () => SearchRegistryAsync(spec, options, token)),
        };

        foreach (var (source, search) in stages)
        {
            token.ThrowIfCancellationRequested();
            ComponentHit? hit;
            try
            {
                hit = await search();
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                continue; // таймаут отдельного источника — переходим к следующему
            }
            catch (UnauthorizedAccessException)
            {
                continue; // нет доступа — источник пропускается
            }
            if (hit is not null)
                return hit with { Source = source };
        }
        return ComponentHit.NotFound(spec.Id);
    }

    private async Task<ComponentHit?> SearchAppDirectoriesAsync(ComponentSpec spec, ComponentSearchOptions options, CancellationToken token)
    {
        foreach (var appDir in options.AppDirectories)
        {
            var candidates = new List<string> { appDir };
            candidates.Add(Path.Combine(appDir, "components"));
            candidates.Add(Path.Combine(appDir, "components", spec.Id));
            var hit = await SearchDirectoriesAsync(spec, candidates, depth: 1, options, token);
            if (hit is not null)
                return hit;
        }
        return null;
    }

    private async Task<ComponentHit?> SearchComponentsDirectoryAsync(ComponentSpec spec, ComponentSearchOptions options, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(options.ComponentsDirectory))
            return null;
        var roots = new List<string>
        {
            Path.Combine(options.ComponentsDirectory, spec.Id),
            options.ComponentsDirectory,
        };
        return await SearchDirectoriesAsync(spec, roots, depth: 1, options, token);
    }

    /// <summary>%LOCALAPPDATA%\bypass-tray\zapret (и bin) — zapret прежней версии приложения
    /// (строчный каталог старого приложения). Тесты подставляют свой каталог через options.LegacyDirectories.</summary>
    private static IReadOnlyList<string> LegacyZapretDirectories(ComponentSearchOptions options)
    {
        if (options.LegacyDirectories.Count > 0)
            return options.LegacyDirectories;
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "bypass-tray", "zapret");
        return [root, Path.Combine(root, "bin")];
    }

    private async Task<ComponentHit?> SearchCoreKitAsync(ComponentSpec spec, ComponentSearchOptions options, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(options.CoreExePath))
            return null;
        var coreDir = Path.GetDirectoryName(options.CoreExePath);
        if (string.IsNullOrEmpty(coreDir) || !Directory.Exists(coreDir))
            return null;
        var roots = new List<string> { coreDir, Path.Combine(coreDir, "bin") };
        // Соседние папки комплекта ядра (../<kit>) и их bin.
        var parent = Directory.GetParent(coreDir);
        if (parent is not null)
        {
            foreach (var sibling in SafeEnumerateDirectories(parent.FullName))
            {
                roots.Add(sibling);
                roots.Add(Path.Combine(sibling, "bin"));
            }
        }
        return await SearchDirectoriesAsync(spec, roots, depth: 1, options, token);
    }

    private async Task<ComponentHit?> SearchTypicalAsync(ComponentSpec spec, ComponentSearchOptions options, CancellationToken token)
    {
        var depth = Math.Clamp(options.MaxDepth, 1, 3);
        foreach (var root in options.TypicalDirectories)
        {
            token.ThrowIfCancellationRequested();
            var hit = await SearchDirectoryTreeAsync(spec, root, depth, options, token);
            if (hit is not null)
                return hit;
        }
        return null;
    }

    private async Task<ComponentHit?> SearchRegistryAsync(ComponentSpec spec, ComponentSearchOptions options, CancellationToken token)
    {
        IReadOnlyList<UninstallEntry> entries;
        try
        {
            entries = _registry.Read();
        }
        catch (Exception)
        {
            return null; // реестр недоступен — не сбой поиска
        }
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (!NameMatches(entry.DisplayName, spec.Id))
                continue;
            if (!string.IsNullOrWhiteSpace(entry.InstallLocation) && Directory.Exists(entry.InstallLocation))
            {
                var hit = await SearchDirectoriesAsync(spec, [entry.InstallLocation!], depth: 1, options, token);
                if (hit is not null)
                    return hit;
            }
        }
        return null;
    }

    private static bool NameMatches(string displayName, string componentId) =>
        componentId switch
        {
            ComponentCatalog.TgWsProxy =>
                displayName.Contains("tg-ws-proxy", StringComparison.OrdinalIgnoreCase)
                || displayName.Contains("tgws", StringComparison.OrdinalIgnoreCase)
                || displayName.Contains("tg ws proxy", StringComparison.OrdinalIgnoreCase),
            ComponentCatalog.Zapret2 => displayName.Contains("zapret", StringComparison.OrdinalIgnoreCase),
            ComponentCatalog.SingBox => displayName.Contains("sing-box", StringComparison.OrdinalIgnoreCase)
                || displayName.Contains("singbox", StringComparison.OrdinalIgnoreCase),
            _ => displayName.Contains(componentId, StringComparison.OrdinalIgnoreCase),
        };

    private async Task<ComponentHit?> SearchDirectoriesAsync(
        ComponentSpec spec, IReadOnlyList<string> roots, int depth, ComponentSearchOptions options, CancellationToken token)
    {
        foreach (var root in roots)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                continue;
            var hit = await SearchDirectoryTreeAsync(spec, root, depth, options, token);
            if (hit is not null)
                return hit;
        }
        return null;
    }

    private async Task<ComponentHit?> SearchDirectoryTreeAsync(
        ComponentSpec spec, string root, int depth, ComponentSearchOptions options, CancellationToken token)
    {
        var stack = new Stack<(string Dir, int Level)>();
        stack.Push((root, 0));
        while (stack.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var (dir, level) = stack.Pop();
            string[] files;
            try
            {
                files = Directory.GetFiles(dir);
            }
            catch (Exception)
            {
                continue; // нет доступа — пропускаем каталог
            }
            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                if (ComponentCatalog.MatchesFileName(spec, name))
                    return await BuildHitAsync(spec, file, options, token);
            }
            if (level >= depth)
                continue;
            try
            {
                foreach (var sub in SafeEnumerateDirectories(dir))
                    stack.Push((sub, level + 1));
            }
            catch (Exception)
            {
                // нет доступа — пропускаем
            }
        }
        return null;
    }

    private async Task<ComponentHit> BuildHitAsync(ComponentSpec spec, string file, ComponentSearchOptions options, CancellationToken token)
    {
        string? version = null;
        // Проба только у движков (xray/sing-box/bypass-manager): сервисные модули (zapret2,
        // tg-ws-proxy) и сопутствующие не пробуем — чужие EXE не запускаются в принципе.
        if (options.ProbeVersions && spec.ProbeVersion && file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                version = await _prober.ProbeAsync(file, token);
            }
            catch (Exception)
            {
                version = null; // проба не удалась — версия «нет данных»
            }
        }
        FileInfo? info = null;
        try
        {
            info = new FileInfo(file);
        }
        catch (Exception)
        {
            info = null;
        }
        return new ComponentHit(
            spec.Id,
            true,
            file,
            ComponentSource.AppDirectory, // источник подставит вызвавший слой; здесь — базовый
            version,
            info?.Length,
            info is null ? null : new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string dir)
    {
        var result = new List<string>();
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (SkipDirectories.Contains(name, StringComparer.OrdinalIgnoreCase))
                    continue;
                if (name.StartsWith('.') || name.StartsWith('$'))
                    continue;
                result.Add(sub);
            }
        }
        catch (Exception)
        {
            // нет доступа — пустой список
        }
        return result;
    }
}

/// <summary>
/// Проба версии БЕЗ запуска процессов: FileVersionInfo.GetVersionInfo(path); если версия
/// пуста — разбор имени файла (xray-25.1.2 / sing-box-1.11.0). Process.Start не вызывается;
/// на пустом/битом/отсутствующем файле — «неизвестна» (null), без исключений.
/// </summary>
public sealed class FileVersionVersionProber : IVersionProber
{
    private const int MaxVersionLength = 120;

    private static readonly Regex VersionFromName = new(
        @"^(?<name>.+?)[-_ ](?<version>\d+(?:\.\d+)+(?:[-+][0-9A-Za-z.]+)?)$",
        RegexOptions.CultureInvariant);

    public Task<string?> ProbeAsync(string exePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Probe(exePath));
    }

    private static string? Probe(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var info = FileVersionInfo.GetVersionInfo(path);
            var version = FirstNonEmpty(info.FileVersion, info.ProductVersion) ?? VersionFromFileName(path);
            if (string.IsNullOrWhiteSpace(version))
                return null;
            version = version.Trim();
            return version.Length > MaxVersionLength ? version[..MaxVersionLength] : version;
        }
        catch (Exception)
        {
            return null; // битый/недоступный файл — версия «неизвестна», без исключений
        }
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private static string? VersionFromFileName(string path)
    {
        var match = VersionFromName.Match(Path.GetFileNameWithoutExtension(path));
        return match.Success ? match.Groups["version"].Value : null;
    }
}