using System.Drawing;
using System.Windows.Forms;

namespace BypassTray.App;

/// <summary>Трей: иконка + подсказка состояния, меню «Открыть/Подключиться/Остановить/Выйти».</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon = new()
    {
        Icon = SystemIcons.Application,
        Visible = true,
        Text = "Bypass Tray",
    };

    public TrayIcon(Action open, Action connect, Action stop, Action exit)
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Открыть", null, (_, _) => open());
        menu.Items.Add("Подключиться", null, (_, _) => connect());
        menu.Items.Add("Остановить", null, (_, _) => stop());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выйти", null, (_, _) => exit());
        _icon.ContextMenuStrip = menu;
        _icon.DoubleClick += (_, _) => open();
    }

    public void SetTooltip(string state) =>
        _icon.Text = state.Length > 63 ? state[..63] : state;

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}