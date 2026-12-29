using System.ComponentModel;
using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows.Input;
using System.Windows.Threading;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Components;
using BypassTray.Application.Core;
using BypassTray.Application.Navigation;
using BypassTray.Application.Onboarding;
using BypassTray.Application.Scenarios;
using BypassTray.Application.Settings;
using BypassTray.Application.State;
using BypassTray.Application.Testing;
using BypassTray.Diagnostics.Masking;
using BypassTray.Ipc.Transport;
using Screen = BypassTray.Application.Navigation.Screen;
using CheckState = BypassTray.Application.Scenarios.CheckState;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace BypassTray.App.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged
{
    private const string BypassCtlPath = @"C:\Users\Egor Egorov\bypass-manager-deepseek\bin\bypass-ctl.exe";

    private readonly ICoreGateway _gateway;
    private readonly IComponentLocator _locator;
    private readonly ComponentInstaller _installer;
    private readonly SessionController _session;
    private readonly CoreMonitor _monitor;
    private readonly QualityTestController _quality;
    private readonly RoutingProfilesEditor _profiles;
    private readonly ConnectionProfilesEditor _connectionProfiles;
    private readonly RoutingAutomationEditor _automation;
    private readonly RoutingActionRequiredController _actionRequired;
    private readonly ServiceCatalogImporter _catalog;
    private readonly DispatcherTimer _pollTimer;
    // P2-9: один активный цикл опроса — тик во время идущего цикла пропускается,
    // но «ещё один прогон» запоминается и выполняется один раз после текущего (без очереди).
    private int _pollCycleInFlight;
    private bool _pollRerunRequested;

    // --- состояние экрана «Профили» (этап 4) ---
    private RoutingProfilesData _profilesData = RoutingProfilesData.Empty;
    private IReadOnlyList<JsonObject> _coreNodes = [];
    private bool _reachabilityActive;
    private string _profilesSignature = string.Empty;
    // P2-9: номер поколения данных — растёт при каждом новом применении данных профилей;
    // устаревший вызов RefreshProfilesAsync выходит без применения, если его поколение уже не новое.
    private int _dataEpoch;
    // P2-9: подпись входных данных плиток; плитки пересобираются только при её изменении.
    private string _tileSignature = string.Empty;
    private List<RoutingRule> _ruleDraft = [];
    // База черновика (P1-2): профиль и правила ядра на момент открытия черновика;
    // опрос RefreshProfilesAsync базу НЕ сбрасывает, иначе правка до опроса станет «своей».
    private RuleDraftBaseline? _ruleBaseline;
    private bool _hasRuleConflict;
    private string _ruleConflictText = string.Empty;
    // P1-3: поля «Режима» (автоматика) — с уведомлением; база — последнее известное состояние ядра.
    // _autoLoading: программное присвоение (загрузка из ядра, сброс) не считается правкой пользователя.
    private string _autoPreset = "manual";
    private string _autoDefaultPath = "direct";
    private string _autoBudget = "balanced";
    private string _autoCapture = "existing";
    private string _autoMaxReadyText = string.Empty;
    private string _autoPoolAllowText = string.Empty;
    private bool _autoLoading;
    private bool _autoEdited;
    private AutoSaved _autoBaseline = AutoSaved.Initial;
    private string _autoConflictText = string.Empty;
    private int _selectedRuleIndex = -1;
    private string _pendingRestartText = string.Empty;
    private IReadOnlyList<RoutingProfileView> _profilesList = [];
    private IReadOnlyList<string> _serviceOptions = [];
    private IReadOnlyList<string> _serviceOptionsForCombo = ["(нет)"];
    private RoutingProfileView? _selectedProfile;
    // --- пакет C3 (пп.1–2): профиль подключения (сессии) и режим подключения (mode) ---
    private IReadOnlyList<ConnectionProfileView> _connectionProfilesList = [];
    private ConnectionProfileView? _selectedConnectionProfile;
    private string _newConnectionProfileNameText = string.Empty;
    private IReadOnlyList<ConnectionModeOption> _connectionModeOptions =
    [
        new(ConnectionModes.Blocked, ConnectionModes.Label(ConnectionModes.Blocked)),
        new(ConnectionModes.All, ConnectionModes.Label(ConnectionModes.All)),
    ];
    private string? _selectedConnectionModeId;
    private bool _connectionModeTouched; // выбор mode изменён пользователем и не сохранён
    private string _connectionModeCurrentText = "Режим подключения: нет данных.";
    private string _connectionProfilesStatusText = "Нет данных.";
    private string _connectionProfilesErrorText = string.Empty;
    private string _connectionProfilesPendingText = string.Empty;
    private int _connectionProfilesEpoch;
    private IReadOnlyList<string> _ruleTexts = [];
    private string _ruleIssuesText = string.Empty;
    private string _previewText = "Изменений нет: предпросмотр появится после правки.";
    private string _profilesStatusText = "Нет данных.";
    // Этап 4: разделение «Сохранить»/«Применить», ошибка рядом с действием, резюме, форма правила.
    private string _actionErrorText = string.Empty;
    private string _summaryText = string.Empty;
    private string _automationSeparateText = string.Empty;
    private string _newProfileNameText = string.Empty;
    private bool _ruleFormReadOnly;
    private string _ruleFormReadOnlyReason = string.Empty;
    private RoutingRuleFormModel? _ruleForm;
    private JsonNode? _profilesSettings;
    private string _serviceError = string.Empty;
    private string _domainsError = string.Empty;
    private string _pathError = string.Empty;
    private string _processError = string.Empty;
    private string _gamePortError = string.Empty;
    private string _serverError = string.Empty;
    private string _pathExplanation = string.Empty;
    private bool _isProcessApplicable = true;
    private bool _isGamePortApplicable = true;
    private bool _isServerApplicable;
    private string _catalogText = "Нет данных.";
    private string _catalogMetaText = "Нет данных.";
    private string _automationText = "Нет данных.";
    private ActionRequiredCard? _actionCard;
    private string _explainText = "Нет данных.";
    private bool _hasPendingRestart;
    private Screen _currentScreen = ScreenCatalog.ById(ScreenId.Dashboard);
    private Screen? _selectedScreen;
    private IReadOnlyList<StatusView> _badges =
    [
        new StatusView("Ядро", "—", StatusKind.Unknown),
        new StatusView("Сеанс", "—", StatusKind.Unknown),
        new StatusView("Захват", "—", StatusKind.Unknown),
        new StatusView("Профиль подключения", "—", StatusKind.Unknown),
        new StatusView("Режим", "—", StatusKind.Unknown),
    ];
    private IReadOnlyList<StatusView> _readinessItems = [];
    private string _captureText = "нет данных";
    private string? _captureWarning;
    private string? _proxyNote;
    private string _executorDetail = "нет данных";
    private string _sessionDetail = "нет данных";
    private string _sessionStatusText = "нет данных";
    private string _panicStatusText = "нет данных";
    private IReadOnlyList<VpnNodeView> _nodes = [];
    private VpnNodeView? _selectedNode;
    private string _qualitySummaryText = "нет данных";
    private string _qualityTargetsText = "нет данных";
    private string _qualityMode = "small";
    private string _qualityHistoryText = "нет данных";
    private string? _statusMessage;
    private ScreenId? _statusMessageScreen;
    private bool _hasStaleDraft;
    private string _diagnosticsHint = string.Empty;
    private string? _lastError;
    private ScreenId? _lastErrorScreen;
    private string _lastUpdatedText = "нет данных";
    private string _connectButtonText = "Подключить";
    private bool _dashboardPrimaryActionHidden;
    private SessionOperationKind _operation = SessionOperationKind.Idle;
    private SessionPrimaryAction _renderedPrimaryAction = SessionPrimaryAction.None;
    private bool _isBusy;
    private bool _isCardExpanded = false; // «Главная» по умолчанию: карточка свёрнута (узкая полоса)
    private NavMode _navMode = NavMode.Overlay; // стартовая ширина 1000 DIP — оверлейная карточка
    private bool _navCollapsed; // видимость свёрнутой навигации (режим Collapsed)
    private readonly Dictionary<NavSectionId, Screen> _lastInSection = [];
    private bool _isWindowVisible;
    private bool _isGraphVisible;
    private string _systemInfoText = "нет данных";
    private AppSnapshot? _lastSnapshot;
    private string? _lastMonitorError;

    // Последнее наблюдаемое состояние подключения: по смене дёргаем полный репейзер CanExecute
    // (этап 16 — иначе команды с гейтом IsConnected «замерзают» в состоянии загрузки).
    private bool _lastObservedConnected;

    // --- пакет 5: автоподключение к ядру при старте ---
    // Кнопка, трей, F2 и автоподключение — один проход подключения: параллельных циклов
    // подключения не возникает. Смена каталога ядра отменяет идущий проход и поднимает эпоху:
    // ответ старого каталога не применяется. Ожидание автопопытки ограничено таймаутом.
    private readonly object _connectGate = new();
    private Task? _connectPass;
    private CancellationTokenSource? _connectCts;
    private int _connectEpoch;
    private bool _autoConnectStarted;
    private static readonly TimeSpan AutoConnectTimeout = TimeSpan.FromSeconds(10);

    // --- этап 12: модульная главная, экран «Настройки», видимость разделов ---
    private readonly ClientSettings _clientSettings;
    private string _coreDirText = string.Empty;
    private string _testDirText = string.Empty;
    private string _coreExePathText = string.Empty;
    private string _updaterExePathText = string.Empty;
    private string _themeChoiceText = "Тёмная";
    private bool _minimizeToTrayOnClose = true;
    private bool _startMinimizedToTray;
    private string _settingsErrorText = string.Empty;
    private IReadOnlyList<DashboardWidget> _dashboardWidgets = [];
    private IReadOnlyList<WidgetOption> _widgetOptions = [];
    private IReadOnlyList<SectionOption> _sectionOptions = [];
    private string _nextActionText = "нет данных";
    private string _nodesSummaryText = "Нет данных.";
    private string _recentEventsText = "Нет данных.";
    private IReadOnlyList<TestScenarioRow> _testScenarioRows = [];
    private string _aboutText = string.Empty;

    // --- этап 13: компоненты, живой граф главной, мастер первого запуска ---
    private IReadOnlyList<ComponentCardView> _componentCards = [];
    private string _componentsSummaryText = "Поиск не выполнялся.";
    private string _componentsStatusText = string.Empty;
    private bool _isComponentsSearching;
    private bool _isComponentsBusy;
    private CancellationTokenSource? _componentsSearchCts;
    private CancellationTokenSource? _componentsDownloadCts;
    private IReadOnlyList<ComponentHit> _componentHits = [];
    private bool _componentsSearchPerformed;
    private IReadOnlyDictionary<string, string> _moduleObservedById = new Dictionary<string, string>();
    private bool _moduleRuntimeAvailable;
    private IReadOnlyList<DashboardFlowRow> _dashboardFlows = [];
    private string _dashboardGraphUpdatedText = string.Empty;
    private string _dashboardGraphEmptyText = string.Empty;
    private string _dashboardProfileText = "Профиль подключения · нет данных";
    private string _dashboardModeText = "Режим · нет данных";
    private string _dashboardNodeText = "нет данных";

    // --- этап 3: главная — заголовок, баннер проблемы, граф/таблица, подробности линии ---
    private string _dashboardHeadlineText = "Уточняем состояние";
    private ProblemBanner? _dashboardProblemBanner;
    private DashboardDisplayMode _dashboardDisplayMode = DashboardDisplayMode.Graph;
    private DashboardFlowRow? _selectedFlowRow;

    // --- этап 3А: конструктор главной (раскладки, плитки, действия, плитки профилей) ---
    private readonly DashboardProfileService _dashboardProfiles;
    private IReadOnlyList<DashboardTileView> _dashboardTiles = [];
    private IReadOnlyList<DashboardRowView> _dashboardRows = [];
    private IReadOnlyList<DashboardActionSource> _dashboardActionSources = [];
    private IReadOnlyList<DashboardAction> _dashboardActions = [];
    private string _activeLayoutId = DashboardPresets.SimpleId;
    private string _activeLayoutName = "Простой";
    private bool _profilesLoaded;
    // P1-4: источник данных плитки — нормализованный каталог подключённого ядра;
    // null — не подключено (источник берётся из сохранённого/текущего каталога).
    private string? _connectedCoreSource;
    private string? _applyingProfileInstanceId;
    private string _dashboardProfileStatusText = string.Empty;
    private string _dashboardNextStepText = string.Empty;
    private string _dashboardStatusDetailsText = "нет данных";
    private string _dashboardReadinessText = "нет данных";
    private string _dashboardModulesText = "Нет данных.";
    // Пакет 6: плитка «Модули» — строки из modules.list (существующий IPC), причина — при отсутствии данных.
    private IReadOnlyList<string> _dashboardModulesLines = [];
    private string? _dashboardModulesReason;
    private DateTimeOffset? _dashboardModulesFetchedAt;
    private bool _dashboardModulesFetched;
    // Пакет 6: факт системного прокси (только чтение HKCU) — читается один раз за подключение.
    // Пакет 7: при смене generation сеанса (рестарт xray) ядро переназначает порт —
    // закешированный адрес устаревает, факт перечитывается (чтение, не управление).
    private string? _systemProxyFact;
    private bool _systemProxyFactRead;
    private long? _proxyGenerationAtRead;
    // Читатель факта — экземплярный шов (параметр конструктора): статический шов
    // SystemProxyReader.ReadFact перезаписывается параллельными тестами других классов.
    private readonly Func<string?>? _systemProxyFactReader;
    // Пакет 6: поколение сеанса на момент получения health-отчёта — для отметки устаревших результатов.
    private long? _healthGenerationAtFetch;
    private DashboardBuilderViewModel? _dashboardBuilder;
    private IReadOnlyList<LayoutOption> _pinLayoutOptions = [];
    private string? _selectedPinLayoutId;
    // P2-6: строки блока «Избранные профили» экрана «Профили» (пересборка — смена вида,
    // обновление профилей, каждое изменение группы).
    private ObservableCollection<ProfileGroupPickView> _groupPickItems = [];

    // --- этап 5: граф и инспектор маркеров ---
    private readonly BypassTray.Application.Graph.GraphProvider _graph;
    private readonly MarkerInspector _markers = new();
    private readonly List<(CoreEvent Event, DateTimeOffset ReceivedAt)> _eventJournal = [];
    private BypassTray.Application.Graph.GraphModel? _graphModel;
    private IReadOnlyList<BypassTray.Application.Graph.TrafficPoint> _trafficPoints = [];
    private GraphViewMode _graphViewMode = GraphViewMode.Paths;
    private string? _selectedGraphVertexId;
    private string _graphDetailText = "Выберите вершину или связь на схеме — карточка покажет правило, причину, резерв, давность и источник.";
    private string _graphDiffText = string.Empty;
    private bool _isViewPaused;
    private BypassTray.Application.Graph.GraphModel? _compareBefore;
    private string? _filterProtocol;
    private string? _filterPath;
    private string _filterTimeMinutesText = string.Empty;
    private bool _filterErrorsOnly;
    private IReadOnlyList<MarkerRow> _markerRows = [];
    private string _markersSearchText = string.Empty;
    private bool _markersChangedSinceAction;
    private string _markersStatusText = "нет данных";
    private bool _markersTabActive;
    private string _pinnedMarkerText = string.Empty;

    // --- этап 6: экран «Модули», tg-ws-proxy, zapret2, матрица ---
    private readonly ModuleCheckRunner _moduleCheck;
    private readonly ZapretCompareController _zapretCompare;
    private CancellationTokenSource? _moduleCheckCts;
    private IReadOnlyList<ModuleCard> _moduleCards = [];
    private ModuleCard? _selectedModule;
    private IReadOnlyList<ModuleCheckStep> _moduleCheckSteps = [];
    private bool _moduleCheckRunning;
    private string _moduleStatusText = "Нет данных.";
    private string _moduleCheckSummary = string.Empty;
    private bool _modulesEmpty;
    private IReadOnlyList<string> _tgwsCandidates = [];
    private TgwsCard? _tgws;
    private readonly TgwsLinkGuard _tgwsLink = new();
    private TgwsVerification _tgwsVerification = TgwsVerification.NotChecked;
    private string _tgwsLinkText = string.Empty;
    private string _tgwsStatusText = string.Empty;
    private ZapretSectionState? _zapret;
    private string _zapretText = "Нет данных.";
    private string _zapretCompareText = string.Empty;
    private IReadOnlyList<MatrixRow> _matrixRows = [];
    private MatrixRow? _selectedMatrixRow;
    private string _matrixText = "Не проверено: пробы не выполнялись.";
    private string _matrixTargetText = string.Empty;
    private string _networkDiffText = string.Empty;
    private NetworkSnapshot? _networkBefore;
    private string _gameProbeText = "Не проверено: цель игры не задана.";

    public MainViewModel(ICoreGateway gateway, string coreDir, string testDir, string? updaterExePath = null,
        ClientSettings? clientSettings = null, IComponentLocator? locator = null, ComponentInstaller? installer = null,
        Func<string?>? systemProxyFactReader = null)
    {
        _gateway = gateway;
        _systemProxyFactReader = systemProxyFactReader;
        _clientSettings = clientSettings ?? new ClientSettings();
        _locator = locator ?? new ComponentLocator();
        _installer = installer ?? new ComponentInstaller();
        _session = new SessionController(gateway, new SystemClock());
        _monitor = new CoreMonitor(gateway, new SystemClock());
        _quality = new QualityTestController(gateway, new SystemClock());
        _profiles = new RoutingProfilesEditor(gateway);
        _connectionProfiles = new ConnectionProfilesEditor(gateway);
        _automation = new RoutingAutomationEditor(gateway);
        _actionRequired = new RoutingActionRequiredController(gateway, new SystemClock());
        _catalog = new ServiceCatalogImporter(gateway);
        _moduleCheck = new ModuleCheckRunner(gateway);
        _zapretCompare = new ZapretCompareController(gateway);
        _dashboardProfiles = new DashboardProfileService(gateway);

        // --- этап 7: Проверки, Сеть, Перенос, Обновления, Контракт ---
        _journal = new CallJournal();
        _checks = new ChecksModel(gateway, _journal);
        _network = new NetworkModel(gateway, _journal);
        _migration = new MigrationModel(gateway, _journal);
        _updater = new UpdaterClient(coreDir, updaterExePath);
        _updates = new UpdateModel(gateway, _updater, _journal);
        _contract = new ContractTable(_journal);
        _zapretCompare.Probe = (url, ct) => new ZapretHttpProbe().MeasureAsync(url, ct);
        _monitor.Updated += view => System.Windows.Application.Current?.Dispatcher.Invoke(() => ApplyMonitor(view));
        _actionRequired.CardChanged += card => System.Windows.Application.Current?.Dispatcher.Invoke(() => ApplyActionCard(card));
        _graph = new BypassTray.Application.Graph.GraphProvider(gateway, new SystemClock());
        _graph.ModelUpdated += model => System.Windows.Application.Current?.Dispatcher.Invoke(() => ApplyGraphModel(model));
        gateway.CoreEventReceived += coreEvent =>
        {
            _actionRequired.OnCoreEvent(coreEvent);
            // Журнал событий: связанные события карточки графа и инспектор маркеров.
            // Метка времени получения — для фильтра по времени (этап 5).
            _eventJournal.Add((coreEvent, DateTimeOffset.Now));
            if (_eventJournal.Count > EventFilterModel.JournalCapacity)
                _eventJournal.RemoveAt(0);
            UpdateRecentEvents();
            _markers.OnCoreEvent(coreEvent);
        };
        CoreDirText = coreDir;
        TestDirText = testDir;
        _coreExePathText = _clientSettings.CoreExePath ?? string.Empty;
        _updaterExePathText = _clientSettings.UpdaterExePath ?? updaterExePath ?? string.Empty;
        _themeChoiceText = _clientSettings.Theme == "light" ? "Светлая" : "Тёмная";
        _minimizeToTrayOnClose = _clientSettings.MinimizeToTrayOnClose;
        _startMinimizedToTray = _clientSettings.StartMinimizedToTray;
        _testScenarioRows = [.. ScenarioCatalog.All.Select(s => new TestScenarioRow(
            s.Id, s.Title,
            s.Mode switch
            {
                TestMode.AutoNoNetwork => "авто (без сети)",
                TestMode.IntegrationDaemon => "интеграционный (демон)",
                TestMode.ControlledBench => "контролируемый стенд",
                TestMode.Manual => "ручной",
                _ => s.Mode.ToString(),
            },
            s.NotVerifiedReason ?? "—"))];
        _aboutText = $"клиент: Bypass Tray {ClientVersion}\nкаталог ядра: {coreDir}\nтестовый каталог: {testDir}";
        _gateway.SnapshotChanged += OnSnapshotChanged;
        _lastObservedConnected = gateway.IsConnected;
        NavigateCommand = new RelayCommandParam<Screen>(Navigate);
        ToggleConnectCommand = new RelayCommand(ToggleConnectAsync, () => !IsBusy);
        ConnectCoreCommand = new RelayCommand(async () => await ConnectCoreAsync(), () => !IsBusy);
        StartSessionCommand = new RelayCommand(RunStartSessionAsync, () => CanRunSession);
        StopSessionCommand = new RelayCommand(RunStopSessionAsync, () => CanRunSession);
        RestartSessionCommand = new RelayCommand(RunRestartSessionAsync, () => CanRunSession);
        PanicDisableCommand = new RelayCommand(RunPanicDisableAsync, () => _gateway.IsConnected && !IsBusy);
        PanicResumeCommand = new RelayCommand(RunPanicResumeAsync, () => _gateway.IsConnected && !IsBusy);
        RetryStaleCommand = new RelayCommand(RunRetryStaleAsync, () => HasStaleDraft && !IsBusy);
        RefreshDataCommand = new RelayCommand(async () => await RefreshDataAsync(), () => !IsBusy);
        SelectNodeCommand = new RelayCommand(RunSelectNodeAsync, () => SelectedNode is not null && !IsBusy);
        RefreshNodesCommand = new RelayCommand(async () => await RunRefreshNodesAsync(), () => _gateway.IsConnected && !IsBusy);
        ImportNodesCommand = new RelayCommand(async () => await RunImportNodesAsync(), () => _gateway.IsConnected && !IsBusy);
        RunQualityTestCommand = new RelayCommand(RunQualityTestAsync, () => _gateway.IsConnected && !IsBusy);
        CancelQualityTestCommand = new RelayCommand(RunCancelQualityTestAsync, () => _gateway.IsConnected && !IsBusy);
        ShowQualityHistoryCommand = new RelayCommand(RunQualityHistoryAsync, () => _gateway.IsConnected && !IsBusy);
        CopyErrorCommand = new RelayCommand(CopyError, () => LastError is not null);
        OpenErrorObjectCommand = new RelayCommand(OpenErrorObject, () => LastErrorScreen is not null);
        ToggleCardCommand = new RelayCommand(() => IsCardExpanded = !IsCardExpanded);
        DeselectCommand = new RelayCommand(Deselect);
        // --- этап 3: главная — баннер проблемы, граф/таблица, подробности линии ---
        DashboardProblemActionCommand = new RelayCommand(RunDashboardProblemAction, () => _dashboardProblemBanner is not null);
        SetDashboardDisplayModeCommand = new RelayCommandParam<DashboardDisplayMode>(mode => DashboardDisplayMode = mode);
        CloseGraphDetailsCommand = new RelayCommand(CloseGraphDetails, () => IsGraphDetailsOpen);
        NavigateSectionCommand = new RelayCommandParam<NavGroup>(g => NavigateToSection(ScreenSections.SectionById(g.SectionId)));
        ToggleNavCommand = new RelayCommand(() => NavCollapsed = !NavCollapsed);

        // --- этап 11: тема и тосты ---
        NavGroups = BuildNavGroups();
        ToggleThemeCommand = new RelayCommand(() => SetTheme(Theme == "light" ? "dark" : "light"));
        DismissToastCommand = new RelayCommandParam<int>(DismissToast);

        // --- этап 12: главная (виджеты), «Настройки», видимость разделов ---
        RebuildDashboard();
        SaveSettingsCommand = new RelayCommand(SaveSettings);
        ResetSettingsCommand = new RelayCommand(ResetSettings);
        MoveWidgetUpCommand = new RelayCommandParam<string>(id => MoveWidget(id, -1), _ => true);
        MoveWidgetDownCommand = new RelayCommandParam<string>(id => MoveWidget(id, +1), _ => true);

        // --- этап 3А: конструктор главной, плитки профилей и действия ---
        OpenDashboardBuilderCommand = new RelayCommand(OpenDashboardBuilder, () => true);
        DashboardProfileApplyCommand = new RelayCommandParam<DashboardProfileTileView>(RunDashboardProfileApplyAsync, _ => true);
        DashboardProfileUnpinCommand = new RelayCommandParam<DashboardProfileTileView>(UnpinDashboardProfile, _ => true);
        DashboardProfileEditCommand = new RelayCommandParam<DashboardProfileTileView>(EditDashboardProfile, _ => true);
        DashboardProfileRebindCommand = new RelayCommandParam<DashboardProfileTileView>(RebindDashboardProfile, _ => true);
        DashboardActionRunCommand = new RelayCommandParam<DashboardActionTileView>(RunDashboardActionButton, _ => true);
        PinProfileToHomeCommand = new RelayCommand(RunPinProfileToHome, () => SelectedProfile is not null);
        GroupPickMoveUpCommand = new RelayCommandParam<ProfileGroupPickView>(p => MoveGroupPick(p.ProfileId, -1), _ => true);
        GroupPickMoveDownCommand = new RelayCommandParam<ProfileGroupPickView>(p => MoveGroupPick(p.ProfileId, +1), _ => true);
        BuildDashboardActionSources();

        // --- этап 13: компоненты, мастер первого запуска ---
        ComponentsSearchCommand = new RelayCommand(async () => await RunComponentsSearchAsync(), () => !IsComponentsSearching && !IsComponentsBusy);
        ComponentsAdoptCommand = new RelayCommandParam<string>(async id => await RunAdoptComponentAsync(id), _ => !IsComponentsBusy);
        ComponentsRemoveCommand = new RelayCommandParam<string>(id => RunRemoveComponent(id), _ => !IsComponentsBusy);
        ComponentsDownloadCommand = new RelayCommandParam<string>(async id => await RunDownloadComponentAsync(id), _ => !IsComponentsBusy);
        ComponentsCancelDownloadCommand = new RelayCommand(() => _componentsDownloadCts?.Cancel(), () => IsComponentsBusy);
        ComponentsOpenModulesCommand = new RelayCommand(() => Navigate(ScreenCatalog.ById(ScreenId.Modules)), () => true);
        ComponentsPickFileCommand = new RelayCommandParam<string>(id => PickComponentFileRequested?.Invoke(id), _ => true);
        LaunchWizardCommand = new RelayCommand(() => OpenWizardRequested?.Invoke(), () => true);

        // --- команды экрана «Профили» (этап 4) ---
        RefreshProfilesCommand = new RelayCommand(
            async () => { await RefreshProfilesAsync(); await RefreshConnectionProfilesAsync(ignoreBusy: true); },
            () => _gateway.IsConnected && !IsBusy);
        CreateProfileCommand = new RelayCommand(RunCreateProfile, () => _gateway.IsConnected && !IsBusy);
        RenameProfileCommand = new RelayCommand(RunRenameProfile, () => SelectedProfile is not null && !IsBusy);
        DuplicateProfileCommand = new RelayCommand(RunDuplicateProfile, () => SelectedProfile is not null && !IsBusy);
        DeleteProfileCommand = new RelayCommand(RunDeleteProfile, () => SelectedProfile is not null && !IsBusy);
        // Пакет C3 (п.4): активный профиль не применяется повторно — «Применить» неактивна.
        ApplyProfileCommand = new RelayCommand(async () => await RunApplyProfileAsync(),
            () => SelectedProfile is not null && !SelectedProfile.IsActive && !IsBusy);
        DiscardDraftCommand = new RelayCommand(RunDiscardDraft, () => HasUnsavedChanges && !IsBusy);
        AddRuleCommand = new RelayCommand(RunAddRule, () => SelectedProfile is not null && !IsBusy);
        DuplicateRuleCommand = new RelayCommand(RunDuplicateRule,
            () => SelectedProfile is not null && SelectedRuleIndex >= 0 && !IsBusy);
        EditRuleAtCommand = new RelayCommandParam<int>(i => LoadRuleEditorFromDraft(i), _ => SelectedProfile is not null);
        RemoveRuleAtCommand = new RelayCommandParam<int>(RunRemoveRuleAt, _ => SelectedProfile is not null);
        UpdateRuleCommand = new RelayCommand(RunUpdateRule, () => SelectedProfile is not null && SelectedRuleIndex >= 0 && !IsBusy);
        RemoveRuleCommand = new RelayCommand(RunRemoveRule, () => SelectedProfile is not null && SelectedRuleIndex >= 0 && !IsBusy);
        WriteProfilesCommand = new RelayCommand(async () => await RunWriteProfilesAsync(), () => _gateway.IsConnected && !IsBusy);
        ReapplyProfilesCommand = new RelayCommand(async () => await RunReapplyProfilesAsync(), () => _profiles.HasDraft && !IsBusy);
        // Пакет C3 (пп.1–2): профиль подключения и режим — секция экрана «Профили».
        RefreshConnectionProfilesCommand = new RelayCommand(
            async () => await RefreshConnectionProfilesAsync(), () => _gateway.IsConnected && !IsBusy);
        CreateConnectionProfileCommand = new RelayCommand(
            async () => await RunCreateConnectionProfileAsync(), () => _gateway.IsConnected && !IsBusy);
        ApplyConnectionProfileCommand = new RelayCommand(
            async () => await RunApplyConnectionProfileAsync(),
            () => SelectedConnectionProfile is not null && !SelectedConnectionProfile.IsActive && !IsBusy);
        SaveConnectionModeCommand = new RelayCommand(
            async () => await RunSaveConnectionModeAsync(),
            () => _gateway.IsConnected && !IsBusy && ConnectionModes.IsValid(SelectedConnectionModeId));
        ResolveConflictReloadCommand = new RelayCommand(RunResolveConflictReload, () => HasRuleConflict && !IsBusy);
        ResolveConflictKeepMineCommand = new RelayCommand(RunResolveConflictKeepMine, () => HasRuleConflict && !IsBusy);
        SaveAutomationCommand = new RelayCommand(async () => await RunSaveAutomationAsync(), () => _gateway.IsConnected && !IsBusy);
        DiscardAutoEditsCommand = new RelayCommand(RunDiscardAutoEdits, () => HasAutoEdits);
        RespondAllowOnceCommand = new RelayCommand(async () => await RunRespondAsync("allow_once"), () => ActionCard is { } && !IsBusy);
        RespondChangeProfileCommand = new RelayCommand(async () => await RunRespondChangeProfileAsync(), () => ActionCard is { } && !IsBusy);
        RespondIgnoreCommand = new RelayCommand(async () => await RunRespondAsync("ignore"), () => ActionCard is { } && !IsBusy);
        ImportCatalogCommand = new RelayCommandParam<string>(async path => await RunImportCatalogAsync(path), _ => _gateway.IsConnected && !IsBusy);
        RollbackCatalogCommand = new RelayCommand(async () => await RunRollbackCatalogAsync(), () => _gateway.IsConnected && !IsBusy);
        ExplainDecisionCommand = new RelayCommand(async () => await RunExplainDecisionAsync(), () => _gateway.IsConnected && !IsBusy);
        RestartPendingCommand = new RelayCommand(async () => await RunRestartPendingAsync(), () => _gateway.IsConnected && !IsBusy);

        // --- команды этапа 5: граф и маркеры ---
        SetGraphViewModeCommand = new RelayCommandParam<GraphViewMode>(mode => GraphViewMode = mode);
        ApplyGraphFilterCommand = new RelayCommand(ApplyGraphFilter);
        ExplainGraphVertexCommand = new RelayCommand(async () => await RunExplainGraphVertexAsync(), () => SelectedGraphVertexId is not null && !IsBusy);
        PauseViewCommand = new RelayCommand(TogglePauseView);
        CompareViewCommand = new RelayCommand(async () => await RunCompareViewAsync(), () => _gateway.IsConnected && !IsBusy);
        ExportSnapshotCommand = new RelayCommandParam<string>(async path => await RunExportSnapshotAsync(path), _ => _graphModel is not null);
        RefreshMarkersCommand = new RelayCommand(async () => await RefreshMarkersAsync(), () => _gateway.IsConnected && !IsBusy);
        PinMarkerCommand = new RelayCommand(PinSelectedMarker, () => MarkerRows.Count > 0);

        // --- команды этапа 6: модули, tg-ws-proxy, zapret2, матрица ---
        RefreshModulesCommand = new RelayCommand(async () => await RefreshModulesAsync(), () => _gateway.IsConnected && !IsBusy);
        RunModuleCheckCommand = new RelayCommand(async () => await RunModuleCheckAsync(), () => SelectedModule is not null && !ModuleCheckRunning && !IsBusy);
        CancelModuleCheckCommand = new RelayCommand(() => _moduleCheckCts?.Cancel(), () => ModuleCheckRunning);
        EnableModuleCommand = new RelayCommand(async () => await RunEnableModuleAsync(), () => SelectedModule is not null && !SelectedModule.Enabled && !IsBusy);
        DisableModuleCommand = new RelayCommand(async () => await RunDisableModuleAsync(), () => SelectedModule is not null && SelectedModule.Enabled && !IsBusy);
        ModuleStartCommand = new RelayCommand(async () => await RunModuleRuntimeAsync("start"), () => SelectedModule is not null && !SelectedModule.IsRunning && !IsBusy);
        ModuleStopCommand = new RelayCommand(async () => await RunModuleRuntimeAsync("stop"), () => SelectedModule is not null && SelectedModule.IsRunning && !IsBusy);
        ModuleRestartCommand = new RelayCommand(async () => await RunModuleRuntimeAsync("restart"), () => SelectedModule is not null && !IsBusy);
        SelectModuleProfileCommand = new RelayCommand(async () => await RunSelectModuleProfileAsync(), () => SelectedModule is not null && !IsBusy);
        UpdateModuleSettingsCommand = new RelayCommand(async () => await RunUpdateModuleSettingsAsync(), () => SelectedModule is not null && !IsBusy);
        ShowTgwsLinkCommand = new RelayCommand(async () => await RunShowTgwsLinkAsync(), () => Tgws is not null && !IsBusy);
        ZapretCompareCommand = new RelayCommand(async () => await RunZapretCompareAsync(), () => Zapret is { IsActive: true } && !IsBusy);
        MatrixProbeCommand = new RelayCommand(async () => await RunMatrixProbeAsync(), () => SelectedMatrixRow is not null && !IsBusy);
        NetworkDiffBeforeCommand = new RelayCommand(async () => await CaptureNetworkBeforeAsync(), () => !IsBusy);
        NetworkDiffAfterCommand = new RelayCommand(async () => await CaptureNetworkAfterAsync(), () => _networkBefore is not null && !IsBusy);
        GameProbeCommand = new RelayCommand(async () => await RunGameProbeAsync(), () => !IsBusy);

        // --- команды этапа 7: Проверки, Сеть, Перенос, Обновления, Контракт ---
        RunChecksNowCommand = new RelayCommand(async () => await RunChecksNowAsync(), () => _gateway.IsConnected && !IsBusy);
        CancelChecksJobCommand = new RelayCommand(async () => await CancelChecksJobAsync(), () => _gateway.IsConnected && !IsBusy && _checks.CurrentJobId is not null);
        RefreshHealthCommand = new RelayCommand(async () => await RefreshHealthAsync(), () => _gateway.IsConnected && !IsBusy);
        RunHealthCommand = new RelayCommand(async () => await RunHealthAsync(), () => _gateway.IsConnected && !IsBusy);
        RefreshReachabilityCommand = new RelayCommand(async () => await RefreshReachabilityAsync(), () => _gateway.IsConnected && !IsBusy);
        ExplainReachabilityCommand = new RelayCommand(async () => await RunExplainReachabilityAsync(), () => _gateway.IsConnected && !IsBusy);
        ResetReachabilityCommand = new RelayCommand(async () => await RunResetReachabilityAsync(), () => _gateway.IsConnected && !IsBusy);

        RefreshNetworkCommand = new RelayCommand(async () => await RefreshNetworkAsync(), () => _gateway.IsConnected && !IsBusy);
        AuditRoutesCommand = new RelayCommand(async () => await RunAuditRoutesAsync(dryRun: true, full: false), () => _gateway.IsConnected && !IsBusy);
        AuditRoutesFullCommand = new RelayCommand(async () => await RunAuditRoutesAsync(dryRun: true, full: true), () => _gateway.IsConnected && !IsBusy);
        ApplyRoutesCommand = new RelayCommand(async () => await RunApplyRoutesAsync(), () => _gateway.IsConnected && !IsBusy);
        RollbackRoutesCommand = new RelayCommand(async () => await RunRollbackRoutesAsync(), () => _gateway.IsConnected && !IsBusy);
        ElevatedCommand = new RelayCommand(async () => await RunElevatedAsync(), () => _gateway.IsConnected && !IsBusy);
        DrouteInstallCommand = new RelayCommand(async () => await RunDrouteAsync(install: true), () => _gateway.IsConnected && !IsBusy);
        DrouteUninstallCommand = new RelayCommand(async () => await RunDrouteAsync(install: false), () => _gateway.IsConnected && !IsBusy);
        GuardArmCommand = new RelayCommand(async () => await RunGuardArmAsync(), () => _gateway.IsConnected && !IsBusy);

        PlanMigrationCommand = new RelayCommand(async () => await RunMigrationPlanAsync(), () => _gateway.IsConnected && !IsBusy);
        ExportBackupCommand = new RelayCommandParam<string>(async path => await RunExportBackupAsync(path), _ => _gateway.IsConnected && !IsBusy);
        ApplyMigrationCommand = new RelayCommand(async () => await RunApplyMigrationAsync(), () => _gateway.IsConnected && !IsBusy);
        AnalyzeTransferCommand = new RelayCommandParam<string>(async path => await RunAnalyzeTransferAsync(path), _ => _gateway.IsConnected && !IsBusy);
        ImportTransferCommand = new RelayCommandParam<string>(async path => await RunImportTransferAsync(path), _ => _gateway.IsConnected && !IsBusy);
        RestoreTransferCommand = new RelayCommand(async () => await RunRestoreTransferAsync(), () => _gateway.IsConnected && !IsBusy && LastImportIdText is not null);

        ConnectUpdaterCommand = new RelayCommand(async () => await RefreshUpdatesAsync(), () => !IsBusy);
        LaunchUpdaterCommand = new RelayCommand(LaunchUpdater, () => !IsBusy && _updater.BuildLaunchProposal() is not null);
        SavePolicyCommand = new RelayCommand(async () => await RunSavePolicyAsync(), () => !IsBusy);
        CheckUpdatesCommand = new RelayCommand(async () => await RunCheckUpdatesAsync(), () => !IsBusy);
        InstallUpdateCommand = new RelayCommand(async () => await RunInstallUpdateAsync(), () => !IsBusy);
        RollbackUpdateCommand = new RelayCommand(async () => await RunRollbackUpdateAsync(), () => !IsBusy);
        ModulesApplyCommand = new RelayCommand(async () => await RunModulesApplyAsync(), () => !IsBusy);
        ModulesRollbackCommand = new RelayCommand(async () => await RunModulesRollbackAsync(), () => !IsBusy);
        PrepareUpdateCommand = new RelayCommand(async () => await RunCoreTransactionAsync("prepare"), () => _gateway.IsConnected && !IsBusy);
        CommitUpdateCommand = new RelayCommand(async () => await RunCoreTransactionAsync("commit"), () => _gateway.IsConnected && !IsBusy);
        AbortUpdateCommand = new RelayCommand(async () => await RunCoreTransactionAsync("abort"), () => _gateway.IsConnected && !IsBusy);

        RefreshContractCommand = new RelayCommand(RefreshContract, () => true);
        OpenContractScreenCommand = new RelayCommand(OpenContractScreen);

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _pollTimer.Tick += (_, _) => _ = RefreshDataAsync();
        _pollTimer.Start();
        // Карточки компонентов строятся сразу: три факта с «нет данных» до поиска/обновления модулей (этап 5).
        RebuildComponentCards();
        RaiseScreenSubtitle();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<Screen> Screens => ScreenCatalog.All;

    public string CoreDirText
    {
        get => _coreDirText;
        set
        {
            if (SetField(ref _coreDirText, value))
                OnCoreDirChanged();
        }
    }

    /// <summary>Смена каталога ядра (пакет 5): идущий проход подключения отменяется,
    /// эпоха растёт — ответ старого каталога не применяется (требование 4).</summary>
    private void OnCoreDirChanged()
    {
        Interlocked.Increment(ref _connectEpoch);
        _connectCts?.Cancel();
    }

    public string TestDirText
    {
        get => _testDirText;
        set => SetField(ref _testDirText, value);
    }

    /// <summary>
    /// P1-4: текущий источник данных плитки (нормализованный каталог): каталог подключённого ядра,
    /// иначе сохранённый каталог, иначе текстовое поле. Плитки с другим источником — Foreign.
    /// </summary>
    public string CurrentProfileSource =>
        DashboardProfileSource.Normalize(_connectedCoreSource ?? _clientSettings.CoreDir ?? CoreDirText);

    // --- этап 12: свойства экрана «Настройки» и модульной главной ---

    /// <summary>Изменения настроек — App сохраняет файл (client-settings.json).</summary>
    public event Action? SettingsChanged;

    public string CoreExePathText
    {
        get => _coreExePathText;
        set => SetField(ref _coreExePathText, value);
    }

    public string UpdaterExePathText
    {
        get => _updaterExePathText;
        set => SetField(ref _updaterExePathText, value);
    }

    /// <summary>Тема через выбор пользователя: «Тёмная»/«Светлая» (применяется сразу).</summary>
    public string ThemeChoiceText
    {
        get => _themeChoiceText;
        set
        {
            if (SetField(ref _themeChoiceText, value))
                SetTheme(value == "Светлая" ? "light" : "dark");
        }
    }

    public bool MinimizeToTrayOnClose
    {
        get => _minimizeToTrayOnClose;
        set => SetField(ref _minimizeToTrayOnClose, value);
    }

    public bool StartMinimizedToTray
    {
        get => _startMinimizedToTray;
        set => SetField(ref _startMinimizedToTray, value);
    }

    public string SettingsErrorText
    {
        get => _settingsErrorText;
        private set => SetField(ref _settingsErrorText, value);
    }

    /// <summary>
    /// Виджеты главной в итоговом порядке (старая схема Enabled/Order — совместимость, этап 12/15b).
    /// Этап 3А: визуальная главная строится из <see cref="DashboardTiles"/> активной раскладки.
    /// </summary>
    public IReadOnlyList<DashboardWidget> DashboardWidgets
    {
        get => _dashboardWidgets;
        private set => SetField(ref _dashboardWidgets, value);
    }

    /// <summary>Элементы активной раскладки (видимые), порядок — массив элементов.</summary>
    public IReadOnlyList<DashboardTileView> DashboardTiles
    {
        get => _dashboardTiles;
        private set => SetField(ref _dashboardTiles, value);
    }

    /// <summary>Строки сетки главной (группировка по размерам; узкое окно — одна колонка).</summary>
    public IReadOnlyList<DashboardRowView> DashboardRows
    {
        get => _dashboardRows;
        private set => SetField(ref _dashboardRows, value);
    }

    /// <summary>Активный вид главной (идентификатор раскладки или готового вида).</summary>
    public string ActiveLayoutId
    {
        get => _activeLayoutId;
        private set => SetField(ref _activeLayoutId, value);
    }

    /// <summary>Имя активного вида («Простой», «Моя главная», …).</summary>
    public string ActiveLayoutName
    {
        get => _activeLayoutName;
        private set => SetField(ref _activeLayoutName, value);
    }

    /// <summary>Статус применения профиля с главной (ожидание и итог).</summary>
    public string DashboardProfileStatusText
    {
        get => _dashboardProfileStatusText;
        private set => SetField(ref _dashboardProfileStatusText, value);
    }

    /// <summary>Один следующий шаг до настройки (вместо пустого графа): подключение/запуск.</summary>
    public string DashboardNextStepText
    {
        get => _dashboardNextStepText;
        private set => SetField(ref _dashboardNextStepText, value);
    }

    /// <summary>Плитка «Статус и подключение»: расширяет сведения без дублирования главной кнопки.</summary>
    public string DashboardStatusDetailsText
    {
        get => _dashboardStatusDetailsText;
        private set => SetField(ref _dashboardStatusDetailsText, value);
    }

    /// <summary>Плитка «Готовность».</summary>
    public string DashboardReadinessText
    {
        get => _dashboardReadinessText;
        private set => SetField(ref _dashboardReadinessText, value);
    }

    /// <summary>Плитка «Модули»: компактная сводка.</summary>
    public string DashboardModulesText
    {
        get => _dashboardModulesText;
        private set => SetField(ref _dashboardModulesText, value);
    }

    /// <summary>Виды для «Закрепить на главной» и выбора в конструкторе.</summary>
    public IReadOnlyList<LayoutOption> PinLayoutOptions
    {
        get => _pinLayoutOptions;
        private set => SetField(ref _pinLayoutOptions, value);
    }

    public string? SelectedPinLayoutId
    {
        get => _selectedPinLayoutId;
        set { if (SetField(ref _selectedPinLayoutId, value)) RebuildGroupPickItems(); }
    }

    /// <summary>
    /// P2-6: строки блока «Избранные профили» экрана «Профили»: отмеченные (в группе выбранного
    /// вида) в порядке profileIds, затем остальные в порядке списка профилей.
    /// </summary>
    public ObservableCollection<ProfileGroupPickView> GroupPickItems => _groupPickItems;

    /// <summary>Список элементов активной раскладки для панели «Что показывать» (чекбоксы + порядок).</summary>
    public IReadOnlyList<WidgetOption> WidgetOptions
    {
        get => _widgetOptions;
        private set => SetField(ref _widgetOptions, value);
    }

    /// <summary>Список разделов рейла для панели «Показывать разделы».</summary>
    public IReadOnlyList<SectionOption> SectionOptions
    {
        get => _sectionOptions;
        private set => SetField(ref _sectionOptions, value);
    }

    public RelayCommand SaveSettingsCommand { get; }
    public RelayCommand ResetSettingsCommand { get; }
    public RelayCommandParam<string> MoveWidgetUpCommand { get; }
    public RelayCommandParam<string> MoveWidgetDownCommand { get; }

    // --- этап 3А: команды плиток и конструктора ---
    public RelayCommandParam<DashboardProfileTileView> DashboardProfileApplyCommand { get; }
    public RelayCommandParam<DashboardProfileTileView> DashboardProfileUnpinCommand { get; }
    public RelayCommandParam<DashboardProfileTileView> DashboardProfileEditCommand { get; }
    public RelayCommandParam<DashboardProfileTileView> DashboardProfileRebindCommand { get; }
    public RelayCommandParam<DashboardActionTileView> DashboardActionRunCommand { get; }
    public RelayCommand PinProfileToHomeCommand { get; }
    public RelayCommandParam<ProfileGroupPickView> GroupPickMoveUpCommand { get; }
    public RelayCommandParam<ProfileGroupPickView> GroupPickMoveDownCommand { get; }

    /// <summary>Вид для выбора («Закрепить на главной», конструктор): готовый или пользовательский.</summary>
    public sealed record LayoutOption(string Id, string Name, bool IsActive)
    {
        public override string ToString() => Name;
    }

    /// <summary>next_action из core.health (виджет «Готовность»).</summary>
    public string NextActionText
    {
        get => _nextActionText;
        private set => SetField(ref _nextActionText, value);
    }

    /// <summary>Активный узел и качество (виджет «Узлы и качество»).</summary>
    public string NodesSummaryText
    {
        get => _nodesSummaryText;
        private set => SetField(ref _nodesSummaryText, value);
    }

    /// <summary>
    /// Пакет C2 (п.6): подсказка, когда ядро не отдаёт метаданные узла (в колонках «—»):
    /// «ядро не отдаёт метаданные узла (движок/доступность/скорость)». Пусто — метаданные есть.
    /// </summary>
    public string NodesMetadataHintText
    {
        get => _nodesMetadataHintText;
        private set => SetField(ref _nodesMetadataHintText, value);
    }

    private string _nodesMetadataHintText = string.Empty;

    /// <summary>Последние события из журнала (виджет «Последние события» и экран «События»).</summary>
    public string RecentEventsText
    {
        get => _recentEventsText;
        private set => SetField(ref _recentEventsText, value);
    }

    /// <summary>Сценарии испытаний T01..T19 (экран «Испытания»).</summary>
    public IReadOnlyList<TestScenarioRow> TestScenarioRows
    {
        get => _testScenarioRows;
        private set => SetField(ref _testScenarioRows, value);
    }

    /// <summary>Экран «О программе»: клиент, каталоги, состояние ядра.</summary>
    public string AboutText
    {
        get => _aboutText;
        private set => SetField(ref _aboutText, value);
    }

    public string ClientVersion { get; } =
        typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "нет данных";

    /// <summary>Цели кнопок перехода между экранами.</summary>
    public Screen ProfilesScreen => ScreenCatalog.ById(ScreenId.Profiles);
    public Screen ModulesScreen => ScreenCatalog.ById(ScreenId.Modules);
    public Screen VpnNodesScreen => ScreenCatalog.ById(ScreenId.VpnNodes);
    public Screen SessionScreen => ScreenCatalog.ById(ScreenId.Session);
    public Screen SettingsScreen => ScreenCatalog.ById(ScreenId.Settings);

    public Screen CurrentScreen
    {
        get => _currentScreen;
        private set => SetField(ref _currentScreen, value);
    }

    /// <summary>Выбор в левой навигации; синхронизируется с CurrentScreen.</summary>
    public Screen? SelectedScreen
    {
        get => _selectedScreen;
        set
        {
            if (SetField(ref _selectedScreen, value) && value is not null)
                Navigate(value);
        }
    }

    /// <summary>
    /// Подзаголовок текущего экрана: динамический по состоянию подключения (не статичный
    /// «появятся после подключения», когда ядро уже подключено и данные идут).
    /// </summary>
    public string ScreenSubtitle
    {
        get => _screenSubtitle;
        private set => SetField(ref _screenSubtitle, value);
    }

    private string _screenSubtitle = string.Empty;

    private void RaiseScreenSubtitle()
    {
        var connected = _gateway.IsConnected;
        var screen = CurrentScreen;
        // События: при подключённом ядре журнал живой — не обещаем «появятся после подключения».
        string subtitle = screen.Id switch
        {
            // Главная: короткая подпись вместо служебного «Смотрите виджеты главной; настройте состав…».
            ScreenId.Dashboard => connected
                ? "Сводка: ядро, сеанс, трафик, события."
                : "Подключитесь к ядру (F2) — виджеты покажут состояние.",
            ScreenId.Events => connected
                ? (_eventJournal.Count > 0
                    ? $"Событий в журнале: {_eventJournal.Count} (последние — справа/ниже)."
                    : "Ядро подключено: события появятся по мере поступления (events.subscribe).")
                : screen.NextAction,
            ScreenId.Checks => connected
                ? "Ядро подключено: запустите проверку доступности."
                : screen.NextAction,
            ScreenId.Modules => connected
                ? "Ядро подключено: установите и запустите модули."
                : screen.NextAction,
            ScreenId.Session => connected
                ? "Ядро подключено: запустите сеанс (F2) и наблюдайте граф."
                : screen.NextAction,
            _ => screen.NextAction,
        };
        ScreenSubtitle = subtitle;
    }

    public IReadOnlyList<StatusView> Badges
    {
        get => _badges;
        private set => SetField(ref _badges, value);
    }

    /// <summary>Раздельная диагностика готовности (каждое значение своим StatusView).</summary>
    public IReadOnlyList<StatusView> ReadinessItems
    {
        get => _readinessItems;
        private set => SetField(ref _readinessItems, value);
    }

    public string CaptureText
    {
        get => _captureText;
        private set => SetField(ref _captureText, value);
    }

    public string? CaptureWarning
    {
        get => _captureWarning;
        private set => SetField(ref _captureWarning, value);
    }

    public string? ProxyNote
    {
        get => _proxyNote;
        private set => SetField(ref _proxyNote, value);
    }

    public string ExecutorDetail
    {
        get => _executorDetail;
        private set => SetField(ref _executorDetail, value);
    }

    public string SessionDetail
    {
        get => _sessionDetail;
        private set => SetField(ref _sessionDetail, value);
    }

    public string SessionStatusText
    {
        get => _sessionStatusText;
        private set => SetField(ref _sessionStatusText, value);
    }

    public string PanicStatusText
    {
        get => _panicStatusText;
        private set => SetField(ref _panicStatusText, value);
    }

    public IReadOnlyList<VpnNodeView> Nodes
    {
        get => _nodes;
        private set => SetField(ref _nodes, value);
    }

    /// <summary>
    /// Инструкция подготовки каталога узлов (этап 5): метод записи узла в контракте отсутствует,
    /// каталог готовится локальным файлом. Показывается на экране «Узлы VPN» вместо кнопки «Добавить».
    /// </summary>
    public string NodesGuideText => VpnNodesGuide.CatalogInstructions(CoreDirText);

    /// <summary>Пустое состояние «нет серверов»: объяснение + инструкция (без чтения JSON).</summary>
    public string NodesEmptyText => VpnNodesGuide.EmptyStateText(_gateway.IsConnected, CoreDirText);

    public VpnNodeView? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (SetField(ref _selectedNode, value))
                SelectNodeCommand.RaiseCanExecuteChanged();
        }
    }

    public string QualitySummaryText
    {
        get => _qualitySummaryText;
        private set => SetField(ref _qualitySummaryText, value);
    }

    public string QualityTargetsText
    {
        get => _qualityTargetsText;
        private set => SetField(ref _qualityTargetsText, value);
    }

    public string QualityMode
    {
        get => _qualityMode;
        set
        {
            if (SetField(ref _qualityMode, value))
                RunQualityTestCommand.RaiseCanExecuteChanged();
        }
    }

    public string QualityHistoryText
    {
        get => _qualityHistoryText;
        private set => SetField(ref _qualityHistoryText, value);
    }

    /// <summary>Последний результат команды управления сеансом.</summary>
    public string? StatusMessage
    {
        get => _statusMessage;
        private set => SetField(ref _statusMessage, value);
    }

    public ScreenId? StatusMessageScreen
    {
        get => _statusMessageScreen;
        private set => SetField(ref _statusMessageScreen, value);
    }

    /// <summary>Есть черновик после STALE_REVISION — доступна кнопка «Повторить».</summary>
    public bool HasStaleDraft
    {
        get => _hasStaleDraft;
        private set
        {
            if (SetField(ref _hasStaleDraft, value))
                RetryStaleCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>Подсказка диагностики bypass-ctl при зависшем IPC.</summary>
    public string DiagnosticsHint
    {
        get => _diagnosticsHint;
        private set => SetField(ref _diagnosticsHint, value);
    }

    /// <summary>Полоса ошибки в подвале видна только при наличии последней ошибки.</summary>
    public bool HasError => !string.IsNullOrEmpty(LastError);

    public string? LastError
    {
        get => _lastError;
        private set
        {
            if (SetField(ref _lastError, value))
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasError)));
        }
    }

    public ScreenId? LastErrorScreen
    {
        get => _lastErrorScreen;
        private set => SetField(ref _lastErrorScreen, value);
    }

    public string LastUpdatedText
    {
        get => _lastUpdatedText;
        private set => SetField(ref _lastUpdatedText, value);
    }

    public string ConnectButtonText
    {
        get => _connectButtonText;
        private set => SetField(ref _connectButtonText, value);
    }

    /// <summary>
    /// P2-11: кнопка в шапке главной скрыта, когда основное действие — «Настроить»
    /// (SessionPrimaryAction.Configure): кнопка верхней панели остаётся единственной.
    /// </summary>
    public bool DashboardPrimaryActionHidden
    {
        get => _dashboardPrimaryActionHidden;
        private set => SetField(ref _dashboardPrimaryActionHidden, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetField(ref _isBusy, value))
            {
                UpdateConnectButtonText();
                RaiseSessionCanExecute();
            }
        }
    }

    public bool IsCardExpanded
    {
        get => _isCardExpanded;
        set
        {
            if (SetField(ref _isCardExpanded, value))
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardColumnWidth)));
        }
    }

    /// <summary>Ширина колонки карточки: в режиме Full — 264/40 по развороту, иначе 0 (карточка — оверлей).</summary>
    public double CardColumnWidth => NavMode == NavMode.Full ? (IsCardExpanded ? 264 : 40) : 0;

    /// <summary>Окно видимо; при скрытии в трей опрос графа останавливается (этап 5).</summary>
    public bool IsWindowVisible
    {
        get => _isWindowVisible;
        set
        {
            if (SetField(ref _isWindowVisible, value))
                UpdateGraphVisibility();
        }
    }

    public bool IsGraphVisible
    {
        get => _isGraphVisible;
        private set => SetField(ref _isGraphVisible, value);
    }

    public string SystemInfoText
    {
        get => _systemInfoText;
        private set => SetField(ref _systemInfoText, value);
    }

    // --- свойства экрана «Профили» (этап 4) ---

    public IReadOnlyList<RoutingProfileView> Profiles
    {
        get => _profilesList;
        private set => SetField(ref _profilesList, value);
    }

    public RoutingProfileView? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            // Единая смена профиля: список, опрос и команды идут через этот сеттер.
            // Переустановка того же id (новый объект после опроса) вопросов не задаёт
            // и черновик не трогает.
            var previousId = _selectedProfile?.Id;
            if (value?.Id == previousId)
            {
                if (SetField(ref _selectedProfile, value))
                {
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanCreateAsCopy)));
                    ApplyProfileCommand.RaiseCanExecuteChanged();
                }
                return;
            }
            // Несохранённые изменения: сохранить/отбросить/остаться. Отмена и «Сохранить»
            // оставляют выбор на старом профиле (список возвращается через PropertyChanged).
            if (HasUnsavedChanges && !ConfirmProfileSwitch(value?.Id))
                return;
            if (SetField(ref _selectedProfile, value))
            {
                LoadRuleDraft(value?.Id);
                ClearRuleConflict(); // смена профиля: у нового профиля своя база и свой конфликт
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanCreateAsCopy)));
                // Пакет C3 (п.4): «Применить» переоценивается при смене выбора —
                // без перевыбора строки (кнопка была неактивна до UIA-выбора).
                ApplyProfileCommand.RaiseCanExecuteChanged();
            }
        }
    }

    // --- свойства секции «Профиль подключения» (пакет C3, пп.1–2) ---

    /// <summary>Профили подключения (сессии): profiles.list — id + имя, отметка активного.</summary>
    public IReadOnlyList<ConnectionProfileView> ConnectionProfiles
    {
        get => _connectionProfilesList;
        private set => SetField(ref _connectionProfilesList, value);
    }

    public ConnectionProfileView? SelectedConnectionProfile
    {
        get => _selectedConnectionProfile;
        set
        {
            if (SetField(ref _selectedConnectionProfile, value))
                ApplyConnectionProfileCommand.RaiseCanExecuteChanged();
        }
    }

    public string NewConnectionProfileName
    {
        get => _newConnectionProfileNameText;
        set
        {
            if (SetField(ref _newConnectionProfileNameText, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NewConnectionProfileIdPreview)));
                CreateConnectionProfileCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>Идентификатор будущего профиля подключения: транслит названия (латиница/цифры/дефис).</summary>
    public string NewConnectionProfileIdPreview =>
        _newConnectionProfileNameText.Trim().Length == 0
            ? string.Empty
            : RoutingProfileIds.Generate(_newConnectionProfileNameText, ConnectionProfiles.Select(p => p.Id));

    public IReadOnlyList<ConnectionModeOption> ConnectionModeOptions
    {
        get => _connectionModeOptions;
        private set => SetField(ref _connectionModeOptions, value);
    }

    /// <summary>Выбранный режим подключения (blocked/all); null — не задан/не выбран.</summary>
    public string? SelectedConnectionModeId
    {
        get => _selectedConnectionModeId;
        set
        {
            if (SetField(ref _selectedConnectionModeId, value))
            {
                _connectionModeTouched = true;
                SaveConnectionModeCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>Текущий режим подключения из ядра (settings.get); «не задан», если ключа нет.</summary>
    public string ConnectionModeCurrentText
    {
        get => _connectionModeCurrentText;
        private set => SetField(ref _connectionModeCurrentText, value);
    }

    public string ConnectionProfilesStatusText
    {
        get => _connectionProfilesStatusText;
        private set => SetField(ref _connectionProfilesStatusText, value);
    }

    public string ConnectionProfilesErrorText
    {
        get => _connectionProfilesErrorText;
        private set => SetField(ref _connectionProfilesErrorText, value);
    }

    /// <summary>Подпись отложенного применения профиля («будет применён после остановки/перезапуска сеанса»).</summary>
    public string ConnectionProfilesPendingText
    {
        get => _connectionProfilesPendingText;
        private set => SetField(ref _connectionProfilesPendingText, value);
    }

    /// <summary>Пустой список профилей подключения: подсказка «без него сеанс не запустится».</summary>
    public string ConnectionProfilesEmptyHint =>
        ConnectionProfiles.Count == 0 && _gateway.IsConnected
            ? "Профиль подключения не создан — без него сеанс не запустится."
            : string.Empty;

    public IReadOnlyList<string> RuleTexts
    {
        get => _ruleTexts;
        private set => SetField(ref _ruleTexts, value);
    }

    private IReadOnlyList<RuleRow> _ruleRows = [];

    /// <summary>Строки таблицы правил: «Что» (сервис/домены), «Куда» (путь по-русски), «Условия».</summary>
    public IReadOnlyList<RuleRow> RuleRows
    {
        get => _ruleRows;
        private set => SetField(ref _ruleRows, value);
    }

    /// <summary>
    /// Строка таблицы правил профиля (индекс — для выбора/удаления/дублирования).
    /// Этап 4А: путь (фильтр) и конфликты возле обеих строк группы (важность — цвет/значок).
    /// </summary>
    public sealed record RuleRow(
        int Index, string What, string Where, string Conditions, string Path, string Issues, RoutingIssueSeverity? IssueSeverity);

    private void RefreshRuleTexts()
    {
        RuleTexts = [.. _ruleDraft.Select(r => r.Describe())];
        // Конфликты привязываются к строкам профиля: замечание у каждой строки группы матчера.
        var conflicts = SelectedProfile is { } profile && _profilesData.Profiles.TryGetValue(profile.Id, out var entry)
            ? RoutingRuleConflicts.ForRules(entry with { Rules = _ruleDraft })
            : [];
        var rows = _ruleDraft.Select((r, i) =>
        {
            var what = new List<string>();
            if (!string.IsNullOrEmpty(r.Service))
                what.Add(r.Service);
            what.AddRange(r.Domains);
            var conditions = new List<string>();
            if (!string.IsNullOrEmpty(r.Process))
                conditions.Add("процесс: " + r.Process);
            if (r.GamePort is { } port)
                conditions.Add("порт: " + port);
            if (!string.IsNullOrEmpty(r.Server))
                conditions.Add("узел: " + r.Server);
            var issues = i < conflicts.Count ? conflicts[i] : [];
            return new RuleRow(
                i,
                what.Count == 0 ? "—" : string.Join(", ", what),
                PathLabel(r.Path),
                conditions.Count == 0 ? "—" : string.Join(" · ", conditions),
                r.Path,
                RoutingRuleConflicts.TextOf(issues),
                RoutingRuleConflicts.SeverityOf(issues));
        }).ToList();

        // Поиск по правилам и фильтр по пути (длинные списки): индексы строк — индексы черновика.
        RuleRows = [.. rows.Where(r =>
            RoutingRuleListFilter.Matches(RuleSearchText, RulePathFilter, r.Path, r.What, r.Where, r.Conditions))];
        _selectedRuleRow = RuleRows.FirstOrDefault(r => r.Index == SelectedRuleIndex);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedRuleRow)));
    }

    private static string PathLabel(string path) => path switch
    {
        "vpn" => "VPN",
        "direct" => "Напрямую",
        "block" => "Блокировка",
        "zapret" => "Zapret",
        "tgws" => "TGWS",
        "auto" => "Авто",
        _ => path,
    };

    public int SelectedRuleIndex
    {
        get => _selectedRuleIndex;
        set
        {
            if (SetField(ref _selectedRuleIndex, value))
                LoadRuleEditorFromDraft(value);
        }
    }

    // --- этап 4А: поиск/фильтр списка правил, выбор строки, «Дополнительно», предупреждения записи ---

    private RuleRow? _selectedRuleRow;
    private string _ruleSearchText = string.Empty;
    private string _rulePathFilter = string.Empty;
    private string _serviceSearchText = string.Empty;
    private bool _advancedExpanded;
    private string _advancedHeaderText = "Дополнительно";
    private string _activeProfileImpactText = string.Empty;
    private string _parallelChangeText = string.Empty;
    private string _postSaveHintText = string.Empty;
    private bool _createProfileAsCopy;

    /// <summary>Выбор строки списка правил: индекс черновика берётся из строки (фильтр не сбивает индекс).</summary>
    public RuleRow? SelectedRuleRow
    {
        get => _selectedRuleRow;
        set
        {
            if (SetField(ref _selectedRuleRow, value) && value is not null && value.Index != SelectedRuleIndex)
                SelectedRuleIndex = value.Index;
        }
    }

    /// <summary>Поиск по правилам: подстрока в «Что/Куда/Условия».</summary>
    public string RuleSearchText
    {
        get => _ruleSearchText;
        set
        {
            if (SetField(ref _ruleSearchText, value))
                RefreshRuleTexts();
        }
    }

    /// <summary>Фильтр списка правил по пути (пусто — все пути).</summary>
    public string RulePathFilter
    {
        get => _rulePathFilter;
        set
        {
            if (SetField(ref _rulePathFilter, value))
                RefreshRuleTexts();
        }
    }

    /// <summary>Варианты фильтра по пути: «Все пути» + пути валидатора с подписями.</summary>
    public IReadOnlyList<RoutingPathChoice> RulePathFilterOptions { get; } =
        [new(string.Empty, "Все пути", string.Empty), .. RoutingPathChoices.All];

    /// <summary>Поиск по каталогу сервисов в вопросе «Для чего?» (подстрока, без учёта регистра).</summary>
    public string ServiceSearchText
    {
        get => _serviceSearchText;
        set
        {
            if (SetField(ref _serviceSearchText, value))
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FilteredTargetOptions)));
        }
    }

    public IReadOnlyList<string> FilteredTargetOptions => RoutingServiceSearch.Filter(TargetOptions, ServiceSearchText);

    /// <summary>Блок «Дополнительно»: домены, процесс, игровой порт, узел. Простой вид и блок
    /// редактируют один черновик — сворачивание не меняет правило.</summary>
    public bool AdvancedExpanded
    {
        get => _advancedExpanded;
        set
        {
            if (SetField(ref _advancedExpanded, value))
                RefreshAdvancedHeader();
        }
    }

    /// <summary>Заголовок «Дополнительно»: количество заданных параметров и краткое резюме.</summary>
    public string AdvancedHeaderText => _advancedHeaderText;

    /// <summary>Отдельное предупреждение о влиянии сохранения активного профиля (пусто — профиль не активный).</summary>
    public string ActiveProfileImpactText => _activeProfileImpactText;

    /// <summary>Параллельное изменение ядра при черновике: перечитать и сравнить, черновик не стёрт.</summary>
    public string ParallelChangeText => _parallelChangeText;

    /// <summary>
    /// Конфликт черновика правил (P1-2): профиль изменён другим клиентом после открытия черновика,
    /// запись заблокирована до решения. Не затирается опросом RefreshProfilesAsync.
    /// </summary>
    public bool HasRuleConflict
    {
        get => _hasRuleConflict;
        private set => SetField(ref _hasRuleConflict, value);
    }

    /// <summary>Различия конфликта (многострочно): что изменил другой клиент и чем отличается черновик.</summary>
    public string RuleConflictText
    {
        get => _ruleConflictText;
        private set => SetField(ref _ruleConflictText, value);
    }

    /// <summary>После успешной записи: «Применить» и «Закрепить на главной» — независимые действия.</summary>
    public string PostSaveHintText => _postSaveHintText;

    /// <summary>Создание как копия текущего профиля (правила копируются; id составляется из названия).</summary>
    public bool CreateProfileAsCopy
    {
        get => _createProfileAsCopy;
        set => SetField(ref _createProfileAsCopy, value);
    }

    public bool CanCreateAsCopy => SelectedProfile is not null;

    private void RefreshAdvancedHeader()
    {
        // Заголовок — по текущему вводу редактора: оба представления правят один черновик.
        _advancedHeaderText = RoutingAdvancedSummary.Header(BuildRuleFromEditor());
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AdvancedHeaderText)));
    }

    public IReadOnlyList<string> ServiceOptions
    {
        get => _serviceOptions;
        private set
        {
            if (SetField(ref _serviceOptions, value))
                SetField(ref _serviceOptionsForCombo, ["(нет)", .. value]);
        }
    }

    public IReadOnlyList<string> ServiceOptionsForCombo => _serviceOptionsForCombo;

    /// <summary>Видимость карточки подтверждения routing.action_required.</summary>
    public bool ActionCardVisible => ActionCard is not null;

    // Поля редактора правила: уведомление нужно, чтобы заголовок свёрнутого «Дополнительно»
    // (количество и резюме параметров) обновлялся при вводе, а не только при смене пути/выборе.
    private string? _selectedService = RoutingRuleFormModel.NoTarget;
    private string _domainsText = string.Empty;
    private string _processText = string.Empty;
    private string _gamePortText = string.Empty;
    private string _serverText = string.Empty;

    public string? SelectedService
    {
        get => _selectedService;
        set { if (SetField(ref _selectedService, value)) RefreshAdvancedHeader(); }
    }

    public string DomainsText
    {
        get => _domainsText;
        set { if (SetField(ref _domainsText, value)) RefreshAdvancedHeader(); }
    }

    private string _selectedPath = "vpn";

    /// <summary>Путь правила: смена пути меняет набор применимых параметров и объяснение.</summary>
    public string SelectedPath
    {
        get => _selectedPath;
        set
        {
            if (SetField(ref _selectedPath, value))
                RefreshRuleForm();
        }
    }

    public string ProcessText
    {
        get => _processText;
        set { if (SetField(ref _processText, value)) RefreshAdvancedHeader(); }
    }

    public string GamePortText
    {
        get => _gamePortText;
        set { if (SetField(ref _gamePortText, value)) RefreshAdvancedHeader(); }
    }

    public string ServerText
    {
        get => _serverText;
        set { if (SetField(ref _serverText, value)) RefreshAdvancedHeader(); }
    }

    // --- этап 4: форма правила (подписи, примеры, применимость, ошибки полей) ---

    /// <summary>Модель формы правила: данные ядра (каталог, узлы, режим доступности).</summary>
    public RoutingRuleFormModel RuleForm => _ruleForm ??= new RoutingRuleFormModel(_profilesData, _coreNodes, _reachabilityActive);

    public IReadOnlyList<RoutingPathChoice> PathOptions => RoutingPathChoices.All;

    public IReadOnlyList<string> TargetOptions => RuleForm.TargetOptions;

    public string PathExplanation => _pathExplanation;

    public bool IsProcessApplicable => _isProcessApplicable;
    public bool IsGamePortApplicable => _isGamePortApplicable;
    public bool IsServerApplicable => _isServerApplicable;

    public string ServiceExample => RoutingRuleFormModel.Example("service");
    public string DomainsExample => RoutingRuleFormModel.Example("domains");
    public string ProcessExample => RoutingRuleFormModel.Example("process");
    public string GamePortExample => RoutingRuleFormModel.Example("game_port");
    public string ServerExample => RoutingRuleFormModel.Example("server");

    /// <summary>Ошибки валидатора рядом с полями (пусто — ошибки нет).</summary>
    public string ServiceError => _serviceError;
    public string DomainsError => _domainsError;
    public string PathError => _pathError;
    public string ProcessError => _processError;
    public string GamePortError => _gamePortError;
    public string ServerError => _serverError;

    /// <summary>Форма только для чтения: запись без потери полей невозможна.</summary>
    public bool IsRuleFormReadOnly => _ruleFormReadOnly;

    public string RuleFormReadOnlyReason => _ruleFormReadOnlyReason;

    /// <summary>Резюме правила перед сохранением — только из выбранных данных.</summary>
    public string SummaryText => _summaryText;

    /// <summary>Автоматика профиля — отдельной строкой (не смешивается с правилом).</summary>
    public string AutomationSeparateText => _automationSeparateText;

    public string NewConnectionsNote => RoutingRuleSummary.NewConnectionsNote;

    public string AutoVsProfileHint => RoutingRuleSummary.AutoVsProfileHint;

    /// <summary>Ошибка сохранения/применения: показывается рядом с действием, черновик не стирается.</summary>
    public string ActionErrorText
    {
        get => _actionErrorText;
        private set => SetField(ref _actionErrorText, value);
    }

    /// <summary>
    /// Несохранённые изменения: отложенный патч или черновик правил, отличающийся от сохранённого.
    /// Сравнение по описанию правила: исходный JSON (Raw) у черновика пустой и на равенство влиять не должен.
    /// </summary>
    public bool HasUnsavedChanges =>
        _pendingPatchBuilder is not null
        || (SelectedProfile is { } profile
            && _profilesData.Profiles.TryGetValue(profile.Id, out var saved)
            && !saved.Rules.Select(r => r.Describe()).SequenceEqual(_ruleDraft.Select(r => r.Describe())));

    /// <summary>Запрос ухода с несохранёнными изменениями (сохранить/отбросить/остаться). В тестах подменяется.</summary>
    public Func<bool>? ConfirmDraftLeaveOverride { get; set; }

    /// <summary>Запрос смены профиля при несохранённых изменениях. В тестах подменяется.</summary>
    public Func<ProfileSwitchChoice>? ProfileSwitchConfirmOverride { get; set; }

    public string RuleIssuesText
    {
        get => _ruleIssuesText;
        private set => SetField(ref _ruleIssuesText, value);
    }

    public string PreviewText
    {
        get => _previewText;
        private set => SetField(ref _previewText, value);
    }

    /// <summary>Форма создания: достаточно названия, идентификатор составляется автоматически.</summary>
    public string NewProfileName
    {
        get => _newProfileNameText;
        set
        {
            if (SetField(ref _newProfileNameText, value))
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NewProfileIdPreview)));
        }
    }

    public string NewProfileIdPreview =>
        RoutingProfileIds.Generate(_newProfileNameText, _profilesData.Profiles.Keys);

    public string RenameNameText { get; set; } = string.Empty;
    public string DuplicateIdText { get; set; } = string.Empty;
    public string DeleteReplacementText { get; set; } = string.Empty;

    public string ProfilesStatusText
    {
        get => _profilesStatusText;
        private set => SetField(ref _profilesStatusText, value);
    }

    public string CatalogText
    {
        get => _catalogText;
        private set => SetField(ref _catalogText, value);
    }

    public string CatalogMetaText
    {
        get => _catalogMetaText;
        private set => SetField(ref _catalogMetaText, value);
    }

    public string ScenarioText => ServiceCatalogModel.ScenarioText;

    public string AutomationText
    {
        get => _automationText;
        private set => SetField(ref _automationText, value);
    }

    public string AutoPreset
    {
        get => _autoPreset;
        set
        {
            if (SetField(ref _autoPreset, value) && !_autoLoading)
                SetAutoEdited(true);
        }
    }

    public string AutoDefaultPath
    {
        get => _autoDefaultPath;
        set
        {
            if (SetField(ref _autoDefaultPath, value) && !_autoLoading)
                SetAutoEdited(true);
        }
    }

    public string AutoBudget
    {
        get => _autoBudget;
        set
        {
            if (SetField(ref _autoBudget, value) && !_autoLoading)
                SetAutoEdited(true);
        }
    }

    public string AutoCapture
    {
        get => _autoCapture;
        set
        {
            if (SetField(ref _autoCapture, value) && !_autoLoading)
                SetAutoEdited(true);
        }
    }

    public string AutoMaxReadyText
    {
        get => _autoMaxReadyText;
        set
        {
            if (SetField(ref _autoMaxReadyText, value) && !_autoLoading)
                SetAutoEdited(true);
        }
    }

    public string AutoPoolAllowText
    {
        get => _autoPoolAllowText;
        set
        {
            if (SetField(ref _autoPoolAllowText, value) && !_autoLoading)
                SetAutoEdited(true);
        }
    }

    /// <summary>P1-3: пользователь правил поля автоматики с последней синхронизации с ядром.</summary>
    public bool HasAutoEdits => _autoEdited;

    /// <summary>P1-3: автоматику изменил другой клиент при правках пользователя; текст показывается в «Режиме».</summary>
    public string AutoConflictText
    {
        get => _autoConflictText;
        private set => SetField(ref _autoConflictText, value);
    }

    public ActionRequiredCard? ActionCard
    {
        get => _actionCard;
        private set
        {
            if (SetField(ref _actionCard, value))
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActionCardVisible)));
        }
    }

    public string ExplainHostText { get; set; } = string.Empty;
    public string ExplainPortText { get; set; } = "443";
    public string ExplainTransport { get; set; } = "tcp";

    public string ExplainText
    {
        get => _explainText;
        private set => SetField(ref _explainText, value);
    }

    public bool HasPendingRestart
    {
        get => _hasPendingRestart;
        private set
        {
            if (SetField(ref _hasPendingRestart, value))
                RestartPendingCommand.RaiseCanExecuteChanged();
        }
    }

    public string PendingRestartText
    {
        get => _pendingRestartText;
        private set => SetField(ref _pendingRestartText, value);
    }

    public ICommand NavigateCommand { get; }
    public RelayCommand ToggleConnectCommand { get; }

    /// <summary>Явное намерение: подключить клиента к ядру (без запуска/остановки сеанса).</summary>
    public RelayCommand ConnectCoreCommand { get; }
    public RelayCommand StartSessionCommand { get; }
    public RelayCommand StopSessionCommand { get; }
    public RelayCommand RestartSessionCommand { get; }
    public RelayCommand PanicDisableCommand { get; }
    public RelayCommand PanicResumeCommand { get; }
    public RelayCommand RetryStaleCommand { get; }
    public RelayCommand RefreshDataCommand { get; }
    public RelayCommand SelectNodeCommand { get; }
    public RelayCommand RefreshNodesCommand { get; }
    /// <summary>«Импорт узлов…» (пакет C2, п.6): nodes.json → каталог данных → catalog.update → перескладка.</summary>
    public RelayCommand ImportNodesCommand { get; }
    public RelayCommand RunQualityTestCommand { get; }
    public RelayCommand CancelQualityTestCommand { get; }
    public RelayCommand ShowQualityHistoryCommand { get; }
    public ICommand CopyErrorCommand { get; }
    public ICommand OpenErrorObjectCommand { get; }
    public ICommand ToggleCardCommand { get; }
    public ICommand DeselectCommand { get; }

    // --- команды экрана «Профили» (этап 4) ---
    public RelayCommand RefreshProfilesCommand { get; }
    public RelayCommand CreateProfileCommand { get; }
    public RelayCommand RenameProfileCommand { get; }
    public RelayCommand DuplicateProfileCommand { get; }
    public RelayCommand DeleteProfileCommand { get; }

    /// <summary>«Применить»: сделать сохранённый профиль активным (routing_active в ядро).</summary>
    public RelayCommand ApplyProfileCommand { get; }

    /// <summary>«Отбросить»: вернуть черновик к данным ядра.</summary>
    public RelayCommand DiscardDraftCommand { get; }
    public RelayCommand AddRuleCommand { get; }
    public RelayCommand UpdateRuleCommand { get; }
    public RelayCommand RemoveRuleCommand { get; }

    /// <summary>Дублировать выбранное правило (этап 4А: длинные списки).</summary>
    public RelayCommand DuplicateRuleCommand { get; }

    /// <summary>Выбрать правило в редакторе по индексу строки таблицы.</summary>
    public RelayCommandParam<int> EditRuleAtCommand { get; }

    /// <summary>Удалить правило по индексу строки таблицы.</summary>
    public RelayCommandParam<int> RemoveRuleAtCommand { get; }
    public RelayCommand WriteProfilesCommand { get; }
    public RelayCommand ReapplyProfilesCommand { get; }

    // --- команды секции «Профиль подключения» экрана «Профили» (пакет C3, пп.1–2) ---

    /// <summary>Перечитать список профилей подключения и режим (profiles.list + settings.get).</summary>
    public RelayCommand RefreshConnectionProfilesCommand { get; }

    /// <summary>«Создать профиль…»: settings.patch полным списком profiles.</summary>
    public RelayCommand CreateConnectionProfileCommand { get; }

    /// <summary>«Применить»: profiles.apply (активный профиль не применяется повторно).</summary>
    public RelayCommand ApplyConnectionProfileCommand { get; }

    /// <summary>«Сохранить» режим подключения: settings.patch {"mode": ...}.</summary>
    public RelayCommand SaveConnectionModeCommand { get; }

    /// <summary>«Загрузить версию ядра»: черновик заменяется правилами ядра, конфликт снят.</summary>
    public RelayCommand ResolveConflictReloadCommand { get; }

    /// <summary>«Оставить мой черновик»: черновик сохраняется, следующая запись перезапишет ядро.</summary>
    public RelayCommand ResolveConflictKeepMineCommand { get; }
    public RelayCommand SaveAutomationCommand { get; }

    /// <summary>«Вернуть сохранённое»: поля режима возвращаются к сохранённому ядром, правки сняты.</summary>
    public RelayCommand DiscardAutoEditsCommand { get; }
    public RelayCommand RespondAllowOnceCommand { get; }
    public RelayCommand RespondChangeProfileCommand { get; }
    public RelayCommand RespondIgnoreCommand { get; }
    public RelayCommandParam<string> ImportCatalogCommand { get; }
    public RelayCommand RollbackCatalogCommand { get; }
    public RelayCommand ExplainDecisionCommand { get; }
    public RelayCommand RestartPendingCommand { get; }

    // --- команды этапа 5: граф и маркеры ---
    public RelayCommandParam<GraphViewMode> SetGraphViewModeCommand { get; }
    public RelayCommand ApplyGraphFilterCommand { get; }
    public RelayCommand ExplainGraphVertexCommand { get; }
    public RelayCommand PauseViewCommand { get; }
    public RelayCommand CompareViewCommand { get; }
    public RelayCommandParam<string> ExportSnapshotCommand { get; }
    public RelayCommand RefreshMarkersCommand { get; }
    public RelayCommand PinMarkerCommand { get; }

    // --- команды этапа 6: модули, tg-ws-proxy, zapret2, матрица ---
    public RelayCommand RefreshModulesCommand { get; }
    public RelayCommand RunModuleCheckCommand { get; }
    public RelayCommand CancelModuleCheckCommand { get; }
    public RelayCommand EnableModuleCommand { get; }
    public RelayCommand DisableModuleCommand { get; }
    public RelayCommand ModuleStartCommand { get; }
    public RelayCommand ModuleStopCommand { get; }
    public RelayCommand ModuleRestartCommand { get; }
    public RelayCommand SelectModuleProfileCommand { get; }
    public RelayCommand UpdateModuleSettingsCommand { get; }
    public RelayCommand ShowTgwsLinkCommand { get; }
    public RelayCommand ZapretCompareCommand { get; }
    public RelayCommand MatrixProbeCommand { get; }
    public RelayCommand NetworkDiffBeforeCommand { get; }
    public RelayCommand NetworkDiffAfterCommand { get; }
    public RelayCommand GameProbeCommand { get; }

    public void Navigate(Screen screen)
    {
        // Уход с экрана «Профили» при несохранённых изменениях: сохранить / отбросить / остаться.
        if (CurrentScreen.Id == ScreenId.Profiles && screen.Id != ScreenId.Profiles
            && HasUnsavedChanges && !ConfirmLeaveProfileDraft())
            return;
        CurrentScreen = screen;
        SelectedScreen = screen;
        // Возврат к последнему выбранному в разделе (Настройки и т.п.).
        if (ScreenSections.SectionOf(screen.Id) is { } section)
            _lastInSection[section.Id] = screen;
        // Выбор вложенного экрана раскрывает свёрнутую навигацию: раздел/вкладка видны.
        if (NavMode == NavMode.Collapsed)
            NavCollapsed = false;
        RaiseNavSelectionChanged();
        RaiseScreenSubtitle();
        // «Главная»: карточка объекта по умолчанию свёрнута; опрос графа — по видимости виджета.
        if (screen.Id == ScreenId.Dashboard)
            IsCardExpanded = false;
        UpdateGraphVisibility();
        // Экран «Модули» — перечитать карточки; «Проверки» — построить матрицу.
        if (screen.Id == ScreenId.Modules)
            FireAndForget(RefreshModulesAsync);
        if (screen.Id == ScreenId.Checks)
            FireAndForget(BuildMatrixAsync);
        // Экран «Маркеры» — включить обновление маркеров (как вкладка этапа 5).
        MarkersTabActive = screen.Id == ScreenId.Markers;
        if (screen.Id == ScreenId.Markers)
            FireAndForget(RefreshMarkersAsync);
        // Этап 7: открытие экрана — только чтение (без мутаций data-dir).
        if (screen.Id == ScreenId.Network)
            FireAndForget(RefreshNetworkAsync);
        if (screen.Id == ScreenId.Transfer)
            FireAndForget(RunMigrationPlanAsync);
        if (screen.Id == ScreenId.Updates)
            FireAndForget(RefreshUpdatesAsync);
        if (screen.Id == ScreenId.Contract)
            RefreshContract();
    }

    /// <summary>
    /// Фоновое обновление экрана без «висящего» таска: без ядра сценарий бросает
    /// CoreNotConnectedException — экран показывает пустое состояние, ошибка в футер не уходит.
    /// Запуск в UI-потоке: continuation'ы возвращаются туда же (IsBusy и команды — UI-состояние).
    /// </summary>
    private async void FireAndForget(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (CoreNotConnectedException)
        {
            // нет ядра — пустое состояние экрана, не ошибка
        }
        catch (Exception ex)
        {
            ReportUnhandledError("Обновление экрана не удалось: " + ex.Message);
        }
    }

    /// <summary>Матрица VPN: строки = сценарии (движок × режим × транспорт × семейство IP).</summary>
    private async Task BuildMatrixAsync()
    {
        bool tunAvailable = false;
        try
        {
            var routing = await _gateway.InvokeAsync("routing.state", null, CancellationToken.None);
            var tun = routing?["tun"] as JsonObject;
            tunAvailable = JsonNodeHelpers.GetString(tun?["observed"]) is "up" or "running" or "ok";
        }
        catch (CoreCallException)
        {
            tunAvailable = false; // TUN-наблюдение недоступно — TUN-строки «Не поддерживается»
        }

        // IPv6 на узле: каталог узлов пуст на этой машине (nodes.json не подготовлен) —
        // IPv6-строки «Не поддерживается» с причиной (не выдумываем узлы).
        var context = new VpnMatrixContext(
            TunAvailable: tunAvailable,
            Ipv6OnNode: false,
            SessionRunning: _gateway.CurrentSnapshot.SessionState is "running" or "degraded",
            Engines: ["sing-box", "xray"],
            ActiveNode: null, // активный узел — в connection.nodes/state.get; для матрицы не требуется
            ControlTarget: null);
        MatrixRows = VpnMatrixModel.Build(context);
        MatrixText = MatrixRows.All(r => r.Cells.All(c => c.State == MatrixCellState.NotTested))
            ? "Не проверено: пробы не выполнялись. Выберите строку и нажмите «Проба строки»."
            : $"Строк: {MatrixRows.Count}.";
        RebuildCheckResultRows();
    }

    /// <summary>Esc: снять выбор (карточка объекта и навигация).</summary>
    public void Deselect()
    {
        SelectedScreen = null;
    }

    /// <summary>
    /// F2 / основная кнопка: выполняет основное действие представления состояния сеанса
    /// (SessionStatusPresentation). Если состояние сменилось с момента отрисовки (устаревшее
    /// нажатие), действие отменяется и вид обновляется — противоположное действие не выполняется
    /// (P0: «Подключиться» при running не останавливает сеанс). Идущая операция блокирует повтор.
    /// </summary>
    private async void ToggleConnectAsync()
    {
        if (IsBusy)
            return;
        var current = BuildSessionPresentation();
        if (current.Action == SessionPrimaryAction.None || current.Action != _renderedPrimaryAction)
        {
            UpdateConnectButtonText();
            return;
        }

        switch (current.Action)
        {
            case SessionPrimaryAction.ConnectCore:
                await ConnectCoreAsync();
                break;
            case SessionPrimaryAction.StartSession:
                if (ConfirmIfNotReady("запустить сеанс", _gateway.CurrentSnapshot.SessionState))
                    await RunSessionActionAsync(_session.StartAsync, "Запуск сеанса", SessionOperationKind.Starting);
                break;
            case SessionPrimaryAction.StopSession:
                if (ConfirmIfNotReady("остановить сеанс", _gateway.CurrentSnapshot.SessionState))
                    await RunSessionActionAsync(_session.StopAsync, "Остановка сеанса", SessionOperationKind.Stopping);
                break;
            case SessionPrimaryAction.Resume:
                RunPanicResumeAsync(); // собственное подтверждение и гейт IsBusy
                break;
            case SessionPrimaryAction.RequestState:
            case SessionPrimaryAction.RefreshConnection:
                await RefreshDataAsync();
                break;
            case SessionPrimaryAction.Configure:
                // Пакет C3 (п.3): «Настроить» ведёт к недостающей настройке —
                // каталог узлов пуст, нужна настройка узлов («Узлы VPN»); иначе — «Профили»
                // (секция профиля подключения и режима).
                Navigate(ScreenCatalog.ById(ConfigureNavigation.TargetScreenId(_monitor.Current.Nodes.Count == 0)));
                break;
        }
    }

    /// <summary>
    /// Явное намерение «подключиться к ядру»: только подключение клиента, сеанс не трогается.
    /// Повторная проверка в момент выполнения: если уже подключено — ничего не делать
    /// (устаревшая команда из трея при running/degraded даёт ноль вызовов остановки).
    /// </summary>
    private async Task ConnectCoreAsync()
    {
        if (IsBusy)
            return;
        if (_gateway.IsConnected)
        {
            StatusMessage = "Ядро уже подключено.";
            UpdateConnectButtonText();
            return;
        }
        IsBusy = true;
        _operation = SessionOperationKind.Other;
        try
        {
            // Пакет 5: один проход подключения — кнопка, трей, F2 и автоподключение идут
            // через общий проход; постобработка успеха общая (требование 6).
            await RunConnectPassAsync(auto: false);
        }
        finally
        {
            _operation = SessionOperationKind.Idle;
            IsBusy = false;
        }
    }

    /// <summary>
    /// Автоподключение при старте (пакет 5): одна фоновая попытка — прочитать штатный
    /// endpoint.json из каталога ядра и подключиться (hello). Без окна, без UAC, без запуска
    /// демона и без предложения запуска (требование 2). Демон не отвечает — остаётся ручная
    /// кнопка «Подключиться к ядру» и состояние «Нет связи с ядром». Ручное отключение в этой
    /// сессии — автоповтора нет. Мастер важнее: вызывающий (App) решает после проверки мастера.
    /// </summary>
    public Task TryAutoConnectAsync()
    {
        if (_autoConnectStarted)
            return Task.CompletedTask; // одна попытка за сессию
        _autoConnectStarted = true;
        if (_gateway.UserDisconnected)
            return Task.CompletedTask;
        return RunConnectPassAsync(auto: true);
    }

    /// <summary>Отмена идущего прохода подключения (выход из приложения, пакет 5).</summary>
    public void CancelConnectPass() => _connectCts?.Cancel();

    // --- пакет C2 (п.4): подключение к ядру после мастера ---
    // После «Открыть Bypass Tray» клиент сам инициирует подключение: демон не запущен —
    // штатный путь запуска с предложением и подтверждением (как «Подключиться к ядру»),
    // без запусков «Нет связи с ядром». Одна попытка за сессию; пропуск мастера и отказ
    // от запуска — прежнее поведение (подключение не навязывается).
    private bool _postWizardConnectStarted;

    /// <summary>Подключение после завершения мастера: один ручной проход (с предложением запуска демона).</summary>
    public Task ConnectAfterWizardAsync()
    {
        if (_postWizardConnectStarted)
            return Task.CompletedTask;
        _postWizardConnectStarted = true;
        if (_gateway.IsConnected || _gateway.UserDisconnected)
            return Task.CompletedTask; // уже подключено / пользователь отключился — не навязываем
        return RunConnectPassAsync(auto: false);
    }

    /// <summary>
    /// Один проход подключения: при идущем проходе вызывающий присоединяется к нему —
    /// два параллельных цикла подключения не возникают (одновременные клики, двойной F2,
    /// автоподключение плюс клик). Ожидание автопопытки ограничено таймаутом.
    /// </summary>
    private async Task RunConnectPassAsync(bool auto)
    {
        Task pass;
        lock (_connectGate)
        {
            if (_gateway.IsConnected)
                return;
            if (_connectPass is { IsCompleted: false } inFlight)
            {
                pass = inFlight; // присоединяемся к идущему проходу — второй цикл не начинаем
            }
            else
            {
                var epoch = Volatile.Read(ref _connectEpoch);
                var cts = new CancellationTokenSource();
                if (auto)
                    cts.CancelAfter(AutoConnectTimeout);
                _connectCts = cts;
                pass = _connectPass = ConnectPassCoreAsync(auto, epoch, cts.Token);
            }
        }
        await pass;
    }

    /// <summary>Тело одного прохода подключения: все отказы штатные, исключение наружу не уходит.</summary>
    private async Task ConnectPassCoreAsync(bool auto, int epoch, CancellationToken cancellationToken)
    {
        try
        {
            if (auto)
            {
                // Авто: только штатный endpoint.json и hello — без предложения запуска и без
                // запуска демона (требование 2: второй демон/сеанс не запускаем, окно не показываем).
                await _gateway.ConnectAsync(CoreDirText, TestDirText, cancellationToken, _installer.ComponentsDirectory);
            }
            else
            {
                await ConnectWithLaunchProposalAsync();
            }
        }
        catch (OperationCanceledException)
        {
            return; // таймаут автопопытки или отмена (выход, смена каталога)
        }
        catch (CoreDaemonNotRunningException) when (auto)
        {
            return; // демон не запущен/не отвечает: ручная кнопка и «Нет связи с ядром»
        }
        catch (CoreCallException) when (auto)
        {
            return; // отказ hello/протокола (например, авторизация): «Нет связи», журнал ядра не пишем
        }
        catch (Exception ex)
        {
            if (!auto)
                SetLastError("Подключение не удалось: " + ex.Message, ScreenId.About);
            return;
        }

        // Смена каталога во время прохода: ответ старого каталога не применяем (требование 4).
        if (epoch != Volatile.Read(ref _connectEpoch))
            return;

        // P1-4: источник плитки — каталог подключённого ядра; данные старого каталога не показываем.
        _connectedCoreSource = DashboardProfileSource.Normalize(CoreDirText);
        ResetProfilesCache();

        if (!_gateway.IsConnected)
            return; // соединение не подтверждено: кэш сброшен, данные не обновляем (как раньше)

        // Успех — общая постобработка ручного и автоподключения (требование 6): подтверждение
        // и обновление данных — как после ручного подключения.
        ShowToast("Ядро подключено", ToastKind.Success);
        // Пилюли и виджеты обновляем сразу по снимку core.health,
        // не дожидаясь следующего тика опроса (3 с).
        try
        {
            await RefreshDataAsync();
        }
        catch (Exception ex)
        {
            SetLastError("Обновление данных не удалось: " + ex.Message, ScreenId.Session, notify: false);
        }
    }

    /// <summary>Шов подтверждения «не готово» (тесты): null — реальный MessageBox.</summary>
    public Func<string, string?, bool>? NotReadyConfirmOverride { get; set; }

    private bool ConfirmIfNotReady(string action, string? state)
    {
        // Пакет C1: вопрос «не готово» — только у реально работающего/переходного сеанса.
        // Остановка при degraded/stopped/failed: сеанс не работает, стоп безопасен — без вопроса.
        if (action == "остановить сеанс" && state is "degraded" or "stopped" or "failed")
            return true;
        var readiness = _monitor.Current.Readiness;
        var configReady = readiness?.Config.Value == "готов";
        if (configReady && state is "running" or "stopped")
            return true;
        if (NotReadyConfirmOverride is { } seam)
            return seam(action, state);
        var answer = MessageBox.Show(
            $"Что-то не готово (состояние сеанса: {state ?? "нет данных"}; конфигурация: {(configReady ? "готова" : "не готова")}).\n"
            + $"{action} всё равно?",
            "Bypass Tray — подтверждение", MessageBoxButton.YesNo, MessageBoxImage.Question);
        return answer == MessageBoxResult.Yes;
    }

    /// <summary>Connect; если демон не запущен — предложение запустить EXE ядра (только ручное
    /// подключение; постобработка успеха — в общем проходе ConnectPassCoreAsync).</summary>
    private async Task ConnectWithLaunchProposalAsync()
    {
        try
        {
            await _gateway.ConnectAsync(CoreDirText, TestDirText, CancellationToken.None, _installer.ComponentsDirectory);
        }
        catch (CoreDaemonNotRunningException ex)
        {
            var proposal = ex.Proposal;
            if (proposal is null)
            {
                SetLastError(ex.Message, ScreenId.About);
                return;
            }
            var answer = MessageBox.Show(
                $"Демон ядра не запущен.\n\nЗапустить: {proposal.ExePath}\n{proposal.DisplayArguments}?",
                "Bypass Tray — запуск ядра", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                SetLastError("Демон ядра не запущен: запуск отменён. "
                    + "Нажмите «Подключиться к ядру», чтобы запустить демон заново.", ScreenId.About);
                return;
            }
            try
            {
                await _gateway.RelaunchDaemonAsync(CancellationToken.None);
            }
            catch (Exception relaunchError)
            {
                SetLastError("Не удалось запустить демон: " + relaunchError.Message, ScreenId.About);
            }
        }
        catch (CoreCallException ex)
        {
            // Соединение установлено, но протокол/hello не прошёл — статусная ошибка, не падение.
            SetLastError("Подключение не удалось: " + ex.Error.Message, ScreenId.About);
        }
    }

    /// <summary>Глобальный обработчик ошибок UI: маскированное сообщение в «Последняя ошибка».</summary>
    public void ReportUnhandledError(string message)
    {
        SetLastError(message, ScreenId.About);
    }

    private void SetLastError(string message, ScreenId screen, bool notify = true)
    {
        LastError = message;
        LastErrorScreen = screen;
        // Опрос каждые 3 с не должен спамить тостами — только явные действия.
        if (notify)
            ShowToast(message, ToastKind.Error);
    }

    // --- команды управления сеансом ---
    // Намерения разведены: остановка сеанса — RunStopSessionAsync (SessionController, таблица
    // переходов); отключение клиента от ядра — ICoreGateway.DisconnectAsync (в UI не требуется:
    // процесс при выходе закрывает канал сам); выход — App.RequestExit (подтверждение, опциональный
    // connection.stop); аварийное отключение — PanicDisableCommand (panic.disable_all + подтверждение).

    private bool CanRunSession => _gateway.IsConnected && !IsBusy && !_session.IsOperationInFlight;

    private async void RunStartSessionAsync() =>
        await RunSessionActionAsync(_session.StartAsync, "Запуск сеанса", SessionOperationKind.Starting, prepareComponents: true);
    private async void RunStopSessionAsync() =>
        await RunSessionActionAsync(_session.StopAsync, "Остановка сеанса", SessionOperationKind.Stopping);
    private async void RunRestartSessionAsync() =>
        await RunSessionActionAsync(_session.RestartAsync, "Перезапуск сеанса", SessionOperationKind.Starting);

    /// <summary>Шов перескладки core-components (тесты, пакет C2 п.5): null — реальный CoreComponentsStage.</summary>
    public Func<string, string, PreparedResult>? ComponentsPrepareOverride { get; set; }

    private async Task RunSessionActionAsync(
        Func<CancellationToken, Task<SessionCommandResult>> action, string title,
        SessionOperationKind operation = SessionOperationKind.Idle, bool prepareComponents = false)
    {
        if (IsBusy)
            return;
        if (prepareComponents)
        {
            // Пакет C2 (п.5): перед connection.start core-components перескладываются —
            // nodes.json и движки актуальны; не Ready — start не отправляем (причина видна).
            var prepared = (ComponentsPrepareOverride ?? CoreComponentsStage.PrepareResult)(
                CoreDirText, _installer.ComponentsDirectory);
            if (!prepared.Ready)
            {
                var reason = "Компоненты не подготовлены: " + prepared.Error
                    + " connection.start не отправлен.";
                StatusMessage = reason;
                StatusMessageScreen = ScreenId.Session;
                SetLastError(reason, ScreenId.Session);
                return;
            }
        }
        _operation = operation;
        IsBusy = true;
        try
        {
            var result = await action(CancellationToken.None);
            ApplySessionResult(result, title);
        }
        finally
        {
            _operation = SessionOperationKind.Idle;
            IsBusy = false;
        }
    }

    private void ApplySessionResult(SessionCommandResult result, string title)
    {
        StatusMessage = result.Message;
        StatusMessageScreen = result.SuggestedScreen;
        HasStaleDraft = result.Outcome == SessionCommandOutcome.StaleRevision;
        if (result.Outcome == SessionCommandOutcome.Completed)
        {
            LastError = null;
            LastErrorScreen = null;
        }
        else
        {
            // Отказ команды виден и в тосте, и в строке последней ошибки (с переходом к объекту).
            LastError = result.Message;
            LastErrorScreen = result.SuggestedScreen ?? CurrentScreen.Id;
        }
        ShowToast(result.Message, result.Outcome switch
        {
            SessionCommandOutcome.Completed => ToastKind.Success,
            SessionCommandOutcome.StaleRevision or SessionCommandOutcome.NotConfirmed => ToastKind.Info,
            _ => ToastKind.Error,
        });
    }

    private async void RunRetryStaleAsync()
    {
        if (IsBusy)
            return;
        IsBusy = true;
        try
        {
            var result = await _session.RetryStaleAsync(CancellationToken.None);
            ApplySessionResult(result, "Повтор после устаревшей ревизии");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async void RunPanicDisableAsync() => await RunPanicDisableCoreAsync(showConfirmation: true);

    /// <summary>
    /// Аварийное отключение. showConfirmation=false — для кнопки главной: подтверждение даёт
    /// каталог действий (явная подпись + диалог), второй диалог не показывается.
    /// </summary>
    private async Task RunPanicDisableCoreAsync(bool showConfirmation)
    {
        if (IsBusy)
            return;
        if (showConfirmation)
        {
            var answer = MessageBox.Show(
                "Аварийно отключить всё (panic.disable_all)?\n\n"
                + "Останавливаются только собственные объекты ядра: сеанс, надзор worker (без автоперезапуска), "
                + "активные задания очереди, TUN/системный прокси. Чужие поля состояния не меняются.\n"
                + "panic_disabled=true переживает перезапуск демона; до panic.resume "
                + "connection.start/restart отвечают BUSY (PANIC_DISABLED).",
                "Bypass Tray — аварийная остановка", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes)
                return;
        }
        IsBusy = true;
        try
        {
            var result = await _session.DisableAllAsync(CancellationToken.None);
            ApplySessionResult(result, "Аварийная остановка");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async void RunPanicResumeAsync()
    {
        if (IsBusy)
            return;
        var answer = MessageBox.Show(
            "Возобновить после аварийной остановки (panic.resume)?\n\n"
            + "panic_disabled будет снят, надзор worker возобновится.\n"
            + "Сеанс после паники не запущен — потребуется явный connection.start.",
            "Bypass Tray — возобновление", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;
        IsBusy = true;
        try
        {
            var result = await _session.ResumeAsync(CancellationToken.None);
            ApplySessionResult(result, "Возобновление");
        }
        finally
        {
            IsBusy = false;
        }
    }

    // --- узлы и тест скорости ---

    /// <summary>
    /// «Перечитать» список узлов (этап 5): каталог обновляется оператором (catalog.update),
    /// экран перечитывает connection.nodes через монитор. Запись узла из UI недоступна —
    /// метод записи отсутствует в контракте (см. NodesGuideText).
    /// </summary>
    private async Task RunRefreshNodesAsync()
    {
        if (IsBusy)
            return;
        IsBusy = true;
        try
        {
            await _monitor.RefreshAsync(CancellationToken.None);
            StatusMessage = "Список узлов перечитан (connection.nodes).";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Шов выбора файла nodes.json (тесты, пакет C2 п.6): null — реальный OpenFileDialog.</summary>
    public Func<string?>? NodesFilePickerOverride { get; set; }

    private async Task RunImportNodesAsync()
    {
        if (IsBusy)
            return;
        var path = NodesFilePickerOverride is { } picker
            ? picker()
            : ShowNodesFileDialog();
        if (!string.IsNullOrWhiteSpace(path))
            await ImportNodesFromFileAsync(path!);
    }

    private static string? ShowNodesFileDialog()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Загрузите nodes.json (объект {\"id\": {...}})",
            Filter = "nodes.json|nodes.json|JSON-файлы|*.json|Все файлы|*.*",
        };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    /// <summary>
    /// Импорт nodes.json (пакет C2, п.6): копия в каталог данных (резерв .bak) → catalog.update
    /// (rev из connection.nodes, expected_config_rev из state.get) → перескладка core-components →
    /// «Перечитать» (connection.nodes). Ошибки — честным текстом; содержимое узлов не печатается.
    /// </summary>
    public async Task ImportNodesFromFileAsync(string filePath)
    {
        if (IsBusy)
            return;
        IsBusy = true;
        try
        {
            var result = await VpnNodesImport.ImportAsync(
                _gateway, CoreDirText, _installer.ComponentsDirectory, filePath);
            StatusMessage = result.Message;
            StatusMessageScreen = ScreenId.VpnNodes;
            if (result.Success)
            {
                LastError = null;
                LastErrorScreen = null;
                await _monitor.RefreshAsync(CancellationToken.None); // «Перечитать»: connection.nodes
            }
            else
            {
                SetLastError(result.Message, ScreenId.VpnNodes);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async void RunSelectNodeAsync()
    {
        if (IsBusy || SelectedNode is not { } node)
            return;
        IsBusy = true;
        try
        {
            var result = await _monitor.SelectNodeAsync(node.Id, CancellationToken.None);
            StatusMessage = result.Message;
            StatusMessageScreen = result.SuggestedScreen;
            await _monitor.RefreshAsync(CancellationToken.None);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async void RunQualityTestAsync()
    {
        if (IsBusy)
            return;
        var estimate = QualityTestController.EstimateText(QualityMode, null);
        var answer = MessageBox.Show(
            estimate + "\n\nЗапустить тест скорости?",
            "Bypass Tray — тест скорости", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;
        IsBusy = true;
        try
        {
            var start = await _quality.StartAsync(null, QualityMode, null, CancellationToken.None);
            QualitySummaryText = start.Message;
            if (start.Outcome == QualityTestOutcome.NotConfigured)
            {
                StatusMessage = start.Message;
                StatusMessageScreen = ScreenId.VpnNodes;
                return;
            }
            if (start.Outcome == QualityTestOutcome.Running)
            {
                var finish = await _quality.WaitForTerminalAsync(CancellationToken.None);
                QualitySummaryText = finish.Message;
                if (finish.Outcome == QualityTestOutcome.Cancelled)
                    StatusMessage = "Тест отменён.";
            }
            await _monitor.RefreshAsync(CancellationToken.None);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async void RunCancelQualityTestAsync()
    {
        if (IsBusy)
            return;
        IsBusy = true;
        try
        {
            var result = await _quality.CancelAsync(CancellationToken.None);
            QualitySummaryText = result.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async void RunQualityHistoryAsync()
    {
        if (IsBusy)
            return;
        IsBusy = true;
        try
        {
            var history = await _quality.HistoryAsync(null, 20, CancellationToken.None);
            var samples = history?["samples"] as System.Text.Json.Nodes.JsonArray;
            QualityHistoryText = samples is null || samples.Count == 0
                ? "Нет данных: история пассивных наблюдений пуста."
                : $"Последние оценки (newest first): {samples.Count} записей; единицы: "
                    + (BypassTray.Ipc.Transport.JsonNodeHelpers.GetString(history?["units"]) ?? "нет данных") + ".";
        }
        catch (CoreCallException ex)
        {
            QualityHistoryText = "Ошибка: " + ex.Error.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    // P2-9: один активный цикл опроса. Тик таймера (или явный запрос) во время идущего цикла
    // не запускает второй: тик пропускается без исключения, но «ещё один прогон» запоминается
    // и выполняется один раз после текущего. Флаг сбрасывается в finally — после ошибки
    // следующий тик снова работает.
    internal async Task RefreshDataAsync()
    {
        if (Interlocked.CompareExchange(ref _pollCycleInFlight, 1, 0) != 0)
        {
            _pollRerunRequested = true;
            return;
        }
        try
        {
            do
            {
                _pollRerunRequested = false;
                try
                {
                    await _monitor.RefreshAsync(CancellationToken.None);
                    await RefreshProfilesAsync();
                    // Пакет C3 (п.1): секция «Профиль подключения» — в том же цикле опроса.
                    await RefreshConnectionProfilesAsync();
                    // Пакет 6: плитка «Модули» — внутри существующего цикла (с частотой не выше 30 с).
                    await RefreshModulesTileAsync();
                    // Маркеры обновляются, когда вкладка «Маркеры» открыта (экран «Система»).
                    if (_markersTabActive)
                        await RefreshMarkersAsync();
                }
                catch (Exception ex)
                {
                    SetLastError("Опрос состояния не удался: " + ex.Message, ScreenId.Session, notify: false);
                }
            } while (_pollRerunRequested);
        }
        finally
        {
            Volatile.Write(ref _pollCycleInFlight, 0);
            _pollRerunRequested = false;
        }
    }

    private void ApplyMonitor(CoreStatusView view)
    {
        ReadinessItems = view.Readiness?.Items ?? [];
        NextActionText = string.IsNullOrWhiteSpace(view.Readiness?.NextAction)
            ? "нет данных"
            : view.Readiness!.NextAction!;
        CaptureText = view.Capture is { } capture
            ? capture.ModeText + "\n" + capture.TrafficText
            : "нет данных";
        CaptureWarning = view.Capture?.Warning;
        ProxyNote = view.Capture?.ProxyNote;
        ExecutorDetail = view.Readiness?.ExecutorDetail ?? "нет данных";
        SessionDetail = view.Readiness?.SessionDetail ?? "нет данных";
        Nodes = view.Nodes;
        NodesSummaryText = BuildNodesSummary(view);
        // Пакет C2 (п.6): ядро не отдаёт метаданные узла — подсказка вместо «Нет данных» в колонках.
        NodesMetadataHintText = view.Nodes.Any(VpnNodesModel.HasMissingMetadata)
            ? VpnNodesModel.MetadataHint
            : string.Empty;
        var activeNode = view.Nodes.FirstOrDefault(n => n.IsActive);
        DashboardNodeText = activeNode is null
            ? "узел: не выбран"
            : "узел: " + activeNode.Name;
        QualityTargetsText = view.QualityTargets.Count > 0
            ? string.Join(", ", view.QualityTargets)
            : "не настроены (quality_test_targets пуст) — тест скорости не запустится";
        // Ошибка опроса показывается, пока ядро не подключено/не отвечает; после восстановления
        // сводка качества возвращается к нейтральной (иначе «Ядро не подключено.» залипало бы).
        // Свою сводку действия (тест скорости/история) не перетираем.
        if (view.Error is not null)
        {
            QualitySummaryText = view.Error;
            _lastMonitorError = view.Error;
        }
        else if (_lastMonitorError is not null)
        {
            if (QualitySummaryText == _lastMonitorError)
                QualitySummaryText = "нет данных";
            _lastMonitorError = null;
        }
        SessionStatusText = view.SessionState is null
            ? "нет данных"
            : $"сеанс: {view.SessionState}; generation: {view.Generation?.ToString() ?? "—"}; observation: {view.Observation ?? "—"}";
        PanicStatusText = view.PanicDisabled switch
        {
            true => "panic_disabled=true — аварийный режим активен; нужен panic.resume.",
            false => "panic_disabled=false.",
            _ => "panic_disabled: нет данных.",
        };
        Badges = BuildBadges(_lastSnapshot, view);
        UpdateDiagnosticsHint();
        UpdateConnectButtonText();
        RaiseScreenSubtitle();
        RaiseSessionCanExecute();
    }

    /// <summary>
    /// Пилюли из снимка state.get могут нести «нет данных»/«—» (пустой профиль fresh):
    /// при подключённом ядре дополняем их данными monitor (core.health session.state,
    /// settings capture_mode/automation.preset). «Нет данных» остаётся, только если ядро
    /// действительно ничего не сообщает.
    /// </summary>
    private IReadOnlyList<StatusView> BuildBadges(AppSnapshot? snapshot, CoreStatusView view)
    {
        if (snapshot is null)
            return Badges;
        var session = snapshot.SessionState is null && view.SessionState is not null
            ? StatusBadges.Session(view.SessionState)
            : snapshot.Session;
        // Пакет 6: режим захвата не заявлен ядром — честный текст с фактом системного прокси
        // (только чтение), а не «— не задан» при работающем прокси.
        var capture = _gateway.IsConnected && snapshot.Capture.Value is "нет данных" or "—" or "не задан"
            ? StatusBadges.Capture(view.Capture?.SelectedMode, ReadSystemProxyFact(), coreConnected: true)
            : snapshot.Capture;
        var mode = _gateway.IsConnected && snapshot.Mode.Value == "—"
            ? StatusBadges.Mode(null, view.AutomationPreset)
            : snapshot.Mode;
        return [snapshot.Core, session, capture, snapshot.Profile, mode];
    }

    /// <summary>
    /// Факт системного прокси (только чтение HKCU, пакет 6): читается один раз за подключение;
    /// при обрыве кэш сбрасывается (факт старого подключения не показываем).
    /// Пакет 7: при смене generation сеанса (рестарт xray/демона) перечитываем — ядро
    /// обновляет ProxyServer на новый порт, старый закешированный адрес неактуален.
    /// Пакет C1: кэш также сбрасывается при смене состояния сеанса в новом снимке
    /// (авторестарт xray может не менять generation — порт уже другой).
    /// </summary>
    private string? ReadSystemProxyFact()
    {
        var generation = _gateway.IsConnected ? _monitor.Current.Generation : null;
        if (!_systemProxyFactRead || (generation is { } gen && gen != _proxyGenerationAtRead))
        {
            _systemProxyFactRead = true;
            _proxyGenerationAtRead = generation;
            _systemProxyFact = (_systemProxyFactReader ?? SystemProxyReader.Read)();
        }
        return _systemProxyFact;
    }

    /// <summary>Виджет «Узлы и качество»: активный узел, доступность, скорость; иначе «Нет данных».</summary>
    private static string BuildNodesSummary(CoreStatusView view)
    {
        var active = view.Nodes.FirstOrDefault(n => n.IsActive);
        if (active is not null)
            return $"активный узел: {active.Name} ({active.Id}); движок: {active.EngineText}; "
                + $"доступность: {active.AvailabilityText}; скорость: {active.SpeedText}; покрытие: {active.CoverageText}.";
        if (view.Nodes.Count == 0)
            return "Нет данных: каталог узлов пуст (nodes.json не подготовлен).";
        return "Активный узел не выбран — выберите узел на экране «Узлы VPN».";
    }

    /// <summary>Журнал событий: последние записи (виджет «Последние события», экран «События»).</summary>
    private void UpdateRecentEvents()
    {
        RecentEventsText = _eventJournal.Count == 0
            ? "Нет данных: события ещё не приходили (подписка events.subscribe)."
            : string.Join("\n", _eventJournal.TakeLast(10).Reverse()
                .Select(e => $"seq {e.Event.Seq} — {e.Event.Topic}"));
        RebuildEventRows();
        RaiseScreenSubtitle();
    }

    // --- экран «События» (этап 5): журнал с меткой времени + фильтр по времени и важности ---

    private IReadOnlyList<EventRow> _eventRows = [];
    private string _eventTimeRangeLabel = EventFilterLabels.TimeRange(EventTimeRange.Last15Minutes);
    private string _eventSeverityLabel = EventFilterLabels.Severity(null);

    /// <summary>Строки журнала событий (тема, важность, время получения, сообщение).</summary>
    public IReadOnlyList<EventRow> EventRows
    {
        get => _eventRows;
        private set => SetField(ref _eventRows, value);
    }

    /// <summary>Метка фильтра по времени (ComboBox): «5 минут» / «15 минут» / «час» / «все».</summary>
    public string EventTimeRangeLabel
    {
        get => _eventTimeRangeLabel;
        set { if (SetField(ref _eventTimeRangeLabel, value)) RebuildEventRows(); }
    }

    /// <summary>Метка фильтра по важности (ComboBox): «все» / «ошибки» / «важные» / «информационные».</summary>
    public string EventSeverityLabel
    {
        get => _eventSeverityLabel;
        set { if (SetField(ref _eventSeverityLabel, value)) RebuildEventRows(); }
    }

    /// <summary>Подписи фильтров для ComboBox.</summary>
    public IReadOnlyList<string> EventTimeRangeLabels =>
        [.. EventFilterLabels.TimeRanges.Select(EventFilterLabels.TimeRange)];

    public IReadOnlyList<string> EventSeverityLabels =>
        [.. EventFilterLabels.Severities.Select(EventFilterLabels.Severity)];

    /// <summary>Событий после фильтра / всего в журнале (для подписи).</summary>
    public string EventsCountText =>
        _eventJournal.Count == 0
            ? "Событий ещё не приходили (подписка events.subscribe)."
            : $"Показано {EventRows.Count} из {_eventJournal.Count} (журнал до {EventFilterModel.JournalCapacity}).";

    private EventTimeRange ParseTimeRange(string label) => label switch
    {
        "5 минут" => EventTimeRange.Last5Minutes,
        "15 минут" => EventTimeRange.Last15Minutes,
        "час" => EventTimeRange.LastHour,
        _ => EventTimeRange.All,
    };

    private EventSeverity? ParseSeverity(string label) => label switch
    {
        "ошибки" => EventSeverity.Error,
        "важные" => EventSeverity.Warning,
        "информационные" => EventSeverity.Info,
        _ => null,
    };

    /// <summary>Пересобрать строки журнала и применить фильтр времени/важности.</summary>
    private void RebuildEventRows()
    {
        var all = _eventJournal.Select(e => new EventRow(
            e.Event.Topic,
            EventSeverityClassifier.FromTopic(e.Event.Topic),
            e.ReceivedAt,
            EventMessageFormatter.Format(e.Event))).ToList();
        EventRows = EventFilterModel.Filter(all, ParseTimeRange(_eventTimeRangeLabel), ParseSeverity(_eventSeverityLabel), DateTimeOffset.Now);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EventsCountText)));
    }

    private void UpdateDiagnosticsHint() => SetField(ref _diagnosticsHint,
        _gateway.State is CoreConnectionState.Stale or CoreConnectionState.Error
            ? $"IPC не отвечает. Штатная диагностика (клиент bypass-ctl не вызывает): {BypassCtlPath} "
                + $"status -data-dir \"{CoreDirText}\" и doctor -data-dir \"{CoreDirText}\"."
            : string.Empty);

    private void UpdateConnectButtonText()
    {
        var presentation = BuildSessionPresentation();
        _renderedPrimaryAction = presentation.Action;
        ConnectButtonText = presentation.ActionText;
        DashboardPrimaryActionHidden = presentation.Action == SessionPrimaryAction.Configure;
        // Этап 3: крупная строка состояния и баннер проблемы главной — из того же представления.
        SetField(ref _dashboardHeadlineText, presentation.StatusText, nameof(DashboardHeadlineText));
        var banner = ProblemBannerModel.Build(presentation);
        if (!Equals(banner, _dashboardProblemBanner))
        {
            _dashboardProblemBanner = banner;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DashboardProblemBanner)));
            DashboardProblemActionCommand.RaiseCanExecuteChanged();
        }
        // Состояние графа обновляется и без снимка (нет ядра — «Данные недоступны»):
        // ApplySnapshot без соединения не вызывается, а пустое состояние обязано показаться.
        RefreshDashboardGraphState();
    }

    /// <summary>
    /// Баннер проблемы главной: одна причина + одно действие. Действие — из представления
    /// состояния (подключиться к ядру / обновить связь); остальные ошибки остаются в журнале.
    /// </summary>
    private void RunDashboardProblemAction()
    {
        switch (_dashboardProblemBanner?.Action)
        {
            case SessionPrimaryAction.ConnectCore:
                _ = ConnectCoreAsync();
                break;
            case SessionPrimaryAction.RefreshConnection:
                _ = RefreshDataAsync();
                break;
        }
    }

    /// <summary>
    /// Чистое представление состояния сеанса (SessionStatusPresentation) из шлюза и состояния VM.
    /// Тип операции отделён от доступности команд: подпись кнопки берётся из представления,
    /// а не выводится из IsBusy + состояние сеанса (старый дефект «Остановка…» при другой задаче).
    /// </summary>
    public SessionStatusPresentation BuildSessionPresentation()
    {
        var snapshot = _lastSnapshot;
        var connected = _gateway.IsConnected;
        var operation = IsBusy && _operation == SessionOperationKind.Idle
            ? SessionOperationKind.Other // любая другая задача: прогресс у инициатора, повтор заблокирован
            : _operation;
        // «Требуется настройка» — только когда ядро явно сообщило, что конфигурация не готова;
        // неизвестная готовность (нет данных) не считается отсутствием конфигурации.
        var config = _monitor.Current.Readiness?.Config.Value;
        var configMissing = config is not null
            && (config == "не готов" || config.StartsWith("не настроена", StringComparison.Ordinal));
        return SessionStatusPresentation.Build(new SessionStatusInput
        {
            IsConnected = connected,
            IsStale = _gateway.State is CoreConnectionState.Stale or CoreConnectionState.Error,
            HasSnapshot = snapshot?.SessionState is not null,
            ConfigReady = !configMissing,
            SessionState = snapshot?.SessionState,
            PanicDisabled = snapshot?.PanicDisabled,
            Operation = operation,
            Reason = snapshot?.LastError,
            LastDataAt = snapshot?.UpdatedAt,
        });
    }

    /// <summary>
    /// Полный репейзер CanExecute при смене общих гейтов (IsBusy/IsConnected):
    /// девять команд сеанса — синхронно, остальные команды с гейтами IsConnected/IsBusy —
    /// через CommandManager.RequerySuggested (все команды подписаны на него в RelayCommand).
    /// </summary>
    private void RaiseSessionCanExecute()
    {
        StartSessionCommand.RaiseCanExecuteChanged();
        StopSessionCommand.RaiseCanExecuteChanged();
        RestartSessionCommand.RaiseCanExecuteChanged();
        PanicDisableCommand.RaiseCanExecuteChanged();
        PanicResumeCommand.RaiseCanExecuteChanged();
        RefreshDataCommand.RaiseCanExecuteChanged();
        RunQualityTestCommand.RaiseCanExecuteChanged();
        CancelQualityTestCommand.RaiseCanExecuteChanged();
        ShowQualityHistoryCommand.RaiseCanExecuteChanged();
        CommandManager.InvalidateRequerySuggested();
    }

    private void CopyError()
    {
        if (LastError is null)
            return;
        System.Windows.Clipboard.SetText(ErrorMasker.Mask(LastError));
    }

    private void OpenErrorObject()
    {
        if (LastErrorScreen is { } screenId)
            Navigate(ScreenCatalog.ById(screenId));
    }

    private void OnSnapshotChanged(AppSnapshot snapshot)
    {
        // Снимки применяются в UI-потоке; UI получает только неизменяемые снимки.
        System.Windows.Application.Current?.Dispatcher.Invoke(() => ApplySnapshot(snapshot));
    }

    public void ApplySnapshot(AppSnapshot snapshot)
    {
        // Пакет C1: смена состояния сеанса (авторестарт xray/смена поколения) — факт
        // системного прокси перечитываем: ядро переназначает ProxyServer на новый порт,
        // закешированный адрес старого сеанса неактуален (пилюля «Захват» показывает факт).
        var previousSessionState = _lastSnapshot?.SessionState;
        _lastSnapshot = snapshot;
        if (_gateway.IsConnected && !Equals(previousSessionState, snapshot.SessionState))
            _systemProxyFactRead = false;
        // Смена IsConnected (подключение/обрыв) — общий гейт большинства команд: полный репейзер,
        // иначе кнопки с гейтом IsConnected остаются в состоянии, вычисленном при загрузке (этап 16).
        var connectedNow = _gateway.IsConnected;
        if (connectedNow != _lastObservedConnected)
        {
            _lastObservedConnected = connectedNow;
            if (!connectedNow)
            {
                // P1-4: обрыв — источник подключённого ядра неизвестен; кэш старого каталога сбрасываем.
                _connectedCoreSource = null;
                _profilesLoaded = false;
                _profilesData = RoutingProfilesData.Empty;
                // Пакет 6: факт системного прокси и health-привязка — к старой сессии не относятся.
                _systemProxyFactRead = false;
                _systemProxyFact = null;
                _proxyGenerationAtRead = null;
                _healthGenerationAtFetch = null;
                // Пакет C3 (п.1): данные профиля подключения к старой сессии не относятся.
                _connectionProfilesEpoch++;
                ConnectionProfiles = [];
                SelectedConnectionProfile = null;
                _connectionModeTouched = false;
                _selectedConnectionModeId = null;
                ConnectionModeCurrentText = "Режим подключения: нет данных.";
                ConnectionProfilesPendingText = string.Empty;
                ConnectionProfilesStatusText = "Нет данных.";
                ConnectionProfilesErrorText = string.Empty;
            }
            RaiseSessionCanExecute();
            // Этап 3А: доступность каталога действий зависит от соединения — перерисовать плитки.
            BuildDashboardActionSources();
            RefreshDashboardTiles();
        }
        var badges = BuildBadges(snapshot, _monitor.Current);
        Badges = badges;
        LastError = snapshot.LastError;
        LastErrorScreen = snapshot.LastErrorScreen;
        LastUpdatedText = snapshot.UpdatedAt.ToLocalTime().ToString("HH:mm:ss");
        SystemInfoText = BuildSystemInfo(snapshot);
        // Главная: «Профиль подключения · <имя>», «Режим · <значение>» из пилюль (после дополнения monitor).
        // Подпись согласована с пилюлей шапки (state.get active_profile — профиль сеанса).
        DashboardProfileText = "Профиль подключения · " + badges[3].Value;
        DashboardModeText = "Режим · " + badges[4].Value;
        UpdateConnectButtonText(); // состояние графа главной обновляется внутри
        UpdateDiagnosticsHint();
        UpdateDashboardSummaries();
        UpdateGraphVisibility();
        RaiseScreenSubtitle();
    }

    /// <summary>Сводки плиток главной (этап 3А): следующие шаги, статус, готовность, модули.</summary>
    private void UpdateDashboardSummaries()
    {
        DashboardNextStepText = !_gateway.IsConnected
            ? "Следующий шаг: подключиться к ядру — граф покажет соединения, которые передаёт ядро."
            : _lastSnapshot?.SessionState == "stopped"
                ? "Следующий шаг: запустить сеанс."
                : string.Empty;
        DashboardStatusDetailsText = "Готовность: " + NextActionText
            + "\nЗахват: " + CaptureText
            + "\nСоединение: " + (_gateway.EndpointText ?? "нет данных");
        DashboardReadinessText = ReadinessItems.Count > 0
            ? string.Join("\n", ReadinessItems.Select(i => i.Name + ": " + i.Value))
            : "нет данных";
        // Пакет 6: плитка «Модули» — реальные данные из IPC; при отсутствии — конкретная причина.
        DashboardModulesText = ModuleCards.Count > 0
            ? string.Join("\n", ModuleCards.Select(c => c.Id + ": " + c.Observed))
            : _dashboardModulesReason is { Length: > 0 } modulesReason
                ? modulesReason
                : _dashboardModulesLines.Count > 0
                    ? string.Join("\n", _dashboardModulesLines)
                    : !_gateway.IsConnected
                        ? "ядро не подключено"
                        : "список модулей ещё не читался (обновится при опросе состояния)";
    }

    /// <summary>Данные для экрана «Система»: instance_id, event_seq, revision, capabilities, endpoint, версия.</summary>
    public string BuildSystemInfo(AppSnapshot snapshot)
    {
        var caps = snapshot.Capabilities.Count > 0
            ? string.Join(", ", snapshot.Capabilities.Take(8)) + (snapshot.Capabilities.Count > 8 ? " …" : string.Empty)
            : "нет данных";
        var version = _monitor.Current.Readiness?.Version ?? _gateway.CoreVersion ?? "нет данных";
        return $"instance_id: {snapshot.InstanceId ?? "—"}\n"
            + $"event_seq: {snapshot.EventSeq?.ToString() ?? "—"}\n"
            + $"revision: {snapshot.Revision?.ToString() ?? "—"}\n"
            + $"capabilities: {caps}\n"
            + $"endpoint: {_gateway.EndpointText ?? "нет данных"} (без токена)\n"
            + $"версия ядра: {version}\n"
            + $"источник: {_gateway.Source}";
    }

    private void UpdateGraphVisibility()
    {
        // Опрос графа ≥2 с — только когда окно видно и граф реально показывается
        // (видимый граф активной раскладки или открыт экран «Сеанс»); трей — остановить.
        // Скрытый граф не требует опроса сам по себе (этап 3А: раскладки вместо Enabled).
        var wanted = IsWindowVisible
            && (CurrentScreen.Id == ScreenId.Session || ActiveLayoutHasVisibleGraph());
        IsGraphVisible = wanted;
        _graph.SetVisible(wanted);
    }

    // ================= Этап 5: граф и инспектор маркеров =================

    public GraphViewMode GraphViewMode
    {
        get => _graphViewMode;
        set => SetField(ref _graphViewMode, value);
    }

    public BypassTray.Application.Graph.GraphModel? GraphModel
    {
        get => _graphModel;
        private set => SetField(ref _graphModel, value);
    }

    public IReadOnlyList<BypassTray.Application.Graph.TrafficPoint> TrafficPoints
    {
        get => _trafficPoints;
        private set => SetField(ref _trafficPoints, value);
    }

    public string? SelectedGraphVertexId
    {
        get => _selectedGraphVertexId;
        private set => SetField(ref _selectedGraphVertexId, value);
    }

    public string GraphDetailText
    {
        get => _graphDetailText;
        private set => SetField(ref _graphDetailText, value);
    }

    public string GraphDiffText
    {
        get => _graphDiffText;
        private set => SetField(ref _graphDiffText, value);
    }

    public bool IsViewPaused
    {
        get => _isViewPaused;
        private set
        {
            if (SetField(ref _isViewPaused, value))
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PauseViewText)));
        }
    }

    public string PauseViewText => IsViewPaused ? "Возобновить вид" : "Пауза вида";

    /// <summary>Фильтр протокола (TCP/UDP). Пусто — все.</summary>
    public string? FilterProtocol
    {
        get => _filterProtocol;
        set { if (SetField(ref _filterProtocol, value)) ApplyGraphFilter(); }
    }

    /// <summary>Фильтр пути (direct/vpn/proxy/block). Пусто — все.</summary>
    public string? FilterPath
    {
        get => _filterPath;
        set { if (SetField(ref _filterPath, value)) ApplyGraphFilter(); }
    }

    /// <summary>Фильтр времени: последние N минут (пусто — все).</summary>
    public string FilterTimeMinutesText
    {
        get => _filterTimeMinutesText;
        set { if (SetField(ref _filterTimeMinutesText, value)) ApplyGraphFilter(); }
    }

    /// <summary>Фильтр «только ошибки».</summary>
    public bool FilterErrorsOnly
    {
        get => _filterErrorsOnly;
        set { if (SetField(ref _filterErrorsOnly, value)) ApplyGraphFilter(); }
    }

    public IReadOnlyList<MarkerRow> MarkerRows
    {
        get => _markerRows;
        private set => SetField(ref _markerRows, value);
    }

    public int SelectedMarkerIndex { get; set; } = -1;

    public string MarkersSearchText
    {
        get => _markersSearchText;
        set
        {
            if (SetField(ref _markersSearchText, value))
            {
                _markers.Search = value;
                RefreshMarkerRows();
            }
        }
    }

    public bool MarkersChangedSinceAction
    {
        get => _markersChangedSinceAction;
        set
        {
            if (SetField(ref _markersChangedSinceAction, value))
            {
                if (value)
                    _markers.MarkAction(DateTimeOffset.UtcNow);
                RefreshMarkerRows();
            }
        }
    }

    public string MarkersStatusText
    {
        get => _markersStatusText;
        private set => SetField(ref _markersStatusText, value);
    }

    public bool MarkersTabActive
    {
        get => _markersTabActive;
        set => SetField(ref _markersTabActive, value);
    }

    public string PinnedMarkerText
    {
        get => _pinnedMarkerText;
        private set => SetField(ref _pinnedMarkerText, value);
    }

    // --- этап 11: навигационный рейл, тема, тосты ---

    /// <summary>Пункт рейла: экран + подпись пункта раздела + признак выбора (уведомление при смене экрана).</summary>
    public sealed class NavEntry : INotifyPropertyChanged
    {
        private readonly MainViewModel _vm;

        public NavEntry(MainViewModel vm, Screen screen, string title)
        {
            _vm = vm;
            Screen = screen;
            Title = title;
        }

        public Screen Screen { get; }

        /// <summary>Подпись пункта раздела (у вкладок может отличаться от заголовка экрана).</summary>
        public string Title { get; }

        public bool IsSelected => _vm.CurrentScreen.Id == Screen.Id;

        public event PropertyChangedEventHandler? PropertyChanged;

        public void RaiseSelectionChanged() =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
    }

    public sealed record NavGroup(NavSectionId SectionId, string Header, List<NavEntry> Items);

    /// <summary>Чекбокс виджета главной («Что показывать»): переключение живое, сохраняется сразу (P2-10).</summary>
    public sealed class WidgetOption : INotifyPropertyChanged
    {
        private readonly MainViewModel _vm;
        private bool _isEnabled;

        public WidgetOption(MainViewModel vm, string id, string title, bool isEnabled)
        {
            _vm = vm;
            Id = id;
            Title = title;
            _isEnabled = isEnabled;
        }

        public string Id { get; }
        public string Title { get; }

        public bool IsEnabled
        {
            get => _isEnabled;
            set
            {
                if (_isEnabled == value)
                    return;
                _isEnabled = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnabled)));
                _vm.SetWidgetEnabled(Id, value);
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>Чекбокс раздела рейла («Показывать разделы»).</summary>
    public sealed class SectionOption : INotifyPropertyChanged
    {
        private readonly MainViewModel _vm;
        private bool _isVisible;

        public SectionOption(MainViewModel vm, string id, string title, bool isVisible)
        {
            _vm = vm;
            Id = id;
            Title = title;
            _isVisible = isVisible;
        }

        public string Id { get; }
        public string Title { get; }

        public bool IsVisible
        {
            get => _isVisible;
            set
            {
                if (_isVisible == value)
                    return;
                _isVisible = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsVisible)));
                _vm.SetSectionVisible(Id, value);
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>Группы рейла навигации: 5 разделов <see cref="ScreenSections"/> (скрытые экраны не показываются).</summary>
    public IReadOnlyList<NavGroup> NavGroups { get; private set; }

    private readonly List<NavEntry> _navEntries = [];

    private IReadOnlyList<NavGroup> BuildNavGroups()
    {
        _navEntries.Clear();
        var groups = new List<NavGroup>();
        foreach (var section in ScreenSections.All)
        {
            var visible = section.Items
                .Where(i => NavigationVisibility.IsVisible(i.Screen, _clientSettings.Navigation))
                .Select(i => new NavEntry(this, ScreenCatalog.ById(i.Screen), i.Title))
                .ToList();
            if (visible.Count == 0)
                continue;
            var group = new NavGroup(section.Id, section.Title, visible);
            foreach (var entry in visible)
                _navEntries.Add(entry);
            groups.Add(group);
        }
        return groups;
    }

    /// <summary>Видимые экраны рейла в порядке каталога (для переключения клавишами).</summary>
    public IReadOnlyList<Screen> VisibleNavScreens =>
        [.. ScreenCatalog.All.Where(s => NavigationVisibility.IsVisible(s.Id, _clientSettings.Navigation))];

    /// <summary>Переключение экранов по порядку (Alt/Ctrl+стрелки).</summary>
    public void CycleScreens(bool forward) =>
        Navigate(ScreenCatalog.Cycle(VisibleNavScreens, CurrentScreen, forward));

    // --- этап 2а: адаптивная оболочка (пороги по ширине, свёрнутая навигация, возврат в раздел) ---

    /// <summary>Режим навигации по фактической ширине окна (≥1150 Full, 900–1149 Overlay, &lt;900 Collapsed).</summary>
    public NavMode NavMode
    {
        get => _navMode;
        private set
        {
            if (SetField(ref _navMode, value))
            {
                // Узкое окно: навигация свёрнута в кнопку «Разделы» по умолчанию;
                // при возврате в Full/Overlay — развёрнута.
                _navCollapsed = value == NavMode.Collapsed;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardColumnWidth)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NavCollapsed)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NavOverlayOpen)));
            }
        }
    }

    /// <summary>Навигация свёрнута в кнопку «Разделы» (имеет смысл только в режиме Collapsed).</summary>
    public bool NavCollapsed
    {
        get => _navCollapsed;
        set
        {
            if (SetField(ref _navCollapsed, value))
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NavOverlayOpen)));
        }
    }

    /// <summary>Раскрытая оверлейная навигация (режим Collapsed) — для приоритета Esc.</summary>
    public bool NavOverlayOpen => NavMode == NavMode.Collapsed && !NavCollapsed;

    /// <summary>Команда перехода в раздел: последний выбранный экран раздела, иначе основной.</summary>
    public ICommand NavigateSectionCommand { get; }

    /// <summary>Команда кнопки «Разделы»: свернуть/развернуть навигацию.</summary>
    public ICommand ToggleNavCommand { get; }

    /// <summary>Ширина окна изменилась: пересчитать режим навигации (DIP).</summary>
    public void SetWindowWidth(double width) => NavMode = ShellLayout.ModeForWidth(width);

    private bool _isNarrowContent;

    /// <summary>Узкое содержимое (этап 2б): рабочая область &lt; 900 DIP — экраны складывают боковые колонки в одну.</summary>
    public bool IsNarrowContent
    {
        get => _isNarrowContent;
        set
        {
            if (SetField(ref _isNarrowContent, value))
            {
                // Этап 3А: узкое окно — отображение в одну колонку; сохранённые размеры не перезаписываются.
                DashboardRows = BuildRows(DashboardTiles.ToList(), value);
            }
        }
    }

    /// <summary>Ширина рабочей области изменилась (ScreenHost ActualWidth): пересчёт узкого признака с гистерезисом.</summary>
    public void SetContentWidth(double width) => IsNarrowContent = ShellLayout.IsNarrowForWidth(_isNarrowContent, width);

    public void NavigateToSection(NavSection section)
    {
        var target = ScreenCatalog.ById(
            ScreenSections.ResolveSectionScreen(section.Id, _lastInSection.TryGetValue(section.Id, out var last) ? last.Id : null));
        Navigate(target);
        // После выбора раздела свёрнутая навигация сворачивается обратно.
        if (NavMode == NavMode.Collapsed)
            NavCollapsed = true;
    }

    /// <summary>Esc: свернуть оверлейную навигацию (фокус — кнопке, открывшей навигацию).</summary>
    public void CollapseNav() => NavCollapsed = true;

    /// <summary>Esc: свернуть карточку объекта.</summary>
    public void CollapseCard() => IsCardExpanded = false;

    // --- этап 12: виджеты главной, видимость разделов, сохранение настроек ---

    private void RebuildDashboard()
    {
        // Совместимость (этапы 12/15b): старый список виджетов — Resolve по Enabled/Order.
        DashboardWidgets = DashboardLayout.Resolve(_clientSettings.Dashboard);
        EnsureDashboardLayouts();
        var layout = ResolveActiveLayout();
        ActiveLayoutId = layout.Id;
        ActiveLayoutName = layout.Name;
        RebuildDashboardTiles(layout);
        SectionOptions =
        [
            .. ScreenCatalog.All
                .Where(s => !ScreenCatalog.AlwaysVisible.Contains(s.Id))
                .Select(s => new SectionOption(this, s.Id.ToString(), s.Title,
                    NavigationVisibility.IsVisible(s.Id, _clientSettings.Navigation))),
        ];
        UpdateGraphVisibility();
    }

    /// <summary>
    /// Этап 3А: раскладки отсутствуют — старые Enabled/Order разворачиваются в «Моя главная»
    /// (однажды, через прежний Resolve); новая установка (пустые Enabled/Order) — активный
    /// виртуальный вид «Простой», раскладки материализуются при сохранении.
    /// </summary>
    private void EnsureDashboardLayouts()
    {
        var section = _clientSettings.Dashboard;
        if (section.Layouts is not null)
            return;
        if (section.Enabled.Count > 0 || section.Order.Count > 0)
            DashboardMigrator.Migrate(section);
    }

    /// <summary>Активный вид: пользовательская раскладка, готовый пресет или «Простой» (резерв).</summary>
    private DashboardLayoutDef ResolveActiveLayout() =>
        DashboardLayoutOps.ResolveActive(_clientSettings.Dashboard);

    /// <summary>Плитки и строки активной раскладки (общие источники данных VM — без таймеров на кнопки).</summary>
    private void RebuildDashboardTiles(DashboardLayoutDef? layout = null)
    {
        layout ??= ResolveActiveLayout();
        if (AssignMissingTileSources(layout))
        {
            // P1-4: источник проставлен старым плиткам — одна перестройка с обновлённой раскладкой
            // (второй проход ничего не меняет — циклов нет).
            RebuildDashboard();
            return;
        }
        ActiveLayoutId = layout.Id;
        ActiveLayoutName = layout.Name;
        var tiles = layout.Items.Where(i => i.Visible).Select(BuildTileView).ToList();
        DashboardTiles = tiles;
        DashboardRows = BuildRows(tiles, IsNarrowContent);
        WidgetOptions =
        [
            .. layout.Items.Select(i => new WidgetOption(this, i.InstanceId, TileTitle(i), i.Visible)),
        ];
        PinLayoutOptions =
        [
            .. DashboardLayoutOps.AllViews(_clientSettings.Dashboard)
                .Select(l => new LayoutOption(l.Id, l.Name, l.Id == ActiveLayoutId)),
        ];
        if (SelectedPinLayoutId is null || PinLayoutOptions.All(o => o.Id != SelectedPinLayoutId))
            SelectedPinLayoutId = ActiveLayoutId;
        // P2-9: подпись фиксируется при каждой перестройке (опрос, сброс кэша, правка раскладки),
        // чтобы следующий опрос сверялся с фактическим состоянием плиток.
        _tileSignature = BuildTileSignature();
    }

    /// <summary>
    /// P2-9: подпись входных данных плиток — активный профиль и список профилей (id, имя, число
    /// правил), загруженность, источник каталога, состояние применения и активная раскладка.
    /// Плитки пересобираются только при её изменении; иначе опрос не трогает DashboardTiles.
    /// </summary>
    private string BuildTileSignature()
    {
        var profiles = string.Join("|", _profilesData.Profiles.Values.OrderBy(p => p.Id)
                .Select(p => p.Id + "=" + p.Name + "#" + p.Rules.Count))
            + "#" + _profilesData.Active;
        return profiles
            + "#" + (_profilesLoaded ? "1" : "0")
            + "#" + CurrentProfileSource
            + "#" + (_applyingProfileInstanceId ?? string.Empty)
            + "#" + DashboardLayoutSignature(ResolveActiveLayout());
    }

    /// <summary>Детерминированная подпись активной раскладки (идентификатор, элементы и их опции).</summary>
    private static string DashboardLayoutSignature(DashboardLayoutDef layout) =>
        layout.Id + "|" + string.Join(";", layout.Items.Select(static i =>
            i.InstanceId + "/" + i.Kind + "/" + i.Span + "/" + i.Visible + "/"
            + string.Join("&", i.Options.OrderBy(o => o.Key)
                .Select(o => o.Key + "=" + (o.Value?.ToJsonString() ?? "null")))));

    private static string TileTitle(DashboardItemDef item)
    {
        var label = DashboardOptions.GetString(item, "label");
        if (!string.IsNullOrWhiteSpace(label))
            return label.Trim();
        return DashboardKindCatalog.Find(item.Kind)?.Title ?? "Неизвестный виджет";
    }

    private DashboardTileView BuildTileView(DashboardItemDef item)
    {
        var kind = DashboardKindCatalog.Find(item.Kind);
        var title = TileTitle(item);
        var tile = new DashboardTileView(
            item.InstanceId, item.Kind, kind?.Title ?? "Неизвестный виджет", title,
            DashboardOptions.GetBool(item, "hideTitle"),
            DashboardOptions.GetString(item, "icon") ?? string.Empty,
            DashboardSpanParsing.ParseOrDefault(item.Span), kind is not null)
        {
            Owner = this,
        };
        switch (item.Kind)
        {
            case DashboardKindCatalog.ProfileKind:
                tile.Profile = BuildProfileTileView(item);
                break;
            case DashboardKindCatalog.ProfilesKind:
                // P1-4: источник группы — на родительском элементе; члены группы берут его же.
                tile.ProfilesGroup = new DashboardProfilesGroupView(item.InstanceId,
                    [.. DashboardOptions.GetStringList(item, "profileIds")
                        .Select(id => BuildProfileTileView(item.InstanceId + ":" + id, id, null,
                            DashboardOptions.GetString(item, "source")))]);
                break;
            case DashboardKindCatalog.ActionKind:
                tile.Action = BuildActionTileView(item);
                break;
            case DashboardKindCatalog.ActionsKind:
                // P3: источник — у каждой ссылки панели («sources»: actionId → каталог), не у первой плитки.
                tile.Actions = [.. DashboardOptions.GetStringList(item, "actionIds")
                    .Select(id => (Action: _dashboardActions.FirstOrDefault(a => a.Id == id),
                        Source: DashboardOptions.GetMapString(item, "sources", id) ?? string.Empty))
                    .Where(x => x.Action is not null)
                    .Select(x => new DashboardActionTileView(item.InstanceId + ":" + x.Action!.Id, x.Action, x.Source))];
                break;
        }
        return tile;
    }

    private DashboardProfileTileView BuildProfileTileView(DashboardItemDef item) =>
        BuildProfileTileView(item.InstanceId, DashboardOptions.GetString(item, "profileId") ?? string.Empty,
            DashboardOptions.GetString(item, "label"), DashboardOptions.GetString(item, "source"));

    private DashboardProfileTileView BuildProfileTileView(string instanceId, string profileId, string? customLabel,
        string? tileSource)
    {
        var currentSource = CurrentProfileSource;
        var label = DashboardProfileTileModel.ResolveLabel(_profilesData, _profilesLoaded, profileId, customLabel,
            tileSource, currentSource);
        var state = DashboardProfileTileModel.ResolveState(_profilesData, _profilesLoaded, profileId, _profilesData.Active,
            tileSource, currentSource);
        var view = new DashboardProfileTileView(instanceId, profileId, label, state)
        {
            Owner = this,
            Source = tileSource ?? string.Empty,
        };
        view.IsApplying = _applyingProfileInstanceId == instanceId;
        return view;
    }

    private DashboardActionTileView? BuildActionTileView(DashboardItemDef item)
    {
        var actionId = DashboardOptions.GetString(item, "actionId");
        var action = actionId is null ? null : _dashboardActions.FirstOrDefault(a => a.Id == actionId);
        // P3: кнопка действия несёт источник самой ссылки («source» элемента).
        return action is null ? null
            : new DashboardActionTileView(item.InstanceId, action,
                DashboardOptions.GetString(item, "source") ?? string.Empty);
    }

    /// <summary>Перерисовать плитки (доступность действий, состояние профиля) без пересборки настроек.</summary>
    private void RefreshDashboardTiles() => RebuildDashboardTiles();

    /// <summary>P1-4: сброс кэша профилей — данные старого каталога не показываются как данные другого.</summary>
    private void ResetProfilesCache()
    {
        _profilesLoaded = false;
        _profilesData = RoutingProfilesData.Empty;
        RefreshDashboardTiles();
    }

    /// <summary>
    /// P1-4 миграция (P3: только при подтверждённом подключении): старые плитки без «source»
    /// привязываются к текущему каталогу (плитка профиля — свой источник; группа «Избранные
    /// профили» — источник на родителе). Виртуальные пресеты не сохраняются — миграция только
    /// в пользовательские раскладки. Возвращает true, если что-то проставлено (тогда вызывающий
    /// перестраивает главную один раз).
    /// </summary>
    private bool AssignMissingTileSources(DashboardLayoutDef layout)
    {
        if (DashboardLayoutOps.FindLayout(_clientSettings.Dashboard, layout.Id) is null)
            return false;
        // P3 (требование 9): источник проставляется только при подключении — ссылка без источника
        // не привязывается молча к неподтверждённому каталогу; чужие ссылки ждут подтверждения.
        if (!_gateway.IsConnected)
            return false;
        var source = CurrentProfileSource;
        if (source.Length == 0)
            return false;
        var changed = false;
        foreach (var item in layout.Items)
        {
            if ((item.Kind == DashboardKindCatalog.ProfileKind || item.Kind == DashboardKindCatalog.ProfilesKind)
                && DashboardOptions.GetString(item, "source") is null)
            {
                DashboardOptions.SetString(item, "source", source);
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>Строки сетки: группировка по размерам + начальные колонки плиток (Grid не исполняет поток сам).</summary>
    private static IReadOnlyList<DashboardRowView> BuildRows(List<DashboardTileView> tiles, bool narrow)
    {
        var rows = DashboardRowGrouping.Group(tiles.Select(t => t.Span).ToList(), narrow);
        var result = new List<DashboardRowView>();
        foreach (var row in rows)
        {
            var cursor = 0;
            var rowTiles = new List<DashboardTileView>();
            foreach (var index in row)
            {
                var tile = tiles[index];
                tile.ColumnStart = cursor;
                cursor += DashboardRowGrouping.ColumnSpan(tile.Span);
                rowTiles.Add(tile);
            }
            result.Add(new DashboardRowView(rowTiles));
        }
        return result;
    }

    /// <summary>Активная раскладка содержит видимый граф (условие опроса графа главной).</summary>
    private bool ActiveLayoutHasVisibleGraph() =>
        ResolveActiveLayout().Items.Any(i => i.Visible && i.Kind == "graph");

    /// <summary>Каталог действий из существующих команд: CanExecute, явные подписи, подтверждение опасных.</summary>
    private void BuildDashboardActionSources()
    {
        _dashboardActionSources =
        [
            new("open-servers", "Открыть серверы", "Навигация", false, null,
                () => true, () => Navigate(ScreenCatalog.ById(ScreenId.VpnNodes))),
            new("open-events", "Перейти к событиям", "Навигация", false, null,
                () => true, () => Navigate(ScreenCatalog.ById(ScreenId.Events))),
            new("open-profiles", "Открыть профили", "Навигация", false, null,
                () => true, () => Navigate(ScreenCatalog.ById(ScreenId.Profiles))),
            new("run-quality-check", "Запустить проверку", "Проверки", false, null,
                () => _gateway.IsConnected && !IsBusy, () => RunQualityTestCommand.Execute(null)),
            new("panic-disable", "Аварийное отключение", "Аварийное", true,
                "Остановить сеанс и аварийно отключить маршрутизацию? До «Возобновить» запуск сеанса будет блокироваться.",
                () => _gateway.IsConnected && !IsBusy, () => _ = RunPanicDisableCoreAsync(showConfirmation: false)),
            .. _profilesData.Profiles.Values.OrderBy(p => p.Id).Select(p => new DashboardActionSource(
                "apply-profile:" + p.Id, "Применить профиль «" + p.Name + "»", "Профили", false, null,
                () => _gateway.IsConnected && !IsBusy,
                () => _ = ApplyDashboardProfileByIdAsync(p.Id))),
        ];
        _dashboardActions = DashboardActionCatalog.Build(_dashboardActionSources);
    }

    /// <summary>
    /// Запуск действия с главной (чистая часть): опасное действие без подтверждения не выполняется.
    /// </summary>
    public DashboardActionResult RunDashboardAction(string actionId, bool confirmed = false)
    {
        var action = _dashboardActions.FirstOrDefault(a => a.Id == actionId);
        if (action is null)
            return DashboardActionResult.Unknown;
        if (action.IsDangerous && !confirmed)
            return DashboardActionResult.ConfirmationRequired;
        var source = _dashboardActionSources.FirstOrDefault(s => s.Id == actionId);
        if (source is null || !source.CanExecute())
            return DashboardActionResult.NotAvailable;
        source.Execute();
        return DashboardActionResult.Executed;
    }

    /// <summary>Кнопка действия на главной: подтверждение опасного действия — диалог, затем выполнение.</summary>
    private void RunDashboardActionButton(DashboardActionTileView? tile)
    {
        if (tile is null)
            return;
        var action = tile.Action;
        if (action.IsDangerous)
        {
            var answer = MessageBox.Show(
                action.ConfirmText ?? "Подтвердите действие.",
                "Bypass Tray — подтверждение действия", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes)
                return;
        }
        // P3: ссылка «применить профиль» проверяется по источнику самой ссылки («source» элемента),
        // а не по первой плитке с совпавшим profileId; кнопка без плитки источника не берёт нигде.
        if (TryGetApplyProfileActionId(action.Id, out var profileId))
        {
            _ = ApplyProfileLinkAsync(profileId, tile);
            return;
        }
        var result = RunDashboardAction(action.Id, confirmed: true);
        if (result == DashboardActionResult.NotAvailable)
            ShowToast("Действие недоступно в текущем состоянии.", ToastKind.Info);
    }

    private const string ApplyProfileActionPrefix = "apply-profile:";

    private static bool TryGetApplyProfileActionId(string actionId, out string profileId)
    {
        if (actionId.StartsWith(ApplyProfileActionPrefix, StringComparison.Ordinal)
            && actionId.Length > ApplyProfileActionPrefix.Length)
        {
            profileId = actionId[ApplyProfileActionPrefix.Length..];
            return true;
        }
        profileId = string.Empty;
        return false;
    }

    /// <summary>
    /// P3 (требования 3–4): источник ссылки сверяется с текущим подтверждённым подключением до записи.
    /// Ссылка без источника не привязывается молча — требуется повторный выбор профиля;
    /// источник чужого каталога — та же блокировка до подтверждения пользователем.
    /// </summary>
    private async Task ApplyProfileLinkAsync(string profileId, DashboardActionTileView tile)
    {
        if (string.IsNullOrWhiteSpace(tile.Source))
        {
            DashboardProfileStatusText =
                $"Кнопка «{tile.Action.Title}» не привязана к каталогу данных — выберите профиль заново "
                + "(в конструкторе главной); применение не отправлено.";
            ShowToast(DashboardProfileStatusText, ToastKind.Error);
            return;
        }
        if (!DashboardProfileSource.Matches(tile.Source, CurrentProfileSource))
        {
            DashboardProfileStatusText =
                $"Кнопка «{tile.Action.Title}» привязана к другому каталогу данных "
                + $"({DashboardProfileSource.Normalize(tile.Source)}) — выберите профиль заново; применение не отправлено.";
            ShowToast(DashboardProfileStatusText, ToastKind.Error);
            return;
        }
        await ApplyDashboardProfileAsync(profileId, tile.InstanceId, tile.Source);
    }

    private async Task ApplyDashboardProfileByIdAsync(string profileId)
    {
        var tile = DashboardTiles.Select(t => t.Profile).FirstOrDefault(p => p is not null && p.ProfileId == profileId);
        if (tile is null)
        {
            // Действие «применить профиль» без плитки: применяем напрямую через сервис.
            await ApplyDashboardProfileAsync(profileId, null, null);
            return;
        }
        await ApplyDashboardProfileAsync(profileId, tile.InstanceId, tile.Source);
    }

    /// <summary>Применение профиля с главной: ожидание, защита от двойной записи, подтверждение повторным чтением.</summary>
    private async Task ApplyDashboardProfileAsync(string profileId, string? instanceId, string? tileSource)
    {
        // P1-4: плитка из другого каталога — до обращения к ядру; причина видна в статусе и тосте.
        if (!string.IsNullOrWhiteSpace(tileSource)
            && !DashboardProfileSource.Matches(tileSource, CurrentProfileSource))
        {
            DashboardProfileStatusText = DashboardProfileSource.SourceMismatchMessage(tileSource);
            ShowToast(DashboardProfileStatusText, ToastKind.Error);
            return;
        }
        if (_applyingProfileInstanceId is not null)
            return; // ожидание показывается на плитке; повторный клик — без второй записи
        _applyingProfileInstanceId = instanceId ?? "__direct__";
        RefreshDashboardTiles();
        try
        {
            var result = await _dashboardProfiles.ApplyAsync(profileId, tileSource,
                () => CurrentProfileSource, CancellationToken.None);
            DashboardProfileStatusText = result.Message;
            ShowToast(result.Message, result.Success ? ToastKind.Success : ToastKind.Error);
            if (result.Success)
                await RefreshProfilesAsync(); // активный профиль и подписи — из свежих данных
        }
        finally
        {
            _applyingProfileInstanceId = null;
            RefreshDashboardTiles();
        }
    }

    private async void RunDashboardProfileApplyAsync(DashboardProfileTileView? tile)
    {
        if (tile is null || tile.IsApplying)
            return;
        await ApplyDashboardProfileAsync(tile.ProfileId, tile.InstanceId, tile.Source);
    }

    /// <summary>Открепить плитку профиля: элемент раскладки удаляется, сам профиль не удаляется.</summary>
    private void UnpinDashboardProfile(DashboardProfileTileView? tile)
    {
        if (tile is null)
            return;
        var layout = DashboardLayoutOps.EnsureEditable(_clientSettings.Dashboard, ActiveLayoutId);
        var separator = tile.InstanceId.IndexOf(':');
        if (separator > 0 && DashboardLayoutOps.FindItem(layout, tile.InstanceId[..separator]) is { } groupItem)
        {
            // Член группы «Избранные профили»: удалить profileId из списка группы.
            var ids = DashboardOptions.GetStringList(groupItem, "profileIds").ToList();
            if (!ids.Remove(tile.ProfileId))
                return; // члена группы нет — нечего откреплять, настройки не переписываем
            groupItem.Options["profileIds"] = new JsonArray([.. ids.Select(id => (JsonNode)id)]);
        }
        else if (DashboardLayoutOps.FindItem(layout, tile.InstanceId) is null)
        {
            return; // плитки в раскладке нет — нечего откреплять
        }
        else
        {
            DashboardLayoutOps.RemoveItem(layout, tile.InstanceId);
        }
        RebuildDashboard();
        RebuildGroupPickItems();
        SettingsChanged?.Invoke(); // P2-10: открепление сохраняется сразу
        ShowToast("Плитка откреплена; профиль не удалён.", ToastKind.Info);
    }

    /// <summary>Меню плитки: редактировать — открыть конструктор с этой плиткой.</summary>
    private void EditDashboardProfile(DashboardProfileTileView? tile)
    {
        if (tile is null)
            return;
        OpenDashboardBuilder();
        _dashboardBuilder?.SelectItem(tile.InstanceId);
    }

    /// <summary>
    /// P1-4: явная перепривязка плитки к текущему каталогу данных (меню «⋮», только для Foreign).
    /// Член группы — источник родителя (до «:»); после привязки плитка считается по текущим данным.
    /// </summary>
    private void RebindDashboardProfile(DashboardProfileTileView? tile)
    {
        if (tile is null)
            return;
        var layout = DashboardLayoutOps.EnsureEditable(_clientSettings.Dashboard, ActiveLayoutId);
        var separator = tile.InstanceId.IndexOf(':');
        var targetId = separator > 0 ? tile.InstanceId[..separator] : tile.InstanceId;
        var item = DashboardLayoutOps.FindItem(layout, targetId);
        if (item is null)
            return;
        DashboardOptions.SetString(item, "source", CurrentProfileSource);
        RebuildDashboard();
        RefreshDashboardTiles();
        RebuildGroupPickItems();
        SettingsChanged?.Invoke(); // P2-10: перепривязка источника сохраняется сразу
        DashboardProfileStatusText = $"Плитка «{tile.Label}» привязана к текущему каталогу данных.";
    }

    /// <summary>Экран «Профили»: «Закрепить на главной» — плитка профиля в выбранном виде.</summary>
    private void RunPinProfileToHome()
    {
        if (SelectedProfile is not { } profile)
            return;
        var layoutId = SelectedPinLayoutId ?? ActiveLayoutId;
        var layout = DashboardLayoutOps.EnsureEditable(_clientSettings.Dashboard, layoutId);
        if (layout.Items.Any(i => i.Kind == DashboardKindCatalog.ProfileKind
                && DashboardOptions.GetString(i, "profileId") == profile.Id))
        {
            ShowToast($"Профиль «{profile.Name}» уже закреплён в виде «{layout.Name}».", ToastKind.Info);
            return;
        }
        var item = DashboardLayoutOps.AddItem(layout, DashboardKindCatalog.ProfileKind, DashboardSpan.Half);
        DashboardOptions.SetString(item, "profileId", profile.Id);
        // P1-4: плитка запоминает каталог, из которого взят профиль.
        DashboardOptions.SetString(item, "source", CurrentProfileSource);
        // P2-10: закрепление не переключает активный вид — он меняется только явным выбором вида.
        RebuildDashboard();
        SettingsChanged?.Invoke(); // P2-10: закрепление сохраняется сразу
        ShowToast($"Профиль «{profile.Name}» закреплён в виде «{layout.Name}».", ToastKind.Success);
    }

    // --- P2-6: блок «Избранные профили» экрана «Профили» (группа kind=profiles) ---

    /// <summary>
    /// Вид-цель блока «Избранные профили» — тот же, куда закрепляет «Закрепить на главной»
    /// (SelectedPinLayoutId, иначе активный). Готовый вид материализуется копией (правка
    /// пресета не ломает шаблон), выбор закрепления — за копией.
    /// </summary>
    private DashboardLayoutDef EnsurePinTargetLayout()
    {
        var layoutId = SelectedPinLayoutId ?? ActiveLayoutId;
        var existing = DashboardLayoutOps.FindLayout(_clientSettings.Dashboard, layoutId);
        if (existing is not null)
            return existing;
        var layout = DashboardLayoutOps.EnsureEditable(_clientSettings.Dashboard, layoutId);
        SelectedPinLayoutId = layout.Id;
        return layout;
    }

    /// <summary>Вид-цель без записи (для пересборки строк): пользовательская раскладка или пресет.</summary>
    private DashboardLayoutDef? ResolvePinTargetView()
    {
        var layoutId = SelectedPinLayoutId ?? ActiveLayoutId;
        return DashboardLayoutOps.FindLayout(_clientSettings.Dashboard, layoutId)
            ?? DashboardPresets.Find(layoutId)?.Build();
    }

    /// <summary>
    /// Пересобрать строки блока: отмеченные в порядке profileIds группы вида-цели,
    /// затем остальные в порядке списка профилей.
    /// </summary>
    private void RebuildGroupPickItems()
    {
        var item = ResolvePinTargetView()?.Items.FirstOrDefault(i => i.Kind == DashboardKindCatalog.ProfilesKind);
        var included = item is null ? [] : DashboardOptions.GetStringList(item, "profileIds");
        _groupPickItems.Clear();
        for (var i = 0; i < included.Count; i++)
        {
            if (Profiles.FirstOrDefault(p => p.Id == included[i]) is { } profile)
                _groupPickItems.Add(new ProfileGroupPickView(profile.Id, profile.Name, true,
                    i > 0, i < included.Count - 1, include => ToggleGroupPick(profile.Id, include)));
        }
        foreach (var profile in Profiles.Where(p => !included.Contains(p.Id)))
            _groupPickItems.Add(new ProfileGroupPickView(profile.Id, profile.Name, false, false, false,
                include => ToggleGroupPick(profile.Id, include)));
    }

    /// <summary>
    /// P2-6: отметка профиля в группе «Избранные профили» вида-цели. Группа создаётся при
    /// первой отметке (элемент profiles на всю строку, источник — текущий каталог); profileIds —
    /// порядок группы. Снятие отметки убирает id (элемент остаётся — пустой список на главной
    /// показывает «Выбрать профили»); профиль не удаляется. Изменение уходит в
    /// _clientSettings.Dashboard и сохраняется сразу (SettingsChanged — P2-10).
    /// </summary>
    public void ToggleGroupPick(string profileId, bool include)
    {
        if (!Profiles.Any(p => p.Id == profileId))
            return;
        var layout = EnsurePinTargetLayout();
        var item = layout.Items.FirstOrDefault(i => i.Kind == DashboardKindCatalog.ProfilesKind);
        if (item is null)
        {
            if (!include)
                return; // группы нет и отметка снимается — нечего менять
            item = DashboardLayoutOps.AddItem(layout, DashboardKindCatalog.ProfilesKind, DashboardSpan.Full);
            DashboardOptions.SetString(item, "source", CurrentProfileSource);
            // P2-10: создание группы не переключает активный вид.
        }
        var ids = DashboardOptions.GetStringList(item, "profileIds").ToList();
        if (include)
        {
            if (ids.Contains(profileId))
                return;
            ids.Add(profileId);
        }
        else if (!ids.Remove(profileId))
            return;
        item.Options["profileIds"] = new JsonArray([.. ids.Select(id => (JsonNode)id)]);
        RebuildDashboard();
        RebuildGroupPickItems();
        SettingsChanged?.Invoke(); // P2-10: отметка в группе сохраняется сразу
    }

    /// <summary>P2-6: переставить профиль в порядке группы «Избранные профили» (в пределах списка).</summary>
    public void MoveGroupPick(string profileId, int delta)
    {
        var layout = EnsurePinTargetLayout();
        var item = layout.Items.FirstOrDefault(i => i.Kind == DashboardKindCatalog.ProfilesKind);
        if (item is null)
            return;
        var ids = DashboardOptions.GetStringList(item, "profileIds").ToList();
        var index = ids.IndexOf(profileId);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= ids.Count)
            return;
        (ids[index], ids[target]) = (ids[target], ids[index]);
        item.Options["profileIds"] = new JsonArray([.. ids.Select(id => (JsonNode)id)]);
        RebuildDashboard();
        RebuildGroupPickItems();
        SettingsChanged?.Invoke(); // P2-10: порядок группы сохраняется сразу
    }

    /// <summary>Открыть конструктор главной («Настроить главную»): окно показывается App по событию.</summary>
    public event Action? OpenDashboardBuilderRequested;

    public RelayCommand OpenDashboardBuilderCommand { get; }

    private void OpenDashboardBuilder()
    {
        // Открытый конструктор переиспользуется: черновик не сбрасывается, окно активирует App.
        _dashboardBuilder ??= new DashboardBuilderViewModel(this);
        OpenDashboardBuilderRequested?.Invoke();
    }

    /// <summary>VM открытого конструктора (создаётся <see cref="OpenDashboardBuilderCommand"/>).</summary>
    public DashboardBuilderViewModel? DashboardBuilder => _dashboardBuilder;

    /// <summary>Окно конструктора закрыто: черновик выбрасывается — следующий запрос создаст новый конструктор.</summary>
    public void ResetDashboardBuilder() => _dashboardBuilder = null;

    /// <summary>Активный вид для черновика редактора (копия — правки не затрагивают сохранённое до «Готово»).</summary>
    public DashboardLayoutDef GetActiveLayoutForBuilder() => ResolveActiveLayout();

    /// <summary>Глубокие копии пользовательских раскладок для копии конструктора.</summary>
    public IReadOnlyList<DashboardLayoutDef> GetLayoutsForBuilder() =>
        [.. (_clientSettings.Dashboard.Layouts ?? []).Select(l => l.Clone())];

    /// <summary>Сохранённый активный вид (null — не задан).</summary>
    public string? GetActiveLayoutIdForBuilder() => _clientSettings.Dashboard.ActiveLayoutId;

    /// <summary>Каталог действий (для пикера плитки action в редакторе).</summary>
    public IReadOnlyList<DashboardAction> DashboardActions => _dashboardActions;

    /// <summary>Результат применения копии конструктора: неуспех — текст ошибки записи.</summary>
    public readonly record struct BuilderApplyResult(bool Success, string? Error);

    /// <summary>
    /// Конструктор: «Готово» — атомарная замена всего раздела главной копией конструктора.
    /// При ошибке записи секция не изменяется (откат), возвращается неуспех с текстом ошибки.
    /// </summary>
    public BuilderApplyResult ApplyBuilderDraft(
        IReadOnlyList<DashboardLayoutDef> layouts, string activeLayoutId, DashboardLayoutDef draft)
    {
        var section = _clientSettings.Dashboard;
        var backupLayouts = section.Layouts?.Select(l => l.Clone()).ToList();
        var backupActive = section.ActiveLayoutId;
        var backupSchema = section.SchemaVersion;
        try
        {
            EnsureDashboardLayouts();
            section.Layouts ??= [];
            var newLayouts = layouts.Select(l => l.Clone()).ToList();
            if (DashboardPresets.IsPresetId(activeLayoutId))
            {
                // Активный вид — готовый пресет: материализуется в пользовательскую раскладку.
                var materialized = DashboardLayoutOps.CopyLayout(draft, "layout-" + Guid.NewGuid().ToString("N"), draft.Name);
                newLayouts.Add(materialized);
                activeLayoutId = materialized.Id;
            }
            section.Layouts = newLayouts;
            section.ActiveLayoutId = activeLayoutId;
            section.SchemaVersion = DashboardMigrator.CurrentSchemaVersion;
            RebuildDashboard();
            RebuildGroupPickItems();
            SettingsChanged?.Invoke();
            ShowToast("Главная настроена", ToastKind.Success);
            return new BuilderApplyResult(true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ошибка записи: секция остаётся прежней (откат), окно конструктора — открытым с ошибкой.
            section.Layouts = backupLayouts;
            section.ActiveLayoutId = backupActive;
            section.SchemaVersion = backupSchema;
            RebuildDashboard();
            return new BuilderApplyResult(false, "Не удалось сохранить: " + ex.Message);
        }
    }

    /// <summary>Смена активного вида: только локальный интерфейс — сеанс и профиль не трогаются.</summary>
    public void SetActiveLayout(string layoutId)
    {
        var section = _clientSettings.Dashboard;
        EnsureDashboardLayouts();
        if (DashboardLayoutOps.FindLayout(section, layoutId) is null && !DashboardPresets.IsPresetId(layoutId))
            return;
        section.ActiveLayoutId = layoutId;
        RebuildDashboard();
        SettingsChanged?.Invoke();
    }

    public void CopyActiveLayout(string newName)
    {
        var section = _clientSettings.Dashboard;
        EnsureDashboardLayouts();
        var source = ResolveActiveLayout();
        section.Layouts ??= [];
        var copy = DashboardLayoutOps.CopyLayout(source, "layout-" + Guid.NewGuid().ToString("N"), newName);
        section.Layouts.Add(copy);
        section.ActiveLayoutId = copy.Id;
        RebuildDashboard();
        SettingsChanged?.Invoke();
    }

    public void RenameActiveLayout(string newName)
    {
        var section = _clientSettings.Dashboard;
        var layout = DashboardLayoutOps.FindLayout(section, ActiveLayoutId);
        if (layout is null)
            return; // готовый вид — шаблон, переименование только у пользовательских раскладок
        DashboardLayoutOps.RenameLayout(layout, newName);
        RebuildDashboard();
        SettingsChanged?.Invoke();
    }

    public void DeleteActiveLayout()
    {
        var section = _clientSettings.Dashboard;
        DashboardLayoutOps.DeleteLayout(section, ActiveLayoutId);
        RebuildDashboard();
        SettingsChanged?.Invoke();
    }

    /// <summary>Сброс вида затрагивает только выбранную раскладку.</summary>
    public void ResetActiveLayout()
    {
        var section = _clientSettings.Dashboard;
        DashboardLayoutOps.ResetLayout(section, ActiveLayoutId);
        RebuildDashboard();
        SettingsChanged?.Invoke();
    }

    /// <summary>
    /// Чекбокс элемента активной раскладки: показать/скрыть (Visible элемента; готовый вид
    /// материализуется копией — шаблон пресета не меняется).
    /// </summary>
    public void SetWidgetEnabled(string instanceId, bool enabled)
    {
        var layout = DashboardLayoutOps.EnsureEditable(_clientSettings.Dashboard, ActiveLayoutId);
        var item = DashboardLayoutOps.FindItem(layout, instanceId);
        if (item is null)
            return;
        item.Visible = enabled;
        RebuildDashboard();
        SettingsChanged?.Invoke(); // P2-10: видимость виджета сохраняется сразу
    }

    /// <summary>Порядок элемента ↑↓ в активной раскладке.</summary>
    public void MoveWidget(string instanceId, int delta)
    {
        var layout = DashboardLayoutOps.EnsureEditable(_clientSettings.Dashboard, ActiveLayoutId);
        if (!DashboardLayoutOps.MoveItem(layout, instanceId, delta))
            return;
        RebuildDashboard();
        SettingsChanged?.Invoke(); // P2-10: порядок виджета сохраняется сразу
    }

    /// <summary>Чекбокс раздела рейла: показать/скрыть (сохраняется в Navigation.Hidden).</summary>
    public void SetSectionVisible(string screenIdName, bool visible)
    {
        if (!Enum.TryParse<ScreenId>(screenIdName, out var id))
            return;
        if (visible)
            _clientSettings.Navigation.Hidden.Remove(screenIdName);
        else if (!_clientSettings.Navigation.Hidden.Contains(screenIdName))
            _clientSettings.Navigation.Hidden.Add(screenIdName);
        NavGroups = BuildNavGroups();
    }

    // ================= Этап 13: экран «Компоненты», живой граф главной, мастер =================

    /// <summary>Открыть мастер первого запуска (кнопка «Настройки» и первый запуск).</summary>
    public event Action? OpenWizardRequested;

    public RelayCommand LaunchWizardCommand { get; }

    /// <summary>Диалог выбора файла компонента (code-behind показывает OpenFileDialog).</summary>
    public event Action<string>? PickComponentFileRequested;

    public IReadOnlyList<ComponentCardView> ComponentCards
    {
        get => _componentCards;
        private set => SetField(ref _componentCards, value);
    }

    public string ComponentsSummaryText
    {
        get => _componentsSummaryText;
        private set => SetField(ref _componentsSummaryText, value);
    }

    public string ComponentsStatusText
    {
        get => _componentsStatusText;
        private set => SetField(ref _componentsStatusText, value);
    }

    public bool IsComponentsSearching
    {
        get => _isComponentsSearching;
        private set => SetField(ref _isComponentsSearching, value);
    }

    public bool IsComponentsBusy
    {
        get => _isComponentsBusy;
        private set => SetField(ref _isComponentsBusy, value);
    }

    public RelayCommand ComponentsSearchCommand { get; }
    public RelayCommandParam<string> ComponentsAdoptCommand { get; }
    public RelayCommandParam<string> ComponentsRemoveCommand { get; }
    public RelayCommandParam<string> ComponentsDownloadCommand { get; }
    public RelayCommand ComponentsCancelDownloadCommand { get; }
    public RelayCommand ComponentsOpenModulesCommand { get; }
    public RelayCommandParam<string> ComponentsPickFileCommand { get; }

    /// <summary>Живой виджет «Граф сети» на главной.</summary>
    public IReadOnlyList<DashboardFlowRow> DashboardFlows
    {
        get => _dashboardFlows;
        private set => SetField(ref _dashboardFlows, value);
    }

    public string DashboardGraphUpdatedText
    {
        get => _dashboardGraphUpdatedText;
        private set => SetField(ref _dashboardGraphUpdatedText, value);
    }

    public string DashboardGraphEmptyText
    {
        get => _dashboardGraphEmptyText;
        private set => SetField(ref _dashboardGraphEmptyText, value);
    }

    // --- этап 3: главная — заголовок, баннер, граф/таблица, подробности ---

    /// <summary>Крупная строка состояния главной («Сеанс работает» / «Сеанс остановлен» / переходные).</summary>
    public string DashboardHeadlineText
    {
        get => _dashboardHeadlineText;
        private set => SetField(ref _dashboardHeadlineText, value);
    }

    /// <summary>Баннер проблемы (одна причина + одно действие); null — проблемы нет.</summary>
    public ProblemBanner? DashboardProblemBanner => _dashboardProblemBanner;

    public RelayCommand DashboardProblemActionCommand { get; }

    /// <summary>Вид графа главной: схема или таблица потоков (тот же выбор строки/подробности).</summary>
    public DashboardDisplayMode DashboardDisplayMode
    {
        get => _dashboardDisplayMode;
        set => SetField(ref _dashboardDisplayMode, value);
    }

    public RelayCommandParam<DashboardDisplayMode> SetDashboardDisplayModeCommand { get; }

    public RelayCommand CloseGraphDetailsCommand { get; }

    /// <summary>Выбранная строка таблицы потоков (подробности линии).</summary>
    public DashboardFlowRow? SelectedFlowRow
    {
        get => _selectedFlowRow;
        set
        {
            if (SetField(ref _selectedFlowRow, value))
            {
                SelectedGraphVertexId = null;
                GraphDetailText = value is null
                    ? _graphDetailText
                    : BuildFlowDetails(value);
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsGraphDetailsOpen)));
            }
        }
    }

    /// <summary>Панель подробностей открыта (выбрана вершина графа или строка таблицы).</summary>
    public bool IsGraphDetailsOpen => SelectedGraphVertexId is not null || _selectedFlowRow is not null;

    /// <summary>Панель подробностей закрыта (Esc): выбор снят, фокус — графу главной.</summary>
    public event Action? GraphDetailsClosed;

    public void CloseGraphDetails()
    {
        var wasOpen = IsGraphDetailsOpen;
        SelectedGraphVertexId = null;
        _selectedFlowRow = null;
        if (wasOpen)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsGraphDetailsOpen)));
            GraphDetailsClosed?.Invoke();
        }
    }

    /// <summary>
    /// Подробности выбранной линии: путь, источник данных, время наблюдения.
    /// Неизвестный путь — «Путь неизвестен», исходный тег relay — в тексте.
    /// </summary>
    public static string BuildFlowDetails(DashboardFlowRow row)
    {
        var path = row.UpstreamTag.Length == 0 ? "Путь неизвестен" : ViaLabel(row.UpstreamTag);
        return $"цель: {row.Target}:{row.Port} ({row.Protocol})\n"
            + $"путь: {path}"
            + (row.UpstreamTag.Length == 0 ? string.Empty : ", тег relay: " + row.UpstreamTag) + "\n"
            + $"источник данных: {BypassTray.Application.Graph.GraphBuilder.SourcesConnections}\n"
            + $"время наблюдения: {(row.AgeMs > 0 ? row.AgeMs + " мс (age_ms)" : "нет данных")}\n"
            + $"скорость: {row.Rate}; объём: {row.Volume}";
    }

    /// <summary>Для Unit-тестов: поставщик графа VM (условия опроса, видимость).</summary>
    internal BypassTray.Application.Graph.GraphProvider TestGraphProvider => _graph;

    /// <summary>Виджет «Статус и подключение»: профиль, режим, узел.</summary>
    public string DashboardProfileText
    {
        get => _dashboardProfileText;
        private set => SetField(ref _dashboardProfileText, value);
    }

    public string DashboardModeText
    {
        get => _dashboardModeText;
        private set => SetField(ref _dashboardModeText, value);
    }

    public string DashboardNodeText
    {
        get => _dashboardNodeText;
        private set => SetField(ref _dashboardNodeText, value);
    }

    /// <summary>Поиск компонентов в фоне (Task.Run), с прогрессом и отменой.</summary>
    private async Task RunComponentsSearchAsync()
    {
        _componentsSearchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _componentsSearchCts = cts;
        IsComponentsSearching = true;
        ComponentsStatusText = "Поиск компонентов…";
        try
        {
            var options = new ComponentSearchOptions
            {
                AppDirectories = [AppContext.BaseDirectory],
                ComponentsDirectory = _installer.ComponentsDirectory,
                CoreExePath = string.IsNullOrWhiteSpace(_clientSettings.CoreExePath) ? CoreExePathText : _clientSettings.CoreExePath,
                PathDirectories = ComponentSearchRoots.PathDirectories(),
                TypicalDirectories = ComponentSearchRoots.TypicalDirectories(),
                MaxDepth = 2,
                ProbeVersions = true,
            };
            var progress = new Progress<ComponentSearchProgress>(p => ComponentsStatusText = $"Поиск: {p.ComponentId} — {p.Stage}");
            var hits = await Task.Run(() => _locator.SearchAsync(options, progress, cts.Token));
            _componentHits = hits;
            _componentsSearchPerformed = true;
            RebuildComponentCards();
            ComponentsStatusText = "Поиск завершён.";
        }
        catch (OperationCanceledException)
        {
            ComponentsStatusText = "Поиск отменён.";
        }
        catch (Exception ex)
        {
            ComponentsStatusText = "Поиск не удался: " + ex.Message;
        }
        finally
        {
            IsComponentsSearching = false;
            _componentsSearchCts = null;
        }
    }

    private void RebuildComponentCards()
    {
        var rows = new List<WizardComponentRow>();
        var cards = new List<ComponentCardView>();
        foreach (var spec in ComponentCatalog.Primary.Concat(ComponentCatalog.Auxiliary))
        {
            var hit = _componentHits.FirstOrDefault(h => h.ComponentId == spec.Id)
                ?? ComponentHit.NotFound(spec.Id);
            var row = WizardComponentRows.FromHit(spec, hit, _clientSettings);
            rows.Add(row);
            cards.Add(ComponentCardView.FromRow(row, BuildComponentFacts(spec, hit, row)));
        }
        ComponentCards = cards;
        ComponentsSummaryText = WizardComponentRows.BuildSummaryText(rows);
    }

    /// <summary>
    /// Три РАЗДЕЛЬНЫХ факта компонента (этап 5): файлы (поиск), процесс (runtime сервисных модулей),
    /// доступность (проверка). Отсутствие данных — «нет данных», а не «нет».
    /// </summary>
    private ComponentFacts BuildComponentFacts(ComponentSpec spec, ComponentHit hit, WizardComponentRow row)
    {
        // Файлы: поиск выполнялся → найдено/не найдено; иначе «нет данных» (учитывает установку приложением).
        var files = ComponentFactsBuilder.BuildFiles(row.Found, _componentsSearchPerformed, row.Path, row.SourceText);

        // Процесс: только для сервисных модулей из modules.runtime.status; файловым компонентам контракт не даёт.
        var isService = spec.IsServiceModule;
        var observed = isService && _moduleRuntimeAvailable
            ? _moduleObservedById.GetValueOrDefault(spec.Id)
            : null;
        var process = ComponentFactsBuilder.BuildProcess(observed, isService && _moduleRuntimeAvailable);

        // Доступность: проверка не выполнялась — «нет данных» с пояснением (сценарий «проверка не проводилась»).
        var availability = isService
            ? ComponentFact.NoData("проверка доступности не выполнялась; запустите её на экране «Модули»")
            : ComponentFact.NoData("контракт не предоставляет проверку доступности компонента");

        return new ComponentFacts(files, process, availability);
    }

    private async Task RunAdoptComponentAsync(string componentId)
    {
        if (IsComponentsBusy)
            return;
        var hit = _componentHits.FirstOrDefault(h => h.ComponentId == componentId);
        if (hit is null || !hit.Found)
        {
            ShowToast("Компонент не найден — укажите файл вручную.", ToastKind.Info);
            return;
        }
        await RunComponentActionAsync(componentId, async ct =>
            await _installer.AdoptAsync(hit, _clientSettings, null, ct));
    }

    private async Task RunDownloadComponentAsync(string componentId)
    {
        if (IsComponentsBusy)
            return;
        _componentsDownloadCts = new CancellationTokenSource();
        await RunComponentActionAsync(componentId, async ct =>
            await _installer.DownloadAsync(componentId, _clientSettings,
                new Progress<ComponentInstallProgress>(p => ComponentsStatusText = p.Message),
                _componentsDownloadCts.Token));
        _componentsDownloadCts = null;
    }

    private async Task RunComponentActionAsync(string componentId, Func<CancellationToken, Task<ComponentRecord>> action)
    {
        IsComponentsBusy = true;
        ComponentsStatusText = $"Действие с компонентом {componentId}…";
        try
        {
            await action(CancellationToken.None);
            SettingsChanged?.Invoke();
            ShowToast("Компонент " + componentId + ": готово.", ToastKind.Success);
            ComponentsStatusText = string.Empty;
            _ = RunComponentsSearchAsync();
        }
        catch (OperationCanceledException)
        {
            ComponentsStatusText = "Действие отменено.";
        }
        catch (ComponentInstallException ex)
        {
            ComponentsStatusText = ex.Message;
            ShowToast(ex.Message, ToastKind.Error);
        }
        catch (Exception ex)
        {
            ComponentsStatusText = "Не удалось выполнить: " + ex.Message;
            ShowToast(ComponentsStatusText, ToastKind.Error);
        }
        finally
        {
            IsComponentsBusy = false;
        }
    }

    private void RunRemoveComponent(string componentId)
    {
        try
        {
            _installer.Remove(componentId, _clientSettings);
            SettingsChanged?.Invoke();
            ShowToast("Компонент " + componentId + " убран из каталога компонентов.", ToastKind.Info);
            _ = RunComponentsSearchAsync();
        }
        catch (ComponentInstallException ex)
        {
            ShowToast(ex.Message, ToastKind.Error);
        }
    }

    /// <summary>Файл, выбранный вручную (code-behind): adopt из выбранного пути.</summary>
    public async Task ComponentFilePickedAsync(string componentId, string path)
    {
        var spec = ComponentCatalog.ById(componentId);
        if (spec is null)
            return;
        var hit = new ComponentHit(componentId, true, path, ComponentSource.Manual, null,
            File.Exists(path) ? new FileInfo(path).Length : null,
            File.Exists(path) ? new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero) : null);
        _componentHits = [.. _componentHits.Where(h => h.ComponentId != componentId), hit];
        await RunAdoptComponentAsync(componentId);
    }

    /// <summary>Основное действие карточки компонента (одно на карточку; остальные — в меню).</summary>
    public enum ComponentPrimaryAction
    {
        /// <summary>Найден и не установлен — «Использовать».</summary>
        Adopt,

        /// <summary>Не найден, есть источник загрузки — «Загрузить».</summary>
        Download,

        /// <summary>Не найден, загрузки нет — «Указать файл…».</summary>
        PickFile,

        /// <summary>Установлен — основного действия нет (оставшиеся — в меню).</summary>
        None,
    }

    /// <summary>
    /// Карточка компонента для экрана «Компоненты» (этап 5): три РАЗДЕЛЬНЫХ факта
    /// (файлы / процесс / доступность; каждый — да/нет/нет данных) и одно основное действие;
    /// остальные действия — в контекстном меню карточки.
    /// </summary>
    public sealed record ComponentCardView(
        string Id,
        string Title,
        string StateText,
        string StateKind,
        string DetailText,
        bool IsServiceModule,
        bool HasDownloadSource,
        bool IsInstalled,
        bool Found,
        ComponentFacts Facts,
        ComponentPrimaryAction PrimaryAction)
    {
        public static ComponentCardView FromRow(WizardComponentRow row, ComponentFacts facts)
        {
            // Статус-подпись не противоречит факту «файлы» (этап 5): до поиска факт —
            // «нет данных», а не «не найден» (легаси-подпись row.StateText молча
            // писала «не найден» до выполнения поиска). После поиска — как раньше.
            var (stateText, stateKind) = facts.Files.State switch
            {
                FactState.Yes => (row.IsInstalled ? "установлен" : "найден", row.IsInstalled ? "Ok" : "Warn"),
                FactState.No => ("не найден", "Error"),
                _ => ("нет данных", "Info"),
            };
            var detailText = facts.Files.State == FactState.NoData
                ? "поиск компонентов не выполнялся — нажмите «Найти»"
                : row.DetailText;
            return new ComponentCardView(
                row.ComponentId,
                row.Title,
                stateText,
                stateKind,
                detailText,
                row.IsServiceModule,
                row.HasDownloadSource,
                row.IsInstalled,
                row.Found,
                facts,
                ResolvePrimaryAction(row));
        }

        /// <summary>Основное действие — следующий шаг установки (по возможностям ядра/загрузки).</summary>
        private static ComponentPrimaryAction ResolvePrimaryAction(WizardComponentRow row)
        {
            if (row.IsInstalled)
                return ComponentPrimaryAction.None;
            if (row.Found)
                return ComponentPrimaryAction.Adopt;
            return row.HasDownloadSource ? ComponentPrimaryAction.Download : ComponentPrimaryAction.PickFile;
        }

        public string PrimaryActionText => PrimaryAction switch
        {
            ComponentPrimaryAction.Adopt => "Использовать",
            ComponentPrimaryAction.Download => "Загрузить",
            ComponentPrimaryAction.PickFile => "Указать файл…",
            _ => string.Empty,
        };
    }

    /// <summary>Строка потока живого виджета «Граф сети».</summary>
    /// <summary>Строка таблицы потоков главной (этап 3): та же выборка, что у графа.</summary>
    public sealed record DashboardFlowRow(
        string FlowId, string Target, int Port, string Protocol,
        string Via, string UpstreamTag, string Rate, string Volume, string Age, long AgeMs);

    /// <summary>Выбор каталога ядра (диалог в code-behind).</summary>
    public void SetCoreDir(string path) => CoreDirText = path;

    public void SetTestDir(string path) => TestDirText = path;

    public void SetCoreExePath(string path) => CoreExePathText = path;

    public void SetUpdaterExePath(string path) => UpdaterExePathText = path;

    private void SaveSettings()
    {
        if (string.IsNullOrWhiteSpace(CoreDirText) || string.IsNullOrWhiteSpace(TestDirText))
        {
            SettingsErrorText = "Каталог ядра и тестовый каталог не могут быть пустыми — заполните поля.";
            return;
        }
        SettingsErrorText = string.Empty;
        // P1-4: каталог ядра сменился — данные старого каталога не должны показываться как данные нового.
        var coreDirChanged = !DashboardProfileSource.Matches(_clientSettings.CoreDir, CoreDirText);
        _clientSettings.CoreDir = CoreDirText.Trim();
        _clientSettings.TestDir = TestDirText.Trim();
        _clientSettings.CoreExePath = string.IsNullOrWhiteSpace(CoreExePathText) ? null : CoreExePathText.Trim();
        _clientSettings.UpdaterExePath = string.IsNullOrWhiteSpace(UpdaterExePathText) ? null : UpdaterExePathText.Trim();
        _clientSettings.Theme = Theme;
        _clientSettings.MinimizeToTrayOnClose = MinimizeToTrayOnClose;
        _clientSettings.StartMinimizedToTray = StartMinimizedToTray;
        // Этап 3А: главная хранится в раскладках; Enabled/Order — старая схема, не перезаписывается.
        EnsureLayoutsPersisted();
        _clientSettings.Navigation.Hidden = [.. SectionOptions.Where(o => !o.IsVisible).Select(o => o.Id)];
        _aboutText = $"клиент: Bypass Tray {ClientVersion}\nкаталог ядра: {CoreDirText}\nтестовый каталог: {TestDirText}";
        AboutText = _aboutText;
        if (coreDirChanged)
            ResetProfilesCache();
        try
        {
            SettingsChanged?.Invoke();
        }
        catch (IOException ex)
        {
            SettingsErrorText = "Не удалось записать настройки: " + ex.Message;
            return;
        }
        ShowToast("Настройки сохранены", ToastKind.Success);
    }

    /// <summary>
    /// Материализация виртуального вида перед сохранением: новая установка (раскладок нет) —
    /// «Простой» записывается раскладкой; активный вид сохраняется в ActiveLayoutId.
    /// </summary>
    private void EnsureLayoutsPersisted()
    {
        var section = _clientSettings.Dashboard;
        if (section.Layouts is not null)
            return;
        EnsureDashboardLayouts(); // старые Enabled/Order (если были) уже развернуты в RebuildDashboard
        section.Layouts ??= [];
        var active = ResolveActiveLayout();
        var copy = DashboardLayoutOps.CopyLayout(active, active.Id, active.Name);
        section.Layouts.Add(copy);
        section.ActiveLayoutId = active.Id;
        section.SchemaVersion = DashboardMigrator.CurrentSchemaVersion;
    }

    /// <summary>Сброс к стандартным: тема, разделы, поведение; сброс вида — только выбранная раскладка. Пути не сбрасываются (привязаны к машине).</summary>
    private void ResetSettings()
    {
        EnsureDashboardLayouts();
        DashboardLayoutOps.ResetLayout(_clientSettings.Dashboard, ActiveLayoutId);
        _clientSettings.Navigation.Hidden.Clear();
        _clientSettings.MinimizeToTrayOnClose = true;
        _clientSettings.StartMinimizedToTray = false;
        MinimizeToTrayOnClose = true;
        StartMinimizedToTray = false;
        SetTheme("dark");
        ThemeChoiceText = "Тёмная";
        NavGroups = BuildNavGroups();
        RebuildDashboard();
        SettingsErrorText = string.Empty;
        SettingsChanged?.Invoke(); // P2-10: сброс к стандартным сохраняется сразу
        ShowToast("Настройки сброшены к стандартным (пути сохранены)", ToastKind.Info);
    }

    /// <summary>Выбор рейла обновляется при смене экрана и темы.</summary>
    private void RaiseNavSelectionChanged()
    {
        foreach (var entry in _navEntries)
            entry.RaiseSelectionChanged();
    }

    private string _theme = "dark";

    /// <summary>Смена темы: App подменяет словарь палитры и сохраняет настройку.</summary>
    public event Action<string>? ThemeChanged;

    public string Theme
    {
        get => _theme;
        set => SetTheme(value);
    }

    private void SetTheme(string theme)
    {
        if (theme is not ("dark" or "light"))
            return;
        if (SetField(ref _theme, theme))
        {
            ThemeChanged?.Invoke(theme);
            RaiseNavSelectionChanged(); // перекрасить выбор рейла под новую палитру
        }
    }

    public RelayCommand ToggleThemeCommand { get; }

    private readonly List<Toast> _toastList = [];
    private IReadOnlyList<Toast> _toasts = [];
    private int _toastSeq;

    /// <summary>Уведомления правого нижнего угла (исчезают через ~4 с).</summary>
    public IReadOnlyList<Toast> Toasts
    {
        get => _toasts;
        private set => SetField(ref _toasts, value);
    }

    public RelayCommandParam<int> DismissToastCommand { get; }

    public void ShowToast(string message, ToastKind kind)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            AddToast(message, kind);
        else
            dispatcher.BeginInvoke(() => AddToast(message, kind));
    }

    private void AddToast(string message, ToastKind kind)
    {
        var toast = new Toast(++_toastSeq, message, kind);
        _toastList.Add(toast);
        while (_toastList.Count > 4)
            _toastList.RemoveAt(0);
        Toasts = _toastList.ToList();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            DismissToast(toast.Id);
        };
        timer.Start();
    }

    private void DismissToast(int id)
    {
        if (_toastList.RemoveAll(t => t.Id == id) == 0)
            return;
        Toasts = _toastList.ToList();
    }

    private void ApplyGraphModel(BypassTray.Application.Graph.GraphModel model)
    {
        GraphModel = model;
        TrafficPoints = _graph.Traffic;
        if (SelectedGraphVertexId is { } id && model.Vertices.All(v => v.Id != id))
            SelectedGraphVertexId = null;
        RefreshDashboardGraphState();
    }

    /// <summary>
    /// Состояние графа главной (этап 3): строки таблицы потоков, текст пустого состояния
    /// (явно различимые случаи), время последнего ответа, метка устаревшего снимка.
    /// </summary>
    private void RefreshDashboardGraphState()
    {
        var flows = _graph.CurrentFlows;
        DashboardFlows =
        [
            .. flows.Select(f => new DashboardFlowRow(
                f.FlowId, f.Target, f.Port, f.Protocol,
                ViaLabel(f.Upstream), f.Upstream,
                FormatRate(f.RxRate, f.TxRate), FormatBytes(f.RxBytes + f.TxBytes),
                f.AgeMs > 0 ? $"{f.AgeMs / 1000.0:F0} с" : "—", f.AgeMs)),
        ];
        if (SelectedFlowRow is { } selected)
        {
            // Строка могла измениться (скорость/давность); выбор линии сохранён, данные свежие.
            SelectedFlowRow = DashboardFlows.FirstOrDefault(r => r.FlowId == selected.FlowId);
        }
        var sessionRunning = _gateway.CurrentSnapshot.SessionState is "running" or "degraded";
        var state = BypassTray.Application.Graph.GraphDisplayStateModel.Resolve(
            _gateway.IsConnected, sessionRunning, flows.Count, IsViewPaused);
        DashboardGraphEmptyText = BypassTray.Application.Graph.GraphDisplayStateModel.EmptyText(
            state, _graph.IsStale, _graph.LastSuccessAt, _graph.FlowsError, _graph.ReachabilityMode);
        DashboardGraphUpdatedText = _graph.Current is { } model
            ? "последний ответ: " + model.BuiltAt.ToLocalTime().ToString("HH:mm:ss")
              + (_graph.IsStale ? " · устарел" : string.Empty)
            : "последний ответ: нет данных";
    }

    /// <summary>«Через что»: только подтверждаемые теги relay ядра; неизвестный — «неизвестно».</summary>
    private static string ViaLabel(string upstream) => upstream switch
    {
        "direct" => "напрямую (через ядро)",
        "vpn" or "proxy" => "VPN/узел",
        "block" => "блокировка",
        "tgws" => "локальный прокси",
        "zapret" => "zapret2",
        "" => "неизвестно",
        _ => "неизвестно (тег: " + upstream + ")",
    };

    private static string FormatRate(long rx, long tx) =>
        $"↓ {FormatBytes(rx)}/с ↑ {FormatBytes(tx)}/с";

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => bytes + " Б",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} КиБ",
        _ => $"{bytes / 1024.0 / 1024.0:F1} МиБ",
    };

    /// <summary>Клик по вершине/связи на канвасе (вызывается из GraphCanvas).</summary>
    public void OnGraphVertexClicked(string vertexId)
    {
        SelectedGraphVertexId = vertexId;
        _selectedFlowRow = null; // выбор вершины графа снимает выбор строки таблицы
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsGraphDetailsOpen)));
        var vertex = GraphModel?.Vertices.FirstOrDefault(v => v.Id == vertexId);
        if (vertex is null)
        {
            GraphDetailText = "Вершина не найдена в текущей модели.";
            return;
        }

        var lines = new List<string>
        {
            $"{vertex.Title} ({vertex.Kind})",
            $"подпись: {vertex.Subtitle}",
            $"наблюдаемо: {(vertex.Observed ? "да" : "нет")}",
            vertex.HasError ? $"ОШИБКА: {vertex.ErrorCode} — место отказа: {vertex.Title}" : "ошибок нет",
            $"источник: {vertex.Source}",
        };
        if (vertex.AgeMs is { } ageMs)
            lines.Add($"давность: {ageMs} мс (age_ms из connections.list)");
        if (vertex.Protocol is not null)
            lines.Add($"протокол: {vertex.Protocol}");

        // Правило и причина: routing.state / reachability (методы уже опрашиваются провайдером).
        lines.Add("Правило: routing.state (routing_active, profile_routes, game_routes, effective).");
        lines.Add("Причина/резерв: reachability.status (reason, proof, budget_bytes, reserve) — кнопка «Объяснить» вызывает reachability.explain/status.");

        // Связанные события из журнала.
        var related = _eventJournal.Where(e =>
            (vertex.Kind is BypassTray.Application.Graph.VertexKind.CoreDecision && e.Event.Topic == "routing.action_required")
            || (vertex.Kind is BypassTray.Application.Graph.VertexKind.VpnNode && e.Event.Topic == "node.changed"))
            .TakeLast(5).ToList();
        if (related.Count > 0)
            lines.Add("Связанные события: " + string.Join("; ", related.Select(e => $"{e.Event.Topic} (seq {e.Event.Seq})")));

        GraphDetailText = string.Join("\n", lines);
    }

    public void OnGraphEdgeClicked(BypassTray.Application.Graph.GraphEdge edge)
    {
        SelectedGraphVertexId = null;
        GraphDetailText = $"Связь {edge.From} → {edge.To}: стиль {edge.Style}, наблюдаемо: {(edge.Observed ? "да" : "нет")}.\n"
            + "Пунктир — правило (routing.state), тонкая — решение ядра (reachability/routing effective), сплошная — наблюдаемый поток (connections.list).";
    }

    private void ApplyGraphFilter()
    {
        int? minutes = null;
        if (!string.IsNullOrWhiteSpace(FilterTimeMinutesText) && int.TryParse(FilterTimeMinutesText.Trim(), out var parsed) && parsed > 0)
            minutes = parsed;
        _graph.Filter = new BypassTray.Application.Graph.GraphFilter(
            string.IsNullOrWhiteSpace(FilterProtocol) ? null : FilterProtocol.Trim().ToLowerInvariant(),
            string.IsNullOrWhiteSpace(FilterPath) ? null : FilterPath.Trim().ToLowerInvariant(),
            null, // сервис: ядро не привязывает потоки к сервисам routing_catalog — фильтр не показываем как рабочий
            minutes,
            FilterErrorsOnly);
    }

    private void TogglePauseView()
    {
        IsViewPaused = !IsViewPaused;
        _graph.SetPaused(IsViewPaused);
        GraphDiffText = IsViewPaused
            ? "Вид на паузе: визуализация остановлена, подписка на события работает; при возврате — свежий снимок."
            : string.Empty;
        RefreshDashboardGraphState(); // «Отображение приостановлено» — различимое состояние графа
    }

    private async Task RunCompareViewAsync()
    {
        if (IsBusy)
            return;
        _compareBefore = _graph.CaptureForCompare();
        // Ждём один цикл опроса графа, затем сравниваем.
        await Task.Delay(TimeSpan.FromSeconds(3));
        var diff = _graph.BuildDiff(_compareBefore);
        _compareBefore = null;
        GraphDiffText = $"Сравнение до/после: вершин +{diff.AddedVertices.Count} / −{diff.RemovedVertices.Count}, "
            + $"изменено {diff.ChangedVertices.Count}, рёбер +{diff.AddedEdges.Count} / −{diff.RemovedEdges.Count}, "
            + $"наблюдений изменено {diff.ChangedObservations.Count}."
            + (diff.AddedVertices.Count > 0 ? " Добавлены: " + string.Join(", ", diff.AddedVertices.Take(5).Select(v => v.Title)) : string.Empty)
            + (diff.RemovedVertices.Count > 0 ? " Удалены: " + string.Join(", ", diff.RemovedVertices.Take(5).Select(v => v.Title)) : string.Empty);
    }

    private async Task RunExportSnapshotAsync(string filePath)
    {
        if (IsBusy || string.IsNullOrWhiteSpace(filePath) || GraphModel is not { } model)
            return;
        IsBusy = true;
        try
        {
            var masker = new BypassTray.Diagnostics.Masking.SecretMasker.Document();
            var content = filePath.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                ? BypassTray.Application.Graph.SnapshotExporter.ToMarkdown(model, TrafficPoints, masker)
                : BypassTray.Application.Graph.SnapshotExporter.ToJson(model, TrafficPoints, masker);
            await File.WriteAllTextAsync(filePath, content);
            GraphDiffText = $"Снимок экспортирован (обезличен): {filePath}";
        }
        catch (Exception ex)
        {
            GraphDiffText = "Экспорт не удался: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunExplainGraphVertexAsync()
    {
        if (IsBusy || SelectedGraphVertexId is not { } id || GraphModel is null)
            return;
        var vertex = GraphModel.Vertices.FirstOrDefault(v => v.Id == id);
        if (vertex is null)
            return;
        IsBusy = true;
        try
        {
            if (vertex.Kind is BypassTray.Application.Graph.VertexKind.CoreDecision)
            {
                var status = await _gateway.InvokeAsync("reachability.status", null, CancellationToken.None);
                GraphDetailText += "\nreachability.status: effective_mode="
                    + (JsonNodeHelpers.GetString(status?["effective_mode"]) ?? "нет данных")
                    + ", reason=" + (JsonNodeHelpers.GetString(status?["reason"]) ?? "нет данных")
                    + ", budget_bytes=" + (status?["budget_bytes"]?.ToString() ?? "нет данных") + ".";
            }
            else
            {
                // Попытка explain по цели потока: target маскирован ядром — передаём как есть,
                // отказ ядра показываем честно (не выдумываем решение).
                var parts = vertex.Title.Split(':', 2);
                if (parts.Length == 2 && int.TryParse(parts[1].TrimEnd(')'), out var port))
                {
                    var parameters = new JsonObject
                    {
                        ["host"] = parts[0].Trim(),
                        ["port"] = port,
                        ["transport"] = vertex.Protocol ?? "tcp",
                    };
                    var result = await _gateway.InvokeAsync("reachability.explain", parameters, CancellationToken.None);
                    GraphDetailText += "\nreachability.explain: путь="
                        + (JsonNodeHelpers.GetString(result?["route"]) ?? "unknown")
                        + ", причина=" + (JsonNodeHelpers.GetString(result?["reason"]) ?? "нет данных") + ".";
                }
                else
                    GraphDetailText += "\nreachability.explain: цель потока маскирована ядром — explain по ней недоступен; см. reachability.status.";
            }
        }
        catch (CoreCallException ex)
        {
            GraphDetailText += "\nОшибка объяснения: " + ex.Error.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Обновить маркеры из реальных ответов ядра (только при открытом графе/экране).</summary>
    public async Task RefreshMarkersAsync()
    {
        if (!_gateway.IsConnected || IsBusy)
            return;
        try
        {
            var health = await _gateway.InvokeAsync("core.health", null, CancellationToken.None);
            _markers.Update("core.health", health);
            var state = await _gateway.InvokeAsync("state.get", null, CancellationToken.None);
            _markers.Update("state.get", state?["data"] as JsonNode);
            _markers.Update("state.get.instance_id", JsonNodeHelpers.GetString(state?["instance_id"]) is { } iid
                ? JsonValue.Create(iid) : null);
            var routing = await _gateway.InvokeAsync("routing.state", null, CancellationToken.None);
            _markers.Update("routing.state", routing);
            var reach = await _gateway.InvokeAsync("reachability.status", null, CancellationToken.None);
            _markers.Update("reachability.status", reach);
            var quality = await _gateway.InvokeAsync("quality.nodes", null, CancellationToken.None);
            _markers.Update("quality.nodes", quality);
            var modules = await _gateway.InvokeAsync("modules.list", null, CancellationToken.None);
            _markers.Update("modules.list", modules);
            var jobs = await _gateway.InvokeAsync("jobs.list", null, CancellationToken.None);
            _markers.Update("jobs.list", jobs);
            _markers.IsStale = _gateway.State is CoreConnectionState.Stale or CoreConnectionState.Error;
            RefreshMarkerRows();
            MarkersStatusText = $"маркеров: {MarkerRows.Count}; обновлено: {DateTimeOffset.Now:HH:mm:ss}";
        }
        catch (CoreCallException ex)
        {
            _markers.ObserveErrorCode(ex.Error.Kind);
            MarkersStatusText = "Ошибка чтения маркеров: " + ex.Error.Message;
        }
    }

    private void RefreshMarkerRows()
    {
        MarkerRows = [.. _markers.Entries().Select(e => new MarkerRow(
            e.Def.Group.ToString(),
            e.Def.Path,
            e.Def.DescriptionRu,
            e.DisplayValue,
            e.Previous.Display,
            e.ChangedAt?.ToLocalTime().ToString("HH:mm:ss") ?? "—",
            e.Source,
            e.Stale ? "устарело" : "свежо",
            e.Computed ? "вычислено" : string.Empty))];
        PinMarkerCommand.RaiseCanExecuteChanged();
    }

    private void PinSelectedMarker()
    {
        if (SelectedMarkerIndex < 0 || SelectedMarkerIndex >= MarkerRows.Count)
            return;
        var row = MarkerRows[SelectedMarkerIndex];
        PinnedMarkerText = $"📌 {row.Path} ({row.Group}): {row.Current} — {row.Description} (источник: {row.Source})";
    }


    // ================= Экран «Профили» (этап 4) =================

    /// <summary>
    /// Перечитать данные профилей: settings.get, routing.state, reachability.status, connection.nodes.
    /// ignoreBusy — перечитать, несмотря на IsBusy (после сохранения режима экран должен обновиться).
    /// </summary>
    private async Task RefreshProfilesAsync(bool ignoreBusy = false)
    {
        if (!_gateway.IsConnected || (IsBusy && !ignoreBusy))
            return;
        // P2-9: своё поколение данных; если во время ожидания стартовал более новый опрос/обновление
        // (или данные уже применены более новым ответом) — выходим без применения, состояние
        // остаётся от более свежего ответа.
        var myEpoch = ++_dataEpoch;
        string? deletedNotice = null; // профиль выбранного id исчез из ответа ядра
        try
        {
            var settings = await _gateway.InvokeAsync("settings.get", null, CancellationToken.None);
            if (myEpoch != _dataEpoch) return;
            var data = RoutingProfilesData.FromSettings(settings);
            var routing = await _gateway.InvokeAsync("routing.state", null, CancellationToken.None);
            if (myEpoch != _dataEpoch) return;
            var reach = await _gateway.InvokeAsync("reachability.status", null, CancellationToken.None);
            if (myEpoch != _dataEpoch) return;
            var nodesResult = await _gateway.InvokeAsync("connection.nodes", null, CancellationToken.None);
            if (myEpoch != _dataEpoch) return;

            // Параллельное изменение при черновике: предложить перечитать и сравнить, черновик не стирать.
            var hadDraft = HasUnsavedChanges;
            var previousData = _profilesData;
            _profilesData = data;
            SetField(ref _parallelChangeText,
                RoutingParallelChange.Notice(previousData, data, hadDraft) ?? string.Empty,
                nameof(ParallelChangeText));
            _profilesSettings = settings;
            _coreNodes = (nodesResult?["nodes"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            var reachMode = JsonNodeHelpers.GetString(reach?["mode"]);
            _reachabilityActive = reachMode is not null and not "off";
            // Форма правила строится из данных ядра: каталог сервисов, узлы, режим доступности.
            _ruleForm = new RoutingRuleFormModel(data, _coreNodes, _reachabilityActive);

            // Подпись списка зависит от имени и числа правил: переименование и правка меняют подпись.
            var signature = string.Join("|", data.Profiles.Values.OrderBy(p => p.Id)
                    .Select(p => p.Id + "=" + p.Name + "#" + p.Rules.Count))
                + "#" + data.Active + "#" + data.ConfigRev
                + "#" + string.Join(",", data.Catalog.Keys.Order());
            if (signature != _profilesSignature)
            {
                _profilesSignature = signature;
                var previousId = SelectedProfile?.Id;
                Profiles = [.. data.Profiles.Values
                    .Select(p => new RoutingProfileView(
                        p.Id,
                        p.Name,
                        p.Rules.Count,
                        p.Id == data.Active,
                        p.Id == data.Active ? "активный" : string.Empty))
                    .OrderBy(p => p.Id)];
                ServiceOptions = [.. data.Catalog.Keys.Concat(RoutingRuleValidator.BuiltinServices).Distinct().Order()];
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TargetOptions)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FilteredTargetOptions)));
                if (previousId is not null && !data.Profiles.ContainsKey(previousId))
                {
                    if (HasRuleConflict)
                    {
                        // Конфликт не решён: черновик и выбор переживают опрос — решение за пользователем (P1-2).
                        deletedNotice = $"Профиль {previousId} удалён другим клиентом — черновик сохранён, запись заблокирована до решения.";
                    }
                    else
                    {
                        // Профиль удалён другим клиентом: «Сохранить» для несуществующего не предлагаем —
                        // черновик отбрасываем, выбираем первый из нового списка.
                        RunDiscardDraft();
                        _profileSwitchTargetId = null;
                        deletedNotice = $"Профиль {previousId} удалён другим клиентом — черновик отброшен.";
                        SelectedProfile = Profiles.FirstOrDefault();
                    }
                }
                else
                {
                    SelectedProfile = Profiles.FirstOrDefault(p => p.Id == previousId) ?? Profiles.FirstOrDefault();
                }
                var catalogView = ServiceCatalogModel.Build(settings);
                CatalogText = catalogView.CatalogText;
                CatalogMetaText = catalogView.MetaText;
            }

            var automationView = AutomationModel.Build(settings, routing, reach);
            AutomationText = automationView.SummaryText;
            if (settings?["settings"]?["automation"] is JsonObject savedAuto)
            {
                var saved = ParseSavedAuto(savedAuto, _autoBaseline);
                if (!HasAutoEdits)
                {
                    // Правок нет — следование за ядром: поля из снимка, база — снимок.
                    ApplyAutoSnapshot(saved);
                    _autoBaseline = saved;
                }
                else if (saved != _autoBaseline)
                {
                    // Другой клиент изменил автоматику: правки пользователя не затираем,
                    // база продвигается к новому состоянию ядра, показываем конфликт.
                    _autoBaseline = saved;
                    AutoConflictText = "Режим изменён другим клиентом (сохранено: preset=" + saved.Preset
                        + ", default_path=" + saved.DefaultPath + "). Ваши правки при сохранении заменят его.";
                }
            }

            var pending = routing?["profile_pending"] is JsonValue pv && pv.TryGetValue(out bool isPending) && isPending;
            HasPendingRestart = pending;
            PendingRestartText = pending
                ? "Изменения применятся после перезапуска сеанса/нового подключения; активные соединения не прерываются. "
                    + "Кнопка «Перезапустить» — только по явному нажатию."
                : string.Empty;

            ProfilesStatusText = (deletedNotice is null ? string.Empty : deletedNotice + "\n")
                + $"Активный профиль: {(data.Active.Length > 0 ? data.Active : "не выбран (стандартная политика)")}; "
                + $"config_rev: {data.ConfigRev}; routing_active: {JsonNodeHelpers.GetString(routing?["routing_active"]) ?? "нет данных"}.";
            // Этап 3А: список профилей загружен — плитки переходят из «ожидания» в состояния
            // («Активен»/«Профиль недоступен»); каталог действий дополняется применением профилей.
            _profilesLoaded = true;
            RebuildPreview();
            RevalidateRules();
            RefreshRuleForm();
            CheckActionExpiry();
            // P2-9: плитки, каталог действий и строки группы пересобираются только если изменилась
            // подпись их входных данных; иначе коллекция DashboardTiles остаётся тем же объектом.
            // Подпись фиксируется внутри RebuildDashboardTiles (она же — при сбросе и правке раскладки).
            if (BuildTileSignature() != _tileSignature)
            {
                BuildDashboardActionSources();
                RefreshDashboardTiles();
                RebuildGroupPickItems();
            }
        }
        catch (CoreCallException ex)
        {
            if (myEpoch != _dataEpoch) return; // устаревший вызов не перетирает свежие данные
            ProfilesStatusText = "Ошибка чтения профилей: " + ex.Error.Message;
        }
    }

    /// <summary>Проверить истечение карточки action_required (таймер до expires_at_ms).</summary>
    private void CheckActionExpiry()
    {
        if (_actionRequired.IsExpired())
            _ = ExpireActionCardAsync();
    }

    private async Task ExpireActionCardAsync()
    {
        var message = await _actionRequired.ExpireAsync(CancellationToken.None);
        if (message.Length > 0)
            ProfilesStatusText = message;
    }

    private void ApplyActionCard(ActionRequiredCard? card)
    {
        ActionCard = card;
        RespondAllowOnceCommand.RaiseCanExecuteChanged();
        RespondChangeProfileCommand.RaiseCanExecuteChanged();
        RespondIgnoreCommand.RaiseCanExecuteChanged();
    }

    private void LoadRuleDraft(string? profileId)
    {
        if (profileId is not null && _profilesData.Profiles.TryGetValue(profileId, out var profile))
        {
            // Независимая копия правил: правки черновика не задевают данные ядра и базу сравнения (P1-2).
            _ruleDraft = [.. profile.Rules.Select(r => r with { Raw = r.Raw?.DeepClone() as JsonObject })];
            // База черновика: правила ядра на момент загрузки (смена профиля/отбрасывание — своя база).
            _ruleBaseline = new RuleDraftBaseline(profile.Id, profile.Rules);
        }
        else
        {
            _ruleDraft = [];
            _ruleBaseline = null;
        }
        SelectedRuleIndex = _ruleDraft.Count > 0 ? 0 : -1;
        RefreshRuleTexts();
        RevalidateRules();
        RebuildPreview();
        RefreshRuleForm();
    }

    private void LoadRuleEditorFromDraft(int index)
    {
        if (index >= 0 && index < _ruleDraft.Count && _ruleDraft[index] is { } rule)
        {
            SelectedService = rule.Service ?? "(нет)";
            DomainsText = string.Join(", ", rule.Domains);
            SelectedPath = rule.Path;
            ProcessText = rule.Process ?? string.Empty;
            GamePortText = rule.GamePort?.ToString() ?? string.Empty;
            ServerText = rule.Server ?? string.Empty;
        }
        else
        {
            SelectedService = "(нет)";
            DomainsText = string.Empty;
            SelectedPath = "vpn";
            ProcessText = string.Empty;
            GamePortText = string.Empty;
            ServerText = string.Empty;
        }
        UpdateRuleCommand.RaiseCanExecuteChanged();
        RemoveRuleCommand.RaiseCanExecuteChanged();
        RefreshRuleForm();
    }

    private RoutingRule BuildRuleFromEditor() =>
        RuleForm.BuildRule(SelectedService, DomainsText, SelectedPath, ProcessText, GamePortText, ServerText);

    /// <summary>
    /// Пересчёт формы правила: применимые поля, объяснение пути, ошибки полей из валидатора,
    /// режим «только чтение» и резюме перед сохранением.
    /// </summary>
    private void RefreshRuleForm()
    {
        var form = RuleForm;
        var rule = BuildRuleFromEditor();
        var errors = form.FieldErrors(rule);
        _serviceError = errors.TryGetValue("service", out var serviceError) ? serviceError : string.Empty;
        _domainsError = errors.TryGetValue("domains", out var domainsError) ? domainsError : string.Empty;
        _pathError = errors.TryGetValue("path", out var pathError) ? pathError : string.Empty;
        _processError = errors.TryGetValue("process", out var processError) ? processError : string.Empty;
        _gamePortError = errors.TryGetValue("game_port", out var gamePortError) ? gamePortError : string.Empty;
        _serverError = errors.TryGetValue("server", out var serverError) ? serverError : string.Empty;
        _pathExplanation = RoutingPathChoices.Find(SelectedPath)?.Explanation ?? string.Empty;
        _isProcessApplicable = form.IsFieldApplicable(SelectedPath, "process");
        _isGamePortApplicable = form.IsFieldApplicable(SelectedPath, "game_port");
        _isServerApplicable = form.IsFieldApplicable(SelectedPath, "server");

        RoutingProfileEntry? saved = SelectedProfile is { } profile
            ? _profilesData.Profiles.GetValueOrDefault(profile.Id)
            : null;
        var reason = form.ReadOnlyReason(saved, rule);
        _ruleFormReadOnly = reason is not null;
        _ruleFormReadOnlyReason = reason ?? string.Empty;

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ServiceError)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DomainsError)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PathError)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProcessError)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(GamePortError)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ServerError)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PathExplanation)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsProcessApplicable)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsGamePortApplicable)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsServerApplicable)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRuleFormReadOnly)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RuleFormReadOnlyReason)));
        RefreshAdvancedHeader();
        // Отдельное предупреждение о влиянии сохранения активного профиля (не смешивается с резюме).
        _activeProfileImpactText = SelectedProfile is { } selected && _profilesData.Active == selected.Id && HasUnsavedChanges
            ? RoutingSaveImpact.ActiveProfileWarning(selected.Name, _profilesData.Active) ?? string.Empty
            : string.Empty;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActiveProfileImpactText)));
        // Новая правка черновика — подсказка о независимых действиях после записи устарела.
        if (HasUnsavedChanges && _postSaveHintText.Length > 0)
        {
            _postSaveHintText = string.Empty;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PostSaveHintText)));
        }
        RefreshSummary();
    }

    /// <summary>Резюме правила (только выбранные данные) и автоматика профиля — отдельно.</summary>
    private void RefreshSummary()
    {
        _summaryText = _ruleDraft.Count == 0
            ? "Правил нет: профиль сохранится пустым."
            : string.Join("\n", _ruleDraft.Select(r => RoutingRuleSummary.Summarize(r, _profilesData)));
        _automationSeparateText = RoutingRuleSummary.ProfileAutomation(_profilesSettings);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SummaryText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AutomationSeparateText)));
    }

    private void RevalidateRules()
    {
        var issues = new List<RoutingRuleIssue>();
        foreach (var rule in _ruleDraft)
            issues.AddRange(RoutingRuleValidator.ValidateRule(rule, _profilesData, _coreNodes, _reachabilityActive));
        if (SelectedProfile is { } profile && _profilesData.Profiles.TryGetValue(profile.Id, out var entry))
            issues.AddRange(RoutingRuleValidator.ValidateProfileConflicts(entry with { Rules = _ruleDraft }));
        RuleIssuesText = issues.Count == 0
            ? "Ошибок валидации нет."
            : string.Join("\n", issues.Select(i => (i.Severity == RoutingIssueSeverity.Error ? "Ошибка: " : "Предупреждение: ") + i.Text));
        WriteProfilesCommand.RaiseCanExecuteChanged();
    }

    private bool HasRuleErrors() =>
        _ruleDraft.Any(r => RoutingRuleValidator.ValidateRule(r, _profilesData, _coreNodes, _reachabilityActive)
            .Any(i => i.Severity == RoutingIssueSeverity.Error));

    private void RebuildPreview()
    {
        if (SelectedProfile is not { } profile || _profilesData.Profiles.Count == 0)
        {
            PreviewText = "Изменений нет: предпросмотр появится после правки.";
            return;
        }
        try
        {
            var patch = RoutingProfilesEditor.SetRulesPatch(profile.Id, _ruleDraft)(_profilesData);
            PreviewText = RoutingProfilesEditor.BuildPreview(_profilesData, patch);
        }
        catch (InvalidOperationException ex)
        {
            // Запись без потерь невозможна: предпросмотр блокируется с объяснением, черновик цел.
            PreviewText = "Запись заблокирована: " + ex.Message;
        }
    }

    private async Task RunWriteProfilesAsync()
    {
        // Цель переключения после «Сохранить» (SelectedProfile → Save): забирается и очищается здесь;
        // при раннем выходе выбор остаётся на старом профиле.
        var switchTarget = _profileSwitchTargetId;
        _profileSwitchTargetId = null;
        if (IsBusy)
            return;
        // Отложенный CRUD-патч (создать/переименовать/дублировать/удалить/переключить)
        // имеет приоритет над правкой правил.
        Func<RoutingProfilesData, JsonObject>? builder = _pendingPatchBuilder;
        string description = _pendingPatchDescription ?? "Изменение профилей";
        var rulesBuilder = false;
        if (builder is null)
        {
            if (SelectedProfile is not { } profile)
                return;
            if (HasRuleConflict)
            {
                // Конфликт не решён: запись правил заблокирована, черновик цел (P1-2).
                ActionErrorText = RuleConflictBlockedText(profile.Id);
                return;
            }
            builder = RoutingProfilesEditor.SetRulesPatch(profile.Id, _ruleDraft);
            description = $"Правила профиля {profile.Id}";
            rulesBuilder = true;
        }
        // Запись без потерь невозможна — блокируем с объяснением, а не шлём патч с молчаливой потерей полей.
        // Проверка важнее ошибок правил: профиль с неожиданным типом поля блокируется всегда.
        try
        {
            builder(_profilesData);
        }
        catch (InvalidOperationException ex)
        {
            ActionErrorText = "Запись заблокирована: " + ex.Message;
            return;
        }
        if (rulesBuilder && HasRuleErrors())
        {
            ProfilesStatusText = "Запись заблокирована: есть ошибки валидации правил (см. список ниже).";
            return;
        }
        RoutingWriteOutcome outcome;
        IsBusy = true;
        try
        {
            // Правила: запись с базой черновика — чужая правка профиля до чтения блокируется (P1-2).
            outcome = await _profiles.WriteAsync(builder, description, CancellationToken.None,
                rulesBuilder ? _ruleBaseline : null);
        }
        catch (InvalidOperationException ex)
        {
            outcome = RoutingWriteOutcome.Fail(ex.Message);
        }
        finally
        {
            IsBusy = false; // перечитывание списка не должно блокироваться собственным IsBusy
        }

        ApplyWriteOutcome(outcome);
        if (outcome.Success)
        {
            _pendingPatchBuilder = null;
            _pendingPatchDescription = null;
            ActionErrorText = string.Empty;
            // Новая база = записанное: следующая проверка конфликта сравнит с фактом записи.
            if (rulesBuilder && SelectedProfile is { } savedProfile)
                _ruleBaseline = new RuleDraftBaseline(savedProfile.Id, _ruleDraft);
            // После подтверждения: «Применить» и «Закрепить на главной» — независимые действия.
            _postSaveHintText = RoutingSaveImpact.PostSaveHint;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PostSaveHintText)));
        }
        else if (outcome.Conflict)
        {
            ApplyRuleConflict(outcome);
        }
        else
        {
            // Ошибка записи: черновик не стирается, ошибка — рядом с действием.
            ActionErrorText = "Сохранение не выполнено: " + outcome.Message;
        }
        await RefreshProfilesAsync();
        // После успешной записи — переключение на профиль, выбранный до сохранения.
        if (switchTarget is not null && outcome.Success)
        {
            var targetView = Profiles.FirstOrDefault(p => p.Id == switchTarget);
            if (targetView is not null)
                SelectedProfile = targetView;
            _postSaveSelectProfileId = null;
        }
        else if (_postSaveSelectProfileId is { } savedId && outcome.Success)
        {
            // Пакет C3 (п.4): созданный/продублированный профиль выбирается автоматически —
            // «Применить» доступна без перевыбора строки.
            var savedView = Profiles.FirstOrDefault(p => p.Id == savedId);
            if (savedView is not null)
                SelectedProfile = savedView;
            _postSaveSelectProfileId = null;
        }
        ApplyProfileCommand.RaiseCanExecuteChanged();
    }

    private async Task RunReapplyProfilesAsync()
    {
        if (IsBusy)
            return;
        var draftBaseline = _profiles.DraftBaseline; // снимок до повтора: после успеха черновик очищается
        RoutingWriteOutcome outcome;
        IsBusy = true;
        try
        {
            outcome = await _profiles.ReapplyDraftAsync(CancellationToken.None);
        }
        finally
        {
            IsBusy = false;
        }

        ApplyWriteOutcome(outcome);
        if (outcome.Success)
        {
            _pendingPatchBuilder = null;
            _pendingPatchDescription = null;
            ActionErrorText = string.Empty;
            // База обновляется только если черновик записывался с базой (правка правил), P1-2.
            if (draftBaseline is not null)
                _ruleBaseline = new RuleDraftBaseline(draftBaseline.ProfileId, _ruleDraft);
        }
        else if (outcome.Conflict)
        {
            // Повтор после STALE_REVISION: профиль изменился снаружи до повтора — не перетираем.
            ApplyRuleConflict(outcome);
        }
        else
        {
            ActionErrorText = "Повтор не выполнен: " + outcome.Message;
        }
        await RefreshProfilesAsync();
    }

    /// <summary>Короткое сообщение ошибки при заблокированной записи правил (конфликт не решён).</summary>
    private static string RuleConflictBlockedText(string profileId) =>
        $"Сохранение остановлено: профиль {profileId} изменён другим клиентом.";

    /// <summary>
    /// Исход конфликта (P1-2): черновик и отложенный патч не трогаем; различия — в RuleConflictText
    /// (что изменил другой клиент + чем отличается черновик от базы), признак HasRuleConflict
    /// переживает опросы до явного решения пользователя.
    /// </summary>
    private void ApplyRuleConflict(RoutingWriteOutcome outcome)
    {
        var profileId = SelectedProfile?.Id ?? _ruleBaseline?.ProfileId ?? string.Empty;
        ActionErrorText = RuleConflictBlockedText(profileId);
        var draftDiff = RoutingProfilesEditor.RuleDiffLines(
            _ruleBaseline?.Descriptions ?? [],
            [.. _ruleDraft.Select(r => r.Describe())]);
        RuleConflictText = outcome.Message
            + (draftDiff.Count == 0
                ? string.Empty
                : "\n" + string.Join("\n", draftDiff.Select(d => "Ваш черновик — " + d)));
        HasRuleConflict = true;
    }

    private void ApplyWriteOutcome(RoutingWriteOutcome outcome)
    {
        ProfilesStatusText = outcome.Message
            + (outcome.VerifyText is null ? string.Empty : "\n" + outcome.VerifyText);
        HasPendingRestart = outcome.Pending;
        if (outcome.Pending)
            PendingRestartText = "Изменения применятся после перезапуска сеанса/нового подключения; "
                + "активные соединения не прерываются. Кнопка «Перезапустить» — только по явному нажатию.";
    }

    private void RunCreateProfile()
    {
        // Форма создания: пользователь даёт название, идентификатор составляется и проверяется валидатором.
        var name = NewProfileName.Trim();
        // Ядро проверяет длину имени в БАЙТАХ UTF-8 (128): кириллица — 2 байта на символ.
        // Проверка по символам пропускала бы имена, которые ядро отклоняет как INVALID_PARAMS.
        if (name.Length == 0 || Encoding.UTF8.GetByteCount(name) > 128)
        {
            ActionErrorText = "Название профиля: непустая строка до 128 байтов UTF-8 "
                + "(латиница — 128 символов, кириллица — 64).";
            return;
        }
        var id = RoutingProfileIds.Generate(name, _profilesData.Profiles.Keys);
        if (!RoutingRuleValidator.IsValidProfileId(id))
        {
            ActionErrorText = $"Не удалось составить идентификатор из названия «{name}»: "
                + "латиница/цифры, первая буква — латинская/цифра, допустимы . _ -, длина ≤ 64.";
            return;
        }
        if (_profilesData.Profiles.ContainsKey(id))
        {
            ActionErrorText = $"Профиль с идентификатором «{id}» уже существует.";
            return;
        }
        // Пакет 4: повтор с тем же названием не плодит дубль — Generate иначе навесил бы
        // суффикс (moy-2), и у пользователя появился бы второй профиль с тем же именем.
        var sameName = _profilesData.Profiles.Values.FirstOrDefault(p =>
            string.Equals(p.Name.Trim(), name, StringComparison.OrdinalIgnoreCase));
        if (sameName is not null)
        {
            ActionErrorText = $"Профиль с названием «{name}» уже существует (id {sameName.Id}): "
                + "повторное создание не нужно — выберите существующий профиль или укажите другое название.";
            return;
        }
        ActionErrorText = string.Empty;
        // Быстрый путь: пустой профиль или копия текущего (правила копируются, id составляется из названия).
        if (CreateProfileAsCopy && SelectedProfile is { } source && _profilesData.Profiles.ContainsKey(source.Id))
        {
            ApplyProfileChange(RoutingProfilesEditor.DuplicateProfilePatch(source.Id, id),
                $"Профиль {source.Id} скопирован в {id}");
        }
        else
        {
            ApplyProfileChange(RoutingProfilesEditor.CreateProfilePatch(id, name), $"Создан профиль {id}");
        }
        // Пакет C3 (п.4): после успешного «Сохранить» новый профиль выбирается в списке автоматически.
        if (_pendingPatchBuilder is not null)
            _postSaveSelectProfileId = id;
        CreateProfileAsCopy = false;
        NewProfileName = string.Empty;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanCreateAsCopy)));
    }

    private void RunRenameProfile()
    {
        if (SelectedProfile is not { } profile)
            return;
        var newName = RenameNameText.Trim();
        if (newName.Length == 0 || Encoding.UTF8.GetByteCount(newName) > 128)
        {
            ActionErrorText = "Имя профиля: непустая строка до 128 байтов UTF-8 "
                + "(латиница — 128 символов, кириллица — 64).";
            return;
        }
        ActionErrorText = string.Empty;
        ApplyProfileChange(RoutingProfilesEditor.RenameProfilePatch(profile.Id, newName),
            $"Переименован профиль {profile.Id}");
        RenameNameText = string.Empty;
    }

    private void RunDuplicateProfile()
    {
        if (SelectedProfile is not { } profile)
            return;
        // Идентификатор копии можно не вводить: составляется из названия выбранного профиля.
        var newId = DuplicateIdText.Trim();
        if (newId.Length == 0)
            newId = RoutingProfileIds.Generate(profile.Name + " копия", _profilesData.Profiles.Keys);
        if (!RoutingRuleValidator.IsValidProfileId(newId))
        {
            ActionErrorText = "Недопустимый идентификатор для копии: латиница/цифры, ≤ 64 символов.";
            return;
        }
        if (_profilesData.Profiles.ContainsKey(newId))
        {
            ActionErrorText = $"Профиль с идентификатором «{newId}» уже существует.";
            return;
        }
        ActionErrorText = string.Empty;
        ApplyProfileChange(RoutingProfilesEditor.DuplicateProfilePatch(profile.Id, newId),
            $"Профиль {profile.Id} продублирован в {newId}");
        // Пакет C3 (п.4): копия выбирается в списке после успешного «Сохранить».
        if (_pendingPatchBuilder is not null)
            _postSaveSelectProfileId = newId;
        DuplicateIdText = string.Empty;
    }

    private void RunDeleteProfile()
    {
        if (SelectedProfile is not { } profile)
            return;
        string? replacement = null;
        if (_profilesData.Active == profile.Id)
        {
            // удаление активного: предложить замену из списка или "" (стандартная политика)
            replacement = DeleteReplacementText.Trim();
            if (replacement.Length > 0 && !_profilesData.Profiles.ContainsKey(replacement))
            {
                ProfilesStatusText = $"Замена «{replacement}» — неизвестный профиль: выберите другой id из списка "
                    + "или оставьте пустым (стандартная политика).";
                return;
            }
        }
        ApplyProfileChange(RoutingProfilesEditor.DeleteProfilePatch(profile.Id, replacement),
            $"Удалён профиль {profile.Id}");
        DeleteReplacementText = string.Empty;
        // Этап 3А: показать, в каких видах есть ссылки на удаляемый профиль (плитки покажут «Профиль недоступен»).
        var references = DashboardLayoutOps.FindLayoutsReferencing(_clientSettings.Dashboard, profile.Id);
        if (references.Count > 0)
        {
            ProfilesStatusText += "\nПрофиль есть в видах: "
                + string.Join(", ", references.Select(r => r.Name))
                + " — плитки покажут «Профиль маршрутизации недоступен» (замена или открепление)."
                + " Одноимённый профиль не подставляется автоматически.";
        }
    }

    /// <summary>
    /// «Применить»: сделать профиль активным (патч только routing_active).
    /// Применить можно сохранённый профиль: черновик сначала пишется в ядро «Сохранить».
    /// Ошибка применения черновик не стирает и не ставит «Активен» — список перечитывается.
    /// </summary>
    private async Task RunApplyProfileAsync()
    {
        if (IsBusy)
            return;
        if (SelectedProfile is not { } profile)
            return;
        if (!_profilesData.Profiles.ContainsKey(profile.Id))
        {
            ActionErrorText = $"Профиль «{profile.Name}» ещё не записан в ядро: сначала «Сохранить».";
            return;
        }
        if (HasUnsavedChanges)
        {
            ActionErrorText = "Есть несохранённые изменения профиля: сначала «Сохранить», затем «Применить».";
            return;
        }
        if (profile.IsActive)
        {
            // Пакет C3 (п.4): активный профиль не применяется повторно.
            ActionErrorText = $"Профиль «{profile.Name}» уже активен — применение не требуется.";
            return;
        }
        IsBusy = true;
        RoutingWriteOutcome outcome;
        try
        {
            outcome = await _profiles.WriteAsync(
                RoutingProfilesEditor.SwitchActivePatch(profile.Id),
                $"Активный профиль: {profile.Id}", CancellationToken.None);
        }
        finally
        {
            IsBusy = false; // перечитывание списка не должно блокироваться собственным IsBusy
        }

        ApplyWriteOutcome(outcome);
        await RefreshProfilesAsync(); // «Активен» — по ответу ядра, не по локальному желанию
        ActionErrorText = outcome.Success
            ? string.Empty
            : "Применение не выполнено: " + outcome.Message;
    }

    // --- пакет C3 (пп.1–2): профиль подключения и режим подключения (секция «Профили») ---

    /// <summary>
    /// Перечитать секцию «Профиль подключения»: список — profiles.list (свежие id/имя/активный/ревизия),
    /// режим — settings.get (mode; нет ключа — «не задан»). Поколение данных: устаревший вызов
    /// выходит без применения. Ошибка чтения — текст рядом с секцией, данные не меняются.
    /// </summary>
    private async Task RefreshConnectionProfilesAsync(bool ignoreBusy = false)
    {
        if (!_gateway.IsConnected || (IsBusy && !ignoreBusy))
            return;
        var myEpoch = ++_connectionProfilesEpoch;
        try
        {
            var list = await _gateway.InvokeAsync("profiles.list", null, CancellationToken.None);
            if (myEpoch != _connectionProfilesEpoch)
                return;
            var settings = await _gateway.InvokeAsync("settings.get", null, CancellationToken.None);
            if (myEpoch != _connectionProfilesEpoch)
                return;
            var data = ConnectionProfilesData.FromList(list);
            var mode = ConnectionProfilesData.ModeFromSettings(settings);
            ApplyConnectionProfilesData(data, mode);
            ConnectionProfilesErrorText = string.Empty;
        }
        catch (CoreCallException ex)
        {
            if (myEpoch != _connectionProfilesEpoch)
                return;
            ConnectionProfilesErrorText = "Не удалось прочитать профили подключения: " + ex.Error.Message;
        }
    }

    /// <summary>Применить прочитанные данные секции к UI (выбор сохраняется по id; mode — если не тронут).</summary>
    private void ApplyConnectionProfilesData(ConnectionProfilesData data, string? mode)
    {
        var previousId = SelectedConnectionProfile?.Id;
        ConnectionProfiles = [.. data.Profiles
            .Select(p => new ConnectionProfileView(p.Id, p.Name, p.Id == data.ActiveProfile))
            .OrderBy(p => p.Id)];
        SelectedConnectionProfile = ConnectionProfiles.FirstOrDefault(p => p.Id == previousId)
            ?? ConnectionProfiles.FirstOrDefault();

        ConnectionModeCurrentText = mode is null
            ? "Режим подключения: не задан."
            : $"Режим подключения: {mode} — {ConnectionModes.Label(mode)}.";
        // Выбор mode следует за ядром, пока пользователь не трогал комбобокс (иначе правка теряется).
        if (!_connectionModeTouched)
        {
            _selectedConnectionModeId = mode;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedConnectionModeId)));
        }
        SaveConnectionModeCommand.RaiseCanExecuteChanged();

        ConnectionProfilesPendingText = data.Pending && data.ActiveProfile.Length > 0
            ? $"Профиль «{data.ActiveProfile}» будет применён после остановки/перезапуска сеанса."
            : string.Empty;
        ConnectionProfilesStatusText =
            $"Активный профиль подключения: {(data.ActiveProfile.Length > 0 ? data.ActiveProfile : "не выбран")}; "
            + $"config_rev: {data.ConfigRev}.";
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ConnectionProfilesEmptyHint)));
    }

    private async Task RunCreateConnectionProfileAsync()
    {
        if (IsBusy)
            return;
        IsBusy = true;
        ConnectionProfilesOutcome outcome;
        try
        {
            outcome = await _connectionProfiles.CreateProfileAsync(NewConnectionProfileName, CancellationToken.None);
        }
        finally
        {
            IsBusy = false; // перечитывание списка не должно блокироваться собственным IsBusy
        }
        if (outcome.Success)
            NewConnectionProfileName = string.Empty;
        await RefreshConnectionProfilesAsync(ignoreBusy: true);
        // Ошибка ставится после перечитывания: перечитывание при успехе очищает текст ошибки.
        if (!outcome.Success)
            ConnectionProfilesErrorText = outcome.Message;
    }

    private async Task RunApplyConnectionProfileAsync()
    {
        if (IsBusy)
            return;
        if (SelectedConnectionProfile is not { } profile)
        {
            ConnectionProfilesErrorText = "Выберите профиль подключения в списке.";
            return;
        }
        if (profile.IsActive)
        {
            ConnectionProfilesErrorText = $"Профиль «{profile.Name}» уже активен — применение не требуется.";
            return;
        }
        IsBusy = true;
        ConnectionProfilesOutcome outcome;
        try
        {
            outcome = await _connectionProfiles.ApplyProfileAsync(profile.Id, CancellationToken.None);
        }
        finally
        {
            IsBusy = false; // перечитывание списка не должно блокироваться собственным IsBusy
        }
        await RefreshConnectionProfilesAsync(ignoreBusy: true);
        // Ошибка ставится после перечитывания: перечитывание при успехе очищает текст ошибки.
        if (!outcome.Success)
            ConnectionProfilesErrorText = outcome.Message;
    }

    private async Task RunSaveConnectionModeAsync()
    {
        if (IsBusy)
            return;
        if (!ConnectionModes.IsValid(SelectedConnectionModeId))
        {
            ConnectionProfilesErrorText = "Выберите режим подключения (blocked или all).";
            return;
        }
        IsBusy = true;
        ConnectionProfilesOutcome outcome;
        try
        {
            outcome = await _connectionProfiles.SaveModeAsync(SelectedConnectionModeId!, CancellationToken.None);
        }
        finally
        {
            IsBusy = false; // перечитывание списка не должно блокироваться собственным IsBusy
        }
        if (outcome.Success)
            _connectionModeTouched = false; // режим сохранён: следующий опрос снова следует за ядром
        await RefreshConnectionProfilesAsync(ignoreBusy: true);
        // Ошибка ставится после перечитывания: перечитывание при успехе очищает текст ошибки.
        if (!outcome.Success)
            ConnectionProfilesErrorText = outcome.Message;
    }

    /// <summary>«Отбросить»: черновик и отложенный патч заменяются данными ядра.</summary>
    private void RunDiscardDraft()
    {
        _pendingPatchBuilder = null;
        _pendingPatchDescription = null;
        _postSaveSelectProfileId = null;
        LoadRuleDraft(SelectedProfile?.Id);
        ClearRuleConflict();
        ActionErrorText = string.Empty;
        _parallelChangeText = string.Empty;
        _postSaveHintText = string.Empty;
        ProfilesStatusText = "Черновик отброшен: показаны данные ядра.";
    }

    /// <summary>Снять состояние конфликта черновика (решение принято, профиль сменился или удалён).</summary>
    private void ClearRuleConflict()
    {
        if (!HasRuleConflict && _ruleConflictText.Length == 0)
            return;
        _ruleConflictText = string.Empty;
        HasRuleConflict = false;
    }

    /// <summary>
    /// «Загрузить версию ядра» (P1-2): черновик A заменяется свежими правилами ядра,
    /// конфликт снят, база = свежие правила (LoadRuleDraft переставляет её).
    /// </summary>
    private void RunResolveConflictReload()
    {
        if (!HasRuleConflict)
            return;
        ClearRuleConflict();
        LoadRuleDraft(SelectedProfile?.Id);
        ActionErrorText = string.Empty;
        ProfilesStatusText = "Загружена версия ядра: черновик заменён правилами профиля из ядра.";
    }

    /// <summary>
    /// «Оставить мой черновик» (P1-2): черновик пользователя сохраняется целиком,
    /// база принимается равной свежим правилам ядра; следующая запись перезапишет ядро
    /// (осознанный выбор пользователя).
    /// </summary>
    private void RunResolveConflictKeepMine()
    {
        if (!HasRuleConflict)
            return;
        if (SelectedProfile is { } profile && _profilesData.Profiles.TryGetValue(profile.Id, out var entry))
            _ruleBaseline = new RuleDraftBaseline(profile.Id, entry.Rules);
        ClearRuleConflict();
        ActionErrorText = string.Empty;
        ProfilesStatusText = "Черновик сохранён: следующая запись перезапишет изменения другого клиента.";
        RevalidateRules();
        RebuildPreview();
        RefreshRuleForm();
    }

    /// <summary>
    /// Уход с экрана «Профили» при несохранённых изменениях: сохранить / отбросить / остаться.
    /// true — уход разрешён.
    /// </summary>
    private bool ConfirmLeaveProfileDraft()
    {
        if (ConfirmDraftLeaveOverride is { } overrideConfirm)
            return overrideConfirm();
        var answer = MessageBox.Show(
            "Есть несохранённые изменения профиля.\n«Да» — сохранить и продолжить, «Нет» — отбросить, «Отмена» — остаться.",
            "Bypass Tray — несохранённые изменения", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        switch (answer)
        {
            case MessageBoxResult.Cancel:
                return false;
            case MessageBoxResult.Yes:
                FireAndForget(RunWriteProfilesAsync);
                return true;
            default:
                RunDiscardDraft();
                return true;
        }
    }

    /// <summary>
    /// Смена профиля при несохранённых изменениях: сохранить/отбросить/остаться.
    /// false — выбор остаётся на старом профиле (список возвращается через PropertyChanged).
    /// </summary>
    private bool ConfirmProfileSwitch(string? targetId)
    {
        var choice = ProfileSwitchConfirmOverride is { } overrideConfirm
            ? overrideConfirm()
            : AskProfileSwitch();
        switch (choice)
        {
            case ProfileSwitchChoice.Cancel:
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedProfile)));
                return false;
            case ProfileSwitchChoice.Discard:
                RunDiscardDraft();
                return true;
            default:
                // Сохранить: сеттер синхронный, запись асинхронная — цель запоминается,
                // переключение произойдёт в RunWriteProfilesAsync после успешной записи.
                _profileSwitchTargetId = targetId;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedProfile)));
                FireAndForget(RunWriteProfilesAsync);
                return false;
        }
    }

    private ProfileSwitchChoice AskProfileSwitch()
    {
        var answer = MessageBox.Show(
            "Есть несохранённые изменения профиля.\n«Да» — сохранить и переключиться, «Нет» — отбросить, «Отмена» — остаться.",
            "Bypass Tray — несохранённые изменения", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        return answer switch
        {
            MessageBoxResult.Yes => ProfileSwitchChoice.Save,
            MessageBoxResult.No => ProfileSwitchChoice.Discard,
            _ => ProfileSwitchChoice.Cancel,
        };
    }

    private void ApplyProfileChange(Func<RoutingProfilesData, JsonObject> buildPatch, string description)
    {
        try
        {
            var patch = buildPatch(_profilesData);
            PreviewText = RoutingProfilesEditor.BuildPreview(_profilesData, patch);
            ProfilesStatusText = $"Черновик: {description}. Нажмите «Записать изменения», чтобы сохранить в настройки.";
            _pendingPatchDescription = description;
            _pendingPatchBuilder = buildPatch;
        }
        catch (InvalidOperationException ex)
        {
            ProfilesStatusText = ex.Message;
        }
    }

    private string? _pendingPatchDescription;
    private Func<RoutingProfilesData, JsonObject>? _pendingPatchBuilder;
    private string? _profileSwitchTargetId; // профиль, на который переключатся после успешной записи
    // Пакет C3 (п.4): профиль, выбираемый в списке после успешной записи (создание/копия) —
    // «Применить» доступна без перевыбора строки.
    private string? _postSaveSelectProfileId;

    private void RunAddRule()
    {
        if (SelectedProfile is null)
            return;
        _ruleDraft.Add(BuildRuleFromEditor());
        SelectedRuleIndex = _ruleDraft.Count - 1;
        RefreshRuleTexts();
        RevalidateRules();
        RebuildPreview();
        RefreshRuleForm();
    }

    private void RunUpdateRule()
    {
        if (SelectedProfile is null || SelectedRuleIndex < 0 || SelectedRuleIndex >= _ruleDraft.Count)
            return;
        // Исходный JSON правила переносится на отредактированное значение: неизвестные поля сохраняются.
        var previous = _ruleDraft[SelectedRuleIndex];
        _ruleDraft[SelectedRuleIndex] = BuildRuleFromEditor() with { Raw = previous.Raw, Lossless = previous.Lossless };
        RefreshRuleTexts();
        RevalidateRules();
        RebuildPreview();
        RefreshRuleForm();
    }

    private void RunDuplicateRule()
    {
        if (SelectedProfile is null || SelectedRuleIndex < 0 || SelectedRuleIndex >= _ruleDraft.Count)
            return;
        // Копия вставляется сразу за выбранным правилом; конфликт дубликата покажет валидатор.
        _ruleDraft.Insert(SelectedRuleIndex + 1, _ruleDraft[SelectedRuleIndex]);
        SelectedRuleIndex = SelectedRuleIndex + 1;
        RefreshRuleTexts();
        RevalidateRules();
        RebuildPreview();
        RefreshRuleForm();
    }

    private void RunRemoveRuleAt(int index)
    {
        SelectedRuleIndex = index;
        RunRemoveRule();
    }

    private void RunRemoveRule()
    {
        if (SelectedProfile is null || SelectedRuleIndex < 0 || SelectedRuleIndex >= _ruleDraft.Count)
            return;
        _ruleDraft.RemoveAt(SelectedRuleIndex);
        SelectedRuleIndex = _ruleDraft.Count > 0 ? Math.Min(SelectedRuleIndex, _ruleDraft.Count - 1) : -1;
        RefreshRuleTexts();
        if (SelectedRuleIndex >= 0)
            LoadRuleEditorFromDraft(SelectedRuleIndex);
        RevalidateRules();
        RebuildPreview();
        RefreshRuleForm();
    }

    /// <summary>Разбор автоматики из settings.get: отсутствующие ключи сохраняют текущие значения.</summary>
    private static AutoSaved ParseSavedAuto(JsonObject savedAuto, AutoSaved current) => new(
        JsonNodeHelpers.GetString(savedAuto["preset"]) ?? current.Preset,
        JsonNodeHelpers.GetString(savedAuto["default_path"]) ?? current.DefaultPath,
        JsonNodeHelpers.GetString(savedAuto["budget"]) ?? current.Budget,
        JsonNodeHelpers.GetString(savedAuto["capture"]) ?? current.Capture,
        savedAuto["pool"]?["max_ready"] is JsonValue mv && mv.TryGetValue(out int mr) ? mr.ToString() : current.MaxReady);

    /// <summary>Присвоить поля автоматики из снимка без пометки «правка пользователя».</summary>
    private void ApplyAutoSnapshot(AutoSaved saved)
    {
        _autoLoading = true;
        try
        {
            AutoPreset = saved.Preset;
            AutoDefaultPath = saved.DefaultPath;
            AutoBudget = saved.Budget;
            AutoCapture = saved.Capture;
            AutoMaxReadyText = saved.MaxReady;
        }
        finally
        {
            _autoLoading = false;
        }
    }

    private void SetAutoEdited(bool edited)
    {
        if (_autoEdited == edited)
            return;
        _autoEdited = edited;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasAutoEdits)));
        DiscardAutoEditsCommand.RaiseCanExecuteChanged();
    }

    private void RunDiscardAutoEdits()
    {
        ApplyAutoSnapshot(_autoBaseline);
        SetAutoEdited(false);
        AutoConflictText = string.Empty;
    }

    private async Task RunSaveAutomationAsync()
    {
        if (IsBusy)
            return;
        IsBusy = true;
        try
        {
            int? maxReady = int.TryParse(AutoMaxReadyText.Trim(), out var mr) ? mr : null;
            var poolAllow = string.IsNullOrWhiteSpace(AutoPoolAllowText)
                ? null
                : AutoPoolAllowText.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var outcome = await _automation.PatchAsync(
                AutoPreset, AutoDefaultPath, AutoBudget, maxReady, poolAllow, AutoCapture, null, false,
                CancellationToken.None);
            ProfilesStatusText = outcome.Message;
            if (outcome.Success)
            {
                // P1-3: база — отправленные значения; правки поглощены; конфликт снят.
                // Перечитываем, несмотря на IsBusy: после сохранения поля равны сохранённому ядром.
                _autoBaseline = new AutoSaved(AutoPreset, AutoDefaultPath, AutoBudget, AutoCapture, AutoMaxReadyText);
                SetAutoEdited(false);
                AutoConflictText = string.Empty;
                await RefreshProfilesAsync(ignoreBusy: true);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunRespondAsync(string action)
    {
        if (IsBusy)
            return;
        IsBusy = true;
        try
        {
            var outcome = await _actionRequired.RespondAsync(action, null, null, CancellationToken.None);
            ProfilesStatusText = outcome.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunRespondChangeProfileAsync()
    {
        if (IsBusy)
            return;
        var profileId = SelectedProfile?.Id;
        if (profileId is null)
        {
            ProfilesStatusText = "Для «Сменить профиль» выберите профиль в списке (патч routing_active).";
            return;
        }
        IsBusy = true;
        try
        {
            var patch = new JsonObject { ["routing_active"] = profileId };
            var outcome = await _actionRequired.RespondAsync(
                "change_profile", patch, _profilesData.ConfigRev, CancellationToken.None);
            ProfilesStatusText = outcome.Message;
            await RefreshProfilesAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunImportCatalogAsync(string filePath)
    {
        if (IsBusy || string.IsNullOrWhiteSpace(filePath))
            return;
        IsBusy = true;
        try
        {
            var outcome = await _catalog.ImportAsync(filePath, _profilesData.ConfigRev, CancellationToken.None);
            ProfilesStatusText = outcome.Message;
            await RefreshProfilesAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunRollbackCatalogAsync()
    {
        if (IsBusy)
            return;
        IsBusy = true;
        try
        {
            var outcome = await _catalog.RollbackAsync(CancellationToken.None);
            ProfilesStatusText = outcome.Message;
            await RefreshProfilesAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunExplainDecisionAsync()
    {
        if (IsBusy)
            return;
        var host = ExplainHostText.Trim();
        if (host.Length == 0 || !int.TryParse(ExplainPortText.Trim(), out var port) || port is < 1 or > 65535)
        {
            ExplainText = "Для проверки решения нужны host и порт (1..65535), transport tcp/udp.";
            return;
        }
        IsBusy = true;
        try
        {
            var parameters = new JsonObject
            {
                ["host"] = host,
                ["port"] = port,
                ["transport"] = ExplainTransport,
            };
            var result = await _gateway.InvokeAsync("reachability.explain", parameters, CancellationToken.None);
            var route = JsonNodeHelpers.GetString(result?["route"]);
            var reason = JsonNodeHelpers.GetString(result?["reason"]);
            var confidence = JsonNodeHelpers.GetString(result?["confidence"]);
            if (!string.IsNullOrEmpty(route))
            {
                ExplainText = $"reachability.explain: путь «{route}», причина: {reason ?? "нет данных"}, "
                    + $"достоверность: {confidence ?? "нет данных"}. Это решение ядра для цели.";
            }
            else
            {
                // explain не покрыл цель — честно показать итоговое решение ядра
                var routing = await _gateway.InvokeAsync("routing.state", null, CancellationToken.None);
                ExplainText = "reachability.explain не покрыл цель (unknown). Итоговое решение ядра: "
                    + RoutingProfilesEditorFormat.Effective(routing) + " "
                    + RoutingProfilesEditorFormat.ProfileRoutes(routing);
            }
        }
        catch (CoreCallException ex)
        {
            ExplainText = "Ошибка проверки решения: " + ex.Error.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunRestartPendingAsync()
    {
        if (IsBusy)
            return;
        var answer = MessageBox.Show(
            "Перезапустить сеанс, чтобы применить изменения профиля?\n"
            + "Активные соединения не прерываются до момента перезапуска; изменения профиля "
            + "применятся новым поколением сеанса.",
            "Bypass Tray — перезапуск", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;
        IsBusy = true;
        try
        {
            var result = await _session.RestartAsync(CancellationToken.None);
            ProfilesStatusText = result.Message;
            HasStaleDraft = result.Outcome == SessionCommandOutcome.StaleRevision;
            await RefreshProfilesAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ================= Этап 6: экран «Модули», tg-ws-proxy, zapret2, матрица =================

    public IReadOnlyList<ModuleCard> ModuleCards
    {
        get => _moduleCards;
        private set => SetField(ref _moduleCards, value);
    }

    public ModuleCard? SelectedModule
    {
        get => _selectedModule;
        set
        {
            if (SetField(ref _selectedModule, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasSelectedModule)));
                RunModuleCheckCommand.RaiseCanExecuteChanged();
                EnableModuleCommand.RaiseCanExecuteChanged();
                DisableModuleCommand.RaiseCanExecuteChanged();
                ModuleStartCommand.RaiseCanExecuteChanged();
                ModuleStopCommand.RaiseCanExecuteChanged();
                ModuleRestartCommand.RaiseCanExecuteChanged();
                SelectModuleProfileCommand.RaiseCanExecuteChanged();
                UpdateModuleSettingsCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>Выбран ли модуль (видимость панели настроек).</summary>
    public bool HasSelectedModule => SelectedModule is not null;

    public IReadOnlyList<ModuleCheckStep> ModuleCheckSteps
    {
        get => _moduleCheckSteps;
        private set
        {
            if (SetField(ref _moduleCheckSteps, value))
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasModuleCheckSteps)));
        }
    }

    /// <summary>Есть ли шаги проверки модуля (иначе список шагов на экране скрыт).</summary>
    public bool HasModuleCheckSteps => ModuleCheckSteps.Count > 0;

    public bool ModuleCheckRunning
    {
        get => _moduleCheckRunning;
        private set
        {
            if (SetField(ref _moduleCheckRunning, value))
            {
                CancelModuleCheckCommand.RaiseCanExecuteChanged();
                RunModuleCheckCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ModuleStatusText
    {
        get => _moduleStatusText;
        private set => SetField(ref _moduleStatusText, value);
    }

    public string ModuleCheckSummary
    {
        get => _moduleCheckSummary;
        private set => SetField(ref _moduleCheckSummary, value);
    }

    /// <summary>Пустое состояние: модули не установлены.</summary>
    public bool ModulesEmpty
    {
        get => _modulesEmpty;
        private set => SetField(ref _modulesEmpty, value);
    }

    public string ModuleProfileText { get; set; } = string.Empty;
    public string ModuleSettingsHostText { get; set; } = "127.0.0.1";
    public string ModuleSettingsPortText { get; set; } = string.Empty;
    public string ModuleSettingsPolicyText { get; set; } = "off";

    public IReadOnlyList<string> TgwsCandidates
    {
        get => _tgwsCandidates;
        private set => SetField(ref _tgwsCandidates, value);
    }

    public TgwsCard? Tgws
    {
        get => _tgws;
        private set
        {
            if (SetField(ref _tgws, value))
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasTgws)));
        }
    }

    /// <summary>Есть ли кандидат tg-ws-proxy (видимость карточки).</summary>
    public bool HasTgws => Tgws is not null;

    /// <summary>Отображение tg:// ссылки: показывается один раз; в журнал/настройки/ошибки не попадает.</summary>
    public string TgwsLinkText
    {
        get => _tgwsLinkText;
        private set => SetField(ref _tgwsLinkText, value);
    }

    /// <summary>Галочка «Telegram ответил»: без неё статус — «Telegram не проверен».</summary>
    public bool TgwsUserConfirmed
    {
        get => _tgwsVerification == TgwsVerification.UserConfirmed;
        set
        {
            _tgwsVerification = value ? TgwsVerification.UserConfirmed : TgwsVerification.NotChecked;
            if (Tgws is not null)
                Tgws = Tgws with { Verification = _tgwsVerification };
            TgwsStatusText = Tgws?.TelegramStatus ?? string.Empty;
        }
    }

    public string TgwsStatusText
    {
        get => _tgwsStatusText;
        private set => SetField(ref _tgwsStatusText, value);
    }

    public ZapretSectionState? Zapret
    {
        get => _zapret;
        private set
        {
            if (SetField(ref _zapret, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasZapret)));
                ZapretCompareCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>Есть ли секция zapret2 (видимость).</summary>
    public bool HasZapret => Zapret is not null;

    public string ZapretText
    {
        get => _zapretText;
        private set => SetField(ref _zapretText, value);
    }

    public string ZapretCompareText
    {
        get => _zapretCompareText;
        private set => SetField(ref _zapretCompareText, value);
    }

    public IReadOnlyList<MatrixRow> MatrixRows
    {
        get => _matrixRows;
        private set => SetField(ref _matrixRows, value);
    }

    public MatrixRow? SelectedMatrixRow
    {
        get => _selectedMatrixRow;
        set
        {
            if (SetField(ref _selectedMatrixRow, value))
                MatrixProbeCommand.RaiseCanExecuteChanged();
        }
    }

    public string MatrixText
    {
        get => _matrixText;
        private set => SetField(ref _matrixText, value);
    }

    /// <summary>Контрольная цель для проб матрицы (host из quality_test_targets или введённая).</summary>
    public string MatrixTargetText { get; set; } = string.Empty;

    public string NetworkDiffText
    {
        get => _networkDiffText;
        private set => SetField(ref _networkDiffText, value);
    }

    public string GameProbeText
    {
        get => _gameProbeText;
        private set => SetField(ref _gameProbeText, value);
    }

    private async Task RefreshModulesAsync()
    {
        if (!_gateway.IsConnected || IsBusy)
            return;
        try
        {
            var list = await _gateway.InvokeAsync("modules.list", null, CancellationToken.None);
            _modulesEmpty = ModuleCardModel.IsEmpty(list);
            var runtime = await _gateway.InvokeAsync("modules.runtime.status", null, CancellationToken.None);

            // Настройки по каждому модулю: FEATURE_UNAVAILABLE — у сервисов без адаптера;
            // карточка честно показывает «нет данных».
            var settingsByModule = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
            foreach (var module in (list?["modules"] as JsonArray)?.OfType<JsonObject>() ?? [])
            {
                var id = JsonNodeHelpers.GetString(module["id"]);
                if (id is null)
                    continue;
                try
                {
                    settingsByModule[id] = await _gateway.InvokeAsync("modules.settings.get",
                        new JsonObject { ["module_id"] = id }, CancellationToken.None);
                }
                catch (CoreCallException)
                {
                    settingsByModule[id] = null;
                }
            }

            ModuleCards = ModuleCardModel.Build(list, runtime, settingsByModule, DateTimeOffset.Now);
            if (SelectedModule is not null && ModuleCards.All(c => c.Id != SelectedModule.Id))
                SelectedModule = null;

            // Факт «процесс» для карточек сервисных модулей (этап 5): observed из modules.runtime.status.
            _moduleRuntimeAvailable = true;
            var observedById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in (runtime?["modules"] as JsonArray)?.OfType<JsonObject>() ?? [])
            {
                var id = JsonNodeHelpers.GetString(item["module_id"]);
                var observed = JsonNodeHelpers.GetString(item["observed"]);
                if (id is not null && observed is not null)
                    observedById[id] = observed;
            }
            _moduleObservedById = observedById;
            RebuildComponentCards();

            var candidates = TgwsModel.FindCandidates(list);
            TgwsCandidates = [.. candidates.Select(c => JsonNodeHelpers.GetString(c["id"]) ?? "?")];
            await RefreshTgwsCardAsync(candidates.Count > 0 ? candidates[0] : null, runtime);
            await RefreshZapretAsync();

            ModuleStatusText = _modulesEmpty
                ? "Модули не установлены: проверьте комплект/модули (modules.list пуст). Нажмите «Обновить»."
                : $"Модулей: {ModuleCards.Count}; обновлено: {DateTimeOffset.Now:HH:mm:ss}.";
        }
        catch (CoreCallException ex)
        {
            ModuleStatusText = "Ошибка чтения модулей: " + ex.Error.Message;
        }
    }

    /// <summary>
    /// Пакет 6: плитка «Модули» на главной — реальные данные из существующего IPC
    /// (modules.list + modules.runtime.status), без новых циклов опроса: вызов внутри
    /// существующего цикла RefreshDataAsync, не чаще раза в 30 с; при отсутствии данных —
    /// конкретная причина (ядро не подключено / modules.list пуст / ошибка вызова).
    /// </summary>
    internal async Task RefreshModulesTileAsync()
    {
        if (!_gateway.IsConnected)
        {
            _dashboardModulesLines = [];
            _dashboardModulesReason = null;
            _dashboardModulesFetched = false;
            _dashboardModulesFetchedAt = null;
            UpdateDashboardSummaries();
            return;
        }
        if (ModuleCards.Count > 0)
            return; // экран «Модули» уже дал полные карточки — плитка берёт их
        if (_dashboardModulesFetched
            && _dashboardModulesFetchedAt is { } fetchedAt
            && DateTimeOffset.UtcNow - fetchedAt < TimeSpan.FromSeconds(30))
            return; // существующая частота опроса: не чаще раза в 30 с

        try
        {
            var list = await _gateway.InvokeAsync("modules.list", null, CancellationToken.None);
            JsonNode? runtime = null;
            try
            {
                runtime = await _gateway.InvokeAsync("modules.runtime.status", null, CancellationToken.None);
            }
            catch (CoreCallException)
            {
                runtime = null; // рантайм недоступен — «процесс: нет данных», не сбой плитки
            }

            var modules = (list?["modules"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            var observed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in (runtime?["modules"] as JsonArray)?.OfType<JsonObject>() ?? [])
            {
                var id = JsonNodeHelpers.GetString(item["module_id"]);
                var value = JsonNodeHelpers.GetString(item["observed"]);
                if (id is not null && value is not null)
                    observed[id] = value;
            }

            _dashboardModulesFetched = true;
            _dashboardModulesFetchedAt = DateTimeOffset.UtcNow;
            if (modules.Count == 0)
            {
                _dashboardModulesLines = [];
                _dashboardModulesReason = "модули не установлены (modules.list пуст)";
            }
            else
            {
                _dashboardModulesReason = null;
                _dashboardModulesLines = [.. modules.Select(m => BuildModuleTileLine(m, observed))];
            }
        }
        catch (CoreCallException ex)
        {
            _dashboardModulesFetched = true;
            _dashboardModulesFetchedAt = DateTimeOffset.UtcNow;
            _dashboardModulesLines = [];
            _dashboardModulesReason = "ядро не отдаёт список модулей: " + ex.Error.Message;
        }
        UpdateDashboardSummaries();
    }

    private static string BuildModuleTileLine(JsonObject module, IReadOnlyDictionary<string, string> observed)
    {
        var id = JsonNodeHelpers.GetString(module["id"]) ?? "?";
        var version = JsonNodeHelpers.GetString(module["version"]);
        var kind = JsonNodeHelpers.GetString(module["kind"]);
        var status = JsonNodeHelpers.GetString(module["status"]);
        var enabled = module["enabled"] is JsonValue ev && ev.TryGetValue(out bool enabledValue) && enabledValue;
        observed.TryGetValue(id, out var processStatus);
        var statusText = status switch
        {
            "ready" => "готов",
            "disabled" => "отключён",
            "incompatible" => "несовместим",
            "absent" => "нет в реестре",
            null => "нет данных",
            _ => status,
        };
        var parts = new List<string> { statusText };
        if (!enabled)
            parts.Add("выключен настройкой");
        parts.Add(processStatus is null
            ? "процесс: нет данных"
            : processStatus == "running" ? "процесс: запущен" : "процесс: " + processStatus);
        return $"{id}{(version is null ? string.Empty : " " + version)}"
            + $"{(kind is null ? string.Empty : " (" + kind + ")")}: {string.Join("; ", parts)}";
    }

    private async Task RefreshTgwsCardAsync(JsonObject? candidate, JsonNode? runtime)
    {
        if (candidate is null)
        {
            Tgws = null;
            _tgwsVerification = TgwsVerification.NotChecked;
            _tgwsLink.Reset();
            TgwsLinkText = string.Empty;
            TgwsStatusText = string.Empty;
            return;
        }

        var id = JsonNodeHelpers.GetString(candidate["id"]) ?? "?";
        JsonNode? settings = null;
        try
        {
            settings = await _gateway.InvokeAsync("modules.settings.get",
                new JsonObject { ["module_id"] = id }, CancellationToken.None);
        }
        catch (CoreCallException)
        {
            // Настройки недоступны — карточка покажет значения по умолчанию ядра.
        }

        var host = JsonNodeHelpers.GetString(settings?["settings"]?["host"]) ?? "127.0.0.1";
        var port = JsonNodeHelpers.GetString(settings?["settings"]?["port"]) ?? "?";
        var policy = JsonNodeHelpers.GetString(settings?["settings"]?["launch_policy"]) ?? "off";

        string observed = "нет данных";
        string readiness = "нет данных";
        foreach (var item in (runtime?["modules"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            if (string.Equals(JsonNodeHelpers.GetString(item["module_id"]), id, StringComparison.OrdinalIgnoreCase))
            {
                observed = JsonNodeHelpers.GetString(item["observed"]) ?? observed;
                readiness = JsonNodeHelpers.GetString(item["readiness"]) ?? readiness;
            }
        }

        var portOpen = false;
        if (int.TryParse(port, out var portNumber))
        {
            try
            {
                using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                using var client = new System.Net.Sockets.TcpClient();
                await client.ConnectAsync(host, portNumber, connectCts.Token);
                portOpen = true;
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or OperationCanceledException or ArgumentException)
            {
                portOpen = false;
            }
        }

        Tgws = new TgwsCard(
            id, host, port, policy, portOpen,
            "адаптер: tg-ws-proxy (регистрируется ядром; профиль не поддерживается — локальный сервис)",
            $"runtime: {observed}; готовность: {readiness}",
            _tgwsVerification);
        TgwsStatusText = Tgws.TelegramStatus;
    }

    private async Task RefreshZapretAsync()
    {
        JsonNode? getModule = null;
        try
        {
            getModule = await _gateway.InvokeAsync("modules.get",
                new JsonObject { ["module_id"] = ZapretModel.PackageId }, CancellationToken.None);
        }
        catch (CoreCallException)
        {
            getModule = null; // модуль не установлен — секция неактивна с причиной
        }

        JsonNode? runtime = null;
        JsonNode? settings = null;
        JsonNode? profiles = null;
        if (getModule is not null)
        {
            try { runtime = await _gateway.InvokeAsync("modules.runtime.status", null, CancellationToken.None); }
            catch (CoreCallException) { }
            try
            {
                settings = await _gateway.InvokeAsync("modules.settings.get",
                    new JsonObject { ["module_id"] = ZapretModel.PackageId }, CancellationToken.None);
            }
            catch (CoreCallException) { }
            try
            {
                profiles = await _gateway.InvokeAsync("modules.profiles.list",
                    new JsonObject { ["module_id"] = ZapretModel.PackageId }, CancellationToken.None);
            }
            catch (CoreCallException) { }
        }

        Zapret = ZapretModel.Build(getModule, runtime, settings, profiles);
        ZapretText = Zapret.Display + "\n" + ZapretModel.PackageVersusPathNote(Zapret);
    }

    private async Task RunModuleCheckAsync()
    {
        if (SelectedModule is not { } module || ModuleCheckRunning)
            return;
        ModuleCheckRunning = true;
        ModuleCheckSteps = [];
        ModuleCheckSummary = string.Empty;
        _moduleCheckCts = new CancellationTokenSource();
        try
        {
            var options = new ModuleCheckOptions(
                ProfileId: string.IsNullOrWhiteSpace(ModuleProfileText) ? null : ModuleProfileText.Trim(),
                KitDir: null, // updater.modules.apply — только с явным kit_dir (действие пользователя), в цикле проверки не выполняется
                ConfirmEnable: async (id, _) => MessageBox.Show(
                    $"Модуль {id} не разрешён. Включить его (modules.enable)?",
                    "Bypass Tray — проверка модуля", MessageBoxButton.YesNo, MessageBoxImage.Question)
                    == MessageBoxResult.Yes,
                AppProbe: (id, ct) => ModuleAppProbe.ProbeAsync(_gateway, id, ct));
            var progress = new Progress<ModuleCheckStep>(_ => ModuleCheckSteps = [.. _moduleCheck.Steps]);
            var outcome = await _moduleCheck.RunAsync(module.Id, options, progress, _moduleCheckCts.Token);
            ModuleCheckSummary = outcome.Message;
            await RefreshModulesAsync();
        }
        catch (OperationCanceledException)
        {
            ModuleCheckSummary = "Цикл отменён пользователем.";
        }
        catch (CoreCallException ex)
        {
            ModuleCheckSummary = "Ошибка: " + ModuleErrorFormatter.Describe(module.Id, ex.Error);
        }
        finally
        {
            ModuleCheckRunning = false;
            _moduleCheckCts = null;
        }
    }

    private async Task RunEnableModuleAsync()
    {
        if (SelectedModule is not { } module)
            return;
        // Зависимости из modules.plan — показать до включения.
        string dependencies = string.Empty;
        try
        {
            var plan = await _gateway.InvokeAsync("modules.plan",
                new JsonObject { ["module_id"] = module.Id }, CancellationToken.None);
            var entry = (plan?["plan"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
            if (entry is not null)
                dependencies = $"зависимости: {string.Join(", ", (entry["requires"] as JsonArray)?.OfType<JsonValue>()
                    .Select(r => r.GetValue<string>()) ?? [])}; конфликты: {string.Join(", ", (entry["conflicts"] as JsonArray)?.OfType<JsonValue>()
                        .Select(c => c.GetValue<string>()) ?? [])}";
        }
        catch (CoreCallException ex)
        {
            dependencies = "план недоступен: " + ex.Error.Message;
        }

        var answer = MessageBox.Show(
            $"Включить модуль {module.Id}? (modules.enable)\n{dependencies}",
            "Bypass Tray — включение модуля", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;
        await RunModuleMutationAsync("modules.enable", module.Id);
    }

    private async Task RunDisableModuleAsync()
    {
        if (SelectedModule is not { } module)
            return;
        // Зависимые сеансы/модули: активный сеанс с этим движком + конфликты из плана.
        var sessionState = _gateway.CurrentSnapshot.SessionState;
        var note = sessionState is "running" or "degraded"
            ? $"Внимание: сеанс активен ({sessionState}). Ядро откажет с BUSY, пока движок сеанса не остановлен."
            : "Активного сеанса нет.";
        var answer = MessageBox.Show(
            $"Отключить модуль {module.Id}? (modules.disable)\n{note}",
            "Bypass Tray — отключение модуля", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
            return;
        await RunModuleMutationAsync("modules.disable", module.Id);
    }

    private async Task RunModuleMutationAsync(string method, string moduleId)
    {
        IsBusy = true;
        try
        {
            await _gateway.InvokeAsync(method, new JsonObject { ["module_id"] = moduleId }, CancellationToken.None);
            ModuleStatusText = $"{method}: выполнено.";
            await RefreshModulesAsync();
        }
        catch (CoreCallException ex)
        {
            ModuleStatusText = "Ошибка: " + ModuleErrorFormatter.Describe(moduleId, ex.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunModuleRuntimeAsync(string action)
    {
        if (SelectedModule is not { } module)
            return;
        IsBusy = true;
        try
        {
            var parameters = new JsonObject { ["module_id"] = module.Id };
            if (action is "start" or "restart" && !string.IsNullOrWhiteSpace(ModuleProfileText))
                parameters["profile_id"] = ModuleProfileText.Trim();
            await _gateway.InvokeAsync("modules.runtime." + action, parameters, CancellationToken.None);

            // После restart — проверка состояния; после stop — освобождение ресурса.
            var status = await _gateway.InvokeAsync("modules.runtime.status",
                new JsonObject { ["module_id"] = module.Id }, CancellationToken.None);
            var entry = (status?["modules"] as JsonArray)?.OfType<JsonObject>()
                .FirstOrDefault(m => string.Equals(JsonNodeHelpers.GetString(m["module_id"]), module.Id, StringComparison.OrdinalIgnoreCase));
            var observed = JsonNodeHelpers.GetString(entry?["observed"]) ?? "нет данных";
            var readiness = JsonNodeHelpers.GetString(entry?["readiness"]);
            ModuleStatusText = $"modules.runtime.{action}: состояние — {observed}"
                + (readiness is null ? string.Empty : $"; готовность — {readiness}")
                + (action == "stop" ? "; ресурс (lease) освобождён после Wait." : string.Empty);
            await RefreshModulesAsync();
        }
        catch (CoreCallException ex)
        {
            ModuleStatusText = "Ошибка: " + ModuleErrorFormatter.Describe(module.Id, ex.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunSelectModuleProfileAsync()
    {
        if (SelectedModule is not { } module)
            return;
        IsBusy = true;
        try
        {
            var profiles = await _gateway.InvokeAsync("modules.profiles.list",
                new JsonObject { ["module_id"] = module.Id }, CancellationToken.None);
            var items = (profiles?["profiles"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            if (items.Count == 0)
            {
                ModuleStatusText = "У сервиса нет движковых профилей (локальный сервис): profiles.list пуст.";
                return;
            }
            var profileId = string.IsNullOrWhiteSpace(ModuleProfileText)
                ? JsonNodeHelpers.GetString(items[0]["id"])
                : ModuleProfileText.Trim();
            if (profileId is null)
            {
                ModuleStatusText = "Профиль не выбран.";
                return;
            }

            var validate = await _gateway.InvokeAsync("modules.profiles.validate", new JsonObject
            {
                ["module_id"] = module.Id,
                ["profile_id"] = profileId,
            }, CancellationToken.None);
            var valid = validate?["valid"] is JsonValue vv && vv.TryGetValue(out bool vb) && vb;
            if (!valid)
            {
                ModuleStatusText = "Профиль не прошёл проверку: "
                    + (JsonNodeHelpers.GetString(validate?["error"]) ?? "без причины");
                return;
            }

            await _gateway.InvokeAsync("modules.profiles.select", new JsonObject
            {
                ["module_id"] = module.Id,
                ["profile_id"] = profileId,
            }, CancellationToken.None);
            ModuleStatusText = $"Профиль {profileId} выбран (modules.profiles.select).";
            await RefreshModulesAsync();
        }
        catch (CoreCallException ex)
        {
            ModuleStatusText = "Ошибка: " + ModuleErrorFormatter.Describe(module.Id, ex.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunUpdateModuleSettingsAsync()
    {
        if (SelectedModule is not { } module)
            return;
        var patch = new JsonObject();
        if (!string.IsNullOrWhiteSpace(ModuleSettingsHostText))
            patch["host"] = ModuleSettingsHostText.Trim();
        if (int.TryParse(ModuleSettingsPortText.Trim(), out var port) && port is > 0 and <= 65535)
            patch["port"] = port;
        if (!string.IsNullOrWhiteSpace(ModuleSettingsPolicyText))
            patch["launch_policy"] = ModuleSettingsPolicyText.Trim();
        if (patch.Count == 0)
        {
            ModuleStatusText = "Нет изменений для записи (поля формы пусты).";
            return;
        }

        IsBusy = true;
        try
        {
            await _gateway.InvokeAsync("modules.settings.update", new JsonObject
            {
                ["module_id"] = module.Id,
                ["patch"] = patch,
            }, CancellationToken.None);

            // После обновления — перечитать modules.get и capabilities.
            var get = await _gateway.InvokeAsync("modules.get",
                new JsonObject { ["module_id"] = module.Id }, CancellationToken.None);
            var capabilities = _gateway.CurrentSnapshot.Capabilities;
            ModuleStatusText = $"Настройки обновлены (ревизия модуля: {JsonNodeHelpers.GetString(get?["revision"]) ?? "?"}); "
                + $"capabilities: {string.Join(", ", capabilities.Take(6))}{(capabilities.Count > 6 ? " …" : string.Empty)}.";
            await RefreshModulesAsync();
        }
        catch (CoreCallException ex)
        {
            ModuleStatusText = "Ошибка: " + ModuleErrorFormatter.Describe(module.Id, ex.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunShowTgwsLinkAsync()
    {
        if (Tgws is not { } tgws)
            return;
        var answer = MessageBox.Show(
            TgwsModel.TrustedClientWarning + "\n\nПоказать ссылку?",
            "Bypass Tray — tg-ws-proxy", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
            return;
        IsBusy = true;
        try
        {
            var result = await _gateway.InvokeAsync("modules.credentials.get",
                new JsonObject { ["module_id"] = tgws.ModuleId }, CancellationToken.None);
            var link = JsonNodeHelpers.GetString(result?["connection"]?["link"]);
            var displayed = _tgwsLink.RevealOnce(link);
            TgwsLinkText = displayed is null
                ? "Ссылка уже была показана один раз; повторная выдача не выполняется (modules.credentials.get — только по явному действию)."
                : "Ссылка (показана один раз; не сохраняется в историю/журнал/настройки): " + displayed;
        }
        catch (CoreCallException ex)
        {
            TgwsLinkText = "Ошибка выдачи параметров: " + ex.Error.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunZapretCompareAsync()
    {
        if (Zapret is not { IsActive: true } zapret)
            return;
        var answer = MessageBox.Show(
            "Запустить сравнение стратегий zapret2?\n\n"
            + "Одинаковый HTTPS-запрос с выключенной и включённой обработкой; замер DNS/TCP/TLS/HTTP. "
            + "Стратегия будет возвращена после пробы. VPN-сеанс должен быть остановлен (иначе сравнение неоднозначно).",
            "Bypass Tray — сравнение стратегий", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;
        IsBusy = true;
        try
        {
            var targets = await _quality.GetTargetsAsync(CancellationToken.None);
            if (targets.Count == 0 && !string.IsNullOrWhiteSpace(MatrixTargetText))
                targets = [MatrixTargetText.Trim()];
            var vpnActive = _gateway.CurrentSnapshot.SessionState is "running" or "degraded";
            var (outcome, text) = await _zapretCompare.CompareAsync(targets, vpnActive, zapret.ModuleId, CancellationToken.None);
            ZapretCompareText = text + "\n" + ZapretCompare.Describe(outcome)
                + "\nГолос/Discord и видео проверяются отдельно: страница — не то же самое, что голосовой канал.";
        }
        catch (CoreCallException ex)
        {
            ZapretCompareText = "Ошибка сравнения: " + ex.Error.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunMatrixProbeAsync()
    {
        if (SelectedMatrixRow is not { } row)
            return;
        IsBusy = true;
        try
        {
            var targets = await _quality.GetTargetsAsync(CancellationToken.None);
            var target = string.IsNullOrWhiteSpace(MatrixTargetText)
                ? targets.FirstOrDefault()
                : MatrixTargetText.Trim();
            if (string.IsNullOrEmpty(target))
            {
                MatrixText = "Не проверено: нет контрольной цели (quality_test_targets пуст или поле цели пусто).";
                return;
            }

            var exe = LocateProbeExe();
            if (exe is null)
            {
                MatrixText = "Ошибка: bypass-probe.exe не найден (соберите tools/probe).";
                return;
            }

            // Проба по процессу: отдельный тестовый EXE с предсказуемым именем (bypass-probe.exe).
            var (ok, detail) = await RunProbeExeAsync(exe, $"http {target}");
            var cells = row.Cells.Select(c => c.Probe == VpnMatrixProbes.ControlServer
                ? c with { State = ok ? MatrixCellState.Ok : MatrixCellState.Failed, Detail = detail }
                : c);
            var updated = row with { Cells = [.. cells] };
            MatrixRows = [.. MatrixRows.Select(r => r.Id == row.Id ? updated : r)];
            MatrixText = $"{row.Scenario}: {detail}";
            RebuildCheckResultRows();
        }
        catch (Exception ex)
        {
            MatrixText = "Ошибка пробы: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task CaptureNetworkBeforeAsync()
    {
        IsBusy = true;
        try
        {
            _networkBefore = await NetworkSnapshotReader.CaptureAsync(CancellationToken.None);
            NetworkDiffText = _networkBefore.Error is null
                ? $"Снимок снят (до TUN-сеанса): адаптеров {_networkBefore.Adapters.Count}, DNS-записей {_networkBefore.DnsServers.Count}, "
                    + $"маршрутов по умолчанию {_networkBefore.DefaultRoutes.Count}. Запустите TUN-сеанс и нажмите «Снимок после»."
                : _networkBefore.Error;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task CaptureNetworkAfterAsync()
    {
        if (_networkBefore is not { } before)
            return;
        IsBusy = true;
        try
        {
            var after = await NetworkSnapshotReader.CaptureAsync(CancellationToken.None);
            NetworkDiffText = NetworkSnapshotReader.Diff(before, after);
            _networkBefore = null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunGameProbeAsync()
    {
        IsBusy = true;
        try
        {
            var exe = LocateProbeExe();
            if (exe is null)
            {
                GameProbeText = "Ошибка: bypass-probe.exe не найден (соберите tools/probe).";
                return;
            }

            // UDP-эхо с одноразовой меткой: свой мини-эхо-сервер (tools/probe echo-server).
            var port = Random.Shared.Next(20000, 60000);
            var label = Guid.NewGuid().ToString("N");
            var serverPsi = new System.Diagnostics.ProcessStartInfo(exe)
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            serverPsi.ArgumentList.Add("echo-server");
            serverPsi.ArgumentList.Add(port.ToString());
            using var server = System.Diagnostics.Process.Start(serverPsi);
            if (server is null)
            {
                GameProbeText = "Ошибка: не удалось запустить эхо-сервер.";
                return;
            }
            var ready = await server.StandardOutput.ReadLineAsync(); // {"ok":true,"listening":port}
            var (ok, detail) = await RunProbeExeAsync(exe, $"udp-echo 127.0.0.1 {port} {label}");
            GameProbeText = ok
                ? $"UDP-эхо с одноразовой меткой: эхо получено ({detail}). Локальная проверка пути; "
                    + "реальная игра — ручной шаг (правило game_port), клиент игру не запускает."
                : $"UDP-эхо не подтверждено: {detail}. Реальная игра — ручной шаг (правило game_port).";
        }
        catch (Exception ex)
        {
            GameProbeText = "Ошибка игровой пробы: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Поиск bypass-probe.exe: tools/probe под корнем решения (от каталога приложения).</summary>
    private static string? LocateProbeExe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "tools", "probe", "bin", "Release", "net10.0", "bypass-probe.exe");
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        return null;
    }

    private static async Task<(bool Ok, string Detail)> RunProbeExeAsync(string exe, string arguments)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            psi.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(psi);
        if (process is null)
            return (false, "процесс не запущен");
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            return (false, $"код {process.ExitCode}: {output.Trim()}");
        return (true, output.Trim());
    }

    // ================= Этап 7: Проверки, Сеть, Перенос, Обновления, Контракт =================

    private readonly CallJournal _journal;
    private readonly ChecksModel _checks;
    private readonly NetworkModel _network;
    private readonly MigrationModel _migration;
    private readonly UpdaterClient _updater;
    private readonly UpdateModel _updates;
    private readonly ContractTable _contract;

    // --- экран «Проверки» ---
    private string _checksTargetsText = string.Empty;
    private string _checksStatusText = "Нет данных.";
    private IReadOnlyList<HealthItemView> _healthItems = [];
    private string _healthText = "Нет данных.";
    private string _reachabilityText = "Нет данных.";
    private string _reachExplainHostText = string.Empty;
    private string _reachExplainPortText = "443";
    private string _reachExplainTransport = "tcp";
    private string _reachExplainProcessText = string.Empty;
    private string _reachExplainGamePortText = string.Empty;
    private string _reachExplainText = "Нет данных.";

    // --- экран «Сеть» ---
    private string _networksText = "Нет данных.";
    private string _routesText = "Нет данных.";
    private IReadOnlyList<RouteDiffRow> _auditRows = [];
    private string _auditText = "Нет данных.";
    private string _networkStatusText = "Нет данных.";
    private string _elevatedOperationText = "tun_create";
    private string _elevatedNameText = string.Empty;
    private string _guardInstanceIdText = string.Empty;
    private string _guardScopeText = string.Empty;

    // --- экран «Перенос» ---
    private string _migrationPlanText = "Нет данных.";
    private string _migrationStatusText = "Нет данных.";
    private string _transferAnalyzeText = "Нет данных.";
    private string? _lastImportIdText;
    private bool _migrationWithSecrets;

    // --- экран «Обновления» ---
    private string _updaterStatusText = "Апдейтер ещё не проверялся.";
    private string _updaterPolicyText = "Нет данных.";
    private string _updaterCheckText = "Нет данных.";
    private string _updaterInstallText = "Нет данных.";
    private string _policyModeText = "manual";
    private string _policyIntervalText = "24";
    private string _policySessionOnlyText = "нет";
    private string _releaseIdText = string.Empty;
    private string _expectedVersionText = string.Empty;
    private string _kitDirText = string.Empty;
    private string _candidateDirText = string.Empty;
    private string _transactionIdText = string.Empty;
    private string _moduleIdText = string.Empty;

    // --- экран «Контракт» ---
    private IReadOnlyList<ContractRow> _contractRows = [];
    private ContractRow? _selectedContractRow;

    public RelayCommand RunChecksNowCommand { get; }
    public RelayCommand CancelChecksJobCommand { get; }
    public RelayCommand RefreshHealthCommand { get; }
    public RelayCommand RunHealthCommand { get; }
    public RelayCommand RefreshReachabilityCommand { get; }
    public RelayCommand ExplainReachabilityCommand { get; }
    public RelayCommand ResetReachabilityCommand { get; }

    public RelayCommand RefreshNetworkCommand { get; }
    public RelayCommand AuditRoutesCommand { get; }
    public RelayCommand AuditRoutesFullCommand { get; }
    public RelayCommand ApplyRoutesCommand { get; }
    public RelayCommand RollbackRoutesCommand { get; }
    public RelayCommand ElevatedCommand { get; }
    public RelayCommand DrouteInstallCommand { get; }
    public RelayCommand DrouteUninstallCommand { get; }
    public RelayCommand GuardArmCommand { get; }

    public RelayCommand PlanMigrationCommand { get; }
    public RelayCommandParam<string> ExportBackupCommand { get; }
    public RelayCommand ApplyMigrationCommand { get; }
    public RelayCommandParam<string> AnalyzeTransferCommand { get; }
    public RelayCommandParam<string> ImportTransferCommand { get; }
    public RelayCommand RestoreTransferCommand { get; }

    public RelayCommand ConnectUpdaterCommand { get; }
    public RelayCommand LaunchUpdaterCommand { get; }
    public RelayCommand SavePolicyCommand { get; }
    public RelayCommand CheckUpdatesCommand { get; }
    public RelayCommand InstallUpdateCommand { get; }
    public RelayCommand RollbackUpdateCommand { get; }
    public RelayCommand ModulesApplyCommand { get; }
    public RelayCommand ModulesRollbackCommand { get; }
    public RelayCommand PrepareUpdateCommand { get; }
    public RelayCommand CommitUpdateCommand { get; }
    public RelayCommand AbortUpdateCommand { get; }

    public RelayCommand RefreshContractCommand { get; }
    public RelayCommand OpenContractScreenCommand { get; }

    public string ChecksTargetsText
    {
        get => _checksTargetsText;
        set => SetField(ref _checksTargetsText, value);
    }

    public string ChecksStatusText
    {
        get => _checksStatusText;
        private set => SetField(ref _checksStatusText, value);
    }

    public IReadOnlyList<HealthItemView> HealthItems
    {
        get => _healthItems;
        private set => SetField(ref _healthItems, value);
    }

    public string HealthText
    {
        get => _healthText;
        private set => SetField(ref _healthText, value);
    }

    // --- экран «Проверки» (этап 5): цель · время · результат · причина · действие ---

    private IReadOnlyList<CheckResultRow> _checkResultRows = [];

    /// <summary>
    /// Строки результатов проверок: цель, время, результат (4 состояния), причина, доступное действие.
    /// Источник — health.get (готовность) и матрица VPN (пробы). Технические поля — в подробностях.
    /// </summary>
    public IReadOnlyList<CheckResultRow> CheckResultRows
    {
        get => _checkResultRows;
        private set => SetField(ref _checkResultRows, value);
    }

    /// <summary>
    /// Пересобрать строки результатов из health-отчёта и матрицы. Пакет 6: диагностика health —
    /// через HealthDiagnostics (причина отрицательного статуса, свежесть по generation/at_ms,
    /// «off» — не сбой); время — только из ответа ядра.
    /// </summary>
    private void RebuildCheckResultRows()
    {
        var rows = new List<CheckResultRow>();
        var now = DateTimeOffset.UtcNow;
        foreach (var item in HealthItems)
        {
            var diagnosis = HealthDiagnostics.Describe(
                item.ToEntry(), now, _healthGenerationAtFetch, _monitor.Current.Generation,
                _checks.LastReportFresh, DisabledByConfigFor(item.Id), ObservedRunningFor(item.Id));
            rows.Add(new CheckResultRow(item.Id, diagnosis.TimeText, diagnosis.State,
                diagnosis.Reason, CheckActionFor(diagnosis.State)));
        }
        foreach (var row in MatrixRows)
        {
            var first = row.Cells.FirstOrDefault();
            rows.Add(CheckStateClassifier.FromMatrix(
                first?.State ?? MatrixCellState.NotTested,
                row.Scenario,
                first?.Detail,
                null));
        }
        CheckResultRows = rows;
    }

    /// <summary>Доступное действие по состоянию строки проверки (пакет 6: «Отключено» — настройки модуля).</summary>
    private static string CheckActionFor(CheckState state) => state switch
    {
        CheckState.NotTested => "Запустить проверку доступности",
        CheckState.Error => "Повторить проверку; см. подробности",
        CheckState.NotSupported => "Настроить проверку",
        CheckState.Disabled => "Проверить настройки модуля (экран «Модули»)",
        _ => string.Empty,
    };

    /// <summary>Выключен ли компонент настройкой (тумблеры zapret/tgws из settings ядра).</summary>
    private bool? DisabledByConfigFor(string itemId) => itemId.ToLowerInvariant() switch
    {
        "zapret" => _monitor.Current.ZapretUserOff,
        "tgwsproxy" => _monitor.Current.TgwsManualOff,
        _ => null,
    };

    /// <summary>Факт запуска по modules.runtime.status (перекрёстная сверка «off» от ядра).</summary>
    private bool? ObservedRunningFor(string itemId) =>
        _moduleObservedById.TryGetValue(itemId, out var observed) ? observed == "running" : null;

    public string ReachabilityText
    {
        get => _reachabilityText;
        private set => SetField(ref _reachabilityText, value);
    }

    public string ReachExplainHostText
    {
        get => _reachExplainHostText;
        set => SetField(ref _reachExplainHostText, value);
    }

    public string ReachExplainPortText
    {
        get => _reachExplainPortText;
        set => SetField(ref _reachExplainPortText, value);
    }

    public string ReachExplainTransport
    {
        get => _reachExplainTransport;
        set => SetField(ref _reachExplainTransport, value);
    }

    public string ReachExplainProcessText
    {
        get => _reachExplainProcessText;
        set => SetField(ref _reachExplainProcessText, value);
    }

    public string ReachExplainGamePortText
    {
        get => _reachExplainGamePortText;
        set => SetField(ref _reachExplainGamePortText, value);
    }

    public string ReachExplainText
    {
        get => _reachExplainText;
        private set => SetField(ref _reachExplainText, value);
    }

    public string NetworksText
    {
        get => _networksText;
        private set => SetField(ref _networksText, value);
    }

    public string RoutesText
    {
        get => _routesText;
        private set => SetField(ref _routesText, value);
    }

    public IReadOnlyList<RouteDiffRow> AuditRows
    {
        get => _auditRows;
        private set => SetField(ref _auditRows, value);
    }

    public string AuditText
    {
        get => _auditText;
        private set => SetField(ref _auditText, value);
    }

    public string NetworkStatusText
    {
        get => _networkStatusText;
        private set => SetField(ref _networkStatusText, value);
    }

    public string ElevatedOperationText
    {
        get => _elevatedOperationText;
        set => SetField(ref _elevatedOperationText, value);
    }

    public string ElevatedNameText
    {
        get => _elevatedNameText;
        set => SetField(ref _elevatedNameText, value);
    }

    public string GuardInstanceIdText
    {
        get => _guardInstanceIdText;
        set => SetField(ref _guardInstanceIdText, value);
    }

    public string GuardScopeText
    {
        get => _guardScopeText;
        set => SetField(ref _guardScopeText, value);
    }

    public string MigrationPlanText
    {
        get => _migrationPlanText;
        private set => SetField(ref _migrationPlanText, value);
    }

    public string MigrationStatusText
    {
        get => _migrationStatusText;
        private set => SetField(ref _migrationStatusText, value);
    }

    public string TransferAnalyzeText
    {
        get => _transferAnalyzeText;
        private set => SetField(ref _transferAnalyzeText, value);
    }

    public string? LastImportIdText
    {
        get => _lastImportIdText;
        private set
        {
            if (SetField(ref _lastImportIdText, value))
                RestoreTransferCommand.RaiseCanExecuteChanged();
        }
    }

    public bool MigrationWithSecrets
    {
        get => _migrationWithSecrets;
        set => SetField(ref _migrationWithSecrets, value);
    }

    public string UpdaterStatusText
    {
        get => _updaterStatusText;
        private set => SetField(ref _updaterStatusText, value);
    }

    public string UpdaterPolicyText
    {
        get => _updaterPolicyText;
        private set => SetField(ref _updaterPolicyText, value);
    }

    public string UpdaterCheckText
    {
        get => _updaterCheckText;
        private set => SetField(ref _updaterCheckText, value);
    }

    public string UpdaterInstallText
    {
        get => _updaterInstallText;
        private set => SetField(ref _updaterInstallText, value);
    }

    public string PolicyModeText
    {
        get => _policyModeText;
        set => SetField(ref _policyModeText, value);
    }

    public string PolicyIntervalText
    {
        get => _policyIntervalText;
        set => SetField(ref _policyIntervalText, value);
    }

    public string PolicySessionOnlyText
    {
        get => _policySessionOnlyText;
        set => SetField(ref _policySessionOnlyText, value);
    }

    public string ReleaseIdText
    {
        get => _releaseIdText;
        set => SetField(ref _releaseIdText, value);
    }

    public string ExpectedVersionText
    {
        get => _expectedVersionText;
        set => SetField(ref _expectedVersionText, value);
    }

    public string KitDirText
    {
        get => _kitDirText;
        set => SetField(ref _kitDirText, value);
    }

    public string CandidateDirText
    {
        get => _candidateDirText;
        set => SetField(ref _candidateDirText, value);
    }

    public string TransactionIdText
    {
        get => _transactionIdText;
        set => SetField(ref _transactionIdText, value);
    }

    public string ModuleIdText
    {
        get => _moduleIdText;
        set => SetField(ref _moduleIdText, value);
    }

    public IReadOnlyList<ContractRow> ContractRows
    {
        get => _contractRows;
        private set => SetField(ref _contractRows, value);
    }

    public ContractRow? SelectedContractRow
    {
        get => _selectedContractRow;
        set => SetField(ref _selectedContractRow, value);
    }

    /// <summary>Выбор каталогов kit_dir/candidate_dir (диалог в MainWindow; путь в VM).</summary>
    public void SetKitDirs(string kitDir, string candidateDir)
    {
        KitDirText = kitDir;
        CandidateDirText = candidateDir;
    }

    private async Task RunChecksNowAsync()
    {
        IsBusy = true;
        try
        {
            var targets = ChecksTargetsText
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            ChecksStatusText = "checks.run: отправляю…";
            var result = await _checks.RunChecksAsync(targets, CancellationToken.None);
            ChecksStatusText = result.Success
                ? $"Задание {result.JobId}: {result.State}. {result.Summary}"
                : $"checks.run: {result.Error ?? result.Summary}";
            CancelChecksJobCommand.RaiseCanExecuteChanged();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task CancelChecksJobAsync()
    {
        if (_checks.CurrentJobId is not { } jobId)
            return;
        IsBusy = true;
        try
        {
            ChecksStatusText = await _checks.CancelJobAsync(jobId, CancellationToken.None);
        }
        finally
        {
            IsBusy = false;
            CancelChecksJobCommand.RaiseCanExecuteChanged();
        }
    }

    private async Task RefreshHealthAsync()
    {
        IsBusy = true;
        try
        {
            var items = await _checks.GetHealthAsync(CancellationToken.None);
            HealthItems = items;
            HealthText = items.Count > 0
                ? $"health.get: {items.Count} проверок."
                : "health.get: отчёт пуст (проверок нет).";
            // Пакет 6: привязка отчёта к поколению сеанса — при смене сеанса результаты
            // помечаются устаревшими, ответ прошлого сеанса не окрашивает текущий статус.
            _healthGenerationAtFetch = _monitor.Current.Generation;
            RebuildCheckResultRows();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunHealthAsync()
    {
        IsBusy = true;
        try
        {
            var result = await _checks.RunHealthAsync(null, CancellationToken.None);
            ChecksStatusText = result.Success
                ? $"health.run: задание {result.JobId} завершено ({result.State})."
                : $"health.run: {result.Error ?? result.Summary}";
            await RefreshHealthAsync();
        }
        finally
        {
            IsBusy = false;
            CancelChecksJobCommand.RaiseCanExecuteChanged();
        }
    }

    private async Task RefreshReachabilityAsync()
    {
        IsBusy = true;
        try
        {
            var status = await _checks.GetReachabilityStatusAsync(CancellationToken.None);
            ReachabilityText = status.Display;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunExplainReachabilityAsync()
    {
        IsBusy = true;
        try
        {
            var result = await _checks.ExplainAsync(
                ReachExplainHostText, ReachExplainPortText, ReachExplainTransport,
                ReachExplainProcessText, ReachExplainGamePortText, CancellationToken.None);
            ReachExplainText = result.Display;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunResetReachabilityAsync()
    {
        var answer = MessageBox.Show(
            "Сброс reachability (reachability.reset).\n\n" +
            "Ядро сбрасывает кеш достижимости. Состав теряемых данных (цели/записи) ядро не описывает — " +
            "после сброса решения будут пересобраны пробами.\n\n" +
            "Сбросить?",
            "Bypass Tray — подтверждение сброса", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
            return;
        IsBusy = true;
        try
        {
            var (message, status) = await _checks.ResetAsync(null, _gateway.CurrentSnapshot.Revision, CancellationToken.None);
            ReachabilityText = status.Display;
            ChecksStatusText = message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RefreshNetworkAsync()
    {
        IsBusy = true;
        try
        {
            var (networks, routes) = await _network.RefreshAsync(CancellationToken.None);
            NetworksText = networks;
            RoutesText = routes;
            NetworkStatusText = "Сети и маршруты перечитаны (только чтение).";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunAuditRoutesAsync(bool dryRun, bool full)
    {
        IsBusy = true;
        try
        {
            var result = await _network.AuditAsync(dryRun, full, CancellationToken.None);
            AuditRows = result.Rows;
            AuditText = result.Success
                ? $"routes.audit(dry_run={dryRun}, full={full}): {result.Summary}"
                : $"routes.audit: {result.Error}";
            NetworkStatusText = result.Success
                ? "Предпросмотр готов (изменения не применены)."
                : "Предпросмотр не выполнен.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunApplyRoutesAsync()
    {
        var answer = MessageBox.Show(
            "Применить изменения маршрутов? (routes.apply)\n\n" +
            $"Последний audit: {AuditText}\n\n" +
            "Применение меняет слои маршрутизации ядра. Продолжить?",
            "Bypass Tray — подтверждение применения маршрутов", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
            return;
        IsBusy = true;
        try
        {
            var result = await _network.ApplyAsync(_gateway.CurrentSnapshot.Revision ?? 0, CancellationToken.None);
            NetworkStatusText = result.Success ? result.Message : "routes.apply: " + result.Error;
            if (result.Success)
                await RefreshNetworkAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunRollbackRoutesAsync()
    {
        var answer = MessageBox.Show(
            "Откатить маршруты? (routes.rollback)\n\n" +
            "Будет восстановлено последнее зафиксированное состояние маршрутов. Продолжить?",
            "Bypass Tray — подтверждение отката", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
            return;
        IsBusy = true;
        try
        {
            var result = await _network.RollbackAsync(CancellationToken.None);
            NetworkStatusText = result.Success ? result.Message : "routes.rollback: " + result.Error;
            if (result.Success)
                await RefreshNetworkAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunElevatedAsync()
    {
        IsBusy = true;
        try
        {
            var result = await _network.ElevatedAsync(ElevatedOperationText, ElevatedNameText, CancellationToken.None);
            NetworkStatusText = result.Success ? result.Message : "system.elevated: " + result.Error;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunDrouteAsync(bool install)
    {
        IsBusy = true;
        try
        {
            var result = install
                ? await _network.DrouteInstallAsync(CancellationToken.None)
                : await _network.DrouteUninstallAsync(CancellationToken.None);
            NetworkStatusText = result.Success ? result.Message : (install ? "droute.install: " : "droute.uninstall: ") + result.Error;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunGuardArmAsync()
    {
        IsBusy = true;
        try
        {
            var result = await _network.GuardArmAsync(GuardInstanceIdText, GuardScopeText, CancellationToken.None);
            NetworkStatusText = result.Success ? result.Message : "guard.arm: " + result.Error;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunMigrationPlanAsync()
    {
        IsBusy = true;
        try
        {
            var result = await _migration.PlanAsync(CancellationToken.None);
            MigrationPlanText = result.Success ? result.Message : "migration.tray.plan: " + result.Error;
            MigrationStatusText = result.Success
                ? "План перечитан (только чтение)."
                : "План недоступен.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunExportBackupAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        var warning = MigrationWithSecrets
            ? "\n\nВНИМАНИЕ: экспорт с секретами (include_secrets=true) — конфиденциальный файл."
            : string.Empty;
        var answer = MessageBox.Show(
            $"Записать резервную копию в\n{path}{warning}\n\nПродолжить?",
            "Bypass Tray — резервная копия", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;
        IsBusy = true;
        try
        {
            var result = await _migration.ExportBackupAsync(
                path, MigrationWithSecrets, _gateway.CurrentSnapshot.Revision ?? 0, CancellationToken.None);
            MigrationStatusText = result.Success ? result.Message : "transfer.export: " + result.Error;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunApplyMigrationAsync()
    {
        var answer = MessageBox.Show(
            "Применить перенос старого трея? (migration.tray.apply)\n\n" +
            $"План: {MigrationPlanText}\n\n" +
            "Рекомендация: сначала протестировать на копии каталога данных. Резервная копия — отдельной кнопкой " +
            "(transfer.export до применения). Продолжить?",
            "Bypass Tray — подтверждение переноса", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
            return;
        IsBusy = true;
        try
        {
            var result = await _migration.ApplyAsync(_gateway.CurrentSnapshot.Revision ?? 0, CancellationToken.None);
            MigrationStatusText = result.Success ? result.Message : "migration.tray.apply: " + result.Error;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunAnalyzeTransferAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        IsBusy = true;
        try
        {
            var result = await _migration.AnalyzeAsync(path, CancellationToken.None);
            TransferAnalyzeText = result.Display;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunImportTransferAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        var answer = MessageBox.Show(
            $"Импортировать файл переноса?\n{path}\n\n" +
            $"Анализ: {TransferAnalyzeText}\n\n" +
            "Импорт меняет настройки ядра. Продолжить?",
            "Bypass Tray — подтверждение импорта", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
            return;
        IsBusy = true;
        try
        {
            // sha256 из анализа — привязка импорта к проанализированному файлу.
            var sha256 = TransferAnalyzeText.Contains("sha256: ")
                ? TransferAnalyzeText.Split("sha256: ")[1].Split(' ')[0]
                : null;
            var result = await _migration.ImportAsync(path, sha256, _gateway.CurrentSnapshot.Revision ?? 0, CancellationToken.None);
            MigrationStatusText = result.Success ? result.Message : "transfer.import: " + result.Error;
            if (result.Success)
                LastImportIdText = result.Message.Contains("import_id для restore: ")
                    ? result.Message.Split("import_id для restore: ")[1].TrimEnd('.')
                    : null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunRestoreTransferAsync()
    {
        if (LastImportIdText is not { } importId)
            return;
        var answer = MessageBox.Show(
            $"Откатить импорт {importId}? (transfer.restore)\n\n"
            + "Объект: настройки ядра, изменённые импортом файла переноса.\n"
            + "Последствия: импорт будет отменён, ядро вернётся к состоянию до импорта; "
            + "резервная копия импорта ограничена сроком хранения ядра.\n\n"
            + "Продолжить?",
            "Bypass Tray — подтверждение отката", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
            return;
        IsBusy = true;
        try
        {
            var result = await _migration.RestoreAsync(importId, _gateway.CurrentSnapshot.Revision ?? 0, CancellationToken.None);
            MigrationStatusText = result.Success ? result.Message : "transfer.restore: " + result.Error;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RefreshUpdatesAsync()
    {
        IsBusy = true;
        try
        {
            var state = await _updates.ConnectAsync(CancellationToken.None);
            UpdaterStatusText = state.Connected
                ? $"Апдейтер подключён: {state.EndpointText} (API {state.ApiVersion ?? "?"}, ядро {state.CoreVersion ?? "?"})."
                : state.Error ?? "Апдейтер не запущен.";
            if (state.Connected)
            {
                UpdaterPolicyText = await _updates.GetPolicyTextAsync(CancellationToken.None);
                UpdaterInstallText = await _updates.GetStatusTextAsync(CancellationToken.None);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void LaunchUpdater()
    {
        try
        {
            _updater.LaunchUpdater();
            UpdaterStatusText = "Апдейтер запускается… Нажмите «Подключиться» через несколько секунд.";
        }
        catch (Exception ex)
        {
            UpdaterStatusText = "Не удалось запустить апдейтер: " + ex.Message;
        }
    }

    private async Task RunSavePolicyAsync()
    {
        var answer = MessageBox.Show(
            $"Сохранить политику обновлений?\nmode={PolicyModeText}; interval_hours={PolicyIntervalText}; " +
            $"active_session_only={PolicySessionOnlyText}.\n\nПродолжить?",
            "Bypass Tray — подтверждение политики", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;
        IsBusy = true;
        try
        {
            int? hours = int.TryParse(PolicyIntervalText, out var h) ? h : null;
            bool? sessionOnly = PolicySessionOnlyText is "да" or "нет" ? PolicySessionOnlyText == "да" : null;
            var result = await _updates.SetPolicyAsync(PolicyModeText, hours, sessionOnly, CancellationToken.None);
            UpdaterPolicyText = result.Success ? result.Message : "updater.policy.set: " + result.Error;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunCheckUpdatesAsync()
    {
        IsBusy = true;
        try
        {
            var result = await _updates.CheckAsync(CancellationToken.None);
            UpdaterCheckText = result.Success ? result.Message : "updater.check: " + result.Error;
            if (result.Success && result.Message.Contains("release_id: "))
                ReleaseIdText = result.Message.Split("release_id: ")[1].Split(')')[0].Trim();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunInstallUpdateAsync()
    {
        if (string.IsNullOrWhiteSpace(ReleaseIdText))
        {
            UpdaterInstallText = "Обновление пропущено: нет подписанного кандидата (запустите проверку).";
            return;
        }
        var answer = MessageBox.Show(
            "Установить комплект ядра? (updater.install)\n\n" +
            $"release_id: {ReleaseIdText}\nexpected_active_version: {ExpectedVersionText}\n" +
            $"kit_dir: {KitDirText}\ncandidate_dir: {CandidateDirText}\n\n" +
            "Требуется остановленный демон (блокировка профиля). Состояние сеанса будет прервано, " +
            "профиль блокируется на время установки. Продолжить?",
            "Bypass Tray — подтверждение установки", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
            return;
        IsBusy = true;
        try
        {
            var result = await _updates.InstallAsync(
                ReleaseIdText, ExpectedVersionText, KitDirText, CandidateDirText, null, CancellationToken.None);
            UpdaterInstallText = result.Success ? result.Message : "updater.install: " + result.Error;
            if (result.Success)
                await RefreshUpdatesAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunRollbackUpdateAsync()
    {
        var answer = MessageBox.Show(
            $"Откатить комплект ядра? (updater.rollback)\n"
            + $"kit_dir: {KitDirText}\ntransaction_id: {(string.IsNullOrWhiteSpace(TransactionIdText) ? "нет" : TransactionIdText)}\n\n"
            + "Объект: активный комплект ядра в kit_dir.\n"
            + "Последствия: ядро вернётся к предыдущему зафиксированному состоянию комплекта; "
            + "незафиксированные изменения текущей транзакции будут потеряны. Требуется остановленный демон.\n\n"
            + "Продолжить?",
            "Bypass Tray — подтверждение отката", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
            return;
        IsBusy = true;
        try
        {
            var result = await _updates.RollbackAsync(KitDirText, TransactionIdText, CancellationToken.None);
            UpdaterInstallText = result.Success ? result.Message : "updater.rollback: " + result.Error;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunModulesApplyAsync()
    {
        IsBusy = true;
        try
        {
            var result = await _updates.ModulesApplyAsync(ModuleIdText, KitDirText, CancellationToken.None);
            UpdaterInstallText = result.Success ? result.Message : "updater.modules.apply: " + result.Error;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunModulesRollbackAsync()
    {
        IsBusy = true;
        try
        {
            var result = await _updates.ModulesRollbackAsync(ModuleIdText, KitDirText, TransactionIdText, CancellationToken.None);
            UpdaterInstallText = result.Success ? result.Message : "updater.modules.rollback: " + result.Error;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunCoreTransactionAsync(string action)
    {
        if (string.IsNullOrWhiteSpace(TransactionIdText))
        {
            UpdaterInstallText = "Нужен transaction_id (core.prepare/commit/abort_update).";
            return;
        }
        if (action == "commit" || action == "abort")
        {
            var answer = MessageBox.Show(
                $"{(action == "commit" ? "Зафиксировать" : "Отменить")} транзакцию {TransactionIdText}? " +
                "(core.commit_update / core.abort_update)\n\nПродолжить?",
                "Bypass Tray — подтверждение транзакции", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes)
                return;
        }
        IsBusy = true;
        try
        {
            var result = action switch
            {
                "prepare" => await _updates.PrepareUpdateAsync(TransactionIdText, null, CancellationToken.None),
                "commit" => await _updates.CommitUpdateAsync(TransactionIdText, CancellationToken.None),
                _ => await _updates.AbortUpdateAsync(TransactionIdText, CancellationToken.None),
            };
            UpdaterInstallText = result.Success ? result.Message : "core-транзакция: " + result.Error;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void RefreshContract()
    {
        ContractRows = _contract.Build(_gateway);
    }

    private void OpenContractScreen()
    {
        if (SelectedContractRow?.Screen is { } screen)
            Navigate(ScreenCatalog.ById(screen));
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}

/// <summary>Строка списка профилей на экране «Профили».</summary>
public sealed record RoutingProfileView(string Id, string Name, int RuleCount, bool IsActive, string Note);

/// <summary>Строка списка профилей подключения (пакет C3, п.1): отметка активного — из ответа ядра.</summary>
public sealed record ConnectionProfileView(string Id, string Name, bool IsActive);

/// <summary>Вариант режима подключения (пакет C3, п.2): id (blocked/all) + подпись для комбобокса.</summary>
public sealed record ConnectionModeOption(string Id, string Label);

/// <summary>
/// P2-6: строка блока «Избранные профили» экрана «Профили»: отметка членства в группе
/// и позиция в её порядке. Отметка уведомляет VM (правка profileIds и пересборка списка);
/// CanMoveUp/CanMoveDown — позиция внутри группы (строки пересобираются после каждого изменения).
/// </summary>
public sealed class ProfileGroupPickView : INotifyPropertyChanged
{
    private bool _isIncluded;
    private readonly Action<bool> _onIncludedChanged;

    public ProfileGroupPickView(string profileId, string name, bool isIncluded,
        bool canMoveUp, bool canMoveDown, Action<bool> onIncludedChanged)
    {
        ProfileId = profileId;
        Name = name;
        _isIncluded = isIncluded;
        CanMoveUp = canMoveUp;
        CanMoveDown = canMoveDown;
        _onIncludedChanged = onIncludedChanged;
    }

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
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsIncluded)));
            _onIncludedChanged(value);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>P1-3: снимок автоматики из ядра (settings.get → settings.automation).</summary>
internal sealed record AutoSaved(string Preset, string DefaultPath, string Budget, string Capture, string MaxReady)
{
    public static AutoSaved Initial { get; } = new("manual", "direct", "balanced", "existing", string.Empty);
}

/// <summary>Ответ на запрос смены профиля при несохранённых изменениях.</summary>
public enum ProfileSwitchChoice
{
    Save,
    Discard,
    Cancel,
}

/// <summary>Режим вида на Обзоре: схема путей или график трафика.</summary>
public enum GraphViewMode
{
    Paths,
    Traffic,
}

/// <summary>Вид графа главной (этап 3): схема или таблица потоков — один выбор строки/подробности.</summary>
public enum DashboardDisplayMode
{
    Graph,
    Table,
}

/// <summary>Строка экрана «Испытания»: сценарий T01..T19 (каталог Application.Testing).</summary>
public sealed record TestScenarioRow(string Id, string Title, string Mode, string NotVerifiedReason);

/// <summary>Строка инспектора маркеров.</summary>
public sealed record MarkerRow(
    string Group,
    string Path,
    string Description,
    string Current,
    string Previous,
    string ChangedAt,
    string Source,
    string Stale,
    string Computed);

/// <summary>Форматирование итогов routing.state для текста «Проверить решение».</summary>
internal static class RoutingProfilesEditorFormat
{
    public static string Effective(JsonNode? routing)
    {
        if (routing?["effective"] is not JsonObject effective || effective.Count == 0)
            return "effective: нет данных;";
        return "effective: " + string.Join(", ", effective.Select(kv =>
            $"{kv.Key}={kv.Value?.GetValue<string>() ?? "?"}")) + ";";
    }

    public static string ProfileRoutes(JsonNode? routing)
    {
        if (routing?["profile_routes"] is not JsonObject routes || routes.Count == 0)
            return "profile_routes: пусто.";
        return "profile_routes: " + string.Join(", ", routes.Take(12).Select(kv =>
            $"{kv.Key}→{kv.Value?.GetValue<string>() ?? "?"}")) + (routes.Count > 12 ? " …" : string.Empty) + ".";
    }
}