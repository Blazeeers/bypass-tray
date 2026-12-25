namespace BypassTray.App.ViewModels;

/// <summary>Класс тоста: успех / ошибка / информация.</summary>
public enum ToastKind
{
    Success,
    Error,
    Info,
}

/// <summary>Уведомление в правом нижнем углу (исчезает через ~4 с; ошибка — с кнопками действий).</summary>
public sealed record Toast(int Id, string Message, ToastKind Kind)
{
    /// <summary>Символ дублирует цвет (как у статусов): ✓ / ✕ / ℹ.</summary>
    public string Symbol => Kind switch
    {
        ToastKind.Success => "✓",
        ToastKind.Error => "✕",
        _ => "ℹ",
    };
}