using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Input;
using BypassTray.Application.Scenarios;
using BypassTray.Application.Settings;

namespace BypassTray.App.ViewModels;

/// <summary>
/// Редактор «Настроить главную» (этап 3А): правки идут в копию активной раскладки;
/// «Готово» атомарно сохраняет локальный снимок, «Отмена» возвращает прежний вид.
/// Галерея с поиском, добавление через плюс, перенос стрелками, размеры (неподходящие
/// отключены с объяснением), подпись, значок, скрытие заголовка, удаление, отмена
/// последнего изменения. Все сетевые команды в редакторе отключены (IsEditorMode).
/// </summary>
public sealed class DashboardBuilderViewModel : INotifyPropertyChanged
{
    private readonly MainViewModel _vm;
    private DashboardLayoutDef _draft;
    private string _originalJson;
    private readonly Stack<string> _undo = [];
    private string _searchText = string.Empty;
    private string? _selectedInstanceId;
    private string _selectedPresetId = DashboardPresets.SimpleId;
    private string _presetPreviewText = string.Empty;
    private string _statusText = string.Empty;
    private string _layoutNameText = string.Empty;
    private string? _selectedViewId;

    public DashboardBuilderViewModel(MainViewModel vm)
    {
        _vm = vm;
        _draft = vm.GetActiveLayoutForBuilder().Clone();
        _originalJson = JsonSerializer.Serialize(_draft);
        _selectedViewId = _draft.Id;
        RefreshPresetPreview();
        AddKindCommand = new RelayCommandParam<string>(AddKind, _ => true);
        RemoveItemCommand = new RelayCommandParam<string>(RemoveItemById, _ => true);
        MoveItemUpCommand = new RelayCommandParam<string>(id => MoveItemById(id, -1), _ => true);
        MoveItemDownCommand = new RelayCommandParam<string>(id => MoveItemById(id, +1), _ => true);
        SelectItemCommand = new RelayCommandParam<string>(SelectItem, _ => true);
        SetSpanCommand = new RelayCommandParam<string>(SetSpanById, _ => true);
        RefreshProfilesCommand = new RelayCommand(() => RefreshProfilesRequested?.Invoke());
        UndoCommand = new RelayCommand(Undo);
        DoneCommand = new RelayCommand(Done);
        CancelCommand = new RelayCommand(Cancel);
        ApplyPresetCommand = new RelayCommand(ApplyPreset);
        SavePresetAsCommand = new RelayCommand(() => SavePresetAs(CopyName()));
        SwitchToSelectedViewCommand = new RelayCommand(SwitchToSelectedView);
        CopyActiveLayoutCommand = new RelayCommand(() => _vm.CopyActiveLayout(CopyName()));
        RenameActiveLayoutCommand = new RelayCommand(() => _vm.RenameActiveLayout(RenameName()));
        DeleteActiveLayoutCommand = new RelayCommand(DeleteActiveLayout);
        ResetActiveLayoutCommand = new RelayCommand(ResetActiveLayout);
    }

    private string CopyName() =>
        string.IsNullOrWhiteSpace(_layoutNameText) ? _draft.Name + " (копия)" : _layoutNameText.Trim();

    private string RenameName() =>
        string.IsNullOrWhiteSpace(_layoutNameText) ? _draft.Name : _layoutNameText.Trim();

    private void RemoveItemById(string instanceId)
    {
        _selectedInstanceId = instanceId;
        RemoveSelected();
    }

    private void MoveItemById(string instanceId, int delta)
    {
        _selectedInstanceId = instanceId;
        MoveSelected(delta);
    }

    private void SetSpanById(string spanValue)
    {
        if (_selectedInstanceId is null)
            return;
        if (!DashboardSpanParsing.TryParse(spanValue, out var span))
            return;
        SetSpan(_selectedInstanceId, span);
    }

    /// <summary>Все виды (готовые + пользовательские) для «Переключить».</summary>
    public IReadOnlyList<MainViewModel.LayoutOption> Views => _vm.PinLayoutOptions;

    public string? SelectedViewId
    {
        get => _selectedViewId;
        set { _selectedViewId = value; Raise(); }
    }

    /// <summary>Имя для копии/переименования (поле в окне).</summary>
    public string LayoutNameText
    {
        get => _layoutNameText;
        set { _layoutNameText = value; Raise(); }
    }

    /// <summary>Переключение вида: готовый — через предпросмотр («Заменить вид»), пользовательский — черновик перезагружается.</summary>
    private void SwitchToSelectedView()
    {
        if (_selectedViewId is null)
            return;
        if (DashboardPresets.IsPresetId(_selectedViewId))
        {
            SelectedPresetId = _selectedViewId;
            ApplyPreset();
            return;
        }
        _vm.SetActiveLayout(_selectedViewId);
        _draft = _vm.GetActiveLayoutForBuilder().Clone();
        _originalJson = JsonSerializer.Serialize(_draft);
        _selectedInstanceId = null;
        StatusText = "Вид переключён: «" + _draft.Name + "».";
        RaiseAll();
    }

    public RelayCommandParam<string> AddKindCommand { get; }
    public RelayCommandParam<string> RemoveItemCommand { get; }
    public RelayCommandParam<string> MoveItemUpCommand { get; }
    public RelayCommandParam<string> MoveItemDownCommand { get; }
    public RelayCommandParam<string> SelectItemCommand { get; }
    public RelayCommandParam<string> SetSpanCommand { get; }
    public RelayCommand RefreshProfilesCommand { get; }
    public RelayCommand UndoCommand { get; }
    public RelayCommand DoneCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand ApplyPresetCommand { get; }
    public RelayCommand SavePresetAsCommand { get; }
    public RelayCommand SwitchToSelectedViewCommand { get; }
    public RelayCommand CopyActiveLayoutCommand { get; }
    public RelayCommand RenameActiveLayoutCommand { get; }
    public RelayCommand DeleteActiveLayoutCommand { get; }
    public RelayCommand ResetActiveLayoutCommand { get; }

    /// <summary>«Готово»: атомарное сохранение черновика (MainViewModel.ApplyBuilderDraft).</summary>
    public event Action<DashboardLayoutDef>? SaveRequested;

    /// <summary>Закрытие окна (после «Готово»/«Отмена»/сохранения при закрытии).</summary>
    public event Action? CloseRequested;

    /// <summary>Перечитать профили (пикер «Добавить → Профиль → Выбрать»).</summary>
    public event Action? RefreshProfilesRequested;

    public bool IsDirty => JsonSerializer.Serialize(_draft) != _originalJson;

    /// <summary>В редакторе все сетевые команды отключены, включая вложенные кнопки.</summary>
    public bool IsEditorMode => true;

    public string DraftName
    {
        get => _draft.Name;
        set { _draft.Name = value; Raise(); }
    }

    public string StatusText
    {
        get => _statusText;
        set { _statusText = value; Raise(); }
    }

    // --- галерея типов ---

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (_searchText != value)
            {
                _searchText = value;
                Raise(nameof(Kinds));
            }
        }
    }

    public IReadOnlyList<BuilderKindView> Kinds
    {
        get
        {
            var query = _searchText.Trim();
            return [.. DashboardKindCatalog.All
                .Where(k => query.Length == 0
                    || k.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || k.Example.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || k.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Select(k => new BuilderKindView(this, k))];
        }
    }

    public void AddKind(string kindId)
    {
        var kind = DashboardKindCatalog.Find(kindId);
        if (kind is null)
            return;
        var existing = _draft.Items.Count(i => i.Kind == kindId);
        if (!kind.Repeatable && existing > 0)
        {
            StatusText = $"«{kind.Title}» уже добавлено — повтор этого типа не допускается.";
            return;
        }
        PushUndo();
        try
        {
            DashboardLayoutOps.AddItem(_draft, kindId, kind.AllowedSpans[0]);
            StatusText = $"Добавлено: «{kind.Title}».";
        }
        catch (InvalidOperationException ex)
        {
            _undo.Pop();
            StatusText = ex.Message;
        }
        RaiseAll();
    }

    // --- элементы черновика ---

    public IReadOnlyList<BuilderItemView> Items =>
        [.. _draft.Items.Select(i => new BuilderItemView(this, i))];

    public string? SelectedInstanceId
    {
        get => _selectedInstanceId;
        set { _selectedInstanceId = value; Raise(nameof(SelectedItem)); Raise(nameof(Items)); }
    }

    public BuilderItemView? SelectedItem =>
        _selectedInstanceId is null ? null : Items.FirstOrDefault(i => i.InstanceId == _selectedInstanceId);

    public void SelectItem(string instanceId) => SelectedInstanceId = instanceId;

    public void MoveSelected(int delta)
    {
        if (_selectedInstanceId is null)
            return;
        PushUndo();
        if (!DashboardLayoutOps.MoveItem(_draft, _selectedInstanceId, delta))
            _undo.Pop();
        RaiseAll();
    }

    public void RemoveSelected()
    {
        if (_selectedInstanceId is null)
            return;
        PushUndo();
        DashboardLayoutOps.RemoveItem(_draft, _selectedInstanceId);
        _selectedInstanceId = null;
        RaiseAll();
    }

    /// <summary>Отмена последнего изменения (стек снимков черновика).</summary>
    public void Undo()
    {
        if (_undo.Count == 0)
        {
            StatusText = "Отменять нечего.";
            return;
        }
        _draft = JsonSerializer.Deserialize<DashboardLayoutDef>(_undo.Pop())!;
        _selectedInstanceId = null;
        StatusText = "Последнее изменение отменено.";
        RaiseAll();
    }

    public void SetSpan(string instanceId, DashboardSpan span)
    {
        PushUndo();
        try
        {
            DashboardLayoutOps.SetSpan(_draft, instanceId, span);
            StatusText = string.Empty;
        }
        catch (InvalidOperationException ex)
        {
            _undo.Pop();
            StatusText = ex.Message; // неподходящий размер отключён с объяснением
        }
        RaiseAll();
    }

    public void SetLabel(string instanceId, string? label)
    {
        var item = DashboardLayoutOps.FindItem(_draft, instanceId);
        if (item is null)
            return;
        PushUndo();
        DashboardOptions.SetString(item, "label", label);
        RaiseAll();
    }

    public void SetIcon(string instanceId, string? icon)
    {
        var item = DashboardLayoutOps.FindItem(_draft, instanceId);
        if (item is null)
            return;
        PushUndo();
        DashboardOptions.SetString(item, "icon", icon);
        RaiseAll();
    }

    public void SetHideTitle(string instanceId, bool hide)
    {
        var item = DashboardLayoutOps.FindItem(_draft, instanceId);
        if (item is null)
            return;
        PushUndo();
        DashboardOptions.SetBool(item, "hideTitle", hide);
        RaiseAll();
    }

    public void SetProfileId(string instanceId, string? profileId)
    {
        var item = DashboardLayoutOps.FindItem(_draft, instanceId);
        if (item is null)
            return;
        PushUndo();
        DashboardOptions.SetString(item, "profileId", profileId);
        // P1-4: плитка запоминает каталог, из которого взят профиль.
        if (!string.IsNullOrWhiteSpace(profileId))
            DashboardOptions.SetString(item, "source", _vm.CurrentProfileSource);
        RaiseAll();
    }

    public void SetActionId(string instanceId, string? actionId)
    {
        var item = DashboardLayoutOps.FindItem(_draft, instanceId);
        if (item is null)
            return;
        PushUndo();
        DashboardOptions.SetString(item, "actionId", actionId);
        RaiseAll();
    }

    public void SetActionIds(string instanceId, string commaSeparated)
    {
        var item = DashboardLayoutOps.FindItem(_draft, instanceId);
        if (item is null)
            return;
        PushUndo();
        var ids = commaSeparated.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        item.Options["actionIds"] = new System.Text.Json.Nodes.JsonArray([.. ids.Select(id => (System.Text.Json.Nodes.JsonNode)id)]);
        RaiseAll();
    }

    public string GetActionIdsText(string instanceId)
    {
        var item = DashboardLayoutOps.FindItem(_draft, instanceId);
        return item is null ? string.Empty : string.Join(", ", DashboardOptions.GetStringList(item, "actionIds"));
    }

    // --- пикер профилей и действий ---

    public IReadOnlyList<RoutingProfileView> ProfileOptions => _vm.Profiles;
    public IReadOnlyList<DashboardAction> ActionOptions => _vm.DashboardActions;
    public bool ProfilesLoaded => ProfileOptions.Count > 0;

    public void RequestRefreshProfiles() => RefreshProfilesRequested?.Invoke();

    // --- готовые виды: предпросмотр до замены, копия под своим именем ---

    public IReadOnlyList<DashboardPreset> Presets => DashboardPresets.All;

    public string SelectedPresetId
    {
        get => _selectedPresetId;
        set { _selectedPresetId = value; RefreshPresetPreview(); }
    }

    public string PresetPreviewText
    {
        get => _presetPreviewText;
        private set { _presetPreviewText = value; Raise(); }
    }

    private void RefreshPresetPreview()
    {
        var preset = DashboardPresets.Find(_selectedPresetId);
        if (preset is null)
        {
            PresetPreviewText = string.Empty;
            return;
        }
        var def = preset.Build();
        PresetPreviewText = preset.Description + "\nСостав: "
            + (def.Items.Count == 0
                ? "только шапка"
                : string.Join(", ", def.Items.Select(i => DashboardKindCatalog.Find(i.Kind)?.Title ?? i.Kind)));
    }

    /// <summary>Заменить активный вид на готовый (предпросмотр показан до замены).</summary>
    public void ApplyPreset() => _vm.SetActiveLayout(_selectedPresetId);

    /// <summary>Сохранить готовый вид под своим именем.</summary>
    public void SavePresetAs(string name) => _vm.CopyPresetToNewLayout(_selectedPresetId, name);

    // --- управление видами (немедленно; сброс затрагивает только выбранный вид) ---

    public void RenameActiveLayout(string name) => _vm.RenameActiveLayout(name);
    public void DeleteActiveLayout() => _vm.DeleteActiveLayout();
    public void ResetActiveLayout() => _vm.ResetActiveLayout();

    // --- готово/отмена ---

    public void Done()
    {
        if (IsDirty)
        {
            SaveRequested?.Invoke(_draft.Clone());
            // Снимок сохранён — закрытие окна больше не спрашивает («Готово» уже подтверждён).
            _originalJson = JsonSerializer.Serialize(_draft);
            _undo.Clear();
        }
        ClosingConfirmed = true;
        CloseRequested?.Invoke();
    }

    public void Cancel()
    {
        ClosingConfirmed = true;
        CloseRequested?.Invoke();
    }

    /// <summary>Закрытие подтверждено кнопкой («Готово»/«Отмена») — промт при закрытии не повторять.</summary>
    public bool ClosingConfirmed { get; private set; }

    private void PushUndo() => _undo.Push(JsonSerializer.Serialize(_draft));

    private void RaiseAll()
    {
        Raise(nameof(Kinds));
        Raise(nameof(Items));
        Raise(nameof(SelectedItem));
        Raise(nameof(DraftName));
        Raise(nameof(IsDirty));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Тип плитки в галерее: название, пример, доступность добавления.</summary>
public sealed class BuilderKindView
{
    private readonly DashboardBuilderViewModel _owner;

    public BuilderKindView(DashboardBuilderViewModel owner, DashboardWidgetKind kind)
    {
        _owner = owner;
        Kind = kind;
    }

    public DashboardWidgetKind Kind { get; }
    public string Id => Kind.Id;
    public string Title => Kind.Title;
    public string Example => Kind.Example;

    public void Add() => _owner.AddKind(Id);
}

/// <summary>Элемент черновика в редакторе: параметры плитки (клик по плитке открывает их).</summary>
public sealed class BuilderItemView
{
    private readonly DashboardBuilderViewModel _owner;
    private readonly DashboardItemDef _item;

    public BuilderItemView(DashboardBuilderViewModel owner, DashboardItemDef item)
    {
        _owner = owner;
        _item = item;
        var kind = DashboardKindCatalog.Find(item.Kind);
        KindTitle = kind?.Title ?? "Неизвестный виджет";
        var allowed = kind?.AllowedSpans ?? [DashboardSpan.Full];
        CompactAllowed = allowed.Contains(DashboardSpan.Compact);
        HalfAllowed = allowed.Contains(DashboardSpan.Half);
        FullAllowed = allowed.Contains(DashboardSpan.Full);
        SpanReason = kind is null
            ? "Неизвестный тип: параметры не меняются, элемент сохраняется как есть."
            : $"Допустимые размеры: {string.Join(", ", allowed.Select(DashboardWidgetKind.SpanName))}.";
        Kind = item.Kind;
    }

    public string InstanceId => _item.InstanceId;
    public string Kind { get; }
    public string KindTitle { get; }
    public DashboardSpan Span => DashboardSpanParsing.ParseOrDefault(_item.Span);
    public bool CompactAllowed { get; }
    public bool HalfAllowed { get; }
    public bool FullAllowed { get; }
    public string SpanReason { get; }
    public bool IsProfileKind => Kind == DashboardKindCatalog.ProfileKind;
    public bool IsProfilesKind => Kind == DashboardKindCatalog.ProfilesKind;
    public bool IsActionKind => Kind == DashboardKindCatalog.ActionKind;
    public bool IsActionsKind => Kind == DashboardKindCatalog.ActionsKind;
    public bool IsKnownKind => DashboardKindCatalog.IsKnown(Kind);

    public string Title => DashboardOptions.GetString(_item, "label") ?? KindTitle;

    public string Label
    {
        get => DashboardOptions.GetString(_item, "label") ?? string.Empty;
        set => _owner.SetLabel(InstanceId, value);
    }

    public string Icon
    {
        get => DashboardOptions.GetString(_item, "icon") ?? string.Empty;
        set => _owner.SetIcon(InstanceId, value);
    }

    public bool HideTitle
    {
        get => DashboardOptions.GetBool(_item, "hideTitle");
        set => _owner.SetHideTitle(InstanceId, value);
    }

    public string? ProfileId
    {
        get => DashboardOptions.GetString(_item, "profileId");
        set => _owner.SetProfileId(InstanceId, value);
    }

    public string? ActionId
    {
        get => DashboardOptions.GetString(_item, "actionId");
        set => _owner.SetActionId(InstanceId, value);
    }

    public string ActionIdsText
    {
        get => _owner.GetActionIdsText(InstanceId);
        set => _owner.SetActionIds(InstanceId, value);
    }

    public IReadOnlyList<RoutingProfileView> ProfileOptions => _owner.ProfileOptions;
    public IReadOnlyList<DashboardAction> ActionOptions => _owner.ActionOptions;

    public void Select() => _owner.SelectItem(InstanceId);
    public void Remove() => _owner.RemoveSelected();
    public void Move(int delta) { _owner.SelectItem(InstanceId); _owner.MoveSelected(delta); }
    public void SetSpan(DashboardSpan span) => _owner.SetSpan(InstanceId, span);
}