using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Components;
using BypassTray.Application.Core;
using BypassTray.Application.Onboarding;
using BypassTray.Application.Settings;
using BypassTray.Ipc.Endpoint;

namespace BypassTray.App.ViewModels;

/// <summary>
/// Мастер первого запуска: логика шагов — OnboardingController (Application),
/// окно — тонкое (WizardWindow). Данные шагов собираются здесь через ComponentLocator
/// и ICoreGateway (прямых обращений к сокету из обработчиков нет).
/// </summary>
public sealed class WizardViewModel : INotifyPropertyChanged
{
    private readonly ICoreGateway _gateway;
    private readonly IComponentLocator _locator;
    private readonly ComponentInstaller _installer;
    private readonly ClientSettings _settings;
    private readonly string _defaultDataDir;
    private readonly OnboardingController _controller = new();
    private readonly CoreVersionProbe _coreVersionProbe = new();
    // Пакет C2 (п.1): версия ядра кэшируется на время мастера по пути EXE —
    // повторный «Найти снова» не запускает процесс заново; смена пути — новая проба.
    private (string? Path, string Text)? _coreVersionCache;
    private string _themeChoiceText = "Тёмная";
    private string _coreExeText = string.Empty;
    private string _coreVersionText = "версия: не определена (поиск ядра не выполнялся)";
    private string _coreStatusText = "Поиск ядра не выполнялся.";
    private string _dataDirText = string.Empty;
    private string _dataDirCheckText = string.Empty;
    private string _coreRunningText = string.Empty;
    private IReadOnlyList<WizardComponentRow> _componentRows = [];
    private IReadOnlyList<WizardCheckRow> _checkRows = [];
    private string _summaryText = string.Empty;
    private string _hintText = string.Empty;
    private string _statusText = string.Empty;
    private bool _isBusy;

    public WizardViewModel(ICoreGateway gateway, string coreDir, string dataDir, ClientSettings settings,
        IComponentLocator? locator = null, ComponentInstaller? installer = null)
    {
        _gateway = gateway;
        _settings = settings;
        _locator = locator ?? new ComponentLocator();
        _installer = installer ?? new ComponentInstaller();
        _defaultDataDir = dataDir;
        _coreExeText = settings.CoreExePath ?? string.Empty;
        _dataDirText = string.IsNullOrWhiteSpace(settings.CoreDir) ? dataDir : settings.CoreDir;
        _themeChoiceText = settings.Theme == "light" ? "Светлая" : "Тёмная";

        NextCommand = new RelayCommand(async () => await RunNextAsync(), () => !IsBusy);
        BackCommand = new RelayCommand(Back, () => !IsBusy);
        SkipCommand = new RelayCommand(Skip, () => !IsBusy);
        FinishCommand = new RelayCommand(Finish, () => !IsBusy);
        RescanCoreCommand = new RelayCommand(async () => await ScanCoreAsync(), () => !IsBusy);
        PickCoreExeCommand = new RelayCommand(() => PickCoreExeRequested?.Invoke(), () => !IsBusy);
        ChangeDataDirCommand = new RelayCommand(() => ChangeDataDirRequested?.Invoke(), () => !IsBusy);
        CheckConnectionCommand = new RelayCommand(async () => await RunCheckConnectionAsync(), () => !IsBusy);
        AdoptComponentCommand = new RelayCommandParam<string>(async id => await RunAdoptAsync(id), _ => !IsBusy);
        PickComponentFileCommand = new RelayCommandParam<string>(id => PickComponentFileRequested?.Invoke(id), _ => !IsBusy);
        DownloadComponentCommand = new RelayCommandParam<string>(async id => await RunDownloadAsync(id), _ => !IsBusy);
        OpenModulesCommand = new RelayCommand(() => OpenModulesRequested?.Invoke(), () => true);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<string>? ThemeChanged;
    public event Action? Finished;
    public event Action? PickCoreExeRequested;
    public event Action? ChangeDataDirRequested;
    public event Action<string>? PickComponentFileRequested;
    public event Action? OpenModulesRequested;

    /// <summary>
    /// Пакет C2 (п.4): мастер завершён кнопкой «Открыть Bypass Tray» (Finish), а не «Пропустить».
    /// App по этому флагу инициирует подключение к ядру после мастера; при пропуске — прежнее
    /// поведение (подключение не инициируется).
    /// </summary>
    public bool CompletedViaFinish { get; private set; }

    public IReadOnlyList<OnboardingStepInfo> Steps => OnboardingController.Steps;

    public OnboardingStep CurrentStep => _controller.Current;
    public string StepTitle => OnboardingController.Steps.First(s => s.Step == _controller.Current).Title;
    public bool CanGoBack => _controller.CanGoBack;
    public bool CanGoNext => _controller.CanGoNext;
    public bool CanSkip => _controller.CanSkip;

    public string ThemeChoiceText
    {
        get => _themeChoiceText;
        set
        {
            if (SetField(ref _themeChoiceText, value))
                ThemeChanged?.Invoke(value == "Светлая" ? "light" : "dark");
        }
    }

    public string CoreExeText
    {
        get => _coreExeText;
        set => SetField(ref _coreExeText, value);
    }

    public string CoreVersionText
    {
        get => _coreVersionText;
        private set => SetField(ref _coreVersionText, value);
    }

    public string CoreStatusText
    {
        get => _coreStatusText;
        private set => SetField(ref _coreStatusText, value);
    }

    public string DataDirText
    {
        get => _dataDirText;
        set
        {
            if (SetField(ref _dataDirText, value))
                _ = ProbeDataDirAsync();
        }
    }

    /// <summary>Результат проверки доступности каталога данных (папка/права) и следующий шаг.</summary>
    public string DataDirCheckText
    {
        get => _dataDirCheckText;
        private set => SetField(ref _dataDirCheckText, value);
    }

    /// <summary>Проверка доступности каталога: существует/создаётся, права на запись.</summary>
    private async Task ProbeDataDirAsync()
    {
        var path = DataDirText;
        if (string.IsNullOrWhiteSpace(path))
        {
            DataDirCheckText = string.Empty;
            return;
        }
        var result = await Task.Run(() => DataDirProbe.Probe(path));
        DataDirCheckText = DataDirProbe.Describe(result);
    }

    public string CoreRunningText
    {
        get => _coreRunningText;
        private set => SetField(ref _coreRunningText, value);
    }

    public IReadOnlyList<WizardComponentRow> ComponentRows
    {
        get => _componentRows;
        private set => SetField(ref _componentRows, value);
    }

    public IReadOnlyList<WizardCheckRow> CheckRows
    {
        get => _checkRows;
        private set => SetField(ref _checkRows, value);
    }

    public string SummaryText
    {
        get => _summaryText;
        private set => SetField(ref _summaryText, value);
    }

    public string HintText
    {
        get => _hintText;
        private set => SetField(ref _hintText, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetField(ref _statusText, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetField(ref _isBusy, value);
    }

    public RelayCommand NextCommand { get; }
    public RelayCommand BackCommand { get; }
    public RelayCommand SkipCommand { get; }
    public RelayCommand FinishCommand { get; }
    public RelayCommand RescanCoreCommand { get; }
    public RelayCommand PickCoreExeCommand { get; }
    public RelayCommand ChangeDataDirCommand { get; }
    public RelayCommand CheckConnectionCommand { get; }
    public RelayCommandParam<string> AdoptComponentCommand { get; }
    public RelayCommandParam<string> PickComponentFileCommand { get; }
    public RelayCommandParam<string> DownloadComponentCommand { get; }
    public RelayCommand OpenModulesCommand { get; }

    private void RaiseStepChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentStep)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StepTitle)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanGoBack)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanGoNext)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanSkip)));
    }

    private void Back()
    {
        _controller.Back();
        StatusText = string.Empty; // статус старого шага не всплывает на новом
        RaiseStepChanged();
    }

    private void Skip()
    {
        _controller.Skip();
        // «Пропустить» — тоже завершение мастера: OnboardingCompleted=true и сохранение,
        // иначе мастер показывался бы при каждом запуске (правило: пока не завершён/пропущен).
        // CompletedViaFinish не ставится: после пропуска подключение к ядру не инициируется (п.4).
        if (CurrentStep == OnboardingStep.Done && !_settings.OnboardingCompleted)
        {
            ApplyWizardSettings();
            _controller.Finish(_settings, () => Finished?.Invoke());
        }
        StatusText = string.Empty;
        RaiseStepChanged();
    }

    private async Task RunNextAsync()
    {
        _controller.Next();
        StatusText = string.Empty; // ошибка старого шага не всплывает на новом
        RaiseStepChanged();
        // Шаг «Ядро»: сразу проверяем доступность каталога данных (папка/права).
        if (CurrentStep == OnboardingStep.Core)
            await ProbeDataDirAsync();
        if (CurrentStep == OnboardingStep.Components && ComponentRows.Count == 0)
            await ScanComponentsAsync();
        if (CurrentStep == OnboardingStep.Done)
            BuildSummary();
    }

    private void Finish()
    {
        CompletedViaFinish = true; // п.4: App инициирует подключение к ядру после «Открыть Bypass Tray»
        ApplyWizardSettings();
        _controller.Finish(_settings, () => Finished?.Invoke());
        RaiseStepChanged();
    }

    /// <summary>Результаты мастера — в настройки: путь ядра, каталог данных, тестовый каталог
    /// и путь апдейтера (иначе главная и «Настройки» показывали бы пустые/старые значения).</summary>
    private void ApplyWizardSettings()
    {
        var updaterPath = ComponentRows.FirstOrDefault(r => r.ComponentId == ComponentCatalog.BypassUpdater)?.Path;
        WizardSettingsApplier.Apply(_settings, CoreExeText, DataDirText, _defaultDataDir, updaterPath);
    }

    /// <summary>Шаг «Ядро»: поиск bypass-manager.exe и проверка, отвечает ли демон.</summary>
    public async Task ScanCoreAsync()
    {
        IsBusy = true;
        CoreStatusText = "Поиск bypass-manager.exe…";
        try
        {
            var options = BuildOptions();
            var hit = await Task.Run(() => _locator.SearchOneAsync(ComponentCatalog.BypassManager, options, CancellationToken.None));
            if (hit.Found)
            {
                CoreExeText = hit.Path!;
                CoreVersionText = "версия: " + await ResolveCoreVersionAsync(hit) + "; источник: " + hit.SourceText;
                CoreStatusText = "Ядро найдено: " + hit.Path;
            }
            else
            {
                _coreVersionCache = null;
                CoreVersionText = "версия: не определена (ядро не найдено)";
                CoreStatusText = "bypass-manager.exe не найден — укажите его вручную.";
            }
            await CheckDaemonRespondingAsync();
        }
        catch (Exception ex)
        {
            CoreStatusText = "Поиск ядра не удался: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Пакет C2 (п.1): честная версия найденного ядра — проба «bypass-manager.exe version»
    /// (или «bypass-ctl version», если он рядом); при неудаче — причина («exe ответил ошибкой: …»),
    /// а не «нет данных» без причины. Результат кэшируется на время мастера по пути EXE.
    /// </summary>
    private async Task<string> ResolveCoreVersionAsync(ComponentHit hit)
    {
        if (_coreVersionCache is { } cache && cache.Path == hit.Path)
            return cache.Text;
        string text;
        try
        {
            var probe = await _coreVersionProbe.ProbeAsync(hit.Path!, CancellationToken.None);
            text = probe.Version
                ?? hit.Version // FileVersionInfo — запасной честный источник
                ?? "не определена (exe ответил ошибкой: " + (probe.Error ?? "нет ответа") + ")";
        }
        catch (Exception ex)
        {
            text = "не определена (exe ответил ошибкой: " + ex.Message + ")";
        }
        _coreVersionCache = (hit.Path, text);
        return text;
    }

    private async Task CheckDaemonRespondingAsync()
    {
        CoreRunningText = string.Empty;
        if (string.IsNullOrWhiteSpace(DataDirText))
            return;
        try
        {
            var info = EndpointFile.TryRead(DataDirText, out _);
            if (info is null)
                return;
            using var client = new System.Net.Sockets.TcpClient();
            using var connectTask = client.ConnectAsync(info.Host, info.Port);
            var finished = await Task.WhenAny(connectTask, Task.Delay(1200)) == connectTask;
            if (finished && client.Connected)
                CoreRunningText = "ядро уже работает (endpoint отвечает)";
        }
        catch (Exception)
        {
            CoreRunningText = string.Empty; // демон не отвечает — не утверждаем обратное
        }
    }

    /// <summary>Шаг «Компоненты»: фоновый поиск, строки таблицы.</summary>
    public async Task ScanComponentsAsync()
    {
        IsBusy = true;
        StatusText = "Поиск компонентов…";
        try
        {
            var options = BuildOptions();
            var hits = await Task.Run(() => _locator.SearchAsync(options, null, CancellationToken.None));
            ComponentRows =
            [
                .. ComponentCatalog.Primary.Concat(ComponentCatalog.Auxiliary)
                    .Select(spec => WizardComponentRows.FromHit(spec,
                        hits.FirstOrDefault(h => h.ComponentId == spec.Id) ?? ComponentHit.NotFound(spec.Id),
                        _settings)),
            ];
            StatusText = WizardComponentRows.BuildSummaryText(ComponentRows);
        }
        catch (Exception ex)
        {
            StatusText = "Поиск компонентов не удался: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Шаг «Проверка»: подключение и core.health; ошибка не блокирует переход.
    /// Пакет C2 (п.2): демон не запущен — клиент сам выполняет штатный запуск демона
    /// (тот же путь, что и «Подключиться к ядру»: предложение + PrepareResult + Launch +
    /// WaitForEndpointAsync), ждёт endpoint и выполняет проверку по-настоящему;
    /// ошибка запуска (stderr демона) — честным текстом в строке «демон».
    /// </summary>
    public async Task RunCheckConnectionAsync()
    {
        IsBusy = true;
        StatusText = "Проверка подключения…";
        var rows = new List<WizardCheckRow>();
        try
        {
            if (!_gateway.IsConnected)
            {
                try
                {
                    await _gateway.ConnectAsync(DataDirText, DataDirText, CancellationToken.None, _installer.ComponentsDirectory);
                }
                catch (CoreDaemonNotRunningException ex)
                {
                    if (!await TryLaunchDaemonAsync(rows, ex.Message, CancellationToken.None))
                    {
                        CheckRows = rows;
                        StatusText = "Демон не отвечает — можно продолжить без подключения.";
                        return;
                    }
                }
            }

            var health = await _gateway.InvokeAsync("core.health", null, CancellationToken.None);
            var readiness = health?["readiness"] as System.Text.Json.Nodes.JsonObject;
            void AddReadiness(string key, string name)
            {
                var ok = readiness?[key] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue(out bool b) && b;
                rows.Add(new WizardCheckRow(name, ok, ok ? "готово" : "не готово"));
            }
            AddReadiness("storage", "хранилище");
            AddReadiness("worker", "worker");
            AddReadiness("api", "api");

            var executor = readiness?["executor"] as System.Text.Json.Nodes.JsonObject;
            var execState = BypassTray.Ipc.Transport.JsonNodeHelpers.GetString(executor?["state"]);
            var executorReady = execState is "ready" or "ok";
            rows.Add(new WizardCheckRow("исполнитель",
                executorReady ? WizardCheckSeverity.Ok : WizardCheckSeverity.Warn,
                executorReady ? "готов" : "нет данных — необязательно для первого запуска"));

            var routing = await _gateway.InvokeAsync("routing.state", null, CancellationToken.None);
            var tun = routing?["tun"] as System.Text.Json.Nodes.JsonObject;
            var tunState = BypassTray.Ipc.Transport.JsonNodeHelpers.GetString(tun?["observed"]);
            var tunUp = tunState is "up" or "running" or "ok";
            rows.Add(new WizardCheckRow("TUN",
                tunUp ? WizardCheckSeverity.Ok : WizardCheckSeverity.Warn,
                tunUp ? "TUN доступен" : "необязательно: " + UacNotice.TunUnavailable));

            var modules = await _gateway.InvokeAsync("modules.list", null, CancellationToken.None);
            var moduleCount = (modules?["modules"] as System.Text.Json.Nodes.JsonArray)?.Count ?? 0;
            rows.Add(new WizardCheckRow("модули",
                moduleCount > 0 ? WizardCheckSeverity.Ok : WizardCheckSeverity.Warn,
                moduleCount > 0
                    ? $"модулей в ядре: {moduleCount}"
                    : "необязательно: модули обхода можно установить позже (экран «Модули»)"));

            CheckRows = rows;
            StatusText = "Проверка завершена: "
                + rows.Count(r => r.Severity == WizardCheckSeverity.Ok) + " готово, "
                + rows.Count(r => r.Severity == WizardCheckSeverity.Warn) + " необязательно (⚠), "
                + rows.Count(r => r.Severity == WizardCheckSeverity.Error) + " ошибок.";
        }
        catch (Exception ex)
        {
            rows.Add(new WizardCheckRow("подключение", false, "Не удалось проверить: " + ex.Message));
            CheckRows = rows;
            StatusText = "Проверка не удалась — можно продолжить без подключения.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Пакет C2 (п.2): запуск демона, если он не запущен — штатный путь «Подключиться к ядру»:
    /// путь найденного EXE — в шлюз (предложение запуска), RelaunchDaemonAsync выполняет
    /// BuildProposal + PrepareResult + Launch + WaitForEndpointAsync и подключение.
    /// Ошибка запуска (включая stderr демона) — честным текстом в строке «демон».
    /// </summary>
    private async Task<bool> TryLaunchDaemonAsync(List<WizardCheckRow> rows, string notRunningReason, CancellationToken cancellationToken)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(CoreExeText))
                _gateway.UpdateCoreExePath(CoreExeText);
            await _gateway.RelaunchDaemonAsync(cancellationToken);
            if (_gateway.IsConnected)
                return true;
            rows.Add(new WizardCheckRow("демон", false,
                "Запуск демона не дал подключения (" + notRunningReason + ")."));
            return false;
        }
        catch (Exception launchEx)
        {
            rows.Add(new WizardCheckRow("демон", false, "Не удалось запустить демон: " + launchEx.Message));
            return false;
        }
    }

    private void BuildSummary()
    {
        SummaryText =
            $"ядро: {(string.IsNullOrWhiteSpace(CoreExeText) ? "не найдено" : CoreExeText)}\n"
            + $"каталог данных: {DataDirText}\n"
            + WizardComponentRows.BuildSummaryText(ComponentRows);
        // Пакет 4: мастер профиль не создаёт — явно сказать, где создаётся профиль маршрутизации
        // и что профиль подключения (активный сеанс) им не меняется.
        HintText = _gateway.IsConnected
            ? "Профиль маршрутизации создайте в разделе «Маршруты → Профили» и выберите узел на «Узлы VPN». "
                + "Мастер профиль не создавал; профиль подключения (активный сеанс) не меняется."
            : "Каталог узлов пуст: подготовьте nodes.json в каталоге данных; профиль маршрутизации — "
                + "в разделе «Маршруты → Профили» (профиль подключения не меняется).";
    }

    /// <summary>
    /// «Использовать»: источник ищется честно (пакет C2, п.3) — «найдено на ПК»/«каталог
    /// компонентов приложения»/«комплект ядра» по факту поиска; «ручной выбор» остаётся
    /// только за «Указать файл…» (ComponentFilePickedAsync).
    /// </summary>
    public async Task RunAdoptAsync(string componentId)
    {
        var row = ComponentRows.FirstOrDefault(r => r.ComponentId == componentId);
        if (row?.Path is null)
            return;
        IsBusy = true;
        try
        {
            await _installer.AdoptAsync(
                new ComponentHit(componentId, true, row.Path, row.Source, row.Version, null, null),
                _settings, null, CancellationToken.None);
            await ScanComponentsAsync();
        }
        catch (ComponentInstallException ex)
        {
            StatusText = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunDownloadAsync(string componentId)
    {
        IsBusy = true;
        try
        {
            await _installer.DownloadAsync(componentId, _settings,
                new Progress<ComponentInstallProgress>(p => StatusText = p.Message), CancellationToken.None);
            await ScanComponentsAsync();
        }
        catch (ComponentInstallException ex)
        {
            StatusText = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Файл, выбранный вручную на шаге компонентов.</summary>
    public async Task ComponentFilePickedAsync(string componentId, string path)
    {
        IsBusy = true;
        try
        {
            await _installer.AdoptAsync(
                new ComponentHit(componentId, true, path, ComponentSource.Manual, null,
                    File.Exists(path) ? new FileInfo(path).Length : null, null),
                _settings, null, CancellationToken.None);
            await ScanComponentsAsync();
        }
        catch (ComponentInstallException ex)
        {
            StatusText = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private ComponentSearchOptions BuildOptions() => new()
    {
        AppDirectories = [AppContext.BaseDirectory],
        ComponentsDirectory = _installer.ComponentsDirectory,
        CoreExePath = string.IsNullOrWhiteSpace(_coreExeText) ? _settings.CoreExePath : _coreExeText,
        PathDirectories = ComponentSearchRoots.PathDirectories(),
        TypicalDirectories = ComponentSearchRoots.TypicalDirectories(),
        MaxDepth = 2,
        ProbeVersions = true,
    };

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}