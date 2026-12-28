using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Input;
using BypassTray.Application.Scenarios;
using BypassTray.Application.Settings;

namespace BypassTray.App.ViewModels;

/// <summary>
/// Редактор «Настроить главную» (этап 3А): все правки идут в рабочую копию раздела главной
/// (список видов + активный id); настройки приложения не меняются ни одним действием редактора.
/// «Готово» атомарно применяет копию целиком (ошибка записи — окно остаётся открытым с текстом
/// ошибки), «Отмена» выбрасывает копию. Галерея с поиском, добавление через плюс, перенос
/// стрелками, размеры (неподходящие отключены с объяснением), подпись, значок, скрытие заголовка,
/// удаление, отмена последнего изменения. Все сетевые команды в редакторе отключены (IsEditorMode).
/// </summary>
public sealed class DashboardBuilderViewModel : INotifyPropertyChanged
{
    private readonly MainViewModel _vm;
    private List<DashboardLayoutDef> _layouts = [];
    private string _activeLayoutId = DashboardPresets.SimpleId;
    private DashboardLayoutDef _draft;
    private string _originalJson;
    private readonly Stack<string> _undo = [];
    private string _searchText = string.Empty;
    private string? _selectedInstanceId;
    private string _selectedPresetId = DashboardPresets.SimpleId;
    private string _presetPreviewText = string.Empty;
    private string _statusText = string.Empty;
    private string _layoutNameText = string.Empty;
    private string _errorText = string.Empty;
    private string? _selectedViewId;
    private readonly Dictionary<string, string> _actionFilters = new();

    public DashboardBuilderViewModel(MainViewModel vm)
    {
        _vm = vm;
        _layouts = [.. vm.GetLayoutsForBuilder()];
        var active = vm.GetActiveLayoutForBuilder();
        _activeLayoutId = active.Id;
        // Пользовательский вид — черновик есть запись копии (правки видны списку видов);
        // готовый — виртуальный черновик пресета (материализуется только на «Готово»).
        _draft = _layouts.FirstOrDefault(l => l.Id == active.Id) ?? active;
        _selectedViewId = active.Id;
        _originalJson = SnapshotJson();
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
        CopyActiveLayoutCommand = new RelayCommand(() => CopyActiveLayout(CopyName()));
        RenameActiveLayoutCommand = new RelayCommand(() => RenameActiveLayout(RenameName()));
        DeleteActiveLayoutCommand = new RelayCommand(DeleteActiveLayout);
        ResetActiveLayoutCommand = new RelayCommand(ResetActiveLayout);
        MoveGroupMemberUpCommand = new RelayCommandParam<BuilderGroupMemberView>(m => MoveGroupMember(m.InstanceId, m.ProfileId, -1), _ => true);
        MoveGroupMemberDownCommand = new RelayCommandParam<BuilderGroupMemberView>(m => MoveGroupMember(m.InstanceId, m.ProfileId, +1), _ => true);
        AddActionCommand = new RelayCommandParam<BuilderAvailableActionRow>(a => AddAction(a.InstanceId, a.Id), _ => true);
        RemoveActionCommand = new RelayCommandParam<BuilderActionRow>(a => RemoveAction(a.InstanceId, a.Id), _ => true);
        MoveActionUpCommand = new RelayCommandParam<BuilderActionRow>(a => MoveAction(a.InstanceId, a.Id, -1), _ => true);
        MoveActionDownCommand = new RelayCommandParam<BuilderActionRow>(a => MoveAction(a.InstanceId, a.Id, +1), _ => true);
        // P2-6: список состава группы пересобирается после обновления профилей (кнопка «Обновить профили»).
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.Profiles))
                Raise(nameof(SelectedItem));
        };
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

    /// <summary>Все виды (готовые + пользовательские) из копии конструктора для «Переключить».</summary>
    public IReadOnlyList<MainViewModel.LayoutOption> Views =>
    [
        .. DashboardPresets.All.Select(p => new MainViewModel.LayoutOption(p.Id, p.Name, p.Id == _activeLayoutId)),
        .. _layouts.Select(l => new MainViewModel.LayoutOption(l.Id, l.Name, l.Id == _activeLayoutId)),
    ];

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

    /// <summary>Переключение вида: готовый — черновик заменяется пресетом (предпросмотр показан), пользовательский — черновик становится этим видом. Всё в копии.</summary>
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
        if (_layouts.FirstOrDefault(l => l.Id == _selectedViewId) is not { } layout)
            return;
        _activeLayoutId = layout.Id;
        _selectedViewId = layout.Id;
        _draft = layout;
        _selectedInstanceId = null;
        StatusText = "Вид переключён: «" + layout.Name + "».";
        RaiseAll();
        Raise(nameof(Views));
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
    public RelayCommandParam<BuilderGroupMemberView> MoveGroupMemberUpCommand { get; }
    public RelayCommandParam<BuilderGroupMemberView> MoveGroupMemberDownCommand { get; }
    public RelayCommandParam<BuilderAvailableActionRow> AddActionCommand { get; }
    public RelayCommandParam<BuilderActionRow> RemoveActionCommand { get; }
    public RelayCommandParam<BuilderActionRow> MoveActionUpCommand { get; }
    public RelayCommandParam<BuilderActionRow> MoveActionDownCommand { get; }

    /// <summary>«Готово»: атомарное применение копии конструктора (MainViewModel.ApplyBuilderDraft); неуспех — ошибка записи.</summary>
    public event Func<IReadOnlyList<DashboardLayoutDef>, string, DashboardLayoutDef, MainViewModel.BuilderApplyResult>? SaveRequested;

    /// <summary>Закрытие окна (после «Готово»/«Отмена»/сохранения при закрытии).</summary>
    public event Action? CloseRequested;

    /// <summary>Перечитать профили (пикер «Добавить → Профиль → Выбрать»).</summary>
    public event Action? RefreshProfilesRequested;

    /// <summary>Копия разошлась с исходным снимком (все виды + активный id + черновик); возврат к снимку — снова false.</summary>
    public bool IsDirty => SnapshotJson() != _originalJson;

    private string SnapshotJson() => JsonSerializer.Serialize(new SectionCopy(_layouts, _activeLayoutId, _draft));

    private sealed record SectionCopy(List<DashboardLayoutDef> Layouts, string ActiveLayoutId, DashboardLayoutDef Draft);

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

    /// <summary>Ошибка применения («Готово»): окно остаётся открытым; очищается при следующей правке.</summary>
    public string ErrorText
    {
        get => _errorText;
        private set { _errorText = value; Raise(); }
    }

    public bool HasError => _errorText.Length > 0;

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
        var restored = JsonSerializer.Deserialize<DashboardLayoutDef>(_undo.Pop())!;
        if (!DashboardPresets.IsPresetId(_activeLayoutId)
                && _layouts.FirstOrDefault(l => l.Id == _activeLayoutId) is { } entry)
        {
            // Пользовательский вид — снимок возвращается в запись копии (черновик остаётся ссылкой на неё).
            entry.Name = restored.Name;
            entry.Items = restored.Items;
            _draft = entry;
        }
        else
        {
            _draft = restored;
        }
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
        // P3: кнопка действия привязывается к текущему каталогу в момент привязки (источник ссылки).
        if (item.Kind == DashboardKindCatalog.ActionKind && !string.IsNullOrWhiteSpace(actionId))
            DashboardOptions.SetString(item, "source", _vm.CurrentProfileSource);
        RaiseAll();
    }

    // --- P2-8: панель действий (правки — в копию черновика; порядок actionIds = порядок кнопок) ---

    /// <summary>Выбранные действия панели черновика (порядок actionIds).</summary>
    public IReadOnlyList<string> GetActionIds(string instanceId)
    {
        var item = DashboardLayoutOps.FindItem(_draft, instanceId);
        return item is null ? [] : DashboardOptions.GetStringList(item, "actionIds");
    }

    /// <summary>Добавить действие в конец панели: дубликат и пустой id игнорируются, каталогу неизвестный id не добавляется.</summary>
    public void AddAction(string instanceId, string actionId)
    {
        var item = DashboardLayoutOps.FindItem(_draft, instanceId);
        if (item is null || string.IsNullOrWhiteSpace(actionId))
            return;
        if (!_vm.DashboardActions.Any(a => a.Id == actionId))
            return; // каталогу неизвестен — не добавляем (кнопки добавления есть только у известных)
        var ids = DashboardOptions.GetStringList(item, "actionIds").ToList();
        if (ids.Contains(actionId))
            return; // дубликат
        ids.Add(actionId);
        PushUndo();
        WriteActionIds(item, ids);
        // P3: кнопка панели привязывается к текущему каталогу в момент добавления (источник ссылки).
        DashboardOptions.SetMapString(item, "sources", actionId, _vm.CurrentProfileSource);
        RaiseAll();
    }

    /// <summary>Убрать действие из панели (в т.ч. id, уже лежащий в данных, но неизвестный каталогу).</summary>
    public void RemoveAction(string instanceId, string actionId)
    {
        var item = DashboardLayoutOps.FindItem(_draft, instanceId);
        if (item is null)
            return;
        var ids = DashboardOptions.GetStringList(item, "actionIds").ToList();
        if (!ids.Remove(actionId))
            return; // такого id нет — правки нет
        PushUndo();
        WriteActionIds(item, ids);
        DashboardOptions.SetMapString(item, "sources", actionId, null); // источник ссылки удаляется вместе с кнопкой
        RaiseAll();
    }

    /// <summary>Сдвинуть действие в пределах списка панели.</summary>
    public void MoveAction(string instanceId, string actionId, int delta)
    {
        var item = DashboardLayoutOps.FindItem(_draft, instanceId);
        if (item is null)
            return;
        var ids = DashboardOptions.GetStringList(item, "actionIds").ToList();
        var index = ids.IndexOf(actionId);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= ids.Count)
            return;
        PushUndo();
        (ids[index], ids[target]) = (ids[target], ids[index]);
        WriteActionIds(item, ids);
        RaiseAll();
    }

    /// <summary>Переместить действие на позицию targetIndex итогового списка (drag): вынуть и вставить, зажимая в границы.</summary>
    public void MoveActionTo(string instanceId, string actionId, int targetIndex)
    {
        var item = DashboardLayoutOps.FindItem(_draft, instanceId);
        if (item is null)
            return;
        var ids = DashboardOptions.GetStringList(item, "actionIds").ToList();
        var from = ids.IndexOf(actionId);
        if (from < 0)
            return;
        var target = Math.Clamp(targetIndex, 0, ids.Count - 1);
        if (target == from)
            return; // уже на месте — правки нет
        PushUndo();
        ids.RemoveAt(from);
        ids.Insert(target, actionId);
        WriteActionIds(item, ids);
        RaiseAll();
    }

    /// <summary>Бросок строки на список панели (drag из code-behind): переместить на позицию targetIndex итогового списка.</summary>
    public void DropAction(string instanceId, string actionId, int targetIndex) =>
        MoveActionTo(instanceId, actionId, targetIndex);

    /// <summary>Фильтр поиска списка «Добавить действие»: не правка данных — без Undo, только обновить строки.</summary>
    public void SetActionFilter(string instanceId, string text)
    {
        _actionFilters[instanceId] = text;
        Raise(nameof(SelectedItem));
    }

    public string GetActionFilter(string instanceId) =>
        _actionFilters.TryGetValue(instanceId, out var filter) ? filter : string.Empty;

    private static void WriteActionIds(DashboardItemDef item, IReadOnlyList<string> ids) =>
        item.Options["actionIds"] = new System.Text.Json.Nodes.JsonArray([.. ids.Select(id => (System.Text.Json.Nodes.JsonNode)id)]);

    // --- P2-6: состав группы «Избранные профили» (правки — в копию черновика) ---

    /// <summary>
    /// Отметка профиля в группе: profileIds черновика (добавление в конец / удаление).
    /// При добавлении первого профиля элемент без «source» получает текущий каталог данных.
    /// </summary>
    public void SetGroupMemberIncluded(string instanceId, string profileId, bool include)
    {
        var item = DashboardLayoutOps.FindItem(_draft, instanceId);
        if (item is null)
            return;
        var ids = DashboardOptions.GetStringList(item, "profileIds").ToList();
        if (include ? ids.Contains(profileId) : !ids.Contains(profileId))
            return; // состояние уже такое — правки нет
        if (include)
            ids.Add(profileId);
        else
            ids.Remove(profileId);
        PushUndo();
        item.Options["profileIds"] = new System.Text.Json.Nodes.JsonArray([.. ids.Select(id => (System.Text.Json.Nodes.JsonNode)id)]);
        if (include && ids.Count == 1 && DashboardOptions.GetString(item, "source") is null)
            DashboardOptions.SetString(item, "source", _vm.CurrentProfileSource);
        RaiseAll();
    }

    /// <summary>Переставить профиль в порядке группы черновика (в пределах списка).</summary>
    public void MoveGroupMember(string instanceId, string profileId, int delta)
    {
        var item = DashboardLayoutOps.FindItem(_draft, instanceId);
        if (item is null)
            return;
        var ids = DashboardOptions.GetStringList(item, "profileIds").ToList();
        var index = ids.IndexOf(profileId);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= ids.Count)
            return;
        PushUndo();
        (ids[index], ids[target]) = (ids[target], ids[index]);
        item.Options["profileIds"] = new System.Text.Json.Nodes.JsonArray([.. ids.Select(id => (System.Text.Json.Nodes.JsonNode)id)]);
        RaiseAll();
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

    /// <summary>Заменить активный вид на готовый (в копии; пресет материализуется только на «Готово»).</summary>
    public void ApplyPreset()
    {
        var preset = DashboardPresets.Find(_selectedPresetId);
        if (preset is null)
            return;
        _activeLayoutId = preset.Id;
        _selectedViewId = preset.Id;
        _draft = preset.Build();
        _selectedInstanceId = null;
        StatusText = "Вид заменён на «" + preset.Name + "» — сохранение только по «Готово».";
        RaiseAll();
        Raise(nameof(Views));
    }

    /// <summary>Сохранить готовый вид под своим именем (новый вид в копии, становится активным).</summary>
    public void SavePresetAs(string name)
    {
        var preset = DashboardPresets.Find(_selectedPresetId);
        if (preset is null)
            return;
        var copy = DashboardLayoutOps.CopyLayout(preset.Build(), "layout-" + Guid.NewGuid().ToString("N"), name);
        _layouts.Add(copy);
        _activeLayoutId = copy.Id;
        _selectedViewId = copy.Id;
        _draft = copy;
        _selectedInstanceId = null;
        StatusText = "Готовый вид сохранён как «" + name + "».";
        RaiseAll();
        Raise(nameof(Views));
    }

    // --- управление видами (в копии; сброс затрагивает только выбранный вид) ---

    /// <summary>Копия активного вида в копии раздела (новый вид становится активным).</summary>
    public void CopyActiveLayout(string newName)
    {
        var copy = DashboardLayoutOps.CopyLayout(_draft, "layout-" + Guid.NewGuid().ToString("N"), newName);
        _layouts.Add(copy);
        _activeLayoutId = copy.Id;
        _selectedViewId = copy.Id;
        _draft = copy;
        _selectedInstanceId = null;
        StatusText = "Вид скопирован как «" + newName + "».";
        RaiseAll();
        Raise(nameof(Views));
    }

    public void RenameActiveLayout(string name)
    {
        if (DashboardPresets.IsPresetId(_activeLayoutId))
            return; // готовый вид — шаблон, переименование только у пользовательских раскладок
        _draft.Name = name;
        StatusText = "Вид переименован в «" + name + "».";
        RaiseAll();
        Raise(nameof(Views));
    }

    public void DeleteActiveLayout()
    {
        if (DashboardPresets.IsPresetId(_activeLayoutId))
            return; // готовый вид — шаблон, удаление невозможно
        _layouts.RemoveAll(l => l.Id == _activeLayoutId);
        if (_layouts.Count == 0)
        {
            // Удаление последнего вида возвращает «Простой» (как в MainViewModel.DeleteActiveLayout).
            _activeLayoutId = DashboardPresets.SimpleId;
            _draft = DashboardPresets.Get(DashboardPresets.SimpleId);
        }
        else
        {
            var next = _layouts[0];
            _activeLayoutId = next.Id;
            _draft = next;
        }
        _selectedViewId = _activeLayoutId;
        _selectedInstanceId = null;
        StatusText = "Вид удалён.";
        RaiseAll();
        Raise(nameof(Views));
    }

    public void ResetActiveLayout()
    {
        if (DashboardPresets.IsPresetId(_activeLayoutId))
            return; // виртуальный пресет — шаблон, сброс к нему не применяется
        _draft.Items = [];
        _selectedInstanceId = null;
        StatusText = "Вид сброшен.";
        RaiseAll();
    }

    // --- готово/отмена ---

    public void Done()
    {
        if (IsDirty)
        {
            var result = SaveRequested?.Invoke(_layouts, _activeLayoutId, _draft);
            if (result is { Success: false } failed)
            {
                // Ошибка записи: окно остаётся открытым, копия и Undo целы — «Готово» можно повторить.
                ErrorText = failed.Error ?? "Не удалось сохранить.";
                return;
            }
            // Копия применена — снимок базиса обновлён, закрытие окна больше не спрашивает.
            ResyncAfterApply();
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

    /// <summary>После успешного применения: копия конструктора синхронизируется с применённым разделом.</summary>
    private void ResyncAfterApply()
    {
        _layouts = [.. _vm.GetLayoutsForBuilder()];
        var activeId = _vm.GetActiveLayoutIdForBuilder();
        if (activeId is { Length: > 0 } aid && _layouts.FirstOrDefault(l => l.Id == aid) is { } found)
        {
            _activeLayoutId = found.Id;
            _draft = found;
        }
        else
        {
            _activeLayoutId = DashboardPresets.SimpleId;
            _draft = DashboardPresets.Get(DashboardPresets.SimpleId);
        }
        _selectedViewId = _activeLayoutId;
        _originalJson = SnapshotJson();
        RaiseAll();
        Raise(nameof(Views));
    }

    /// <summary>Закрытие подтверждено кнопкой («Готово»/«Отмена») — промт при закрытии не повторять.</summary>
    public bool ClosingConfirmed { get; private set; }

    private void PushUndo() => _undo.Push(JsonSerializer.Serialize(_draft));

    private void RaiseAll()
    {
        if (_errorText.Length > 0)
        {
            _errorText = string.Empty; // ошибка применения очищается при следующей правке/повторе
            Raise(nameof(ErrorText));
            Raise(nameof(HasError));
        }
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

    /// <summary>P2-8: фильтр поиска списка «Добавить действие» (не правка данных).</summary>
    public string ActionFilter
    {
        get => _owner.GetActionFilter(InstanceId);
        set => _owner.SetActionFilter(InstanceId, value);
    }

    /// <summary>
    /// P2-8: выбранные действия панели в порядке actionIds черновика; id, неизвестные каталогу,
    /// — Title = id и IsKnown = false. Список пересобирается после каждой правки (RaiseAll → SelectedItem).
    /// </summary>
    public IReadOnlyList<BuilderActionRow> SelectedActions
    {
        get
        {
            var ids = DashboardOptions.GetStringList(_item, "actionIds");
            var result = new List<BuilderActionRow>(ids.Count);
            for (var i = 0; i < ids.Count; i++)
            {
                var action = _owner.ActionOptions.FirstOrDefault(a => a.Id == ids[i]);
                result.Add(new BuilderActionRow(InstanceId, ids[i], action?.Title ?? ids[i],
                    action is not null, i > 0, i < ids.Count - 1));
            }
            return result;
        }
    }

    /// <summary>
    /// P2-8: действия, ещё не входящие в панель, отфильтрованные по ActionFilter
    /// (подстрока в Title, Id или Category без учёта регистра; пустой фильтр — все).
    /// </summary>
    public IReadOnlyList<BuilderAvailableActionRow> AvailableActions
    {
        get
        {
            var ids = DashboardOptions.GetStringList(_item, "actionIds");
            var query = ActionFilter.Trim();
            var result = new List<BuilderAvailableActionRow>();
            foreach (var action in _owner.ActionOptions)
            {
                if (ids.Contains(action.Id))
                    continue;
                if (query.Length > 0
                        && !action.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                        && !action.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                        && !action.Category.Contains(query, StringComparison.OrdinalIgnoreCase))
                    continue;
                result.Add(new BuilderAvailableActionRow(InstanceId, action.Id, action.Title, action.Category));
            }
            return result;
        }
    }

    /// <summary>
    /// P2-6: состав группы «Избранные профили»: отмеченные в порядке profileIds черновика,
    /// затем остальные в порядке списка профилей. Список пересобирается после каждой правки.
    /// </summary>
    public IReadOnlyList<BuilderGroupMemberView> GroupMembers
    {
        get
        {
            var ids = DashboardOptions.GetStringList(_item, "profileIds");
            var result = new List<BuilderGroupMemberView>();
            for (var i = 0; i < ids.Count; i++)
            {
                if (_owner.ProfileOptions.FirstOrDefault(p => p.Id == ids[i]) is { } profile)
                    result.Add(new BuilderGroupMemberView(_owner, InstanceId, profile.Id, profile.Name,
                        true, i > 0, i < ids.Count - 1));
            }
            foreach (var profile in _owner.ProfileOptions.Where(p => !ids.Contains(p.Id)))
                result.Add(new BuilderGroupMemberView(_owner, InstanceId, profile.Id, profile.Name, false, false, false));
            return result;
        }
    }

    public IReadOnlyList<RoutingProfileView> ProfileOptions => _owner.ProfileOptions;
    public IReadOnlyList<DashboardAction> ActionOptions => _owner.ActionOptions;

    public void Select() => _owner.SelectItem(InstanceId);
    public void Remove() => _owner.RemoveSelected();
    public void Move(int delta) { _owner.SelectItem(InstanceId); _owner.MoveSelected(delta); }
    public void SetSpan(DashboardSpan span) => _owner.SetSpan(InstanceId, span);
}

/// <summary>
/// P2-6: строка состава группы «Избранные профили» в конструкторе: отметка членства
/// и позиция в её порядке. Отметка и стрелки — правки черновика (PushUndo до изменения);
/// список пересобирается после каждой правки (RaiseAll → SelectedItem).
/// </summary>
public sealed class BuilderGroupMemberView
{
    private readonly DashboardBuilderViewModel _owner;
    private bool _isIncluded;

    public BuilderGroupMemberView(DashboardBuilderViewModel owner, string instanceId, string profileId,
        string name, bool isIncluded, bool canMoveUp, bool canMoveDown)
    {
        _owner = owner;
        InstanceId = instanceId;
        ProfileId = profileId;
        Name = name;
        _isIncluded = isIncluded;
        CanMoveUp = canMoveUp;
        CanMoveDown = canMoveDown;
    }

    public string InstanceId { get; }
    public string ProfileId { get; }
    public string Name { get; }
    public bool CanMoveUp { get; }
    public bool CanMoveDown { get; }

    public bool IsIncluded
    {
        get => _isIncluded;
        set
        {
            if (_isIncluded == value)
                return;
            _isIncluded = value;
            _owner.SetGroupMemberIncluded(InstanceId, ProfileId, value);
        }
    }
}

/// <summary>
/// P2-8: строка выбранного действия панели в конструкторе: название (для неизвестного каталогу — id)
/// и позиция в порядке кнопок. Список пересобирается после каждой правки (RaiseAll → SelectedItem).
/// </summary>
public sealed class BuilderActionRow
{
    public BuilderActionRow(string instanceId, string id, string title, bool isKnown, bool canMoveUp, bool canMoveDown)
    {
        InstanceId = instanceId;
        Id = id;
        Title = title;
        IsKnown = isKnown;
        CanMoveUp = canMoveUp;
        CanMoveDown = canMoveDown;
    }

    public string InstanceId { get; }
    public string Id { get; }
    public string Title { get; }
    public bool IsKnown { get; }
    public bool CanMoveUp { get; }
    public bool CanMoveDown { get; }
}

/// <summary>P2-8: строка списка «Добавить действие» (действие, ещё не входящее в панель).</summary>
public sealed class BuilderAvailableActionRow
{
    public BuilderAvailableActionRow(string instanceId, string id, string title, string category)
    {
        InstanceId = instanceId;
        Id = id;
        Title = title;
        Category = category;
    }

    public string InstanceId { get; }
    public string Id { get; }
    public string Title { get; }
    public string Category { get; }
}