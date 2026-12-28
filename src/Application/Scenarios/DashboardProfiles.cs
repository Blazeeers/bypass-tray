using System.IO;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Settings;

namespace BypassTray.Application.Scenarios;

/// <summary>Состояние плитки профиля на главной.</summary>
public enum DashboardProfileTileState
{
    /// <summary>Список профилей ещё не загружен — это не «профиль недоступен».</summary>
    Loading,

    /// <summary>Профиль есть в данных и не активен.</summary>
    Ok,

    /// <summary>Профиль активен (галочка и текст «Активен»).</summary>
    Active,

    /// <summary>Подтверждённое отсутствие профиля в текущих данных (замена или открепление).</summary>
    Unavailable,

    /// <summary>Плитка привязана к другому каталогу данных (другая установка/копия с тем же id).</summary>
    Foreign,
}

/// <summary>Статус применения профиля с главной.</summary>
public enum DashboardProfileApplyStatus
{
    Applied,
    NotApplied,
    Busy,
    CoreOffline,
    ProfileMissing,
    /// <summary>Плитка привязана к другому каталогу данных — применение не отправлено.</summary>
    SourceMismatch,
    Error,
}

/// <summary>
/// Идентификатор источника данных плитки (P1-4): каталог данных, к которому плитка привязана.
/// Нормализация — полный путь без хвостового разделителя (корень диска сохраняется);
/// сравнение — без учёта регистра и разделителей «\»/«/».
/// </summary>
public static class DashboardProfileSource
{
    public static string Normalize(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
            return string.Empty;
        var full = Path.GetFullPath(dir.Trim());
        // Хвостовой разделитель снимаем, кроме корня диска («C:\» — длина 3).
        if (full.Length > 3 && (full[^1] == '\\' || full[^1] == '/'))
            full = full.TrimEnd('\\', '/');
        return full;
    }

    public static bool Matches(string? left, string? right) =>
        string.Equals(Normalize(left).Replace('/', '\\'), Normalize(right).Replace('/', '\\'),
            StringComparison.OrdinalIgnoreCase);

    public static string SourceMismatchMessage(string? expectedSource) =>
        $"Плитка привязана к другому каталогу данных ({Normalize(expectedSource)}). "
        + "Перепривяжите её к текущему каталогу или открепите — профиль не применён.";
}

/// <summary>Итог применения профиля с главной.</summary>
public sealed record DashboardProfileApplyResult(DashboardProfileApplyStatus Status, string Message)
{
    public bool Success => Status == DashboardProfileApplyStatus.Applied;
}

/// <summary>
/// Чистая логика плитки профиля: состояние (незагруженный список ≠ подтверждённое отсутствие)
/// и подпись (собственная сохраняется; стандартная следует за текущим именем после переименования).
/// Плитка, привязанная к другому каталогу данных (P1-4), — Foreign: данные чужого каталога не читаются.
/// </summary>
public static class DashboardProfileTileModel
{
    public static DashboardProfileTileState ResolveState(
        RoutingProfilesData data, bool profilesLoaded, string profileId, string activeId) =>
        ResolveState(data, profilesLoaded, profileId, activeId, null, null);

    public static DashboardProfileTileState ResolveState(
        RoutingProfilesData data, bool profilesLoaded, string profileId, string activeId,
        string? tileSource, string? currentSource)
    {
        // Пустой tileSource (старые раскладки) = привязана к текущему каталогу (миграция).
        if (!string.IsNullOrWhiteSpace(tileSource) && !DashboardProfileSource.Matches(tileSource, currentSource))
            return DashboardProfileTileState.Foreign; // важнее Loading/Unavailable
        if (!profilesLoaded)
            return DashboardProfileTileState.Loading;
        if (!data.Profiles.ContainsKey(profileId))
            return DashboardProfileTileState.Unavailable;
        return profileId == activeId ? DashboardProfileTileState.Active : DashboardProfileTileState.Ok;
    }

    /// <summary>
    /// Подпись плитки: собственная сохраняется; стандартная — текущее имя профиля (обновляется
    /// после переименования). Пока список не загружен, показывается идентификатор (не «недоступен»).
    /// </summary>
    public static string ResolveLabel(RoutingProfilesData data, bool profilesLoaded, string profileId, string? customLabel) =>
        ResolveLabel(data, profilesLoaded, profileId, customLabel, null, null);

    public static string ResolveLabel(
        RoutingProfilesData data, bool profilesLoaded, string profileId, string? customLabel,
        string? tileSource, string? currentSource)
    {
        if (!string.IsNullOrWhiteSpace(customLabel))
            return customLabel.Trim();
        // Иностранная плитка: имя из текущего каталога может совпасть случайно — показываем идентификатор.
        if (!string.IsNullOrWhiteSpace(tileSource) && !DashboardProfileSource.Matches(tileSource, currentSource))
            return profileId;
        if (data.Profiles.TryGetValue(profileId, out var profile))
            return profile.Name;
        // Конкретный текст: какая сущность и какой id отсутствуют (пакет 4: плитка — профиль
        // маршрутизации; шапка — профиль подключения; одно слово «Профиль» противоречило бы шапке).
        return profilesLoaded ? $"Профиль маршрутизации «{profileId}» недоступен" : profileId;
    }
}

/// <summary>
/// Применение профиля с плитки главной: через существующий SwitchActivePatch после проверки
/// доступности и актуальной версии (свежее чтение settings.get); ожидание показывается флагом
/// вызывающей стороны; двойная запись исключается (Interlocked); результат подтверждается
/// повторным чтением. При отключённом ядре применение не отправляется (отложенного применения нет).
/// </summary>
public sealed class DashboardProfileService
{
    private readonly ICoreGateway _gateway;
    private readonly RoutingProfilesEditor _editor;
    private int _applying;

    public DashboardProfileService(ICoreGateway gateway)
    {
        _gateway = gateway;
        _editor = new RoutingProfilesEditor(gateway);
    }

    public async Task<DashboardProfileApplyResult> ApplyAsync(string profileId, CancellationToken cancellationToken) =>
        await ApplyAsync(profileId, null, () => null, cancellationToken);

    /// <summary>
    /// Применение с проверкой источника (P1-4): ожидаемый источник плитки сверяется с текущим
    /// до чтения и повторно после свежего чтения (каталог мог смениться, пока шла загрузка).
    /// При расхождении — SourceMismatch и ни одной записи; пустой ожидаемый источник = текущий каталог.
    /// </summary>
    public async Task<DashboardProfileApplyResult> ApplyAsync(
        string profileId, string? expectedSource, Func<string?> currentSource, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(profileId))
            return new DashboardProfileApplyResult(DashboardProfileApplyStatus.NotApplied, "Профиль не выбран.");
        if (!_gateway.IsConnected)
            return new DashboardProfileApplyResult(DashboardProfileApplyStatus.CoreOffline,
                "Ядро не подключено — применение профиля не отправлено.");
        if (Interlocked.Exchange(ref _applying, 1) == 1)
            return new DashboardProfileApplyResult(DashboardProfileApplyStatus.Busy,
                "Применение уже выполняется — дождитесь окончания.");
        try
        {
            if (!SourceMatches(expectedSource, currentSource))
                return SourceMismatch(expectedSource);

            RoutingProfilesData data;
            try
            {
                data = await _editor.LoadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (CoreCallException ex)
            {
                return new DashboardProfileApplyResult(DashboardProfileApplyStatus.Error,
                    "Не удалось проверить профиль: " + ex.Error.Message);
            }

            // Каталог мог смениться, пока шла загрузка: сверка повторяется перед записью.
            if (!SourceMatches(expectedSource, currentSource))
                return SourceMismatch(expectedSource);

            // Доступность и привязка: профиль ищется строго по id в текущих данных (не подбирается по имени);
            // id из другой установки здесь не проходит.
            if (!data.Profiles.ContainsKey(profileId))
                return new DashboardProfileApplyResult(DashboardProfileApplyStatus.ProfileMissing,
                    $"Профиль «{profileId}» недоступен в текущих данных — замените плитку или открепите её.");

            var outcome = await _editor
                .WriteAsync(RoutingProfilesEditor.SwitchActivePatch(profileId),
                    $"Активный профиль: {profileId}", cancellationToken)
                .ConfigureAwait(false);
            if (!outcome.Success)
                return new DashboardProfileApplyResult(DashboardProfileApplyStatus.NotApplied, outcome.Message);

            // Подтверждение результата повторным чтением.
            var after = await _editor.LoadAsync(cancellationToken).ConfigureAwait(false);
            return after.Active == profileId
                ? new DashboardProfileApplyResult(DashboardProfileApplyStatus.Applied,
                    $"Профиль «{profileId}» применён; повторное чтение подтвердило активный профиль.")
                : new DashboardProfileApplyResult(DashboardProfileApplyStatus.NotApplied,
                    "Ядро подтвердило другое состояние: "
                    + (after.Active.Length > 0 ? after.Active : "стандартная политика") + ".");
        }
        catch (CoreCallException ex)
        {
            return new DashboardProfileApplyResult(DashboardProfileApplyStatus.Error,
                "Ошибка применения профиля: " + ex.Error.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _applying, 0);
        }
    }

    // Пустой ожидаемый источник = плитка привязана к текущему каталогу (старые раскладки);
    // пустой текущий (делегат вернул ""/null) при непустом ожидаемом — чужой источник не пропускается.
    private static bool SourceMatches(string? expectedSource, Func<string?> currentSource) =>
        string.IsNullOrWhiteSpace(expectedSource) || DashboardProfileSource.Matches(expectedSource, currentSource());

    private static DashboardProfileApplyResult SourceMismatch(string? expectedSource) =>
        new(DashboardProfileApplyStatus.SourceMismatch, DashboardProfileSource.SourceMismatchMessage(expectedSource));
}