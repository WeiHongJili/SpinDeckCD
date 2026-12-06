using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using SpinDeckCD.Models;

namespace SpinDeckCD.Services;

/// <summary>
/// Manages the Windows System Tray (NotifyIcon) with a custom retro CD icon and rich context menu.
/// </summary>
public sealed class TrayManager : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _playPauseItem;
    private readonly ToolStripMenuItem _pinItem;
    private readonly ToolStripMenuItem _hotkeyItem;
    private readonly ToolStripMenuItem _drivesMenu;
    private readonly Icon _trayIcon;
    private readonly IntPtr _iconHandle;

    public event Action? ToggleWindowRequested;
    public event Action? PlayPauseRequested;
    public event Action? PrevRequested;
    public event Action? NextRequested;
    public event Action? StopRequested;
    public event Action? EjectRequested;
    public event Action? TogglePinRequested;
    public event Action? ToggleHotkeysRequested;
    public event Action<string>? SelectDriveRequested;
    public event Action? OpenLibraryRequested;
    public event Action? ShowHotkeyHelpRequested;
    public event Action? ExitRequested;

    public TrayManager()
    {
        (_trayIcon, _iconHandle) = CreateRetroDiscIcon();

        _menu = new ContextMenuStrip();

        _statusItem = new ToolStripMenuItem("SpinDeck CD — 無光碟")
        {
            Enabled = false,
            Font = new Font(_menu.Font, FontStyle.Bold)
        };
        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new ToolStripSeparator());

        _playPauseItem = new ToolStripMenuItem("播放 / 暫停  (Ctrl+Alt+Space)", null, (_, _) => PlayPauseRequested?.Invoke());
        _menu.Items.Add(_playPauseItem);
        _menu.Items.Add(new ToolStripMenuItem("上一首  (Ctrl+Alt+←)", null, (_, _) => PrevRequested?.Invoke()));
        _menu.Items.Add(new ToolStripMenuItem("下一首  (Ctrl+Alt+→)", null, (_, _) => NextRequested?.Invoke()));
        _menu.Items.Add(new ToolStripMenuItem("停止", null, (_, _) => StopRequested?.Invoke()));
        _menu.Items.Add(new ToolStripMenuItem("退片  (Ctrl+Alt+E)", null, (_, _) => EjectRequested?.Invoke()));
        _menu.Items.Add(new ToolStripSeparator());

        _menu.Items.Add(new ToolStripMenuItem("顯示 / 隱藏播放器  (Ctrl+Alt+D)", null, (_, _) => ToggleWindowRequested?.Invoke()));

        _pinItem = new ToolStripMenuItem("釘選在最上層 (置頂)", null, (_, _) => TogglePinRequested?.Invoke())
        {
            CheckOnClick = false
        };
        _menu.Items.Add(_pinItem);

        _hotkeyItem = new ToolStripMenuItem("啟用全域快捷鍵", null, (_, _) => ToggleHotkeysRequested?.Invoke())
        {
            CheckOnClick = false
        };
        _menu.Items.Add(_hotkeyItem);

        _drivesMenu = new ToolStripMenuItem("光碟機");
        _menu.Items.Add(_drivesMenu);

        _menu.Items.Add(new ToolStripMenuItem("開啟專輯庫...", null, (_, _) => OpenLibraryRequested?.Invoke()));
        _menu.Items.Add(new ToolStripMenuItem("快捷鍵說明...", null, (_, _) => ShowHotkeyHelpRequested?.Invoke()));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem("結束 SpinDeck CD", null, (_, _) => ExitRequested?.Invoke()));

        _notifyIcon = new NotifyIcon
        {
            Icon = _trayIcon,
            Text = "SpinDeck CD",
            Visible = true,
            ContextMenuStrip = _menu
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                ToggleWindowRequested?.Invoke();
        };
    }

    public void UpdateState(
        PlaybackState state,
        CdDiscInfo? disc,
        CdTrackInfo? track,
        bool isPinned,
        bool hotkeysEnabled,
        IReadOnlyList<string> drives,
        string selectedDrive)
    {
        _pinItem.Checked = isPinned;
        _hotkeyItem.Checked = hotkeysEnabled;
        _playPauseItem.Text = state == PlaybackState.Playing
            ? "暫停  (Ctrl+Alt+Space)"
            : "播放  (Ctrl+Alt+Space)";

        string status;
        string tooltip;
        if (disc == null || state == PlaybackState.NoDisc)
        {
            status = "SpinDeck CD — 無光碟";
            tooltip = "SpinDeck CD — 請放入音樂光碟";
        }
        else
        {
            string prefix = state switch
            {
                PlaybackState.Playing => "▶ ",
                PlaybackState.Paused => "⏸ ",
                PlaybackState.Ripping => "💾 ",
                _ => "■ "
            };
            string trackLabel = track != null ? $"{track.TrackNumber:D2}. {track.DisplayTitle}" : disc.AlbumTitle;
            status = $"{prefix}{trackLabel}";
            tooltip = $"SpinDeck CD\n{status}";
        }

        _statusItem.Text = status.Length > 48 ? status[..45] + "..." : status;
        // Windows NotifyIcon.Text has a strict 63-char limit
        _notifyIcon.Text = tooltip.Length > 63 ? tooltip[..60] + "..." : tooltip;

        // Rebuild drives submenu
        _drivesMenu.DropDownItems.Clear();
        if (drives.Count == 0)
        {
            _drivesMenu.DropDownItems.Add(new ToolStripMenuItem("（未偵測到實體光碟機）") { Enabled = false });
        }
        else
        {
            foreach (string drv in drives)
            {
                string captured = drv;
                var item = new ToolStripMenuItem($"光碟機 ({drv})", null, (_, _) => SelectDriveRequested?.Invoke(captured))
                {
                    Checked = string.Equals(drv, selectedDrive, StringComparison.OrdinalIgnoreCase) && disc?.IsLocalAlbum != true
                };
                _drivesMenu.DropDownItems.Add(item);
            }
        }
    }

    public void ShowBalloon(string title, string message)
    {
        _notifyIcon.BalloonTipTitle = title;
        _notifyIcon.BalloonTipText = message;
        _notifyIcon.BalloonTipIcon = ToolTipIcon.Info;
        _notifyIcon.ShowBalloonTip(2500);
    }

    private static (Icon icon, IntPtr handle) CreateRetroDiscIcon()
    {
        try
        {
            var res = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/SpinDeckCD;component/Assets/SpinDeckCD.ico", UriKind.Absolute));
            if (res?.Stream != null)
            {
                using var stream = res.Stream;
                return (new Icon(stream, new Size(32, 32)), IntPtr.Zero);
            }
        }
        catch
        {
            // Fall back to procedural icon if resource is unavailable
        }

        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        // Metallic disc outer body
        using (var bgBrush = new LinearGradientBrush(
            new Rectangle(1, 1, 30, 30),
            Color.FromArgb(240, 245, 250),
            Color.FromArgb(120, 134, 150),
            45f))
        {
            g.FillEllipse(bgBrush, 1, 1, 30, 30);
        }

        // Subtle iridescent rainbow sheen arc
        using (var penCyan = new Pen(Color.FromArgb(140, 70, 220, 235), 4f))
        using (var penPink = new Pen(Color.FromArgb(120, 240, 120, 210), 3.5f))
        using (var penAmber = new Pen(Color.FromArgb(120, 250, 200, 90), 3f))
        {
            g.DrawArc(penCyan, 6, 6, 20, 20, 200, 75);
            g.DrawArc(penPink, 6, 6, 20, 20, 25, 70);
            g.DrawArc(penAmber, 7, 7, 18, 18, 110, 45);
        }

        // Rim highlight
        using (var rimPen = new Pen(Color.FromArgb(220, 45, 50, 58), 1.5f))
        {
            g.DrawEllipse(rimPen, 1.5f, 1.5f, 29, 29);
        }

        // Inner clamping ring & spindle hole
        using (var ringBrush = new SolidBrush(Color.FromArgb(180, 225, 230, 236)))
        {
            g.FillEllipse(ringBrush, 10, 10, 12, 12);
        }
        using (var holeBrush = new SolidBrush(Color.FromArgb(255, 28, 32, 38)))
        {
            g.FillEllipse(holeBrush, 12.5f, 12.5f, 7, 7);
        }

        IntPtr hIcon = bmp.GetHicon();
        Icon icon = (Icon)Icon.FromHandle(hIcon).Clone();
        DestroyIcon(hIcon);
        return (icon, IntPtr.Zero);
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _trayIcon.Dispose();
        if (_iconHandle != IntPtr.Zero)
            DestroyIcon(_iconHandle);
    }
}
