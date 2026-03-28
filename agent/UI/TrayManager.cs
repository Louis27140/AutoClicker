using System.Drawing;
using System.Windows.Forms;

namespace AutoClicker.Agent.UI;

/// <summary>
/// System-tray icon with context menu.
/// Menu: Show/Hide window | Exit
/// </summary>
public sealed class TrayManager : IDisposable
{
    private readonly NotifyIcon      _tray;
    private readonly AgentWindow     _window;
    private readonly ToolStripMenuItem _miToggleWindow;

    public TrayManager(AgentWindow window)
    {
        _window = window;

        _miToggleWindow = new ToolStripMenuItem("Hide window", null, OnToggleWindow);
        var miExit      = new ToolStripMenuItem("Exit",        null, OnExit);

        var header = new ToolStripMenuItem("AutoClicker Agent") { Enabled = false };

        var menu = new ContextMenuStrip();
        menu.Items.Add(header);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_miToggleWindow);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(miExit);

        _tray = new NotifyIcon
        {
            Icon             = BuildIcon(),
            Text             = "AutoClicker Agent",
            ContextMenuStrip = menu,
            Visible          = true,
        };
        _tray.DoubleClick += (_, _) => ShowWindow();

        _window.IsVisibleChanged += (_, _) => RefreshLabel();
    }

    // ── Handlers ─────────────────────────────────────────────────────────────

    private void OnToggleWindow(object? s, EventArgs e)
    {
        if (_window.IsVisible) HideWindow(); else ShowWindow();
    }

    private void OnExit(object? s, EventArgs e) =>
        _window.Dispatcher.Invoke(() => _window.ExitApplication());

    // ── Helpers ───────────────────────────────────────────────────────────────

    private void ShowWindow()
    {
        _window.Dispatcher.Invoke(() =>
        {
            _window.Show();
            _window.WindowState = System.Windows.WindowState.Normal;
            _window.Activate();
        });
        RefreshLabel();
    }

    private void HideWindow()
    {
        _window.Dispatcher.Invoke(() => _window.Hide());
        RefreshLabel();
    }

    private void RefreshLabel() =>
        _miToggleWindow.Text = _window.IsVisible ? "Hide window" : "Show window";

    private static Icon BuildIcon()
    {
        using var bmp = new Bitmap(16, 16);
        using var g   = Graphics.FromImage(bmp);
        g.Clear(Color.FromArgb(30, 30, 46));
        using var pen = new SolidBrush(Color.FromArgb(137, 180, 250));
        Point[] bolt = [new(9,1), new(4,8), new(8,8), new(6,15), new(12,7), new(8,7)];
        g.FillPolygon(pen, bolt);
        var hIcon = bmp.GetHicon();
        var icon  = Icon.FromHandle(hIcon);
        var clone = (Icon)icon.Clone();
        NativeMethods.DestroyIcon(hIcon);
        return clone;
    }

    public void Dispose()
    {
        _tray.Visible = false;
        _tray.Dispose();
    }

    private static class NativeMethods
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        internal static extern bool DestroyIcon(nint handle);
    }
}
