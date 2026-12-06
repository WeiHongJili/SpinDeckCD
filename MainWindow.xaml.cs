using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TrayDeck.Audio;
using TrayDeck.Models;
using TrayDeck.Services;

using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfDataFormats = System.Windows.DataFormats;
using WpfDragDropEffects = System.Windows.DragDropEffects;
using WpfDragEventArgs = System.Windows.DragEventArgs;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfMessageBox = System.Windows.MessageBox;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfPoint = System.Windows.Point;
using WpfRectangle = System.Windows.Shapes.Rectangle;

namespace TrayDeck;

public partial class MainWindow : Window
{
    private const int WM_DEVICECHANGE = 0x0219;
    private const int DBT_DEVICEARRIVAL = 0x8000;
    private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;
    private const int DBT_DEVTYP_VOLUME = 0x00000002;
    private const int VuSegmentCount = 8;

    private readonly CdAudioEngine _engine = new();
    private readonly MetadataService _metadata = new();
    private readonly AlbumLibraryService _library = new();
    private readonly GlobalHotkeyManager _hotkeys = new();
    private readonly TrayManager _tray = new();
    private readonly AppSettings _settings;

    private readonly DispatcherTimer _uiTimer;
    private readonly List<WpfRectangle> _vuLeftSegments = new();
    private readonly List<WpfRectangle> _vuRightSegments = new();

    private LibraryWindow? _libraryWindow;
    private CancellationTokenSource? _metadataCts;
    private CancellationTokenSource? _ripCts;
    private HwndSource? _hwndSource;
    private DateTime _lastRenderTime = DateTime.UtcNow;

    private double _discAngle;
    private double _discVelocity; // deg/sec with realistic spin-up/coast-down inertia
    private double _marqueeOffset;
    private double _marqueePauseTimer = 1.4;
    private string _currentMarqueeText = string.Empty;
    private string? _transientStatus;
    private DateTime _transientStatusUntil;

    private float _smoothedVuL;
    private float _smoothedVuR;

    private bool _showRemainingTime;
    private bool _isSeeking;
    private bool _suppressVolumeEvent = true;
    private bool _suppressTrackSelectEvent = true;
    private bool _isExiting;

    private WpfBrush _lcdInkBrush = new SolidColorBrush(WpfColor.FromRgb(31, 40, 18));
    private WpfBrush _lcdDimBrush = new SolidColorBrush(WpfColor.FromArgb(42, 31, 40, 18));

    private sealed class TrackRowViewModel
    {
        public int Index { get; init; }
        public string NumberLabel { get; init; } = string.Empty;
        public string DisplayTitle { get; init; } = string.Empty;
        public string DurationText { get; init; } = string.Empty;
        public WpfBrush AccentBrush { get; init; } = WpfBrushes.Gray;
        public WpfBrush TitleBrush { get; init; } = WpfBrushes.White;
        public FontWeight TitleWeight { get; init; } = FontWeights.Normal;
    }

    public MainWindow()
    {
        _settings = SettingsService.Load();
        InitializeComponent();

        BuildVuMeterSegments();
        ApplySavedSettings();

        _engine.StateChanged += () => Dispatcher.BeginInvoke(() =>
        {
            RefreshAllUi();
            _libraryWindow?.RefreshExternalState();
        });
        _engine.DiscChanged += disc => Dispatcher.BeginInvoke(() => OnDiscChanged(disc));
        _engine.StatusMessage += msg => Dispatcher.BeginInvoke(() => ShowTransientStatus(msg, 3.0));

        WireTrayEvents();
        WireHotkeyEvents();

        _uiTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _uiTimer.Tick += (_, _) => UpdatePlaybackProgressUi();

        SourceInitialized += MainWindow_SourceInitialized;
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        Closed += MainWindow_Closed;
        LocationChanged += (_, _) => SaveWindowLocation();
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(DeviceChangeWndProc);
        _hotkeys.Attach(hwnd, _settings.GlobalHotkeysEnabled);
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        CompositionTarget.Rendering += OnCompositionRendering;
        _uiTimer.Start();

        _engine.Initialize();
        if (!string.IsNullOrWhiteSpace(_settings.LastDriveLetter) &&
            _engine.AvailableDrives.Contains(_settings.LastDriveLetter))
        {
            _engine.SelectDrive(_settings.LastDriveLetter);
        }

        RefreshAllUi();
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        CompositionTarget.Rendering -= OnCompositionRendering;
        _uiTimer.Stop();
        _ripCts?.Cancel();
        _ripCts?.Dispose();
        _metadataCts?.Cancel();
        _metadataCts?.Dispose();
        _libraryWindow?.Close();
        _hwndSource?.RemoveHook(DeviceChangeWndProc);
        _hotkeys.Dispose();
        _tray.Dispose();
        _engine.Dispose();
        _metadata.Dispose();
        SettingsService.Save(_settings);
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        System.Windows.Application.Current?.Shutdown();
    }

    private void BuildVuMeterSegments()
    {
        VuLeftPanel.Children.Clear();
        VuRightPanel.Children.Clear();
        _vuLeftSegments.Clear();
        _vuRightSegments.Clear();

        for (int i = 0; i < VuSegmentCount; i++)
        {
            var rL = new WpfRectangle { Width = 3.5, Height = 3.5, RadiusX = 0.6, RadiusY = 0.6, Margin = new Thickness(0, 0, 1.5, 0), Fill = _lcdDimBrush };
            var rR = new WpfRectangle { Width = 3.5, Height = 3.5, RadiusX = 0.6, RadiusY = 0.6, Margin = new Thickness(0, 0, 1.5, 0), Fill = _lcdDimBrush };
            _vuLeftSegments.Add(rL);
            _vuRightSegments.Add(rR);
            VuLeftPanel.Children.Add(rL);
            VuRightPanel.Children.Add(rR);
        }
    }

    private void ApplySavedSettings()
    {
        Topmost = _settings.AlwaysOnTop;
        UpdatePinVisual();

        _suppressVolumeEvent = true;
        VolumeSlider.Value = Math.Clamp(_settings.Volume * 100.0, 0, 100);
        _suppressVolumeEvent = false;
        _suppressTrackSelectEvent = false;
        _engine.SetVolume(_settings.Volume);
        if (_settings.Muted)
            _engine.ToggleMute();

        ApplyLcdTheme(_settings.LcdTheme);

        // Position safely inside virtual screen (default: bottom-right desktop corner)
        double virtLeft = SystemParameters.VirtualScreenLeft;
        double virtTop = SystemParameters.VirtualScreenTop;
        double virtRight = virtLeft + SystemParameters.VirtualScreenWidth;
        double virtBottom = virtTop + SystemParameters.VirtualScreenHeight;

        if (_settings.WindowLeft.HasValue && _settings.WindowTop.HasValue &&
            _settings.WindowLeft.Value >= virtLeft - 50 && _settings.WindowLeft.Value <= virtRight - 100 &&
            _settings.WindowTop.Value >= virtTop - 20 && _settings.WindowTop.Value <= virtBottom - 80)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = _settings.WindowLeft.Value;
            Top = _settings.WindowTop.Value;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            var work = SystemParameters.WorkArea;
            Left = Math.Max(work.Left + 20, work.Right - Width - 20);
            Top = Math.Max(work.Top + 20, work.Bottom - 230);
        }
    }

    private void SaveWindowLocation()
    {
        if (WindowState == WindowState.Normal && IsVisible)
        {
            _settings.WindowLeft = Left;
            _settings.WindowTop = Top;
        }
    }

    private void WireTrayEvents()
    {
        _tray.ToggleWindowRequested += () => Dispatcher.BeginInvoke(ToggleWindowVisibility);
        _tray.PlayPauseRequested += () => Dispatcher.BeginInvoke(_engine.TogglePlayPause);
        _tray.PrevRequested += () => Dispatcher.BeginInvoke(_engine.PreviousTrack);
        _tray.NextRequested += () => Dispatcher.BeginInvoke(() => _engine.NextTrack(true));
        _tray.StopRequested += () => Dispatcher.BeginInvoke(_engine.Stop);
        _tray.EjectRequested += () => Dispatcher.BeginInvoke(_engine.Eject);
        _tray.TogglePinRequested += () => Dispatcher.BeginInvoke(TogglePin);
        _tray.ToggleHotkeysRequested += () => Dispatcher.BeginInvoke(ToggleGlobalHotkeys);
        _tray.SelectDriveRequested += drv => Dispatcher.BeginInvoke(() =>
        {
            _settings.LastDriveLetter = drv;
            SettingsService.Save(_settings);
            _engine.SelectDrive(drv);
        });
        _tray.OpenLibraryRequested += () => Dispatcher.BeginInvoke(OpenLibraryWindow);
        _tray.ShowHotkeyHelpRequested += () => Dispatcher.BeginInvoke(ShowHotkeyHelp);
        _tray.ExitRequested += () => Dispatcher.BeginInvoke(ExitApplication);
    }

    private void WireHotkeyEvents()
    {
        _hotkeys.HotkeyPressed += action => Dispatcher.BeginInvoke(() =>
        {
            switch (action)
            {
                case HotkeyAction.PlayPause:
                    _engine.TogglePlayPause();
                    break;
                case HotkeyAction.PreviousTrack:
                    _engine.PreviousTrack();
                    break;
                case HotkeyAction.NextTrack:
                    _engine.NextTrack(true);
                    break;
                case HotkeyAction.VolumeUp:
                    _engine.AdjustVolume(0.05f);
                    SyncVolumeSliderFromEngine();
                    ShowTransientStatus($"VOL {(int)Math.Round(_engine.Volume * 100)}%", 1.4);
                    break;
                case HotkeyAction.VolumeDown:
                    _engine.AdjustVolume(-0.05f);
                    SyncVolumeSliderFromEngine();
                    ShowTransientStatus($"VOL {(int)Math.Round(_engine.Volume * 100)}%", 1.4);
                    break;
                case HotkeyAction.Eject:
                    _engine.Eject();
                    break;
                case HotkeyAction.ToggleVisibility:
                    ToggleWindowVisibility();
                    break;
            }
        });
    }

    /// <summary>
    /// Detects physical CD insertion & ejection in real time via Windows WM_DEVICECHANGE.
    /// </summary>
    private IntPtr DeviceChangeWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_DEVICECHANGE)
        {
            int evt = wParam.ToInt32();
            if ((evt == DBT_DEVICEARRIVAL || evt == DBT_DEVICEREMOVECOMPLETE) && lParam != IntPtr.Zero)
            {
                int devType = Marshal.ReadInt32(lParam, 4);
                if (devType == DBT_DEVTYP_VOLUME)
                {
                    Dispatcher.BeginInvoke(async () =>
                    {
                        await Task.Delay(evt == DBT_DEVICEARRIVAL ? 900 : 250);
                        _engine.RefreshDrives();
                        // If playing a local library album and no physical disc was inserted, don't interrupt it
                        _engine.ScanCurrentDrive(keepLocalAlbumIfEmpty: evt == DBT_DEVICEREMOVECOMPLETE);
                        RefreshAllUi();
                        _libraryWindow?.RefreshExternalState();
                    });
                }
            }
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// 60fps animation tick: physical disc spin inertia, smooth LCD marquee scrolling, and VU meter decay.
    /// </summary>
    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        DateTime now = DateTime.UtcNow;
        double dt = Math.Clamp((now - _lastRenderTime).TotalSeconds, 0.001, 0.1);
        _lastRenderTime = now;

        // 1. Realistic CD spin-up & coast-down physics (also spins faster during ripping!)
        double targetVelocity = _engine.State switch
        {
            PlaybackState.Playing => 98.0,
            PlaybackState.Ripping => 210.0,
            _ => 0.0
        };
        double accel = targetVelocity > 0 ? 155.0 : 120.0;
        if (_discVelocity < targetVelocity)
            _discVelocity = Math.Min(targetVelocity, _discVelocity + accel * dt);
        else if (_discVelocity > targetVelocity)
            _discVelocity = Math.Max(targetVelocity, _discVelocity - accel * dt);

        if (_discVelocity > 0.1)
        {
            _discAngle = (_discAngle + _discVelocity * dt) % 360.0;
            DiscRotateTransform.Angle = _discAngle;
        }

        // 2. Smooth LCD Marquee scrolling
        double textWidth = LcdMarqueeText.ActualWidth;
        double viewWidth = MarqueeCanvas.ActualWidth;
        if (textWidth > viewWidth + 2 && viewWidth > 10)
        {
            if (_marqueePauseTimer > 0)
            {
                _marqueePauseTimer -= dt;
            }
            else
            {
                _marqueeOffset += 26.0 * dt;
                double maxScroll = textWidth - viewWidth + 14;
                if (_marqueeOffset >= maxScroll)
                {
                    _marqueeOffset = 0;
                    _marqueePauseTimer = 1.8;
                }
            }
            Canvas.SetLeft(LcdMarqueeText, -_marqueeOffset);
        }
        else
        {
            _marqueeOffset = 0;
            Canvas.SetLeft(LcdMarqueeText, 0);
        }

        // 3. Smooth Retro Segmented VU Meter
        float targetL = _engine.LeftLevel;
        float targetR = _engine.RightLevel;
        _smoothedVuL = targetL > _smoothedVuL ? targetL : Math.Max(0f, _smoothedVuL - (float)(2.8 * dt));
        _smoothedVuR = targetR > _smoothedVuR ? targetR : Math.Max(0f, _smoothedVuR - (float)(2.8 * dt));

        int activeL = (int)Math.Round(_smoothedVuL * VuSegmentCount);
        int activeR = (int)Math.Round(_smoothedVuR * VuSegmentCount);
        for (int i = 0; i < VuSegmentCount; i++)
        {
            _vuLeftSegments[i].Fill = i < activeL ? _lcdInkBrush : _lcdDimBrush;
            _vuRightSegments[i].Fill = i < activeR ? _lcdInkBrush : _lcdDimBrush;
        }
    }

    private void OnDiscChanged(CdDiscInfo? disc)
    {
        _metadataCts?.Cancel();
        _metadataCts?.Dispose();
        _metadataCts = null;

        ApplyCoverArtToUi(disc?.CoverArtPath);

        if (disc != null)
        {
            _library.UpsertDisc(disc);
        }

        RefreshAllUi();
        _libraryWindow?.RefreshExternalState();

        if (disc != null && !disc.IsLocalAlbum)
        {
            FetchMetadataForDiscAsync(disc, forceRefresh: false);
        }
    }

    private async void FetchMetadataForDiscAsync(CdDiscInfo disc, bool forceRefresh)
    {
        _metadataCts?.Cancel();
        _metadataCts?.Dispose();
        var cts = new CancellationTokenSource();
        _metadataCts = cts;

        ShowTransientStatus("正在連網搜尋專輯資訊與封面...", 5.0);
        try
        {
            bool found = await _metadata.PopulateDiscMetadataAsync(
                disc,
                forceRefresh,
                onPartialUpdate: () => Dispatcher.BeginInvoke(() =>
                {
                    if (cts.IsCancellationRequested || _engine.CurrentDisc != disc)
                        return;
                    _library.UpsertDisc(disc);
                    ApplyCoverArtToUi(disc.CoverArtPath);
                    RefreshAllUi();
                    _libraryWindow?.RefreshExternalState();
                }),
                ct: cts.Token);

            if (cts.IsCancellationRequested || _engine.CurrentDisc != disc)
                return;

            if (found)
            {
                _library.UpsertDisc(disc);
                ApplyCoverArtToUi(disc.CoverArtPath);
                ShowTransientStatus($"已載入：{disc.AlbumTitle}", 2.5);
            }
            else if (forceRefresh)
            {
                ShowTransientStatus("線上資料庫查無此光碟資訊", 2.8);
            }

            RefreshAllUi();
            _libraryWindow?.RefreshExternalState();
        }
        catch
        {
            // Ignore cancellation/network errors
        }
    }

    private void OpenLibraryWindow()
    {
        if (_engine.CurrentDisc != null && !_engine.CurrentDisc.IsLocalAlbum)
        {
            _library.UpsertDisc(_engine.CurrentDisc);
        }

        if (_libraryWindow != null && _libraryWindow.IsLoaded)
        {
            if (_libraryWindow.WindowState == WindowState.Minimized)
                _libraryWindow.WindowState = WindowState.Normal;
            _libraryWindow.Show();
            _libraryWindow.Activate();
            _libraryWindow.RefreshExternalState();
            return;
        }

        _libraryWindow = new LibraryWindow(
            _library,
            () => _engine.CurrentDisc,
            () => _engine.IsRipping,
            PlayAlbumFromLibrary,
            () => _ = StartRipCurrentDiscAsync(),
            CancelRip,
            (discId, newCoverPath) =>
            {
                if (_engine.CurrentDisc != null &&
                    string.Equals(_engine.CurrentDisc.DiscId, discId, StringComparison.Ordinal))
                {
                    _engine.CurrentDisc.CoverArtPath = newCoverPath;
                    ApplyCoverArtToUi(newCoverPath);
                }
            });

        _libraryWindow.Closed += (_, _) => _libraryWindow = null;
        _libraryWindow.Show();
        _libraryWindow.Activate();
    }

    private void PlayAlbumFromLibrary(LibraryAlbumEntry entry, int trackIndex)
    {
        if (_engine.IsRipping)
        {
            ShowTransientStatus("正在存入 CD，請稍候...", 2.5);
            return;
        }

        var active = _engine.CurrentDisc;
        if (active != null && !active.IsLocalAlbum &&
            string.Equals(active.DiscId, entry.DiscId, StringComparison.Ordinal))
        {
            _engine.PlayTrack(Math.Clamp(trackIndex, 0, Math.Max(0, active.Tracks.Count - 1)), 0);
            ShowAndActivate();
            return;
        }

        var playable = _library.BuildPlayableDisc(entry);
        if (playable != null)
        {
            _engine.LoadLocalAlbum(playable, trackIndex, autoPlay: true);
            ShowAndActivate();
        }
        else
        {
            ShowTransientStatus("找不到本機音檔，請放入實體光碟", 2.8);
        }
    }

    private async Task StartRipCurrentDiscAsync()
    {
        if (_engine.IsRipping)
            return;

        var disc = _engine.CurrentDisc;
        if (disc == null || disc.IsLocalAlbum)
        {
            ShowTransientStatus("請先放入實體音樂 CD 才能存入本機", 2.8);
            return;
        }

        string destFolder = _library.BuildDestinationFolderForDisc(disc);

        _ripCts?.Cancel();
        _ripCts?.Dispose();
        var cts = new CancellationTokenSource();
        _ripCts = cts;

        DrawerRipPanel.Visibility = Visibility.Visible;
        DrawerRipBar.Value = 0;
        DrawerRipText.Text = "準備擷取無損 WAV...";

        var progress = new Progress<RipProgressInfo>(info =>
        {
            int pct = (int)Math.Round(info.OverallProgress01 * 100);
            DrawerRipBar.Value = pct;
            DrawerRipText.Text = $"存入 WAV ({info.CurrentTrackIndex}/{info.TotalTracks})：{info.TrackTitle} ({pct}%)";
            ShowTransientStatus($"存入中 {pct}% ({info.CurrentTrackIndex}/{info.TotalTracks}) {info.TrackTitle}", 3.0);
            _libraryWindow?.UpdateRipProgress(info);
        });

        try
        {
            var savedTrackPaths = await _engine.RipCurrentPhysicalDiscAsync(destFolder, progress, cts.Token);
            if (savedTrackPaths != null && savedTrackPaths.Count > 0)
            {
                _library.MarkAlbumSaved(disc, destFolder, savedTrackPaths);
                ShowTransientStatus($"✓ 已存入本機：{disc.AlbumTitle}", 4.0);
                _tray.ShowBalloon("專輯已存入本機", $"「{disc.AlbumTitle}」已存為無損 WAV，之後免放光碟也能在專輯庫播放！");
            }
        }
        catch (OperationCanceledException)
        {
            ShowTransientStatus("已取消存入本機", 2.5);
        }
        catch (Exception ex)
        {
            ShowTransientStatus($"存入失敗：{ex.Message}", 4.0);
            WpfMessageBox.Show(
                this,
                $"無法完成 CD 擷取：\n{ex.Message}",
                "存入本機失敗",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            DrawerRipPanel.Visibility = Visibility.Collapsed;
            _libraryWindow?.UpdateRipProgress(null);
            _ripCts?.Dispose();
            _ripCts = null;
            RefreshAllUi();
        }
    }

    private void CancelRip()
    {
        try
        {
            _ripCts?.Cancel();
        }
        catch { }
    }

    private void ApplyCoverArtToUi(string? coverPath)
    {
        if (!string.IsNullOrWhiteSpace(coverPath) && File.Exists(coverPath))
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(coverPath, UriKind.Absolute);
                bmp.DecodePixelWidth = 240;
                bmp.EndInit();
                bmp.Freeze();

                DiscArtImage.Source = bmp;
                DiscArtImage.Visibility = Visibility.Visible;
                DiscLabelStamp.Visibility = Visibility.Collapsed;

                DrawerCoverImage.Source = bmp;
                DrawerCoverImage.Visibility = Visibility.Visible;
                CoverPlaceholderIcon.Visibility = Visibility.Collapsed;
                return;
            }
            catch
            {
                // Fallback to silver CD surface
            }
        }

        DiscArtImage.Source = null;
        DiscArtImage.Visibility = Visibility.Collapsed;
        DiscLabelStamp.Visibility = Visibility.Visible;

        DrawerCoverImage.Source = null;
        DrawerCoverImage.Visibility = Visibility.Collapsed;
        CoverPlaceholderIcon.Visibility = Visibility.Visible;
    }

    private void RefreshAllUi()
    {
        var disc = _engine.CurrentDisc;
        var track = _engine.CurrentTrack;
        var state = _engine.State;

        // Drive badge
        if (disc?.IsLocalAlbum == true)
            DriveBadgeText.Text = string.IsNullOrWhiteSpace(disc.DriveLetter) ? "LIB" : disc.DriveLetter;
        else if (!string.IsNullOrEmpty(_engine.SelectedDrive))
            DriveBadgeText.Text = _engine.SelectedDrive;
        else
            DriveBadgeText.Text = "NO DRV";

        // Spinning disc visibility
        SpinningDiscGroup.Visibility = disc != null ? Visibility.Visible : Visibility.Collapsed;

        // Power / Play LED + Primary button LED
        switch (state)
        {
            case PlaybackState.Playing:
                StatusLed.Fill = new SolidColorBrush(WpfColor.FromRgb(140, 224, 74));
                StatusLedGlow.Color = WpfColor.FromRgb(140, 224, 74);
                StatusLedGlow.Opacity = 0.9;
                PlayLedBar.Background = new SolidColorBrush(WpfColor.FromRgb(140, 224, 74));
                PlayPauseGlyph.Text = "⏸";
                break;
            case PlaybackState.Paused:
                StatusLed.Fill = new SolidColorBrush(WpfColor.FromRgb(255, 153, 31));
                StatusLedGlow.Color = WpfColor.FromRgb(255, 153, 31);
                StatusLedGlow.Opacity = 0.85;
                PlayLedBar.Background = new SolidColorBrush(WpfColor.FromRgb(255, 153, 31));
                PlayPauseGlyph.Text = "▶";
                break;
            case PlaybackState.Ripping:
                StatusLed.Fill = new SolidColorBrush(WpfColor.FromRgb(255, 90, 54));
                StatusLedGlow.Color = WpfColor.FromRgb(255, 90, 54);
                StatusLedGlow.Opacity = 0.95;
                PlayLedBar.Background = new SolidColorBrush(WpfColor.FromRgb(255, 90, 54));
                PlayPauseGlyph.Text = "▶";
                break;
            case PlaybackState.Stopped:
                StatusLed.Fill = new SolidColorBrush(WpfColor.FromRgb(180, 169, 152));
                StatusLedGlow.Opacity = 0.2;
                PlayLedBar.Background = new SolidColorBrush(WpfColor.FromRgb(117, 107, 93));
                PlayPauseGlyph.Text = "▶";
                break;
            default:
                StatusLed.Fill = new SolidColorBrush(WpfColor.FromRgb(114, 105, 91));
                StatusLedGlow.Opacity = 0;
                PlayLedBar.Background = new SolidColorBrush(WpfColor.FromRgb(89, 83, 73));
                PlayPauseGlyph.Text = "▶";
                break;
        }

        // LCD State + Track + Mode flags
        LcdStateText.Text = state switch
        {
            PlaybackState.Playing => "▶ PLAY",
            PlaybackState.Paused => "⏸ PAUSE",
            PlaybackState.Stopped => "■ STOP",
            PlaybackState.Ripping => "💾 SAVE",
            PlaybackState.Loading => "LOAD...",
            _ => "NO DISC"
        };

        if (disc != null && track != null)
            LcdTrackText.Text = $"TRK {track.TrackNumber:D2}/{disc.Tracks.Count:D2}";
        else
            LcdTrackText.Text = "TRK --/--";

        var flags = new List<string>();
        if (disc?.IsLocalAlbum == true) flags.Add("LIB");
        if (_engine.Shuffle) flags.Add("SHF");
        if (_engine.RepeatMode == RepeatMode.All) flags.Add("RPT");
        else if (_engine.RepeatMode == RepeatMode.One) flags.Add("RPT1");
        LcdFlagsText.Text = string.Join(" ", flags);

        // Shuffle / Repeat / Mute button states
        ShuffleGlyph.Opacity = _engine.Shuffle ? 1.0 : 0.45;
        RepeatGlyph.Opacity = _engine.RepeatMode == RepeatMode.Off ? 0.45 : 1.0;
        RepeatGlyph.Text = _engine.RepeatMode == RepeatMode.One ? "🔂" : "🔁";
        MuteGlyph.Text = _engine.Muted || _engine.Volume <= 0.001f ? "🔇" : (_engine.Volume < 0.45f ? "🔉" : "🔊");
        VolumePercentText.Text = _engine.Muted ? "--" : ((int)Math.Round(_engine.Volume * 100)).ToString();

        // Rip-to-PC button state in drawer
        if (_engine.IsRipping)
        {
            RipToPcButton.Visibility = Visibility.Visible;
            RipToPcButtonText.Text = "✕ 取消存入";
        }
        else if (disc != null && !disc.IsLocalAlbum)
        {
            RipToPcButton.Visibility = Visibility.Visible;
            bool alreadySaved = _library.IsSavedLocally(disc.DiscId);
            RipToPcButtonText.Text = alreadySaved ? "✓ 重新存入" : "💾 存入本機";
        }
        else
        {
            RipToPcButton.Visibility = Visibility.Collapsed;
        }

        // Update marquee text
        UpdateMarqueeText();

        // Update Drawer album header + tracklist
        if (disc != null)
        {
            DrawerAlbumTitle.Text = disc.AlbumTitle;
            string artistLine = string.IsNullOrWhiteSpace(disc.AlbumArtist) ? "Unknown Artist" : disc.AlbumArtist;
            if (!string.IsNullOrWhiteSpace(disc.ReleaseYear))
                artistLine += $" ({disc.ReleaseYear})";
            DrawerAlbumArtist.Text = artistLine;
            DrawerSourceBadge.Text = string.IsNullOrWhiteSpace(disc.MetadataSource) ? "CD" : disc.MetadataSource.ToUpperInvariant();
            DrawerTotalTime.Text = $"{disc.Tracks.Count} 首 • {(int)disc.TotalDuration.TotalMinutes:D2}:{disc.TotalDuration.Seconds:D2}";

            var rows = new List<TrackRowViewModel>(disc.Tracks.Count);
            for (int i = 0; i < disc.Tracks.Count; i++)
            {
                var t = disc.Tracks[i];
                bool isCurrent = i == _engine.CurrentTrackIndex;
                rows.Add(new TrackRowViewModel
                {
                    Index = i,
                    NumberLabel = isCurrent && state == PlaybackState.Playing ? "▶" : $"{t.TrackNumber:D2}",
                    DisplayTitle = t.DisplayTitle,
                    DurationText = t.DurationText,
                    AccentBrush = isCurrent
                        ? new SolidColorBrush(WpfColor.FromRgb(230, 161, 60))
                        : new SolidColorBrush(WpfColor.FromRgb(154, 144, 130)),
                    TitleBrush = isCurrent
                        ? WpfBrushes.White
                        : new SolidColorBrush(WpfColor.FromRgb(231, 223, 211)),
                    TitleWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Normal
                });
            }

            _suppressTrackSelectEvent = true;
            TrackListBox.ItemsSource = rows;
            if (_engine.CurrentTrackIndex >= 0 && _engine.CurrentTrackIndex < rows.Count)
            {
                TrackListBox.SelectedIndex = _engine.CurrentTrackIndex;
            }
            _suppressTrackSelectEvent = false;
        }
        else
        {
            DrawerAlbumTitle.Text = _engine.AvailableDrives.Count == 0
                ? "未偵測到實體光碟機"
                : "光碟機內無音樂光碟";
            DrawerAlbumArtist.Text = "放入 Audio CD 或按「📚 專輯庫」播放已存專輯";
            DrawerSourceBadge.Text = "EMPTY";
            DrawerTotalTime.Text = string.Empty;
            TrackListBox.ItemsSource = null;
        }

        UpdatePlaybackProgressUi();

        // Update System Tray
        _tray.UpdateState(
            state,
            disc,
            track,
            Topmost,
            _hotkeys.IsEnabled,
            _engine.AvailableDrives,
            _engine.SelectedDrive);
    }

    private void UpdatePlaybackProgressUi()
    {
        if (_transientStatus != null && DateTime.UtcNow > _transientStatusUntil)
        {
            _transientStatus = null;
            UpdateMarqueeText();
        }

        var track = _engine.CurrentTrack;
        if (track == null || _engine.State == PlaybackState.NoDisc)
        {
            LcdTimeText.Text = "00:00";
            if (!_isSeeking) SeekBarFill.Width = 0;
            return;
        }

        TimeSpan pos = _engine.CurrentPosition;
        TimeSpan dur = _engine.CurrentDuration;

        if (_showRemainingTime)
        {
            TimeSpan rem = dur > pos ? dur - pos : TimeSpan.Zero;
            LcdTimeText.Text = $"-{(int)rem.TotalMinutes:D2}:{rem.Seconds:D2}";
        }
        else
        {
            LcdTimeText.Text = $"{(int)pos.TotalMinutes:D2}:{pos.Seconds:D2}";
        }

        if (!_isSeeking && SeekBarTrack.ActualWidth > 2)
        {
            SeekBarFill.Width = Math.Max(0, (SeekBarTrack.ActualWidth - 2) * _engine.ProgressRatio);
        }
    }

    private void UpdateMarqueeText()
    {
        string text;
        if (!string.IsNullOrWhiteSpace(_transientStatus))
        {
            text = _transientStatus;
        }
        else if (_engine.CurrentDisc == null || _engine.CurrentTrack == null)
        {
            text = _engine.AvailableDrives.Count == 0
                ? "DROP AUDIO OR OPEN 📚  •  拖曳音樂檔或點此開啟專輯庫"
                : "INSERT CD OR DROP AUDIO  •  放入光碟、拖曳音樂或點此開專輯庫";
        }
        else
        {
            var disc = _engine.CurrentDisc;
            var trk = _engine.CurrentTrack;
            string artist = !string.IsNullOrWhiteSpace(trk.Artist) ? trk.Artist : disc.AlbumArtist;
            text = string.IsNullOrWhiteSpace(artist)
                ? $"{trk.DisplayTitle}  •  {disc.AlbumTitle}"
                : $"{trk.DisplayTitle}  —  {artist}  •  {disc.AlbumTitle}";
        }

        if (text != _currentMarqueeText)
        {
            _currentMarqueeText = text;
            LcdMarqueeText.Text = text;
            _marqueeOffset = 0;
            _marqueePauseTimer = 1.4;
            Canvas.SetLeft(LcdMarqueeText, 0);
        }
    }

    private void ShowTransientStatus(string message, double seconds)
    {
        _transientStatus = message;
        _transientStatusUntil = DateTime.UtcNow.AddSeconds(seconds);
        UpdateMarqueeText();
    }

    private void ApplyLcdTheme(LcdTheme theme)
    {
        _settings.LcdTheme = theme;
        WpfColor top, bottom, ink;

        switch (theme)
        {
            case LcdTheme.WarmAmber:
                top = WpfColor.FromRgb(240, 170, 70);
                bottom = WpfColor.FromRgb(214, 130, 36);
                ink = WpfColor.FromRgb(48, 20, 4);
                break;
            case LcdTheme.IceCyan:
                top = WpfColor.FromRgb(195, 186, 173);
                bottom = WpfColor.FromRgb(160, 150, 136);
                ink = WpfColor.FromRgb(29, 27, 23);
                break;
            default: // ClassicGreen
                top = WpfColor.FromRgb(178, 191, 135);
                bottom = WpfColor.FromRgb(152, 168, 106);
                ink = WpfColor.FromRgb(31, 40, 18);
                break;
        }

        LcdScreenBorder.Background = new LinearGradientBrush(top, bottom, 90.0);
        _lcdInkBrush = new SolidColorBrush(ink);
        _lcdDimBrush = new SolidColorBrush(WpfColor.FromArgb(42, ink.R, ink.G, ink.B));

        LcdStateText.Foreground = _lcdInkBrush;
        LcdTrackText.Foreground = _lcdInkBrush;
        LcdFlagsText.Foreground = _lcdInkBrush;
        LcdTimeText.Foreground = _lcdInkBrush;
        LcdMarqueeText.Foreground = _lcdInkBrush;
        SeekBarFill.Background = _lcdInkBrush;
    }

    private void SyncVolumeSliderFromEngine()
    {
        _suppressVolumeEvent = true;
        VolumeSlider.Value = Math.Clamp(_engine.Volume * 100.0, 0, 100);
        _suppressVolumeEvent = false;
        _settings.Volume = _engine.Volume;
        _settings.Muted = _engine.Muted;
    }

    private void TogglePin()
    {
        Topmost = !Topmost;
        _settings.AlwaysOnTop = Topmost;
        SettingsService.Save(_settings);
        UpdatePinVisual();
        RefreshAllUi();
    }

    private void UpdatePinVisual()
    {
        PinIcon.Opacity = Topmost ? 1.0 : 0.4;
        PinButton.Background = Topmost
            ? new SolidColorBrush(WpfColor.FromArgb(55, 230, 161, 60))
            : WpfBrushes.Transparent;
    }

    private void ToggleGlobalHotkeys()
    {
        bool next = !_hotkeys.IsEnabled;
        _hotkeys.SetEnabled(next);
        _settings.GlobalHotkeysEnabled = next;
        SettingsService.Save(_settings);
        ShowTransientStatus(next ? "全域快捷鍵：已啟用" : "全域快捷鍵：已停用", 2.0);
        RefreshAllUi();
    }

    private void HideToTray()
    {
        SaveWindowLocation();
        SettingsService.Save(_settings);
        Hide();

        if (!_settings.ShownTrayBalloon)
        {
            _settings.ShownTrayBalloon = true;
            SettingsService.Save(_settings);
            _tray.ShowBalloon("TrayDeck 已縮小至系統匣", "按 Ctrl+Alt+D 可隨時叫出視窗，或用 Ctrl+Alt+Space 播放/暫停。");
        }
    }

    private void ShowAndActivate()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void ToggleWindowVisibility()
    {
        if (IsVisible)
            HideToTray();
        else
            ShowAndActivate();
    }

    private void ShowHotkeyHelp()
    {
        WpfMessageBox.Show(
            this,
            GlobalHotkeyManager.GetCheatsheetText(),
            "TrayDeck — 快捷鍵說明",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private void ExitApplication()
    {
        if (_isExiting)
            return;
        _isExiting = true;
        Close();
    }

    // ================= UI Event Handlers =================

    private void Chassis_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Chassis_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var menu = new ContextMenu();

        var libItem = new MenuItem { Header = "📚 開啟專輯庫..." };
        libItem.Click += (_, _) => OpenLibraryWindow();
        menu.Items.Add(libItem);

        var importFolderItem = new MenuItem { Header = "📁 匯入本機專輯資料夾..." };
        importFolderItem.Click += (_, _) => ImportLocalFolderAndPlay();
        menu.Items.Add(importFolderItem);

        var importFilesItem = new MenuItem { Header = "🎵 匯入本機音樂檔案..." };
        importFilesItem.Click += (_, _) => ImportLocalFilesAndPlay();
        menu.Items.Add(importFilesItem);

        if (_engine.CurrentDisc != null && !_engine.CurrentDisc.IsLocalAlbum)
        {
            if (_engine.IsRipping)
            {
                var cancelRipItem = new MenuItem { Header = "✕ 取消存入本機" };
                cancelRipItem.Click += (_, _) => CancelRip();
                menu.Items.Add(cancelRipItem);
            }
            else
            {
                var ripItem = new MenuItem { Header = "💾 將目前 CD 存入本機 (無損 WAV)" };
                ripItem.Click += (_, _) => _ = StartRipCurrentDiscAsync();
                menu.Items.Add(ripItem);
            }
        }

        var scanItem = new MenuItem { Header = "↻ 重新掃描實體光碟機" };
        scanItem.Click += (_, _) =>
        {
            _engine.RefreshDrives();
            _engine.ScanCurrentDrive(keepLocalAlbumIfEmpty: false);
            RefreshAllUi();
        };
        menu.Items.Add(scanItem);

        if (_engine.CurrentDisc != null && !_engine.CurrentDisc.IsLocalAlbum)
        {
            var metaItem = new MenuItem { Header = "🌐 重新抓取專輯封面與曲目" };
            metaItem.Click += (_, _) => FetchMetadataForDiscAsync(_engine.CurrentDisc, forceRefresh: true);
            menu.Items.Add(metaItem);
        }

        menu.Items.Add(new Separator());

        var pinItem = new MenuItem { Header = "📌 釘選在最上層 (置頂)", IsCheckable = true, IsChecked = Topmost };
        pinItem.Click += (_, _) => TogglePin();
        menu.Items.Add(pinItem);

        var hkItem = new MenuItem { Header = "⌨ 啟用全域快捷鍵", IsCheckable = true, IsChecked = _hotkeys.IsEnabled };
        hkItem.Click += (_, _) => ToggleGlobalHotkeys();
        menu.Items.Add(hkItem);

        var helpItem = new MenuItem { Header = "❓ 快捷鍵說明..." };
        helpItem.Click += (_, _) => ShowHotkeyHelp();
        menu.Items.Add(helpItem);

        menu.Items.Add(new Separator());

        var trayItem = new MenuItem { Header = "縮小至系統匣" };
        trayItem.Click += (_, _) => HideToTray();
        menu.Items.Add(trayItem);

        var exitItem = new MenuItem { Header = "結束 TrayDeck" };
        exitItem.Click += (_, _) => ExitApplication();
        menu.Items.Add(exitItem);

        menu.IsOpen = true;
    }

    private void DiscWindow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _engine.TogglePlayPause();
    }

    private void MarqueeCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_engine.CurrentDisc == null)
        {
            OpenLibraryWindow();
        }
        else
        {
            ToggleTracklistDrawer();
        }
    }

    private void LcdTimeText_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _showRemainingTime = !_showRemainingTime;
        UpdatePlaybackProgressUi();
    }

    private void DriveBadgeButton_Click(object sender, RoutedEventArgs e)
    {
        _engine.RefreshDrives();
        if (_engine.AvailableDrives.Count > 1)
        {
            int idx = _engine.AvailableDrives.ToList().IndexOf(_engine.SelectedDrive);
            string nextDrive = _engine.AvailableDrives[(idx + 1) % _engine.AvailableDrives.Count];
            _settings.LastDriveLetter = nextDrive;
            SettingsService.Save(_settings);
            _engine.SelectDrive(nextDrive);
            ShowTransientStatus($"已切換至光碟機 {nextDrive}", 2.0);
        }
        else if (_engine.AvailableDrives.Count == 1)
        {
            _engine.ScanCurrentDrive(keepLocalAlbumIfEmpty: false);
            ShowTransientStatus($"已掃描光碟機 {_engine.SelectedDrive}", 1.8);
        }
        else
        {
            OpenLibraryWindow();
        }
        RefreshAllUi();
    }

    private void OpenLibraryButton_Click(object sender, RoutedEventArgs e) => OpenLibraryWindow();

    private void RipToPcButton_Click(object sender, RoutedEventArgs e)
    {
        if (_engine.IsRipping)
            CancelRip();
        else
            _ = StartRipCurrentDiscAsync();
    }

    private void PinButton_Click(object sender, RoutedEventArgs e) => TogglePin();

    private void DrawerButton_Click(object sender, RoutedEventArgs e) => ToggleTracklistDrawer();

    private void ToggleTracklistDrawer()
    {
        TracklistDrawer.Visibility = TracklistDrawer.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void HideToTray_Click(object sender, RoutedEventArgs e) => HideToTray();

    private void CloseApp_Click(object sender, RoutedEventArgs e) => ExitApplication();

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e) => _engine.TogglePlayPause();
    private void PrevButton_Click(object sender, RoutedEventArgs e) => _engine.PreviousTrack();
    private void NextButton_Click(object sender, RoutedEventArgs e) => _engine.NextTrack(true);
    private void StopButton_Click(object sender, RoutedEventArgs e) => _engine.Stop();
    private void EjectButton_Click(object sender, RoutedEventArgs e) => _engine.Eject();
    private void ShuffleButton_Click(object sender, RoutedEventArgs e) => _engine.ToggleShuffle();
    private void RepeatButton_Click(object sender, RoutedEventArgs e) => _engine.CycleRepeatMode();

    private void BacklightButton_Click(object sender, RoutedEventArgs e)
    {
        LcdTheme next = _settings.LcdTheme switch
        {
            LcdTheme.ClassicGreen => LcdTheme.WarmAmber,
            LcdTheme.WarmAmber => LcdTheme.IceCyan,
            _ => LcdTheme.ClassicGreen
        };
        ApplyLcdTheme(next);
        SettingsService.Save(_settings);
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        _engine.ToggleMute();
        _settings.Muted = _engine.Muted;
        SettingsService.Save(_settings);
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressVolumeEvent || _settings == null)
            return;

        float vol = (float)(e.NewValue / 100.0);
        _engine.SetVolume(vol);
        _settings.Volume = vol;
        _settings.Muted = _engine.Muted;
    }

    private void SeekBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_engine.CurrentTrack == null)
            return;

        _isSeeking = true;
        SeekBarTrack.CaptureMouse();
        UpdateSeekPreview(e.GetPosition(SeekBarTrack));
    }

    private void SeekBar_MouseMove(object sender, WpfMouseEventArgs e)
    {
        if (_isSeeking)
        {
            UpdateSeekPreview(e.GetPosition(SeekBarTrack));
        }
    }

    private void SeekBar_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isSeeking)
            return;

        e.Handled = true;
        _isSeeking = false;
        SeekBarTrack.ReleaseMouseCapture();

        double ratio = CalculateSeekRatio(e.GetPosition(SeekBarTrack));
        _engine.Seek(ratio);
    }

    private double CalculateSeekRatio(WpfPoint p)
    {
        double w = Math.Max(1.0, SeekBarTrack.ActualWidth);
        return Math.Clamp(p.X / w, 0.0, 1.0);
    }

    private void UpdateSeekPreview(WpfPoint p)
    {
        double ratio = CalculateSeekRatio(p);
        SeekBarFill.Width = Math.Max(0, (SeekBarTrack.ActualWidth - 2) * ratio);
    }

    private void TrackListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TrackListBox.SelectedItem is TrackRowViewModel row)
        {
            _engine.PlayTrack(row.Index, 0);
        }
    }

    private void TrackListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTrackSelectEvent)
            return;

        if (TrackListBox.SelectedItem is TrackRowViewModel row && row.Index != _engine.CurrentTrackIndex)
        {
            _engine.PlayTrack(row.Index, 0);
        }
    }

    private void RefreshMetadataButton_Click(object sender, RoutedEventArgs e)
    {
        if (_engine.CurrentDisc == null)
        {
            _engine.RefreshDrives();
            _engine.ScanCurrentDrive(keepLocalAlbumIfEmpty: false);
            RefreshAllUi();
            return;
        }

        if (_engine.CurrentDisc.IsLocalAlbum)
        {
            ShowTransientStatus("目前播放的是本機專輯庫檔案", 2.0);
            return;
        }

        FetchMetadataForDiscAsync(_engine.CurrentDisc, forceRefresh: true);
    }

    private void RescanDriveButton_Click(object sender, RoutedEventArgs e)
    {
        _engine.RefreshDrives();
        _engine.ScanCurrentDrive(keepLocalAlbumIfEmpty: false);
        if (_engine.CurrentDisc != null && !_engine.CurrentDisc.IsLocalAlbum)
        {
            _library.UpsertDisc(_engine.CurrentDisc);
            _libraryWindow?.RefreshExternalState();
        }
        ShowTransientStatus(_engine.CurrentDisc != null ? "已偵測到音樂光碟" : "未偵測到實體音樂光碟", 2.0);
        RefreshAllUi();
    }

    private void HotkeyHelpButton_Click(object sender, RoutedEventArgs e) => ShowHotkeyHelp();

    private void ImportLocalFolderAndPlay()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "選擇包含音樂檔案的專輯資料夾"
        };
        if (dlg.ShowDialog(this) == true)
        {
            var entry = _library.ImportLocalFolder(dlg.FolderName);
            if (entry != null)
            {
                PlayAlbumFromLibrary(entry, 0);
                ShowTransientStatus($"已匯入：{entry.AlbumTitle}", 2.5);
            }
            else
            {
                ShowTransientStatus("資料夾內找不到支援的音樂檔案", 2.8);
            }
        }
    }

    private void ImportLocalFilesAndPlay()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "選擇要播放的音樂檔案",
            Multiselect = true,
            Filter = "音樂檔案 (*.mp3;*.flac;*.m4a;*.aac;*.wav;*.wma;*.ogg)|*.mp3;*.flac;*.m4a;*.aac;*.wav;*.wma;*.ogg|所有檔案 (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
        {
            var entry = _library.ImportLocalFiles(dlg.FileNames);
            if (entry != null)
            {
                PlayAlbumFromLibrary(entry, 0);
                ShowTransientStatus($"已匯入：{entry.AlbumTitle}", 2.5);
            }
        }
    }

    private void Window_DragOver(object sender, WpfDragEventArgs e)
    {
        if (e.Data.GetDataPresent(WpfDataFormats.FileDrop))
        {
            e.Effects = WpfDragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.Effects = WpfDragDropEffects.None;
        }
    }

    private void Window_Drop(object sender, WpfDragEventArgs e)
    {
        if (!e.Data.GetDataPresent(WpfDataFormats.FileDrop))
            return;

        if (e.Data.GetData(WpfDataFormats.FileDrop) is string[] dropped && dropped.Length > 0)
        {
            var added = _library.ImportDroppedPaths(dropped);
            if (added.Count > 0)
            {
                var first = added[0];
                PlayAlbumFromLibrary(first, 0);
                ShowTransientStatus($"已匯入並播放：{first.AlbumTitle}", 2.8);
            }
            else
            {
                ShowTransientStatus("拖曳的項目不含支援的音樂檔案", 2.8);
            }
        }
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (TrackListBox.IsMouseOver)
            return;

        float delta = e.Delta > 0 ? 0.05f : -0.05f;
        _engine.AdjustVolume(delta);
        SyncVolumeSliderFromEngine();
        ShowTransientStatus($"VOL {(int)Math.Round(_engine.Volume * 100)}%", 1.2);
        e.Handled = true;
    }

    private void Window_PreviewKeyDown(object sender, WpfKeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Space:
                _engine.TogglePlayPause();
                e.Handled = true;
                break;
            case Key.Left:
                _engine.PreviousTrack();
                e.Handled = true;
                break;
            case Key.Right:
                _engine.NextTrack(true);
                e.Handled = true;
                break;
            case Key.Up:
                _engine.AdjustVolume(0.05f);
                SyncVolumeSliderFromEngine();
                e.Handled = true;
                break;
            case Key.Down:
                _engine.AdjustVolume(-0.05f);
                SyncVolumeSliderFromEngine();
                e.Handled = true;
                break;
            case Key.M:
                _engine.ToggleMute();
                e.Handled = true;
                break;
            case Key.S:
                _engine.ToggleShuffle();
                e.Handled = true;
                break;
            case Key.R:
                _engine.CycleRepeatMode();
                e.Handled = true;
                break;
            case Key.L:
                ToggleTracklistDrawer();
                e.Handled = true;
                break;
            case Key.K:
                OpenLibraryWindow();
                e.Handled = true;
                break;
            case Key.T:
                TogglePin();
                e.Handled = true;
                break;
            case Key.Escape:
                HideToTray();
                e.Handled = true;
                break;
        }
    }
}
