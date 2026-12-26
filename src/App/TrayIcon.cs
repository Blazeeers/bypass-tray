using System.Drawing;
using System.Windows.Forms;
using BypassTray.Application.State;

namespace BypassTray.App;

/// <summary>
/// Трей: иконка + подсказка состояния, меню явных команд по намерению
/// («Подключиться к ядру» / «Запустить сеанс» / «Остановить сеанс» / «Выйти»).
/// Команда не переключается на противоположную: обработчики вызывают команды VM,
/// которые повторно проверяют состояние в момент выполнения.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon = new()
    {
        Icon = SystemIcons.Application,
        Visible = true,
        Text = "Bypass Tray",
    };

    private readonly ToolStripMenuItem _connectItem;
    private readonly ToolStripMenuItem _startItem;
    private readonly ToolStripMenuItem _stopItem;

    public TrayIcon(Action open, Action connectCore, Action startSession, Action stopSession, Action exit)
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Открыть", null, (_, _) => open());
        _connectItem = (ToolStripMenuItem)menu.Items.Add("Подключиться к ядру", null, (_, _) => connectCore());
        _startItem = (ToolStripMenuItem)menu.Items.Add("Запустить сеанс", null, (_, _) => startSession());
        _stopItem = (ToolStripMenuItem)menu.Items.Add("Остановить сеанс", null, (_, _) => stopSession());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выйти", null, (_, _) => exit());
        _icon.ContextMenuStrip = menu;
        _icon.DoubleClick += (_, _) => open();
    }

    /// <summary>Обновление активности пунктов по состоянию; устаревшее меню перестраивается.</summary>
    public void Refresh(SessionStatusPresentation presentation)
    {
        var model = TrayMenuModel.Build(presentation);
        _connectItem.Enabled = model.ConnectEnabled;
        _startItem.Enabled = model.StartEnabled;
        _stopItem.Enabled = model.StopEnabled;
    }

    public void SetTooltip(string state) =>
        _icon.Text = state.Length > 63 ? state[..63] : state;

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}