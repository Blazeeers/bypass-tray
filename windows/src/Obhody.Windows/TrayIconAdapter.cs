using System.Runtime.InteropServices;
using Obhody.Domain;
using LinkState = Obhody.Domain.LinkState;
using WinForms = System.Windows.Forms;

namespace Obhody.Windows;

/// <summary>
/// Системный трей через NotifyIcon в изолированном адаптере. Правое меню —
/// текущее состояние, узел, подключение, аварийное отключение и выход.
/// Один и тот же статус, что на графе: адаптер получает снимок из контроллера.
/// </summary>
public sealed class TrayIconAdapter : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly WinForms.ContextMenuStrip _menu;
    private readonly WinForms.ToolStripMenuItem _stateItem;
    private readonly WinForms.ToolStripMenuItem _nodeItem;
    private readonly WinForms.ToolStripMenuItem _panicItem;
    private readonly SessionBridge _bridge;

    public event Action? OpenRequested;
    public event Action? ExitRequested;

    public TrayIconAdapter(SessionBridge bridge)
    {
        _bridge = bridge;
        _menu = new WinForms.ContextMenuStrip();
        _stateItem = new WinForms.ToolStripMenuItem("Состояние: неизвестно");
        _nodeItem = new WinForms.ToolStripMenuItem("Узел: —");
        _panicItem = new WinForms.ToolStripMenuItem("Отключить всё");
        var openItem = new WinForms.ToolStripMenuItem("Открыть Обходы");
        var exitItem = new WinForms.ToolStripMenuItem("Выйти из интерфейса");

        openItem.Click += (_, _) => OpenRequested?.Invoke();
        exitItem.Click += (_, _) => ExitRequested?.Invoke();
        _panicItem.Click += (_, _) => _bridge.RequestPanicDisable();

        _menu.Items.Add(_stateItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(_nodeItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(_panicItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(openItem);
        _menu.Items.Add(exitItem);

        _icon = new WinForms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Shield,
            Text = "Обходы",
            Visible = true,
            ContextMenuStrip = _menu,
        };
        _icon.DoubleClick += (_, _) => OpenRequested?.Invoke();
    }

    /// <summary>Обновление меню из снимка. Вызывается из потока UI.</summary>
    public void Update(SnapshotLink link)
    {
        _stateItem.Text = link.State switch
        {
            LinkState.Connected => "Состояние: " + DescribeSession(link.Snapshot),
            LinkState.Disconnected => "Нет связи с ядром" + (link.LastSeenAt is { } t ? $" (снимок {t:HH:mm:ss})" : ""),
            _ => "Соединение…",
        };
        _nodeItem.Text = "Узел: " + (link.Snapshot?.EffectiveWorkingNode ?? "—");
        _panicItem.Enabled = link.State == LinkState.Connected;
    }

    private static string DescribeSession(CoreSnapshot? snapshot) => snapshot?.Session switch
    {
        SessionState.Running => "работает",
        SessionState.Stopped => "остановлено",
        SessionState.Degraded => "degraded",
        SessionState.Starting => "запускается",
        SessionState.Stopping => "останавливается",
        SessionState.Recovery => "восстановление",
        _ => "неизвестно",
    };

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
    }
}

/// <summary>Мост между треем и контроллером сеанса без ссылок на UI.</summary>
public sealed class SessionBridge
{
    private readonly Action<SnapshotLink> _updateTray;
    private readonly Func<Task> _panic;

    public SessionBridge(Action<SnapshotLink> updateTray, Func<Task> panic)
    {
        _updateTray = updateTray;
        _panic = panic;
    }

    public void Publish(SnapshotLink link) => _updateTray(link);

    public void RequestPanicDisable() => _ = _panic();
}