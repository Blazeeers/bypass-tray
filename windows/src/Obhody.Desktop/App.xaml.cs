using System.IO;
using System.Windows;
using Obhody.Application;
using Obhody.Desktop.ViewModels;
using Obhody.Windows;

namespace Obhody.Desktop;

public partial class App : System.Windows.Application, IDisposable
{
    public void Dispose()
    {
        _gateway?.Dispose();
        _controller?.Dispose();
        _tray?.Dispose();
        _singleInstance?.Dispose();
        GC.SuppressFinalize(this);
    }
    private const string DataDirArgument = "--data-dir";
    private const string TrayOnlyArgument = "--tray-only";

    private SingleInstance? _singleInstance;
    private SessionController? _controller;
    private ReconnectingGateway? _gateway;
    private TrayIconAdapter? _tray;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = new SingleInstance();
        if (!_singleInstance.IsPrimary)
        {
            SingleInstance.SignalActivate();
            Shutdown();
            return;
        }

        var dataDir = ResolveDataDir(e.Args);
        if (Environment.GetEnvironmentVariable("OBHODY_LINK_TRACE") == "1")
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "obhody-link.log"),
                $"startup args=[{string.Join("|", e.Args)}] dataDir={dataDir}\n");
        }

        SessionController? controller = null;
        _gateway = new ReconnectingGateway(
            dataDir,
            onConnected: () =>
            {
                controller!.OnConnected();
                _ = controller.RefreshSnapshotAsync(CancellationToken.None);
            },
            onDisconnected: () => controller!.OnDisconnected())
        {
            OnProfileEvent = (instanceId, seq) => controller?.HandleEvent(instanceId, seq),
        };
        controller = new SessionController(_gateway);
        _controller = controller;

        // Трей обновляется из потока шлюза: WinForms-меню требует поток UI.
        _controller.LinkChanged += link => Dispatcher.BeginInvoke(() => _tray?.Update(link));
        _tray = new TrayIconAdapter(new SessionBridge(
            updateTray: _ => { },
            panic: () => controller.PanicDisableAsync(CancellationToken.None)));
        _tray.OpenRequested += ShowMainWindow;
        _tray.ExitRequested += () => Shutdown();

        // Канал активации работает в фоновом потоке: окно создаётся только
        // в потоке UI.
        SingleInstance.StartActivationListener(() => Dispatcher.Invoke(ShowMainWindow));
        _gateway.Start();

        // Запуск в трей не создаёт главное окно (план, фаза 01).
        if (!e.Args.Contains(TrayOnlyArgument, StringComparer.Ordinal))
        {
            ShowMainWindow();
        }
    }

    private static string ResolveDataDir(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == DataDirArgument)
            {
                return args[i + 1];
            }
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "Obhody", "profile");
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is not null)
        {
            _mainWindow.Activate();
            return;
        }

        var viewModel = new MainViewModel(_controller!);
        _mainWindow = new MainWindow(viewModel);
        _mainWindow.Closed += (_, _) =>
        {
            _mainWindow = null;
            viewModel.Dispose();
        };
        _mainWindow.Show();
        _mainWindow.Activate();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _gateway?.CancelAndDispose();
        _controller?.Dispose();
        _tray?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}