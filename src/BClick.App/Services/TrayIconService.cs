using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace BClick.App.Services;

/// <summary>
/// Manages the Windows system tray NotifyIcon and quick-access context menu.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _pauseMenuItem;
    private bool _disposed;

    public event Action? ShowWindowRequested;
    public event Action? ReturnToHostRequested;
    public event Action? PauseToggleRequested;
    public event Action? LockAllRequested;
    public event Action? ScreenSaverAllRequested;
    public event Action? ExitRequested;

    public TrayIconService()
    {
        var menu = new ContextMenuStrip();

        var openItem = new ToolStripMenuItem("Open BClick");
        openItem.Font = new Font(openItem.Font, FontStyle.Bold);
        openItem.Click += (_, _) => ShowWindowRequested?.Invoke();

        var returnHostItem = new ToolStripMenuItem("Return Focus to Host");
        returnHostItem.Click += (_, _) => ReturnToHostRequested?.Invoke();

        _pauseMenuItem = new ToolStripMenuItem("Pause Sharing");
        _pauseMenuItem.Click += (_, _) => PauseToggleRequested?.Invoke();

        var lockItem = new ToolStripMenuItem("Lock All Connected PCs");
        lockItem.Click += (_, _) => LockAllRequested?.Invoke();

        var saverItem = new ToolStripMenuItem("Start Screen Saver on All");
        saverItem.Click += (_, _) => ScreenSaverAllRequested?.Invoke();

        var exitItem = new ToolStripMenuItem("Exit BClick");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        menu.Items.Add(openItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(returnHostItem);
        menu.Items.Add(_pauseMenuItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(lockItem);
        menu.Items.Add(saverItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = LoadAppIcon() ?? CreateFallbackIcon(Color.FromArgb(215, 255, 0)),
            Text = "BClick — LAN Mouse & Keyboard Sharing",
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => ShowWindowRequested?.Invoke();
    }

    public void UpdateStatus(string statusText, bool isActive, bool isPaused)
    {
        string tooltip = $"BClick — {statusText}";
        if (tooltip.Length > 63) tooltip = tooltip[..63]; // NotifyIcon 63-char Windows limit
        _notifyIcon.Text = tooltip;
        _pauseMenuItem.Text = isPaused ? "Resume Sharing" : "Pause Sharing";
    }

    public void ShowBalloon(string title, string message)
    {
        try
        {
            _notifyIcon.BalloonTipTitle = title;
            _notifyIcon.BalloonTipText = message;
            _notifyIcon.ShowBalloonTip(3000);
        }
        catch { }
    }

    private static Icon? LoadAppIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/Images/bclick.ico", UriKind.Absolute);
            var streamInfo = System.Windows.Application.GetResourceStream(uri);
            if (streamInfo?.Stream is not null)
            {
                using var s = streamInfo.Stream;
                return new Icon(s, 32, 32);
            }
        }
        catch { }
        return null;
    }

    private static Icon CreateFallbackIcon(Color accent)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var bgBrush = new SolidBrush(accent);
            g.FillEllipse(bgBrush, 2, 2, 28, 28);

            Point[] arrow =
            {
                new(11, 8),
                new(11, 23),
                new(15, 19),
                new(19, 25),
                new(22, 23),
                new(18, 17),
                new(23, 17)
            };
            using var arrowBrush = new SolidBrush(Color.FromArgb(30, 32, 34));
            g.FillPolygon(arrowBrush, arrow);
        }

        IntPtr hIcon = bmp.GetHicon();
        using var tmp = Icon.FromHandle(hIcon);
        return (Icon)tmp.Clone();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
    }
}
