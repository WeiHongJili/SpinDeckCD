using System.IO;
using System.Text;
using TrayDeck.Models;

namespace TrayDeck.Audio;

/// <summary>
/// Core playback engine managing physical Audio CD playback (DAE + waveOut) and saved local Library WAV albums.
/// </summary>
public sealed class CdAudioEngine : IDisposable
{
    private const int SectorsPerRead = 12; // ~160ms per chunk

    private readonly CdRomDrive _drive = new();
    private readonly WaveOutPlayer _waveOut = new(bufferCount: 5, bufferCapacityBytes: SectorsPerRead * CdDriveNative.RAW_SECTOR_SIZE);
    private readonly object _sync = new();
    private readonly Random _rng = new();

    private CancellationTokenSource? _playCts;
    private Task? _playTask;

    private List<string> _availableDrives = new();
    private string _selectedDrive = string.Empty;
    private CdDiscInfo? _currentDisc;
    private PlaybackState _state = PlaybackState.NoDisc;
    private int _currentTrackIndex = -1;
    private int _currentTrackSector; // relative to start of current track
    private bool _shuffle;
    private RepeatMode _repeatMode = RepeatMode.Off;
    private float _volume = 0.85f;
    private bool _muted;
    private List<int> _shuffleOrder = new();
    private int _shuffleCursor = -1;
    private bool _isRipping;
    private bool _disposed;

    public event Action? StateChanged;
    public event Action<CdDiscInfo?>? DiscChanged;
    public event Action<string>? StatusMessage;

    public IReadOnlyList<string> AvailableDrives => _availableDrives;
    public string SelectedDrive => _selectedDrive;
    public CdDiscInfo? CurrentDisc => _currentDisc;
    public PlaybackState State => _state;
    public bool IsRipping => _isRipping;
    public int CurrentTrackIndex => _currentTrackIndex;
    public CdTrackInfo? CurrentTrack =>
        _currentDisc != null && _currentTrackIndex >= 0 && _currentTrackIndex < _currentDisc.Tracks.Count
            ? _currentDisc.Tracks[_currentTrackIndex]
            : null;

    public TimeSpan CurrentPosition => TimeSpan.FromSeconds(_currentTrackSector / 75.0);
    public TimeSpan CurrentDuration => CurrentTrack?.Duration ?? TimeSpan.Zero;
    public double ProgressRatio =>
        CurrentTrack != null && CurrentTrack.SectorCount > 0
            ? Math.Clamp((double)_currentTrackSector / CurrentTrack.SectorCount, 0.0, 1.0)
            : 0.0;

    public bool Shuffle => _shuffle;
    public RepeatMode RepeatMode => _repeatMode;
    public float Volume => _volume;
    public bool Muted => _muted;

    public float LeftLevel => _state == PlaybackState.Playing ? _waveOut.LeftLevel : 0f;
    public float RightLevel => _state == PlaybackState.Playing ? _waveOut.RightLevel : 0f;

    public void Initialize()
    {
        RefreshDrives();
        if (_availableDrives.Count > 0)
        {
            SelectDrive(_availableDrives[0]);
        }
        else
        {
            _state = PlaybackState.NoDisc;
            RaiseStateChanged();
        }
    }

    public void RefreshDrives()
    {
        _availableDrives = CdRomDrive.GetOpticalDrives();
        if (string.IsNullOrEmpty(_selectedDrive) && _availableDrives.Count > 0)
        {
            _selectedDrive = _availableDrives[0];
        }
        else if (!string.IsNullOrEmpty(_selectedDrive) && !_availableDrives.Contains(_selectedDrive))
        {
            _selectedDrive = _availableDrives.FirstOrDefault() ?? string.Empty;
        }
    }

    public void SelectDrive(string driveLetter)
    {
        if (_isRipping)
            return;

        StopPlaybackInternal();
        _selectedDrive = driveLetter;
        _drive.Open(driveLetter);
        ScanCurrentDrive();
    }

    public void ScanCurrentDrive(bool keepLocalAlbumIfEmpty = false)
    {
        if (_isRipping)
            return;

        if (string.IsNullOrEmpty(_selectedDrive))
        {
            RefreshDrives();
            if (_availableDrives.Count > 0)
            {
                _selectedDrive = _availableDrives[0];
                _drive.Open(_selectedDrive);
            }
        }

        if (string.IsNullOrEmpty(_selectedDrive))
        {
            if (keepLocalAlbumIfEmpty && _currentDisc?.IsLocalAlbum == true)
                return;

            SetDiscInternal(null);
            return;
        }

        _drive.Open(_selectedDrive);
        if (!_drive.IsDiscInserted())
        {
            if (keepLocalAlbumIfEmpty && _currentDisc?.IsLocalAlbum == true)
                return;

            SetDiscInternal(null);
            return;
        }

        var disc = _drive.ReadDiscInfo();
        if (disc == null)
        {
            if (keepLocalAlbumIfEmpty && _currentDisc?.IsLocalAlbum == true)
                return;

            SetDiscInternal(null);
            StatusMessage?.Invoke("光碟中找不到音樂音軌 (Audio CD)");
            return;
        }

        // Skip resetting if identical physical disc is already loaded
        if (_currentDisc != null && !_currentDisc.IsLocalAlbum &&
            _currentDisc.DiscId == disc.DiscId && _currentDisc.DriveLetter == disc.DriveLetter)
        {
            return;
        }

        SetDiscInternal(disc);
    }

    /// <summary>
    /// Loads a saved local WAV album from the Album Library onto the player deck.
    /// </summary>
    public void LoadLocalAlbum(CdDiscInfo localDisc, int startTrackIndex = 0, bool autoPlay = true)
    {
        if (_isRipping)
        {
            StatusMessage?.Invoke("正在匯入 CD，請等待完成後再切換專輯");
            return;
        }

        SetDiscInternal(localDisc);
        if (autoPlay && localDisc.Tracks.Count > 0)
        {
            PlayTrack(Math.Clamp(startTrackIndex, 0, localDisc.Tracks.Count - 1), 0);
        }
    }

    /// <summary>
    /// Rips the currently inserted physical Audio CD to lossless CD-quality WAV files in destinationFolder.
    /// </summary>
    public async Task<Dictionary<int, string>?> RipCurrentPhysicalDiscAsync(
        string destinationFolder,
        IProgress<RipProgressInfo>? progress,
        CancellationToken ct)
    {
        if (_isRipping)
            return null;

        var disc = _currentDisc;
        if (disc == null || disc.IsLocalAlbum || disc.Tracks.Count == 0)
            return null;

        StopPlaybackInternal();
        _isRipping = true;
        _state = PlaybackState.Ripping;
        RaiseStateChanged();

        try
        {
            _drive.Open(disc.DriveLetter);
            var savedPaths = await CdRipper.RipDiscToWavAsync(_drive, disc, destinationFolder, progress, ct);
            return savedPaths;
        }
        finally
        {
            _isRipping = false;
            _state = _currentDisc != null ? PlaybackState.Stopped : PlaybackState.NoDisc;
            RaiseStateChanged();
        }
    }

    private void SetDiscInternal(CdDiscInfo? disc)
    {
        StopPlaybackInternal();
        _currentDisc = disc;
        if (disc != null && disc.Tracks.Count > 0)
        {
            _currentTrackIndex = 0;
            _currentTrackSector = 0;
            _state = PlaybackState.Stopped;
            RebuildShuffleOrder(0);
        }
        else
        {
            _currentTrackIndex = -1;
            _currentTrackSector = 0;
            _state = PlaybackState.NoDisc;
            _shuffleOrder.Clear();
            _shuffleCursor = -1;
        }

        DiscChanged?.Invoke(_currentDisc);
        RaiseStateChanged();
    }

    public void TogglePlayPause()
    {
        if (_isRipping)
        {
            StatusMessage?.Invoke("正在存入本機電腦，暫時無法播放");
            return;
        }

        if (_currentDisc == null || _currentDisc.Tracks.Count == 0)
        {
            ScanCurrentDrive();
            if (_currentDisc == null || _currentDisc.Tracks.Count == 0)
                return;
        }

        if (_state == PlaybackState.Playing)
        {
            Pause();
        }
        else if (_state == PlaybackState.Paused)
        {
            Resume();
        }
        else
        {
            PlayTrack(_currentTrackIndex >= 0 ? _currentTrackIndex : 0, _currentTrackSector);
        }
    }

    public void PlayTrack(int trackIndex, int startOffsetSectors = 0)
    {
        if (_isRipping || _currentDisc == null || trackIndex < 0 || trackIndex >= _currentDisc.Tracks.Count)
            return;

        StopPlaybackInternal();

        _currentTrackIndex = trackIndex;
        var track = _currentDisc.Tracks[trackIndex];
        _currentTrackSector = Math.Clamp(startOffsetSectors, 0, Math.Max(0, track.SectorCount - 1));

        if (_shuffle && (_shuffleOrder.Count != _currentDisc.Tracks.Count || !_shuffleOrder.Contains(trackIndex)))
        {
            RebuildShuffleOrder(trackIndex);
        }
        else if (_shuffle)
        {
            _shuffleCursor = _shuffleOrder.IndexOf(trackIndex);
        }

        StartPlaybackWorker(trackIndex, _currentTrackSector);
    }

    public void Pause()
    {
        if (_state != PlaybackState.Playing)
            return;

        _waveOut.Pause();
        _state = PlaybackState.Paused;
        RaiseStateChanged();
    }

    public void Resume()
    {
        if (_state != PlaybackState.Paused)
            return;

        _waveOut.Resume();
        _state = PlaybackState.Playing;
        RaiseStateChanged();
    }

    public void Stop()
    {
        if (_isRipping || _currentDisc == null)
            return;

        StopPlaybackInternal();
        _currentTrackSector = 0;
        _state = PlaybackState.Stopped;
        RaiseStateChanged();
    }

    public void Seek(double ratio01)
    {
        if (_isRipping)
            return;

        var track = CurrentTrack;
        if (_currentDisc == null || track == null || track.SectorCount <= 0)
            return;

        int targetSector = (int)Math.Round(Math.Clamp(ratio01, 0.0, 0.995) * track.SectorCount);
        bool wasPlaying = _state == PlaybackState.Playing;
        bool wasPaused = _state == PlaybackState.Paused;

        if (wasPlaying)
        {
            PlayTrack(_currentTrackIndex, targetSector);
        }
        else
        {
            StopPlaybackInternal();
            _currentTrackSector = targetSector;
            if (wasPaused)
            {
                PlayTrack(_currentTrackIndex, targetSector);
                Pause();
            }
            else
            {
                RaiseStateChanged();
            }
        }
    }

    public void NextTrack(bool userInitiated = true)
    {
        if (_isRipping || _currentDisc == null || _currentDisc.Tracks.Count == 0)
            return;

        int nextIdx = GetNextTrackIndex(userInitiated);
        if (nextIdx < 0)
        {
            Stop();
            return;
        }

        bool shouldPlay = _state == PlaybackState.Playing || _state == PlaybackState.Paused || !userInitiated;
        if (shouldPlay)
        {
            PlayTrack(nextIdx, 0);
        }
        else
        {
            _currentTrackIndex = nextIdx;
            _currentTrackSector = 0;
            RaiseStateChanged();
        }
    }

    public void PreviousTrack()
    {
        if (_isRipping || _currentDisc == null || _currentDisc.Tracks.Count == 0)
            return;

        // Classic Discman behavior: if > 3 seconds into the song, restart current track
        if (_currentTrackSector > 3 * 75)
        {
            if (_state == PlaybackState.Playing)
                PlayTrack(_currentTrackIndex, 0);
            else
            {
                _currentTrackSector = 0;
                RaiseStateChanged();
            }
            return;
        }

        int prevIdx = GetPreviousTrackIndex();
        bool shouldPlay = _state == PlaybackState.Playing || _state == PlaybackState.Paused;
        if (shouldPlay)
        {
            PlayTrack(prevIdx, 0);
        }
        else
        {
            _currentTrackIndex = prevIdx;
            _currentTrackSector = 0;
            RaiseStateChanged();
        }
    }

    public void ToggleShuffle()
    {
        _shuffle = !_shuffle;
        if (_shuffle && _currentDisc != null)
        {
            RebuildShuffleOrder(Math.Max(0, _currentTrackIndex));
        }
        RaiseStateChanged();
    }

    public void CycleRepeatMode()
    {
        _repeatMode = _repeatMode switch
        {
            RepeatMode.Off => RepeatMode.All,
            RepeatMode.All => RepeatMode.One,
            _ => RepeatMode.Off
        };
        RaiseStateChanged();
    }

    public void SetVolume(float volume01)
    {
        _volume = Math.Clamp(volume01, 0f, 1f);
        if (_volume > 0f && _muted)
            _muted = false;
        _waveOut.SetVolume(_volume, _muted);
        RaiseStateChanged();
    }

    public void AdjustVolume(float delta)
    {
        SetVolume(_volume + delta);
    }

    public void ToggleMute()
    {
        _muted = !_muted;
        _waveOut.SetVolume(_volume, _muted);
        RaiseStateChanged();
    }

    public void Eject()
    {
        if (_isRipping)
        {
            StatusMessage?.Invoke("正在匯入 CD，請先取消匯入再退片");
            return;
        }

        if (_currentDisc?.IsLocalAlbum == true)
        {
            SetDiscInternal(null);
            StatusMessage?.Invoke("已退出目前播放的本機專輯");
            return;
        }

        StopPlaybackInternal();
        if (!string.IsNullOrEmpty(_selectedDrive))
        {
            _drive.Open(_selectedDrive);
            bool ejected = _drive.Eject();
            SetDiscInternal(null);
            StatusMessage?.Invoke(ejected ? $"已退片 ({_selectedDrive})" : $"無法退片 ({_selectedDrive})");
        }
        else
        {
            StatusMessage?.Invoke("找不到可用的光碟機");
        }
    }

    private void StartPlaybackWorker(int trackIndex, int startOffsetSectors)
    {
        if (!_waveOut.Open())
        {
            StatusMessage?.Invoke("無法開啟音效輸出裝置");
            _state = PlaybackState.Stopped;
            RaiseStateChanged();
            return;
        }

        _waveOut.SetVolume(_volume, _muted);
        _state = PlaybackState.Playing;
        RaiseStateChanged();

        var cts = new CancellationTokenSource();
        _playCts = cts;
        var discSnapshot = _currentDisc;

        _playTask = Task.Run(() => PlaybackLoop(discSnapshot!, trackIndex, startOffsetSectors, cts.Token), cts.Token);
    }

    private void PlaybackLoop(CdDiscInfo disc, int trackIndex, int startOffsetSectors, CancellationToken ct)
    {
        byte[] sectorBuf = new byte[SectorsPerRead * CdDriveNative.RAW_SECTOR_SIZE];
        int currentIdx = trackIndex;
        int offsetSector = startOffsetSectors;

        try
        {
            while (!ct.IsCancellationRequested && currentIdx >= 0 && currentIdx < disc.Tracks.Count)
            {
                var track = disc.Tracks[currentIdx];
                _currentTrackIndex = currentIdx;

                if (disc.IsLocalAlbum)
                {
                    if (!PlayLocalAudioTrack(track, ref offsetSector, sectorBuf, ct))
                        return;
                }
                else
                {
                    if (!PlayPhysicalTrack(track, ref offsetSector, sectorBuf, ct))
                        return;
                }

                if (ct.IsCancellationRequested)
                    return;

                // Track finished -> choose next track automatically
                int nextIdx = GetNextTrackIndex(userInitiated: false);
                if (nextIdx < 0)
                {
                    Thread.Sleep(650);
                    if (!ct.IsCancellationRequested)
                    {
                        _currentTrackSector = 0;
                        _state = PlaybackState.Stopped;
                        RaiseStateChanged();
                    }
                    return;
                }

                currentIdx = nextIdx;
                offsetSector = 0;
                _currentTrackIndex = currentIdx;
                _currentTrackSector = 0;
                RaiseStateChanged();
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on stop/seek/skip
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke($"播放錯誤: {ex.Message}");
            _state = PlaybackState.Stopped;
            RaiseStateChanged();
        }
    }

    private bool PlayPhysicalTrack(CdTrackInfo track, ref int offsetSector, byte[] sectorBuf, CancellationToken ct)
    {
        int totalSectors = track.SectorCount;

        while (offsetSector < totalSectors && !ct.IsCancellationRequested)
        {
            while (_state == PlaybackState.Paused && !ct.IsCancellationRequested)
            {
                Thread.Sleep(40);
            }
            if (ct.IsCancellationRequested)
                return false;

            int sectorsToRead = Math.Min(SectorsPerRead, totalSectors - offsetSector);
            int absLba = track.StartLba + offsetSector;
            bool ok = _drive.ReadAudioSectors(absLba, sectorsToRead, sectorBuf, out int bytesReady);
            if (!ok || bytesReady <= 0)
            {
                Thread.Sleep(150);
                ok = _drive.ReadAudioSectors(absLba, sectorsToRead, sectorBuf, out bytesReady);
                if (!ok || bytesReady <= 0)
                {
                    StatusMessage?.Invoke("光碟讀取中斷或光碟已取出");
                    _state = PlaybackState.Stopped;
                    RaiseStateChanged();
                    return false;
                }
            }

            _currentTrackSector = offsetSector;
            if (!_waveOut.WritePcm(sectorBuf, bytesReady, ct))
                return false;

            offsetSector += sectorsToRead;
        }

        return true;
    }

    private bool PlayLocalAudioTrack(CdTrackInfo track, ref int offsetSector, byte[] sectorBuf, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(track.LocalAudioPath) || !File.Exists(track.LocalAudioPath))
        {
            StatusMessage?.Invoke($"找不到音檔：{track.DisplayTitle}");
            _state = PlaybackState.Stopped;
            RaiseStateChanged();
            return false;
        }

        // Fast zero-overhead direct PCM path for standard CD-quality 44.1kHz 16-bit stereo WAV files
        if (string.Equals(Path.GetExtension(track.LocalAudioPath), ".wav", StringComparison.OrdinalIgnoreCase) &&
            IsStandardCdQualityWav(track.LocalAudioPath))
        {
            return PlayStandardWavFile(track, ref offsetSector, sectorBuf, ct);
        }

        // Universal Windows Media Foundation decoder path (MP3, FLAC, M4A/AAC, WMA, Hi-Res WAV, OGG)
        using var reader = new MediaFoundationAudioReader(track.LocalAudioPath);

        if (offsetSector > 0)
        {
            reader.Seek(TimeSpan.FromSeconds(offsetSector / 75.0));
        }

        long bytePos = (long)offsetSector * CdDriveNative.RAW_SECTOR_SIZE;

        while (!ct.IsCancellationRequested)
        {
            while (_state == PlaybackState.Paused && !ct.IsCancellationRequested)
            {
                Thread.Sleep(40);
            }
            if (ct.IsCancellationRequested)
                return false;

            int read = reader.ReadPcm(sectorBuf, sectorBuf.Length);
            if (read <= 0)
                break;

            _currentTrackSector = (int)(bytePos / CdDriveNative.RAW_SECTOR_SIZE);
            if (!_waveOut.WritePcm(sectorBuf, read, ct))
                return false;

            bytePos += read;
        }

        offsetSector = (int)(bytePos / CdDriveNative.RAW_SECTOR_SIZE);
        return true;
    }

    private static bool IsStandardCdQualityWav(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < 44) return false;
            byte[] hdr = new byte[36];
            if (fs.Read(hdr, 0, 36) < 36) return false;
            if (Encoding.ASCII.GetString(hdr, 0, 4) != "RIFF" ||
                Encoding.ASCII.GetString(hdr, 8, 4) != "WAVE" ||
                Encoding.ASCII.GetString(hdr, 12, 4) != "fmt ")
                return false;

            ushort format = BitConverter.ToUInt16(hdr, 20);
            ushort channels = BitConverter.ToUInt16(hdr, 22);
            uint sampleRate = BitConverter.ToUInt32(hdr, 24);
            ushort bits = BitConverter.ToUInt16(hdr, 34);
            return format == 1 && channels == 2 && sampleRate == 44100 && bits == 16;
        }
        catch
        {
            return false;
        }
    }

    private bool PlayStandardWavFile(CdTrackInfo track, ref int offsetSector, byte[] sectorBuf, CancellationToken ct)
    {
        using var fs = new FileStream(track.LocalAudioPath!, FileMode.Open, FileAccess.Read, FileShare.Read);
        (long dataStart, long dataLength) = FindWavDataChunk(fs);
        if (dataLength <= 0)
            return true;

        long bytePos = (long)offsetSector * CdDriveNative.RAW_SECTOR_SIZE;
        if (bytePos >= dataLength)
            return true;

        fs.Seek(dataStart + bytePos, SeekOrigin.Begin);

        while (bytePos < dataLength && !ct.IsCancellationRequested)
        {
            while (_state == PlaybackState.Paused && !ct.IsCancellationRequested)
            {
                Thread.Sleep(40);
            }
            if (ct.IsCancellationRequested)
                return false;

            int toRead = (int)Math.Min(sectorBuf.Length, dataLength - bytePos);
            toRead &= ~3;
            if (toRead <= 0)
                break;

            int read = fs.Read(sectorBuf, 0, toRead);
            if (read <= 0)
                break;

            read &= ~3;
            if (read <= 0)
                break;

            _currentTrackSector = (int)(bytePos / CdDriveNative.RAW_SECTOR_SIZE);
            if (!_waveOut.WritePcm(sectorBuf, read, ct))
                return false;

            bytePos += read;
        }

        offsetSector = (int)(bytePos / CdDriveNative.RAW_SECTOR_SIZE);
        return true;
    }

    private static (long dataStart, long dataLength) FindWavDataChunk(FileStream fs)
    {
        if (fs.Length < 44)
            return (0, 0);

        byte[] header = new byte[12];
        fs.Seek(0, SeekOrigin.Begin);
        if (fs.Read(header, 0, 12) < 12)
            return (0, 0);

        if (Encoding.ASCII.GetString(header, 0, 4) != "RIFF" ||
            Encoding.ASCII.GetString(header, 8, 4) != "WAVE")
        {
            return (0, fs.Length);
        }

        byte[] chunkHdr = new byte[8];
        while (fs.Position + 8 <= fs.Length)
        {
            if (fs.Read(chunkHdr, 0, 8) < 8)
                break;

            string id = Encoding.ASCII.GetString(chunkHdr, 0, 4);
            uint size = BitConverter.ToUInt32(chunkHdr, 4);
            if (id == "data")
            {
                long start = fs.Position;
                long avail = Math.Min(size, fs.Length - start);
                return (start, avail);
            }

            long skip = size + (size % 2);
            fs.Seek(skip, SeekOrigin.Current);
        }

        return (44, Math.Max(0, fs.Length - 44));
    }

    private int GetNextTrackIndex(bool userInitiated)
    {
        if (_currentDisc == null || _currentDisc.Tracks.Count == 0)
            return -1;

        int count = _currentDisc.Tracks.Count;
        if (!userInitiated && _repeatMode == RepeatMode.One)
            return _currentTrackIndex;

        if (_shuffle)
        {
            if (_shuffleOrder.Count != count)
                RebuildShuffleOrder(Math.Max(0, _currentTrackIndex));

            if (_shuffleCursor + 1 < _shuffleOrder.Count)
            {
                _shuffleCursor++;
                return _shuffleOrder[_shuffleCursor];
            }

            if (_repeatMode == RepeatMode.All || userInitiated)
            {
                RebuildShuffleOrder(-1);
                _shuffleCursor = 0;
                return _shuffleOrder[0];
            }
            return -1;
        }

        if (_currentTrackIndex + 1 < count)
            return _currentTrackIndex + 1;

        if (_repeatMode == RepeatMode.All || userInitiated)
            return 0;

        return -1;
    }

    private int GetPreviousTrackIndex()
    {
        if (_currentDisc == null || _currentDisc.Tracks.Count == 0)
            return 0;

        int count = _currentDisc.Tracks.Count;
        if (_shuffle && _shuffleOrder.Count == count)
        {
            _shuffleCursor = (_shuffleCursor - 1 + count) % count;
            return _shuffleOrder[_shuffleCursor];
        }

        return (_currentTrackIndex - 1 + count) % count;
    }

    private void RebuildShuffleOrder(int anchorTrackIndex)
    {
        _shuffleOrder.Clear();
        if (_currentDisc == null || _currentDisc.Tracks.Count == 0)
        {
            _shuffleCursor = -1;
            return;
        }

        int count = _currentDisc.Tracks.Count;
        for (int i = 0; i < count; i++)
        {
            if (i != anchorTrackIndex)
                _shuffleOrder.Add(i);
        }

        for (int i = _shuffleOrder.Count - 1; i > 0; i--)
        {
            int j = _rng.Next(i + 1);
            (_shuffleOrder[i], _shuffleOrder[j]) = (_shuffleOrder[j], _shuffleOrder[i]);
        }

        if (anchorTrackIndex >= 0 && anchorTrackIndex < count)
        {
            _shuffleOrder.Insert(0, anchorTrackIndex);
            _shuffleCursor = 0;
        }
        else
        {
            _shuffleCursor = -1;
        }
    }

    private void StopPlaybackInternal()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_sync)
        {
            cts = _playCts;
            task = _playTask;
            _playCts = null;
            _playTask = null;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }

        _waveOut.Reset();

        if (task != null)
        {
            try { task.Wait(1200); } catch { }
        }

        cts?.Dispose();
    }

    private void RaiseStateChanged() => StateChanged?.Invoke();

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        StopPlaybackInternal();
        _waveOut.Dispose();
        _drive.Dispose();
    }
}
