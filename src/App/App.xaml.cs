using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using MessageBox = System.Windows.MessageBox;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Components;
using BypassTray.Application.Navigation;
using BypassTray.Application.Onboarding;
using BypassTray.Application.Scenarios;
using BypassTray.Application.Settings;
using BypassTray.Application.SingleInstance;
using BypassTray.App.ViewModels;

namespace BypassTray.App;

public partial class App : System.Windows.Application
{
    private Mutex? _instanceMutex;
    private EventWaitHandle? _activationEvent;
    private CancellationTokenSource? _activationLoop;
    private TrayIcon? _tray;
    private MainWindow? _window;
    private BypassTray.App.Views.DashboardBuilderWindow? _builderWindow;
    private MainViewModel? _viewModel;
    private JsonClientSettingsStore _settingsStore = null!;
    private ClientSettings _settings = null!;
    private ICoreGateway _gateway = null!;
    private IComponentLocator _componentLocator = null!;
    private ComponentInstaller _componentInstaller = null!;
    private bool _exiting;
    private bool _startupCompleted;
    private bool _settingsFileExisted;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Глобальная защита UI: необработанное исключение не закрывает приложение,
        // а показывается в «Последняя ошибка» (маскированное, без стека с токенами).
        UnhandledErrorGuard.ErrorReported = message => _viewModel?.ReportUnhandledError(message);
        DispatcherUnhandledException += (_, args) =>
        {
            UnhandledErrorGuard.Report(args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            UnhandledErrorGuard.Report(args.ExceptionObject as Exception
                ?? new InvalidOperationException(args.ExceptionObject?.ToString() ?? "неизвестная ошибка"));
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            args.SetObserved();
            UnhandledErrorGuard.Report(args.Exception);
        };

        _settingsStore = new JsonClientSettingsStore(JsonClientSettingsStore.DefaultDirectory);
        _settingsFileExisted = File.Exists(_settingsStore.FilePath);
        _settings = _settingsStore.Load();
        // Этап 3А: старые Enabled/Order один раз развернуть в вид «Моя главная» (резервная копия
        // файла — до миграции). Миграция — только для существующей установки (в файле есть секция
        // Dashboard); новая установка получает «Простой». Повреждённый файл не трогаем.
        if (_settingsFileExisted && !_settingsStore.LastLoadCorrupted && _settingsStore.LegacyDashboardPresent
            && DashboardMigrator.NeedsMigration(_settings.Dashboard))
        {
            _settingsStore.Backup(".pre-layouts.bak");
            DashboardMigrator.Migrate(_settings.Dashboard);
            _settingsStore.Save(_settings);
        }
        ApplyTheme(_settings.Theme);

        // Каталог ядра по умолчанию — generic-каталог приложения (без путей конкретной машины).
        var coreDir = _settings.CoreDir ?? DefaultDataDir;
        var testDir = _settings.TestDir ?? coreDir;

        // Один экземпляр на каталог: именованный Mutex по нормализованному пути.
        _instanceMutex = new Mutex(true, InstanceKey.MutexName(coreDir), out bool createdNew);
        if (!createdNew)
        {
            TryActivateExisting(coreDir);
            MessageBox.Show(
                "Экземпляр Bypass Tray для этого каталога уже запущен. Окно первого экземпляра активировано.",
                "Bypass Tray", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _activationEvent = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceKey.ActivationEventName(coreDir));
        _activationLoop = new CancellationTokenSource();
        var token = _activationLoop.Token;
        _ = Task.Run(() => ActivationLoopAsync(token));

        // Пакет C1: файловый журнал клиента (%LOCALAPPDATA%\BypassTray\logs): запуск, версия,
        // аргументы; ошибки подключения/запуска демона, stderr, смены сеанса и RPC-ошибки
        // пишет шлюз. Секреты не логируются (аргументы запуска демона токена не содержат).
        var clientLog = new BypassTray.Diagnostics.Logging.ClientFileLog();
        clientLog.Info($"запуск Bypass Tray; версия {System.Reflection.Assembly.GetExecutingAssembly().GetName().Version}; "
            + $"аргументы: {string.Join(' ', Environment.GetCommandLineArgs())}");
        _gateway = new CoreGateway(new SystemClock(), coreExePath: _settings.CoreExePath, log: clientLog);
        // Путь апдейтера: из настроек; иначе — рядом с бинарём ядра (bypass-updater.exe).
        var updaterExePath = _settings.UpdaterExePath;
        if (string.IsNullOrEmpty(updaterExePath) && !string.IsNullOrEmpty(_settings.CoreExePath))
        {
            var candidate = Path.Combine(Path.GetDirectoryName(_settings.CoreExePath) ?? string.Empty,
                BypassTray.Application.Scenarios.UpdaterClient.UpdaterExeFileName);
            updaterExePath = File.Exists(candidate) ? candidate : null;
        }
        _componentLocator = new ComponentLocator(new RegistryUninstallReader(), new FileVersionVersionProber());
        _componentInstaller = new ComponentInstaller();
        _viewModel = new MainViewModel(_gateway, coreDir, testDir, updaterExePath, _settings,
            _componentLocator, _componentInstaller);
        _viewModel.ThemeChanged += theme =>
        {
            ApplyTheme(theme);
            _settings.Theme = theme;
            _settingsStore.Save(_settings);
        };
        // Экран «Настройки»: сохранение виджетов/разделов/поведения — в тот же файл.
        _viewModel.SettingsChanged += () => _settingsStore.Save(_settings);
        _viewModel.OpenWizardRequested += ShowWizard;
        // Этап 3А: конструктор главной («Настроить главную») — модальное окно поверх главного.
        _viewModel.OpenDashboardBuilderRequested += ShowDashboardBuilder;

        _window = new MainWindow
        {
            DataContext = _viewModel,
            Width = Math.Max(_settings.WindowWidth, 1000),
            Height = Math.Max(_settings.WindowHeight, 680),
        };
        _window.Show();
        _viewModel.IsWindowVisible = true;

        // «Запускать свёрнутым в трей»: окно скрыто сразу после старта.
        if (_settings.StartMinimizedToTray)
        {
            _window.Hide();
            _viewModel.IsWindowVisible = false;
        }

        // Мастер первого запуска: OnboardingCompleted != true — показывать (независимо от
        // заполненности путей), один раз до завершения/пропуска; отдельным окном поверх главного.
        // Пакет 5: автоподключение к уже работающему ядру — только если мастер не требуется
        // (мастер важнее): одна фоновая попытка без окна и без UAC; отмена — при выходе.
        if (OnboardingRules.ShouldShow(_settings, _settingsFileExisted))
            ShowWizard();
        else
            _ = _viewModel.TryAutoConnectAsync();

        // Закрытие окна (крестик): свернуть в трей либо выйти (настройка «Настройки»).
        _window.Closing += OnWindowClosing;

        // Явные команды по намерению: «Подключиться» в трее больше не вызывает toggle —
        // при running/degraded он не может остановить сеанс (P0 из docs/ui-plan.md).
        _tray = new TrayIcon(
            open: ShowWindow,
            connectCore: () => _viewModel!.ConnectCoreCommand.Execute(null),
            startSession: () => _viewModel!.StartSessionCommand.Execute(null),
            stopSession: () => _viewModel!.StopSessionCommand.Execute(null),
            exit: () => RequestExit());

        _gateway.SnapshotChanged += _ => UpdateTray();
        UpdateTray();
        _startupCompleted = true;
    }

    private Task ActivationLoopAsync(CancellationToken token)
    {
        ActivationLoop.Run(_activationEvent!, token, () => Dispatcher.BeginInvoke(ShowWindow));
        return Task.CompletedTask;
    }

    private static void TryActivateExisting(string coreDir)
    {
        try
        {
            if (EventWaitHandle.OpenExisting(InstanceKey.ActivationEventName(coreDir)) is { } handle)
                handle.Set();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            // Первый экземпляр уже завершился — просто выходим.
        }
    }

    private void ShowWindow()
    {
        if (_window is null)
            return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized)
            _window.WindowState = WindowState.Normal;
        _window.Activate();
        if (_viewModel is not null)
            _viewModel.IsWindowVisible = true;
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_exiting)
            return;
        if (!_settings.MinimizeToTrayOnClose)
        {
            // «Закрыть окно → выйти»: соединение остаётся (как «Да» в меню «Выйти»).
            _exiting = true;
            Shutdown();
            return;
        }
        e.Cancel = true;
        _window!.Hide();
        if (_viewModel is not null)
            _viewModel.IsWindowVisible = false; // опрос графа останавливается при скрытом окне
    }

    /// <summary>Выход: «Оставить соединение» / «Отключить и выйти» / «Отмена».</summary>
    private async void RequestExit()
    {
        var answer = MessageBox.Show(
            "Выйти из Bypass Tray?\n\n" +
            "«Да» — оставить соединение: приложение закроется, ядро не останавливается.\n" +
            "«Нет» — сначала команда stop ядру, затем выход.\n" +
            "«Отмена» — не выходить.",
            "Bypass Tray — выход", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

        if (answer == MessageBoxResult.Cancel)
            return;

        _exiting = true;
        if (answer == MessageBoxResult.No)
        {
            try
            {
                await _gateway.StopAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Не удалось остановить ядро: " + ex.Message,
                    "Bypass Tray", MessageBoxButton.OK, MessageBoxImage.Warning);
                _exiting = false;
                return;
            }
        }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _exiting = true;
        _activationLoop?.Cancel();
        _viewModel?.CancelConnectPass(); // пакет 5: идущая автопопытка подключения отменяется
        _activationEvent?.Dispose();
        _instanceMutex?.Dispose();
        _tray?.Dispose();

        // Второй экземпляр (завершился до создания окна) настройки не перезаписывает.
        if (_startupCompleted && _window is not null && _viewModel is not null)
        {
            _settings.WindowWidth = (int)Math.Round(_window.ActualWidth);
            _settings.WindowHeight = (int)Math.Round(_window.ActualHeight);
            _settingsStore.Save(_settings);
        }
        base.OnExit(e);
    }

    /// <summary>%LOCALAPPDATA%\BypassTray\data — каталог данных по умолчанию (generic).</summary>
    private static string DefaultDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BypassTray", "data");

    /// <summary>Мастер первого запуска (первый запуск и «Настройки» → «Запустить мастер настройки»).</summary>
    private void ShowWizard()
    {
        var wizardVm = new WizardViewModel(_gateway, _viewModel?.CoreDirText ?? string.Empty, DefaultDataDir, _settings,
            _componentLocator, _componentInstaller);
        wizardVm.ThemeChanged += theme =>
        {
            ApplyTheme(theme);
            _settings.Theme = theme;
        };
        var wizard = new WizardWindow { DataContext = wizardVm, Owner = _window };
        wizardVm.Finished += () =>
        {
            ApplyWizardPaths();
            _settingsStore.Save(_settings);
            _window?.Show();
            // Пакет C2 (п.4): после «Открыть Bypass Tray» клиент сам инициирует подключение
            // к ядру (демон не запущен — штатный путь запуска с предложением и подтверждением);
            // после «Пропустить» — прежнее поведение (подключение не инициируется).
            if (wizardVm.CompletedViaFinish)
                _ = _viewModel?.ConnectAfterWizardAsync();
            // «Открыть Bypass Tray» / «Пропустить» закрывают мастер: окно не остаётся в списке окон.
            wizard.Close();
        };
        wizardVm.OpenModulesRequested += () =>
        {
            ShowWindow();
            _viewModel?.Navigate(ScreenCatalog.ById(ScreenId.Modules));
        };
        wizard.Closed += (_, _) =>
        {
            if (_viewModel is not null)
                _viewModel.IsWindowVisible = _window is { IsVisible: true };
        };
        wizard.Show();
        _ = wizardVm.ScanCoreAsync();
    }

    /// <summary>Мастер записал найденные пути в настройки — применить к уже созданным объектам:
    /// путь EXE ядра (предложение запуска демона) и поля каталогов главного окна/«Настройки».</summary>
    private void ApplyWizardPaths()
    {
        _gateway.UpdateCoreExePath(_settings.CoreExePath);
        if (_viewModel is { } vm)
        {
            vm.SetCoreDir(_settings.CoreDir ?? string.Empty);
            vm.SetTestDir(_settings.TestDir ?? string.Empty);
            vm.SetCoreExePath(_settings.CoreExePath ?? string.Empty);
            vm.SetUpdaterExePath(_settings.UpdaterExePath ?? string.Empty);
        }
    }

    /// <summary>Конструктор главной (этап 3А): одно окно — повторный запрос активирует существующее;
    /// «Готово» — атомарное применение копии, «Отмена» — прежний вид.</summary>
    private void ShowDashboardBuilder()
    {
        if (_viewModel is not { } vm)
            return;
        if (_builderWindow is { } open)
        {
            // Повторный запрос: активировать существующее окно, черновик открытого не сбрасывать.
            if (open.WindowState == WindowState.Minimized)
                open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }
        if (vm.DashboardBuilder is not { } builder)
            return;
        var window = new BypassTray.App.Views.DashboardBuilderWindow
        {
            Owner = _window,
            DataContext = builder,
        };
        _builderWindow = window;
        builder.SaveRequested += (layouts, activeId, draft) => vm.ApplyBuilderDraft(layouts, activeId, draft);
        builder.CloseRequested += window.Close;
        builder.RefreshProfilesRequested += () => vm.RefreshProfilesCommand.Execute(null);
        window.Closed += (_, _) =>
        {
            _builderWindow = null;
            vm.ResetDashboardBuilder(); // черновик выбрасывается — следующий запрос создаст новый конструктор
        };
        window.Show();
    }

    /// <summary>Смена темы: замена словаря палитры (dark|light) на лету.</summary>
    private void ApplyTheme(string theme)
    {
        var source = theme == "light" ? "Theme/Theme.Light.xaml" : "Theme/Theme.Dark.xaml";
        var merged = Resources.MergedDictionaries;
        var current = merged.FirstOrDefault(d =>
            d.Source is { } s && s.OriginalString.StartsWith("Theme/Theme.", StringComparison.Ordinal));
        if (current?.Source?.OriginalString == source)
            return;
        if (current is not null)
            merged.Remove(current);
        merged.Add(new ResourceDictionary { Source = new Uri(source, UriKind.Relative) });
    }

    private void UpdateTray()
    {
        if (_tray is null || _viewModel is null)
            return;
        var core = _viewModel.Badges.Count > 0 ? _viewModel.Badges[0].Display : "Ядро: ?";
        _tray.SetTooltip($"Bypass Tray — {core} — {_gateway.Source}");
        _tray.Refresh(_viewModel.BuildSessionPresentation());
    }
}