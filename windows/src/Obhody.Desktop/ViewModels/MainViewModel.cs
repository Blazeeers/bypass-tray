using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Obhody.Application;
using Obhody.Domain;
using Obhody.Migration;

namespace Obhody.Desktop.ViewModels;

public enum PageId
{
    Overview,
    Connections,
    Profiles,
    Components,
    Checks,
    Migration,
    Logs,
    Settings,
    About,
}

public sealed record PageEntry(PageId Id, string Title, string Glyph);

/// <summary>
/// Состояние приложения: навигация, страницы, граф, журнал, тема.
/// Один снимок ядра питает обзор, список и трей. Команды — только через
/// SessionController и сервисы страниц; линии графа действий не несут.
/// </summary>
public partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly SessionController _controller;
    private readonly ProfilesService _profilesService;
    private readonly SettingsService _settings;
    private readonly ChecksService _checks;
    private readonly ComponentsService _componentsService;
    private readonly LogJournal _journal = new();
    private string? _pendingCheckJobId;
    private string _pendingCheckOperationId = "";

    [ObservableProperty]
    private GraphModel _graph = GraphModel.Empty;

    [ObservableProperty]
    private LinkState _linkState = LinkState.Connecting;

    [ObservableProperty]
    private DateTimeOffset? _lastSeenAt;

    [ObservableProperty]
    private string? _statusCaption;

    [ObservableProperty]
    private string? _deferredCaption;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private bool _showListInsteadOfGraph;

    [ObservableProperty]
    private string? _selectedNodeId;

    [ObservableProperty]
    private PageId _selectedPage = PageId.Overview;

    public bool IsOverview => SelectedPage == PageId.Overview;
    public bool IsConnections => SelectedPage == PageId.Connections;
    public bool IsProfiles => SelectedPage == PageId.Profiles;
    public bool IsComponents => SelectedPage == PageId.Components;
    public bool IsChecks => SelectedPage == PageId.Checks;
    public bool IsMigration => SelectedPage == PageId.Migration;
    public bool IsLogs => SelectedPage == PageId.Logs;
    public bool IsSettings => SelectedPage == PageId.Settings;
    public bool IsAbout => SelectedPage == PageId.About;

    partial void OnSelectedPageChanged(PageId value)
    {
        OnPropertyChanged(nameof(IsOverview));
        OnPropertyChanged(nameof(IsConnections));
        OnPropertyChanged(nameof(IsProfiles));
        OnPropertyChanged(nameof(IsComponents));
        OnPropertyChanged(nameof(IsChecks));
        OnPropertyChanged(nameof(IsMigration));
        OnPropertyChanged(nameof(IsLogs));
        OnPropertyChanged(nameof(IsSettings));
        OnPropertyChanged(nameof(IsAbout));
    }

    [ObservableProperty]
    private bool _isLightTheme;

    [ObservableProperty]
    private bool _isPaletteOpen;

    [ObservableProperty]
    private string _paletteQuery = "";

    [ObservableProperty]
    private IReadOnlyList<ProfileItem> _profiles = [];

    [ObservableProperty]
    private string? _activeProfile;

    [ObservableProperty]
    private IReadOnlyList<ComponentStatus> _components = [];

    [ObservableProperty]
    private string _checkState = "нет запуска";

    [ObservableProperty]
    private string _settingsMode = "";

    [ObservableProperty]
    private int _settingsRevision;

    public IReadOnlyList<PageEntry> Pages { get; } =
    [
        new(PageId.Overview, "Обзор", "◈"),
        new(PageId.Connections, "Подключения", "⇄"),
        new(PageId.Profiles, "Профили", "☰"),
        new(PageId.Components, "Компоненты", "⚙"),
        new(PageId.Checks, "Проверки", "✓"),
        new(PageId.Migration, "Перенос", "↦"),
        new(PageId.Logs, "Журнал", "≡"),
        new(PageId.Settings, "Настройки", "⚒"),
        new(PageId.About, "О программе", "ⓘ"),
    ];

    public ObservableCollection<JournalEntry> Journal { get; } = [];

    public IReadOnlyList<CatalogNode> Nodes => _controller.Link.Snapshot?.Nodes ?? [];

    public bool HasNodes => Nodes.Count > 0;
    public bool HasProfiles => Profiles.Count > 0;
    public bool HasComponents => Components.Count > 0;
    public bool HasJournal => Journal.Count > 0;

    public static string VersionText => "Обходы 0.1.0 (vNext) · ядро bypass-manager 16de836 · API v1";

    public MainViewModel(SessionController controller)
    {
        _controller = controller;
        _profilesService = new ProfilesService(controller.Gateway);
        _settings = new SettingsService(controller.Gateway);
        _checks = new ChecksService(controller.Gateway);
        _componentsService = new ComponentsService(controller.Gateway);
        _updates = new UpdateService(controller.Gateway);

        _controller.LinkChanged += OnLinkChanged;
        _controller.CommandFailed += OnCommandFailed;
        _journal.Changed += OnJournalChanged;
    }

    /// <summary>Метка статуса для StatusBadge: ok/warn/error/idle.</summary>
    public string StatusTag => LinkState switch
    {
        LinkState.Disconnected => "error",
        LinkState.Connecting => "idle",
        _ => _controller.Link.Snapshot?.Session switch
        {
            SessionState.Running => "ok",
            SessionState.Degraded => "error",
            SessionState.Starting or SessionState.Stopping or SessionState.Recovery => "warn",
            _ => "idle",
        } ?? "idle",
    };

    public ActionAvailability StartAvailability => ActionAvailabilityRules.Start(_controller.Link);
    public ActionAvailability StopAvailability => ActionAvailabilityRules.Stop(_controller.Link);
    public ActionAvailability RestartAvailability => ActionAvailabilityRules.Restart(_controller.Link);
    public ActionAvailability PanicAvailability => ActionAvailabilityRules.PanicDisable(_controller.Link);

    private void OnLinkChanged(SnapshotLink link)
    {
        LinkState = link.State;
        LastSeenAt = link.LastSeenAt;
        Graph = link.Snapshot is { } snapshot ? GraphBuilder.Build(snapshot) : GraphModel.Empty;
        DeferredCaption = Graph.DeferredCaption;
        StatusCaption = BuildStatusCaption(link);
        ActiveProfile = link.Snapshot?.ActiveProfile;
        _journal.Add($"Связь: {link.State}, состояние: {link.Snapshot?.Session.ToString() ?? "неизвестно"}");
        OnPropertyChanged(nameof(Nodes));
        OnPropertyChanged(nameof(HasNodes));
        OnPropertyChanged(nameof(StatusTag));
        OnPropertyChanged(nameof(StartAvailability));
        OnPropertyChanged(nameof(StopAvailability));
        OnPropertyChanged(nameof(RestartAvailability));
        OnPropertyChanged(nameof(PanicAvailability));
    }

    private void OnCommandFailed(string message)
    {
        ErrorMessage = message;
        _journal.Add("Ошибка: " + message);
    }

    private static string BuildStatusCaption(SnapshotLink link) => link.State switch
    {
        LinkState.Disconnected => link.Snapshot is null
            ? "Нет связи с ядром"
            : $"Нет связи с ядром. Последний снимок: {link.LastSeenAt:HH:mm:ss}",
        LinkState.Connecting => "Соединение с ядром…",
        _ => link.Snapshot?.Session switch
        {
            SessionState.Running => "Соединение работает",
            SessionState.Stopped => "Соединение остановлено",
            SessionState.Degraded => "Соединение degraded — путь не подтверждён",
            SessionState.Starting => "Запуск соединения…",
            SessionState.Stopping => "Остановка соединения…",
            SessionState.Recovery => "Восстановление после перезапуска",
            _ => null,
        } ?? "Ожидание состояния",
    };

    [RelayCommand]
    private Task RefreshAsync(CancellationToken ct) => _controller.RefreshSnapshotAsync(ct);

    [RelayCommand]
    private Task StartAsync(CancellationToken ct) => _controller.StartAsync(ct);

    [RelayCommand]
    private Task StopAsync(CancellationToken ct) => _controller.StopAsync(ct);

    [RelayCommand]
    private Task RestartAsync(CancellationToken ct) => _controller.RestartAsync(ct);

    /// <summary>Подтверждение опасного действия задаёт окно (модало).</summary>
    public event Func<Task<bool>>? ConfirmPanicAsync;

    [RelayCommand]
    private async Task PanicAsync(CancellationToken ct)
    {
        if (ConfirmPanicAsync is not null && !await ConfirmPanicAsync().ConfigureAwait(false))
        {
            return;
        }

        await _controller.PanicDisableAsync(ct).ConfigureAwait(false);
    }

    [RelayCommand]
    private Task SelectNodeAsync(string nodeId, CancellationToken ct) => _controller.SelectNodeAsync(nodeId, ct);

    [RelayCommand]
    private void ToggleView() => ShowListInsteadOfGraph = !ShowListInsteadOfGraph;

    [RelayCommand]
    private void DismissError() => ErrorMessage = null;

    /// <summary>«Оставить на потом»: отложенный выбор остаётся в ядре, подсказка скрывается.</summary>
    [RelayCommand]
    private void KeepDeferred() => DeferredCaption = null;

    [RelayCommand]
    private async Task LoadProfilesAsync(CancellationToken ct)
    {
        try
        {
            Profiles = await _profilesService.ListAsync(ct).ConfigureAwait(false);
            OnPropertyChanged(nameof(HasProfiles));
        }
        catch (Exception ex)
        {
            OnCommandFailed("Профили: " + ex.Message);
        }
    }

    [RelayCommand]
    private async Task ApplyProfileAsync(string profileId, CancellationToken ct)
    {
        try
        {
            var operationId = Guid.NewGuid().ToString("D");
            var result = await _profilesService.ApplyAsync(operationId, profileId, SettingsRevision, ct).ConfigureAwait(false);
            SettingsRevision = result.ConfigRev;
            _journal.Add($"Профиль {profileId}: deferred={result.Deferred}, применён={result.AppliedProfile ?? "—"}");
            await _controller.RefreshSnapshotAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            OnCommandFailed("Профиль: " + ex.Message);
        }
    }

    [RelayCommand]
    private async Task LoadComponentsAsync(CancellationToken ct)
    {
        try
        {
            Components = await _componentsService.GetAsync(ct).ConfigureAwait(false);
            OnPropertyChanged(nameof(HasComponents));
        }
        catch (Exception ex)
        {
            OnCommandFailed("Компоненты: " + ex.Message);
        }
    }

    [RelayCommand]
    private async Task RunCheckAsync(CancellationToken ct)
    {
        try
        {
            _pendingCheckOperationId = Guid.NewGuid().ToString("D");
            _pendingCheckJobId = await _checks.RunAsync(_pendingCheckOperationId, ct).ConfigureAwait(false);
            CheckState = "задание отправлено: " + _pendingCheckJobId;
            _journal.Add("Проверка запущена: " + _pendingCheckJobId);
        }
        catch (Exception ex)
        {
            OnCommandFailed("Проверка: " + ex.Message);
        }
    }

    [RelayCommand]
    private async Task RefreshCheckAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_pendingCheckJobId))
        {
            return;
        }

        try
        {
            var job = await _checks.GetAsync(_pendingCheckOperationId, _pendingCheckJobId, ct).ConfigureAwait(false);
            CheckState = job.State;
        }
        catch (Exception ex)
        {
            OnCommandFailed("Проверка: " + ex.Message);
        }
    }

    [RelayCommand]
    private async Task LoadSettingsAsync(CancellationToken ct)
    {
        try
        {
            var model = await _settings.GetAsync(ct).ConfigureAwait(false);
            SettingsRevision = model.ConfigRev;
            SettingsMode = model.Mode ?? "";
        }
        catch (Exception ex)
        {
            OnCommandFailed("Настройки: " + ex.Message);
        }
    }

    [RelayCommand]
    private async Task SaveSettingsAsync(CancellationToken ct)
    {
        try
        {
            var operationId = Guid.NewGuid().ToString("D");
            var patch = $"{{\"mode\":\"{SettingsMode}\"}}";
            SettingsRevision = await _settings.PatchAsync(operationId, patch, SettingsRevision, ct).ConfigureAwait(false);
            _journal.Add($"Настройки сохранены, ревизия {SettingsRevision}");
        }
        catch (Exception ex)
        {
            OnCommandFailed("Настройки: " + ex.Message);
        }
    }

    [RelayCommand]
    private void OpenPalette()
    {
        IsPaletteOpen = true;
        PaletteQuery = "";
    }

    [RelayCommand]
    private void RunPalette(string entry)
    {
        IsPaletteOpen = false;
        SelectedPage = entry switch
        {
            "Обзор" => PageId.Overview,
            "Подключения" => PageId.Connections,
            "Профили" => PageId.Profiles,
            "Компоненты" => PageId.Components,
            "Проверки" => PageId.Checks,
            "Перенос" => PageId.Migration,
            "Журнал" => PageId.Logs,
            "Настройки" => PageId.Settings,
            "О программе" => PageId.About,
            _ => SelectedPage,
        };
    }

    [ObservableProperty]
    private string _updateState = "не проверялось";

    private readonly UpdateService _updates;

    [RelayCommand]
    private async Task CheckUpdatesAsync(CancellationToken ct)
    {
        try
        {
            var operationId = Guid.NewGuid().ToString("D");
            var job = await _updates.CheckAsync(operationId, ct).ConfigureAwait(false);
            UpdateState = "проверка отправлена: " + (job.Length > 0 ? job : "без задания");
            _journal.Add("Обновления: " + UpdateState);
        }
        catch (Exception ex)
        {
            OnCommandFailed("Обновления: " + ex.Message);
        }
    }

    [ObservableProperty]
    private string _legacyDir = "";

    [ObservableProperty]
    private IReadOnlyList<PlanItem> _migrationPlan = [];

    [ObservableProperty]
    private string _migrationReport = "";

    [RelayCommand]
    private void AnalyzeMigration()
    {
        try
        {
            var config = LegacyConfigReader.Read(LegacyDir);
            var plan = MigrationPlanner.Plan(config);
            MigrationPlan = [.. plan.Migrate, .. plan.NeedsConfirmation];
            MigrationReport = config.Warnings.Count > 0 ? string.Join("; ", config.Warnings) : "";
            _journal.Add($"Перенос: анализ {LegacyDir} — {MigrationPlan.Count} пунктов");
        }
        catch (Exception ex)
        {
            OnCommandFailed("Перенос: " + ex.Message);
        }
    }

    [RelayCommand]
    private async Task ExecuteMigrationAsync(CancellationToken ct)
    {
        try
        {
            var service = new MigrationService(_controller.Gateway);
            var report = await service.ExecuteAsync(LegacyDir, Guid.NewGuid().ToString("N"), ct).ConfigureAwait(false);
            MigrationReport = string.Join("; ", report.Applied.Concat(report.Skipped).Concat(report.Errors));
            _journal.Add($"Перенос: применено {report.Applied.Count}, пропущено {report.Skipped.Count}, ошибок {report.Errors.Count}");
        }
        catch (Exception ex)
        {
            OnCommandFailed("Перенос: " + ex.Message);
        }
    }

    public IEnumerable<string> FilteredPaletteEntries =>
        string.IsNullOrEmpty(PaletteQuery)
            ? Pages.Select(p => p.Title)
            : Pages.Where(p => p.Title.Contains(PaletteQuery, StringComparison.CurrentCultureIgnoreCase)).Select(p => p.Title);

    /// <summary>
    /// Освобождение при закрытии окна: контроллер сеанса живёт всё время
    /// приложения и держит подписки — без отписки каждая закрытая модель
    /// остаётся в памяти.
    /// </summary>
    public void Dispose()
    {
        _controller.LinkChanged -= OnLinkChanged;
        _controller.CommandFailed -= OnCommandFailed;
        _journal.Changed -= OnJournalChanged;
        GC.SuppressFinalize(this);
    }

    private void OnJournalChanged()
    {
        // Журнал обновляется из потока шлюза: CollectionView требует
        // поток Dispatcher, иначе WPF бросает NotSupportedException.
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            ApplyJournal();
            return;
        }

        dispatcher.BeginInvoke(ApplyJournal);
    }

    private void ApplyJournal()
    {
        Journal.Clear();
        foreach (var entry in _journal.Snapshot())
        {
            Journal.Add(entry);
        }

        OnPropertyChanged(nameof(HasJournal));
    }
}