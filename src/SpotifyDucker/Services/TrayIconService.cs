using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using SpotifyDucker.Models;

namespace SpotifyDucker.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _toggleItem;
    private readonly ToolStripMenuItem _modeDuckItem;
    private readonly ToolStripMenuItem _modePauseItem;
    private readonly ToolStripMenuItem _modeFadePauseItem;

    private readonly Icon _iconActive;
    private readonly Icon _iconDucking;
    private readonly Icon _iconDisabled;

    private DuckerPhase _lastIconPhase = (DuckerPhase)(-1);
    private bool _disposed;

    public event Action? OpenRequested;
    public event Action? ToggleEnabledRequested;
    public event Action<DuckerMode>? ModeChangeRequested;
    public event Action? ExitRequested;

    public TrayIconService()
    {
        _iconActive = CreateStatusIcon(Color.FromArgb(29, 185, 84), ducked: false);   // Spotify green
        _iconDucking = CreateStatusIcon(Color.FromArgb(245, 158, 11), ducked: true); // Studio amber
        _iconDisabled = CreateStatusIcon(Color.FromArgb(113, 113, 122), ducked: false); // Muted zinc

        var menu = new ContextMenuStrip();

        var openItem = new ToolStripMenuItem("Open Spotify Ducker");
        openItem.Font = new Font(openItem.Font, FontStyle.Bold);
        openItem.Click += (_, _) => OpenRequested?.Invoke();

        _toggleItem = new ToolStripMenuItem("Pause Ducker (Ctrl+Alt+D)");
        _toggleItem.Click += (_, _) => ToggleEnabledRequested?.Invoke();

        var modeMenu = new ToolStripMenuItem("Mode");
        _modeDuckItem = new ToolStripMenuItem("Smooth Duck");
        _modeDuckItem.Click += (_, _) => ModeChangeRequested?.Invoke(DuckerMode.SmoothDuck);

        _modePauseItem = new ToolStripMenuItem("Auto Pause / Resume");
        _modePauseItem.Click += (_, _) => ModeChangeRequested?.Invoke(DuckerMode.AutoPause);

        _modeFadePauseItem = new ToolStripMenuItem("Fade & Pause");
        _modeFadePauseItem.Click += (_, _) => ModeChangeRequested?.Invoke(DuckerMode.FadeAndPause);

        modeMenu.DropDownItems.Add(_modeDuckItem);
        modeMenu.DropDownItems.Add(_modePauseItem);
        modeMenu.DropDownItems.Add(_modeFadePauseItem);

        var exitItem = new ToolStripMenuItem("Quit (Restore Spotify)");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        menu.Items.Add(openItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_toggleItem);
        menu.Items.Add(modeMenu);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = _iconActive,
            Text = "Spotify Ducker — Ready",
            Visible = true,
            ContextMenuStrip = menu
        };

        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke();
    }

    public void UpdateState(DuckerStateSnapshot snapshot)
    {
        if (_disposed) return;

        bool isDuckingOrPaused = snapshot.Phase is DuckerPhase.DuckingOut or DuckerPhase.Ducked or DuckerPhase.Paused or DuckerPhase.Holding or DuckerPhase.FadingIn;

        if (_lastIconPhase != snapshot.Phase)
        {
            _lastIconPhase = snapshot.Phase;
            _notifyIcon.Icon = !snapshot.IsEnabled
                ? _iconDisabled
                : isDuckingOrPaused
                    ? _iconDucking
                    : _iconActive;
        }

        _toggleItem.Text = snapshot.IsEnabled
            ? "Disable Ducker (Ctrl+Alt+D)"
            : "Enable Ducker (Ctrl+Alt+D)";

        _modeDuckItem.Checked = snapshot.Mode == DuckerMode.SmoothDuck;
        _modePauseItem.Checked = snapshot.Mode == DuckerMode.AutoPause;
        _modeFadePauseItem.Checked = snapshot.Mode == DuckerMode.FadeAndPause;

        string statusText = snapshot.Phase switch
        {
            DuckerPhase.Disabled => "Spotify Ducker — Disabled",
            DuckerPhase.DuckingOut or DuckerPhase.Ducked => $"Spotify Ducker — Ducking ({snapshot.TriggerAppName ?? "Editor"})",
            DuckerPhase.Paused => $"Spotify Ducker — Paused ({snapshot.TriggerAppName ?? "Editor"})",
            DuckerPhase.Holding => $"Spotify Ducker — Resuming in {snapshot.HoldRemainingSeconds:0.0}s",
            DuckerPhase.FadingIn => "Spotify Ducker — Restoring volume...",
            _ => snapshot.SpotifyDetected ? "Spotify Ducker — Watching" : "Spotify Ducker — Waiting for Spotify"
        };

        // NotifyIcon.Text limit is 63 characters on Windows
        if (statusText.Length > 63)
            statusText = statusText[..60] + "...";
        _notifyIcon.Text = statusText;
    }

    public void ShowBalloon(string title, string text)
    {
        if (_disposed) return;
        _notifyIcon.ShowBalloonTip(2000, title, text, ToolTipIcon.Info);
    }

    private static Icon CreateStatusIcon(Color accent, bool ducked)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            // Dark circular badge with colored ring
            using var bgBrush = new SolidBrush(Color.FromArgb(20, 20, 26));
            using var ringPen = new Pen(accent, 3f);
            g.FillEllipse(bgBrush, 2, 2, 28, 28);
            g.DrawEllipse(ringPen, 2.5f, 2.5f, 27, 27);

            // Equalizer bars (low when ducked, tall when normal)
            using var barBrush = new SolidBrush(accent);
            int[] heights = ducked ? [6, 9, 5] : [11, 17, 13];
            int[] xs = [9, 14, 19];
            for (int i = 0; i < 3; i++)
            {
                int h = heights[i];
                int y = 24 - h;
                g.FillRectangle(barBrush, xs[i], y, 4, h);
            }
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            // Clone so we can safely destroy the native handle
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _iconActive.Dispose();
        _iconDucking.Dispose();
        _iconDisabled.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
