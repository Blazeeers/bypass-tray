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
}

/// <summary>Статус применения профиля с главной.</summary>
public enum DashboardProfileApplyStatus
{
    Applied,
    NotApplied,
    Busy,
    CoreOffline,
    ProfileMissing,
    Error,
}

/// <summary>Итог применения профиля с главной.</summary>
public sealed record DashboardProfileApplyResult(DashboardProfileApplyStatus Status, string Message)
{
    public bool Success => Status == DashboardProfileApplyStatus.Applied;
}

/// <summary>
/// Чистая логика плитки профиля: состояние (незагруженный список ≠ подтверждённое отсутствие)
/// и подпись (собственная сохраняется; стандартная следует за текущим именем после переименования).
/// </summary>
public static class DashboardProfileTileModel
{
    public static DashboardProfileTileState ResolveState(
        RoutingProfilesData data, bool profilesLoaded, string profileId, string activeId)
    {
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
    public static string ResolveLabel(RoutingProfilesData data, bool profilesLoaded, string profileId, string? customLabel)
    {
        if (!string.IsNullOrWhiteSpace(customLabel))
            return customLabel.Trim();
        if (data.Profiles.TryGetValue(profileId, out var profile))
            return profile.Name;
        return profilesLoaded ? "Профиль недоступен" : profileId;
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

    public async Task<DashboardProfileApplyResult> ApplyAsync(string profileId, CancellationToken cancellationToken)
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
}