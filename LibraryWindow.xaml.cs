using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TrayDeck.Models;
using TrayDeck.Services;

using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfDataFormats = System.Windows.DataFormats;
using WpfDragDropEffects = System.Windows.DragDropEffects;
using WpfDragEventArgs = System.Windows.DragEventArgs;
using WpfMessageBox = System.Windows.MessageBox;

namespace TrayDeck;

public partial class LibraryWindow : Window
{
    private enum FilterKind
    {
        All,
        LocalOnly,
        PhysicalOnly
    }

    private sealed class AlbumCardViewModel
    {
        public required LibraryAlbumEntry Entry { get; init; }
        public string AlbumTitle { get; init; } = string.Empty;
        public string Subtitle { get; init; } = string.Empty;
        public BitmapImage? CoverImage { get; init; }
        public Visibility CoverVisibility => CoverImage != null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility PlaceholderVisibility => CoverImage == null ? Visibility.Visible : Visibility.Collapsed;
        public string BadgeText { get; init; } = string.Empty;
        public WpfBrush BadgeBackground { get; init; } = WpfBrushes.Transparent;
        public WpfBrush BadgeForeground { get; init; } = WpfBrushes.White;
        public WpfBrush CardBackground { get; init; } = WpfBrushes.Transparent;
        public WpfBrush CardBorder { get; init; } = WpfBrushes.Transparent;
    }

    private readonly AlbumLibraryService _library;
    private readonly Func<CdDiscInfo?> _getActiveDisc;
    private readonly Func<bool> _isRipping;
    private readonly Action<LibraryAlbumEntry, int> _onPlayAlbum;
    private readonly Action _onRipCurrentDisc;
    private readonly Action _onCancelRip;
    private readonly Action<string, string>? _onCoverUpdated;

    private FilterKind _filter = FilterKind.All;
    private string _searchQuery = string.Empty;
    private string? _selectedDiscId;

    public LibraryWindow(
        AlbumLibraryService library,
        Func<CdDiscInfo?> getActiveDisc,
        Func<bool> isRipping,
        Action<LibraryAlbumEntry, int> onPlayAlbum,
        Action onRipCurrentDisc,
        Action onCancelRip,
        Action<string, string>? onCoverUpdated = null)
    {
        InitializeComponent();

        _library = library;
        _getActiveDisc = getActiveDisc;
        _isRipping = isRipping;
        _onPlayAlbum = onPlayAlbum;
        _onRipCurrentDisc = onRipCurrentDisc;
        _onCancelRip = onCancelRip;
        _onCoverUpdated = onCoverUpdated;

        _library.LibraryChanged += OnLibraryChanged;
        Closed += (_, _) => _library.LibraryChanged -= OnLibraryChanged;

        RefreshView();
    }

    private void OnLibraryChanged() => Dispatcher.BeginInvoke(RefreshView);

    public void RefreshExternalState() => Dispatcher.BeginInvoke(RefreshView);

    public void UpdateRipProgress(RipProgressInfo? info)
    {
        if (info == null)
        {
            RipProgressBanner.Visibility = Visibility.Collapsed;
            RefreshView();
            return;
        }

        RipProgressBanner.Visibility = Visibility.Visible;
        int pct = (int)Math.Round(info.OverallProgress01 * 100);
        RipProgressLabel.Text = $"正在存入無損 WAV ({info.CurrentTrackIndex}/{info.TotalTracks})：{info.TrackTitle}  —  {pct}%";
        RipProgressBar.Value = pct;
    }

    private void RefreshView()
    {
        var allAlbums = _library.GetAlbums();
        var activeDisc = _getActiveDisc();
        bool ripping = _isRipping();

        int localCount = allAlbums.Count(a => a.IsSavedLocally);
        StatsText.Text = $"共 {allAlbums.Count} 張專輯  •  {localCount} 張已存本機";

        // Show top "Save Current CD" button only when a physical CD is inserted and not yet saved locally
        bool canRipActivePhysical = activeDisc != null && !activeDisc.IsLocalAlbum && !ripping &&
                                    !_library.IsSavedLocally(activeDisc.DiscId);
        RipCurrentCdBtn.Visibility = canRipActivePhysical ? Visibility.Visible : Visibility.Collapsed;

        // Filter
        IEnumerable<LibraryAlbumEntry> filtered = allAlbums;
        if (_filter == FilterKind.LocalOnly)
            filtered = filtered.Where(a => a.IsSavedLocally);
        else if (_filter == FilterKind.PhysicalOnly)
            filtered = filtered.Where(a => !a.IsSavedLocally);

        if (!string.IsNullOrWhiteSpace(_searchQuery))
        {
            string q = _searchQuery.Trim();
            filtered = filtered.Where(a =>
                a.AlbumTitle.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.AlbumArtist.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.Tracks.Any(t => t.DisplayTitle.Contains(q, StringComparison.OrdinalIgnoreCase)));
        }

        var list = filtered.ToList();

        // Keep selection valid
        if (_selectedDiscId == null && list.Count > 0)
            _selectedDiscId = list[0].DiscId;
        else if (_selectedDiscId != null && !list.Any(a => a.DiscId == _selectedDiscId))
            _selectedDiscId = list.FirstOrDefault()?.DiscId;

        var cards = new List<AlbumCardViewModel>(list.Count);
        foreach (var entry in list)
        {
            bool isSelected = string.Equals(entry.DiscId, _selectedDiscId, StringComparison.Ordinal);
            bool isCurrentlyLoaded = activeDisc != null && string.Equals(activeDisc.DiscId, entry.DiscId, StringComparison.Ordinal);

            string badgeText;
            WpfBrush badgeBg;
            WpfBrush badgeFg;
            if (isCurrentlyLoaded)
            {
                badgeText = activeDisc!.IsLocalAlbum ? "播放中" : "在光碟機";
                badgeBg = new SolidColorBrush(WpfColor.FromArgb(225, 230, 161, 60));
                badgeFg = new SolidColorBrush(WpfColor.FromRgb(22, 16, 6));
            }
            else if (entry.IsImportedLocal)
            {
                string fmt = string.IsNullOrWhiteSpace(entry.MetadataSource) ? "音樂" : entry.MetadataSource;
                badgeText = $"本機 {fmt}";
                badgeBg = new SolidColorBrush(WpfColor.FromArgb(215, 45, 125, 140));
                badgeFg = WpfBrushes.White;
            }
            else if (entry.IsSavedLocally)
            {
                badgeText = "已存本機";
                badgeBg = new SolidColorBrush(WpfColor.FromArgb(215, 92, 158, 56));
                badgeFg = WpfBrushes.White;
            }
            else
            {
                badgeText = "實體紀錄";
                badgeBg = new SolidColorBrush(WpfColor.FromArgb(200, 75, 69, 61));
                badgeFg = new SolidColorBrush(WpfColor.FromRgb(237, 231, 223));
            }

            string artist = string.IsNullOrWhiteSpace(entry.AlbumArtist) ? "Unknown Artist" : entry.AlbumArtist;
            cards.Add(new AlbumCardViewModel
            {
                Entry = entry,
                AlbumTitle = entry.AlbumTitle,
                Subtitle = $"{artist} • {entry.Tracks.Count} 首",
                CoverImage = LoadBitmap(entry.CoverArtPath, 200),
                BadgeText = badgeText,
                BadgeBackground = badgeBg,
                BadgeForeground = badgeFg,
                CardBackground = isSelected
                    ? new SolidColorBrush(WpfColor.FromRgb(54, 50, 44))
                    : new SolidColorBrush(WpfColor.FromRgb(36, 34, 30)),
                CardBorder = isSelected
                    ? new SolidColorBrush(WpfColor.FromRgb(230, 161, 60))
                    : new SolidColorBrush(WpfColor.FromRgb(58, 54, 48))
            });
        }

        AlbumGrid.ItemsSource = cards;

        if (list.Count == 0)
        {
            EmptyStatePanel.Visibility = Visibility.Visible;
            if (allAlbums.Count == 0)
            {
                EmptyStateTitle.Text = "專輯庫目前還是空的";
                EmptyStateDesc.Text = "放入實體音樂 CD 會自動收錄封面與曲目；\n也可以點右上角「➕ 匯入音樂」或直接將 MP3 / FLAC / M4A / WAV 資料夾拖曳進來播放！";
            }
            else
            {
                EmptyStateTitle.Text = "找不到符合條件的專輯";
                EmptyStateDesc.Text = "試著清除搜尋關鍵字或切換上方篩選分類。";
            }
        }
        else
        {
            EmptyStatePanel.Visibility = Visibility.Collapsed;
        }

        UpdateFilterButtonVisuals();
        UpdateDetailPanel(list.FirstOrDefault(a => a.DiscId == _selectedDiscId), activeDisc, ripping);
    }

    private void UpdateDetailPanel(LibraryAlbumEntry? entry, CdDiscInfo? activeDisc, bool ripping)
    {
        if (entry == null)
        {
            NoSelectionPanel.Visibility = Visibility.Visible;
            DetailPanel.Visibility = Visibility.Collapsed;
            return;
        }

        NoSelectionPanel.Visibility = Visibility.Collapsed;
        DetailPanel.Visibility = Visibility.Visible;

        var bmp = LoadBitmap(entry.CoverArtPath, 260);
        if (bmp != null)
        {
            DetailCoverImage.Source = bmp;
            DetailCoverImage.Visibility = Visibility.Visible;
            DetailCoverPlaceholder.Visibility = Visibility.Collapsed;
        }
        else
        {
            DetailCoverImage.Source = null;
            DetailCoverImage.Visibility = Visibility.Collapsed;
            DetailCoverPlaceholder.Visibility = Visibility.Visible;
        }

        DetailTitle.Text = entry.AlbumTitle;
        string artist = string.IsNullOrWhiteSpace(entry.AlbumArtist) ? "Unknown Artist" : entry.AlbumArtist;
        if (!string.IsNullOrWhiteSpace(entry.ReleaseYear))
            artist += $" ({entry.ReleaseYear})";
        DetailArtist.Text = artist;

        string statusLabel = entry.IsImportedLocal
            ? $"本機匯入 ({(string.IsNullOrWhiteSpace(entry.MetadataSource) ? "AUDIO" : entry.MetadataSource)})"
            : (entry.IsSavedLocally ? "無損 WAV 已存本機" : "僅實體 CD 紀錄");
        DetailMeta.Text = $"{entry.Tracks.Count} 首 • {entry.TotalDurationText} • {statusLabel}";

        DetailTrackList.ItemsSource = entry.Tracks;

        bool isPhysicalInDrive = activeDisc != null && !activeDisc.IsLocalAlbum &&
                                 string.Equals(activeDisc.DiscId, entry.DiscId, StringComparison.Ordinal);

        if (entry.IsSavedLocally)
        {
            DetailPlayBtn.IsEnabled = !ripping;
            DetailPlayBtnText.Text = "▶ 播放本機專輯";
            DetailRipBtn.Visibility = Visibility.Collapsed;
            DetailHintText.Visibility = Visibility.Collapsed;
            DetailOpenFolderBtn.Visibility = !string.IsNullOrWhiteSpace(entry.LocalFolderPath) && Directory.Exists(entry.LocalFolderPath)
                ? Visibility.Visible
                : Visibility.Collapsed;
            DetailDeleteBtn.Content = entry.IsImportedLocal ? "✕ 移出清單" : "🗑 刪除本機檔";
        }
        else if (isPhysicalInDrive)
        {
            DetailPlayBtn.IsEnabled = !ripping;
            DetailPlayBtnText.Text = "▶ 播放實體 CD";
            DetailRipBtn.Visibility = ripping ? Visibility.Collapsed : Visibility.Visible;
            DetailHintText.Visibility = Visibility.Collapsed;
            DetailOpenFolderBtn.Visibility = Visibility.Collapsed;
            DetailDeleteBtn.Content = "✕ 移除紀錄";
        }
        else
        {
            DetailPlayBtn.IsEnabled = false;
            DetailPlayBtnText.Text = "💿 請先放入此實體 CD";
            DetailRipBtn.Visibility = Visibility.Collapsed;
            DetailHintText.Text = "此專輯尚未存入本機，放入實體光碟後即可播放或一鍵存入電腦。";
            DetailHintText.Visibility = Visibility.Visible;
            DetailOpenFolderBtn.Visibility = Visibility.Collapsed;
            DetailDeleteBtn.Content = "✕ 移除紀錄";
        }
    }

    private void UpdateFilterButtonVisuals()
    {
        var activeBg = new SolidColorBrush(WpfColor.FromArgb(65, 230, 161, 60));
        var idleBg = WpfBrushes.Transparent;
        var activeFg = WpfBrushes.White;
        var idleFg = new SolidColorBrush(WpfColor.FromRgb(196, 187, 174));

        FilterAllBtn.Background = _filter == FilterKind.All ? activeBg : idleBg;
        FilterAllBtn.Foreground = _filter == FilterKind.All ? activeFg : idleFg;

        FilterLocalBtn.Background = _filter == FilterKind.LocalOnly ? activeBg : idleBg;
        FilterLocalBtn.Foreground = _filter == FilterKind.LocalOnly ? activeFg : idleFg;

        FilterPhysicalBtn.Background = _filter == FilterKind.PhysicalOnly ? activeBg : idleBg;
        FilterPhysicalBtn.Foreground = _filter == FilterKind.PhysicalOnly ? activeFg : idleFg;
    }

    private static BitmapImage? LoadBitmap(string? path, int decodeWidth)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.DecodePixelWidth = decodeWidth;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    // ================= Event Handlers =================

    private void FilterAllBtn_Click(object sender, RoutedEventArgs e)
    {
        _filter = FilterKind.All;
        RefreshView();
    }

    private void FilterLocalBtn_Click(object sender, RoutedEventArgs e)
    {
        _filter = FilterKind.LocalOnly;
        RefreshView();
    }

    private void FilterPhysicalBtn_Click(object sender, RoutedEventArgs e)
    {
        _filter = FilterKind.PhysicalOnly;
        RefreshView();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchQuery = SearchBox.Text;
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(_searchQuery)
            ? Visibility.Visible
            : Visibility.Collapsed;
        RefreshView();
    }

    private void AlbumCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is AlbumCardViewModel vm)
        {
            _selectedDiscId = vm.Entry.DiscId;
            RefreshView();

            if (e.ClickCount >= 2)
            {
                PlaySelectedAlbum(0);
            }
        }
    }

    private void DetailPlayBtn_Click(object sender, RoutedEventArgs e) => PlaySelectedAlbum(0);

    private void DetailTrackList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        int idx = DetailTrackList.SelectedIndex;
        if (idx >= 0)
            PlaySelectedAlbum(idx);
    }

    private void PlaySelectedAlbum(int trackIndex)
    {
        var entry = _library.FindByDiscId(_selectedDiscId);
        if (entry == null)
            return;

        var activeDisc = _getActiveDisc();
        bool canPlay = entry.IsSavedLocally ||
                       (activeDisc != null && !activeDisc.IsLocalAlbum &&
                        string.Equals(activeDisc.DiscId, entry.DiscId, StringComparison.Ordinal));

        if (!canPlay)
            return;

        _onPlayAlbum(entry, trackIndex);
    }

    private void RipCurrentCdBtn_Click(object sender, RoutedEventArgs e) => _onRipCurrentDisc();
    private void DetailRipBtn_Click(object sender, RoutedEventArgs e) => _onRipCurrentDisc();
    private void CancelRipBtn_Click(object sender, RoutedEventArgs e) => _onCancelRip();

    private void OpenMusicRootBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_library.MusicRootFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", _library.MusicRootFolder) { UseShellExecute = true });
        }
        catch { }
    }

    private void DetailOpenFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        var entry = _library.FindByDiscId(_selectedDiscId);
        if (entry != null && !string.IsNullOrWhiteSpace(entry.LocalFolderPath) && Directory.Exists(entry.LocalFolderPath))
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", entry.LocalFolderPath) { UseShellExecute = true });
            }
            catch { }
        }
    }

    private void DetailChangeCoverBtn_Click(object sender, RoutedEventArgs e)
    {
        var entry = _library.FindByDiscId(_selectedDiscId);
        if (entry == null)
            return;

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "選擇專輯封面圖片",
            Filter = "圖片檔案 (*.jpg;*.jpeg;*.png;*.webp;*.bmp)|*.jpg;*.jpeg;*.png;*.webp;*.bmp|所有檔案 (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
        {
            try
            {
                string? saved = _library.SetCustomCover(entry.DiscId, dlg.FileName);
                if (!string.IsNullOrWhiteSpace(saved))
                {
                    _onCoverUpdated?.Invoke(entry.DiscId, saved);
                }
            }
            catch (Exception ex)
            {
                WpfMessageBox.Show(this, $"無法套用封面圖片：\n{ex.Message}", "更換封面失敗", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void ImportMusicBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();

        var folderItem = new MenuItem { Header = "📁 匯入專輯資料夾（支援 MP3 / FLAC / M4A / WAV / WMA）..." };
        folderItem.Click += (_, _) => ImportFolderDialog();
        menu.Items.Add(folderItem);

        var filesItem = new MenuItem { Header = "🎵 匯入音樂檔案（可多選）..." };
        filesItem.Click += (_, _) => ImportFilesDialog();
        menu.Items.Add(filesItem);

        menu.PlacementTarget = ImportMusicBtn;
        menu.IsOpen = true;
    }

    private void ImportFolderDialog()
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
                _selectedDiscId = entry.DiscId;
                RefreshView();
            }
            else
            {
                WpfMessageBox.Show(
                    this,
                    "這個資料夾中找不到支援的音樂檔案（支援 MP3、FLAC、M4A、AAC、WAV、WMA）。",
                    "匯入音樂",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
    }

    private void ImportFilesDialog()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "選擇要匯入的音樂檔案",
            Multiselect = true,
            Filter = "音樂檔案 (*.mp3;*.flac;*.m4a;*.aac;*.wav;*.wma;*.ogg)|*.mp3;*.flac;*.m4a;*.aac;*.wav;*.wma;*.ogg|所有檔案 (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
        {
            var entry = _library.ImportLocalFiles(dlg.FileNames);
            if (entry != null)
            {
                _selectedDiscId = entry.DiscId;
                RefreshView();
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
                _selectedDiscId = added[^1].DiscId;
                RefreshView();
            }
            else
            {
                WpfMessageBox.Show(
                    this,
                    "拖曳的項目中找不到支援的音樂檔案（支援 MP3、FLAC、M4A、AAC、WAV、WMA）。",
                    "匯入音樂",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
    }

    private void DetailDeleteBtn_Click(object sender, RoutedEventArgs e)
    {
        var entry = _library.FindByDiscId(_selectedDiscId);
        if (entry == null)
            return;

        if (entry.IsImportedLocal)
        {
            var res = WpfMessageBox.Show(
                this,
                $"確定要將「{entry.AlbumTitle}」從專輯庫移出嗎？\n（只會移除清單紀錄，不會刪除你電腦裡的原始音樂檔案）",
                "移出專輯庫",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (res == MessageBoxResult.Yes)
            {
                _library.DeleteLocalAudio(entry.DiscId);
                _selectedDiscId = null;
            }
        }
        else if (entry.IsSavedLocally)
        {
            var res = WpfMessageBox.Show(
                this,
                $"確定要刪除「{entry.AlbumTitle}」存在電腦中的無損 WAV 音檔嗎？\n（實體光碟不會受影響，之後隨時可再重新存入）",
                "刪除本機音檔",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (res == MessageBoxResult.Yes)
            {
                _library.DeleteLocalAudio(entry.DiscId);
            }
        }
        else
        {
            var res = WpfMessageBox.Show(
                this,
                $"確定要從專輯庫移除「{entry.AlbumTitle}」的紀錄嗎？",
                "移除專輯紀錄",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (res == MessageBoxResult.Yes)
            {
                _library.RemoveAlbumRecord(entry.DiscId, deleteFilesToo: false);
                _selectedDiscId = null;
            }
        }
    }
}
