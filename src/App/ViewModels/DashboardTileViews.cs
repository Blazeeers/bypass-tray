using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using BypassTray.Application.Scenarios;
using BypassTray.Application.Settings;

namespace BypassTray.App.ViewModels;

/// <summary>
/// Плитка главной в представлении: тип, заголовок (с учётом подписи и скрытия), размер,
/// типизированное содержимое (профиль, действия). Одинаковые плитки используют общие
/// источники данных VM (граф, тексты сводок) — отдельных таймеров на кнопки нет.
/// </summary>
public sealed class DashboardTileView
{
    public DashboardTileView(
        string instanceId, string kind, string kindTitle, string title,
        bool hideTitle, string icon, DashboardSpan span, bool isKnownKind)
    {
        InstanceId = instanceId;
        Kind = kind;
        KindTitle = kindTitle;
        Title = title;
        HideTitle = hideTitle;
        Icon = icon;
        Span = span;
        IsKnownKind = isKnownKind;
        ColumnSpan = DashboardRowGrouping.ColumnSpan(span);
    }

    public string InstanceId { get; }
    public string Kind { get; }
    public string KindTitle { get; }
    public string Title { get; }
    public bool HideTitle { get; }
    public string Icon { get; }
    public DashboardSpan Span { get; }
    public bool IsKnownKind { get; }

    /// <summary>VM окна: доступ к командам из контекстных меню (popup — вне дерева окна).</summary>
    public MainViewModel? Owner { get; set; }

    /// <summary>Ширина в колонках сетки главной (1/2/4).</summary>
    public int ColumnSpan { get; }

    /// <summary>Начальная колонка в строке (выставляется при группировке строк).</summary>
    public int ColumnStart { get; set; }

    /// <summary>Содержимое плитки профиля (kind=profile).</summary>
    public DashboardProfileTileView? Profile { get; set; }

    /// <summary>Содержимое группы избранных (kind=profiles).</summary>
    public DashboardProfilesGroupView? ProfilesGroup { get; set; }

    /// <summary>Кнопка действия (kind=action).</summary>
    public DashboardActionTileView? Action { get; set; }

    /// <summary>Кнопки действий (kind=actions).</summary>
    public IReadOnlyList<DashboardActionTileView> Actions { get; set; } = [];

    /// <summary>Плитка «Действие» с доступным действием (пакет 6: кнопка видна только при наличии действия).</summary>
    public bool HasAction => Kind == DashboardKindCatalog.ActionKind && Action is not null;

    /// <summary>Пустая плитка «Действие»: показываем подпись «нет действий», а не пустую кнопку.</summary>
    public bool IsActionEmpty => Kind == DashboardKindCatalog.ActionKind && Action is null;

    /// <summary>Панель действий с хотя бы одной кнопкой.</summary>
    public bool HasActions => Kind == DashboardKindCatalog.ActionsKind && Actions.Count > 0;

    /// <summary>Пустая панель действий: подпись «нет действий» вместо пустого контейнера.</summary>
    public bool IsActionsEmpty => Kind == DashboardKindCatalog.ActionsKind && Actions.Count == 0;
}

/// <summary>Плитка одного профиля маршрутизации: подпись, состояние («Активен»/«Профиль маршрутизации недоступен»), ожидание применения.</summary>
public sealed class DashboardProfileTileView : INotifyPropertyChanged
{
    private bool _isApplying;

    public DashboardProfileTileView(string instanceId, string profileId, string label, DashboardProfileTileState state)
    {
        InstanceId = instanceId;
        ProfileId = profileId;
        Label = label;
        State = state;
    }

    public string InstanceId { get; }
    public string ProfileId { get; }
    public string Label { get; }
    public DashboardProfileTileState State { get; }

    /// <summary>Каталог данных, к которому привязана плитка («source»; пусто — текущий каталог).</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>VM окна: доступ к командам из контекстных меню (popup — вне дерева окна).</summary>
    public MainViewModel? Owner { get; set; }

    public bool IsApplying
    {
        get => _isApplying;
        set { if (_isApplying != value) { _isApplying = value; Raise(nameof(IsApplying)); } }
    }

    public bool IsActive => State == DashboardProfileTileState.Active;
    public bool IsUnavailable => State == DashboardProfileTileState.Unavailable;
    public bool IsLoading => State == DashboardProfileTileState.Loading;
    public bool IsForeign => State == DashboardProfileTileState.Foreign;

    /// <summary>Кнопка применения: плитка из чужого каталога не применяется (перепривязка — через меню).</summary>
    public bool CanApply => !IsForeign;

    public string StateText => State switch
    {
        DashboardProfileTileState.Loading => "Список профилей ещё не загружен",
        // Пакет 4: конкретный текст — плитка показывает профиль маршрутизации (routing_profiles),
        // шапка — профиль подключения (active_profile); отсутствие не должно читаться как «профиль недоступен» у сеанса.
        DashboardProfileTileState.Unavailable => $"Профиль маршрутизации «{ProfileId}» недоступен",
        DashboardProfileTileState.Foreign => "Из другого каталога данных — нажмите «Привязать» или открепите",
        _ => string.Empty,
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Группа избранных профилей: закреплённые плитки; пусто — «Выбрать профили».</summary>
public sealed class DashboardProfilesGroupView
{
    public DashboardProfilesGroupView(string instanceId, IReadOnlyList<DashboardProfileTileView> tiles)
    {
        InstanceId = instanceId;
        Tiles = tiles;
    }

    public string InstanceId { get; }
    public IReadOnlyList<DashboardProfileTileView> Tiles { get; }
    public bool HasSelection => Tiles.Count > 0;
}

/// <summary>Кнопка действия из каталога существующих команд.</summary>
public sealed class DashboardActionTileView
{
    public DashboardActionTileView(string instanceId, DashboardAction action, string source = "")
    {
        InstanceId = instanceId;
        Action = action;
        Source = source;
    }

    public string InstanceId { get; }
    public DashboardAction Action { get; }
    public bool IsDangerous => Action.IsDangerous;

    /// <summary>
    /// Каталог данных, к которому привязана сама ссылка (опция «source» элемента / «sources» панели);
    /// пусто — ссылка не привязана (старая): применение требует повторного выбора профиля.
    /// </summary>
    public string Source { get; }
}

/// <summary>Строка сетки главной: плитки в одной строке (группировка по размерам).</summary>
public sealed record DashboardRowView(IReadOnlyList<DashboardTileView> Tiles);