using BypassTray.Application.State;

namespace BypassTray.App;

/// <summary>
/// Чистая модель меню трея: активность пунктов по представлению состояния сеанса.
/// Пункты — явные намерения; «Подключиться к ядру» никогда не останавливает сеанс,
/// «Запустить»/«Остановить» не переключаются на противоположное (устаревшее меню
/// защищено повторной проверкой состояния в момент выполнения команды).
/// </summary>
public sealed record TrayMenuModel(bool ConnectEnabled, bool StartEnabled, bool StopEnabled)
{
    public static TrayMenuModel Build(SessionStatusPresentation presentation) => presentation.Action switch
    {
        SessionPrimaryAction.ConnectCore or SessionPrimaryAction.RefreshConnection => new(true, false, false),
        SessionPrimaryAction.StartSession => new(false, true, false),
        SessionPrimaryAction.StopSession => new(false, false, true),
        _ => new(false, false, false),
    };
}