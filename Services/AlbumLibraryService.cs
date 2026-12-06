using System.IO;
using System.Text.Json;
using SpinDeckCD.Audio;
using SpinDeckCD.Models;

namespace SpinDeckCD.Services;

/// <summary>
/// Persists the user's CD Album Library (inserted disc history + locally saved lossless WAV albums).
/// </summary>
public sealed class AlbumLibraryService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _catalogPath;
    private readonly string _musicRoot;
    private readonly object _lock = new();
    private List<LibraryAlbumEntry> _albums = new();

    public event Action? LibraryChanged;

    public string MusicRootFolder => _musicRoot;

    public AlbumLibraryService()
    {
        string appDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SpinDeckCD");
        Directory.CreateDirectory(appDir);
        _catalogPath = Path.Combine(appDir, "library.json");

        string myMusic = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
        if (string.IsNullOrWhiteSpace(myMusic))
            myMusic = appDir;

        _musicRoot = Path.Combine(myMusic, "SpinDeckCD");
        Load();
    }

    public IReadOnlyList<LibraryAlbumEntry> GetAlbums()
    {
        lock (_lock)
        {
            return _albums
                .OrderByDescending(a => a.IsSavedLocally)
                .ThenByDescending(a => a.LastPlayedAt)
                .ToList();
        }
    }

    public LibraryAlbumEntry? FindByDiscId(string? discId)
    {
        if (string.IsNullOrWhiteSpace(discId))
            return null;

        lock (_lock)
        {
            return _albums.FirstOrDefault(a => string.Equals(a.DiscId, discId, StringComparison.Ordinal));
        }
    }

    public bool IsSavedLocally(string? discId)
    {
        var entry = FindByDiscId(discId);
        return entry != null && entry.IsSavedLocally && VerifyEntryFiles(entry);
    }

    public string BuildDestinationFolderForDisc(CdDiscInfo disc)
    {
        string artist = string.IsNullOrWhiteSpace(disc.AlbumArtist) ? "Unknown Artist" : disc.AlbumArtist;
        string album = string.IsNullOrWhiteSpace(disc.AlbumTitle) ? "Audio CD" : disc.AlbumTitle;
        string folderName = CdRipper.SanitizeFileName($"{artist} - {album}");
        if (folderName.Equals("Unknown Artist - Audio CD", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(disc.DiscId))
        {
            string shortId = disc.DiscId.Length > 8 ? disc.DiscId[..8] : disc.DiscId;
            folderName = CdRipper.SanitizeFileName($"Audio CD ({shortId})");
        }
        return Path.Combine(_musicRoot, folderName);
    }

    /// <summary>
    /// Adds or updates a disc in the library (preserving any existing locally saved WAV paths).
    /// </summary>
    public void UpsertDisc(CdDiscInfo disc)
    {
        if (string.IsNullOrWhiteSpace(disc.DiscId) || disc.Tracks.Count == 0)
            return;

        lock (_lock)
        {
            var existing = _albums.FirstOrDefault(a => string.Equals(a.DiscId, disc.DiscId, StringComparison.Ordinal));
            if (existing == null)
            {
                existing = new LibraryAlbumEntry
                {
                    DiscId = disc.DiscId,
                    AddedAt = DateTimeOffset.UtcNow
                };
                _albums.Add(existing);
            }

            existing.LastPlayedAt = DateTimeOffset.UtcNow;

            if (!string.IsNullOrWhiteSpace(disc.AlbumTitle) &&
                (!string.Equals(disc.AlbumTitle, "Audio CD", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(existing.AlbumTitle)))
            {
                existing.AlbumTitle = disc.AlbumTitle;
            }
            if (!string.IsNullOrWhiteSpace(disc.AlbumArtist))
                existing.AlbumArtist = disc.AlbumArtist;
            if (!string.IsNullOrWhiteSpace(disc.ReleaseYear))
                existing.ReleaseYear = disc.ReleaseYear;
            if (!string.IsNullOrWhiteSpace(disc.MetadataSource))
                existing.MetadataSource = disc.MetadataSource;
            if (!string.IsNullOrWhiteSpace(disc.CoverArtPath) && File.Exists(disc.CoverArtPath))
                existing.CoverArtPath = disc.CoverArtPath;

            var oldPaths = existing.Tracks
                .Where(t => !string.IsNullOrWhiteSpace(t.LocalAudioPath))
                .ToDictionary(t => t.TrackNumber, t => t.LocalAudioPath);

            var updatedTracks = new List<LibraryTrackEntry>(disc.Tracks.Count);
            foreach (var t in disc.Tracks)
            {
                string? localPath = t.LocalAudioPath;
                if (string.IsNullOrWhiteSpace(localPath) && oldPaths.TryGetValue(t.TrackNumber, out string? prevPath))
                {
                    localPath = prevPath;
                }

                updatedTracks.Add(new LibraryTrackEntry
                {
                    TrackNumber = t.TrackNumber,
                    Title = t.Title,
                    Artist = t.Artist,
                    SectorCount = t.SectorCount,
                    LocalAudioPath = localPath
                });
            }

            existing.Tracks = updatedTracks;
            if (existing.IsSavedLocally)
            {
                existing.IsSavedLocally = VerifyEntryFiles(existing);
            }

            SaveInternal();
        }

        LibraryChanged?.Invoke();
    }

    public void MarkAlbumSaved(CdDiscInfo disc, string folderPath, Dictionary<int, string> trackFilePaths)
    {
        lock (_lock)
        {
            var entry = _albums.FirstOrDefault(a => string.Equals(a.DiscId, disc.DiscId, StringComparison.Ordinal));
            if (entry == null)
            {
                entry = new LibraryAlbumEntry
                {
                    DiscId = disc.DiscId,
                    AddedAt = DateTimeOffset.UtcNow
                };
                _albums.Add(entry);
            }

            entry.AlbumTitle = disc.AlbumTitle;
            entry.AlbumArtist = disc.AlbumArtist;
            entry.ReleaseYear = disc.ReleaseYear;
            entry.MetadataSource = disc.MetadataSource;
            entry.LocalFolderPath = folderPath;
            entry.IsSavedLocally = true;
            entry.LastPlayedAt = DateTimeOffset.UtcNow;

            string folderCover = Path.Combine(folderPath, "cover.jpg");
            if (File.Exists(folderCover))
                entry.CoverArtPath = folderCover;
            else if (!string.IsNullOrWhiteSpace(disc.CoverArtPath) && File.Exists(disc.CoverArtPath))
                entry.CoverArtPath = disc.CoverArtPath;

            entry.Tracks = disc.Tracks.Select(t => new LibraryTrackEntry
            {
                TrackNumber = t.TrackNumber,
                Title = t.Title,
                Artist = t.Artist,
                SectorCount = t.SectorCount,
                LocalAudioPath = trackFilePaths.TryGetValue(t.TrackNumber, out string? path) ? path : null
            }).ToList();

            SaveInternal();
        }

        LibraryChanged?.Invoke();
    }

    public CdDiscInfo? BuildPlayableDisc(LibraryAlbumEntry entry)
    {
        if (!entry.IsSavedLocally || !VerifyEntryFiles(entry))
            return null;

        int runningLba = 0;
        var tracks = new List<CdTrackInfo>(entry.Tracks.Count);
        foreach (var t in entry.Tracks)
        {
            int sectors = t.SectorCount;
            if (sectors <= 0 && !string.IsNullOrWhiteSpace(t.LocalAudioPath) && File.Exists(t.LocalAudioPath))
            {
                long len = new FileInfo(t.LocalAudioPath).Length;
                sectors = (int)Math.Max(1, (len - 44) / CdDriveNative.RAW_SECTOR_SIZE);
            }

            tracks.Add(new CdTrackInfo
            {
                TrackNumber = t.TrackNumber,
                StartLba = runningLba,
                EndLba = runningLba + sectors,
                FrameOffset = runningLba + 150,
                IsAudio = true,
                Title = t.Title,
                Artist = t.Artist,
                LocalAudioPath = t.LocalAudioPath
            });
            runningLba += sectors;
        }

        return new CdDiscInfo
        {
            DriveLetter = "LIB",
            IsLocalAlbum = true,
            LocalFolderPath = entry.LocalFolderPath,
            DiscId = entry.DiscId,
            FirstAudioTrack = tracks.Count > 0 ? tracks[0].TrackNumber : 1,
            LastAudioTrack = tracks.Count > 0 ? tracks[^1].TrackNumber : 0,
            LeadOutOffset = runningLba + 150,
            AlbumTitle = entry.AlbumTitle,
            AlbumArtist = entry.AlbumArtist,
            ReleaseYear = entry.ReleaseYear,
            MetadataSource = "LOCAL WAV",
            CoverArtPath = entry.CoverArtPath,
            Tracks = tracks
        };
    }

    public string? SetCustomCover(string discId, string sourceImagePath)
    {
        if (string.IsNullOrWhiteSpace(discId) || string.IsNullOrWhiteSpace(sourceImagePath) || !File.Exists(sourceImagePath))
            return null;

        string? savedPath = null;
        lock (_lock)
        {
            var entry = _albums.FirstOrDefault(a => string.Equals(a.DiscId, discId, StringComparison.Ordinal));
            if (entry == null)
                return null;

            string ext = Path.GetExtension(sourceImagePath);
            if (string.IsNullOrWhiteSpace(ext))
                ext = ".jpg";

            string coverDir = !string.IsNullOrWhiteSpace(entry.LocalFolderPath) && Directory.Exists(entry.LocalFolderPath)
                ? entry.LocalFolderPath
                : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "SpinDeckCD",
                    "cache",
                    CdRipper.SanitizeFileName(discId));

            Directory.CreateDirectory(coverDir);
            savedPath = Path.Combine(coverDir, "cover_custom" + ext.ToLowerInvariant());
            File.Copy(sourceImagePath, savedPath, overwrite: true);

            entry.CoverArtPath = savedPath;
            SaveInternal();
        }

        LibraryChanged?.Invoke();
        return savedPath;
    }

    public void DeleteLocalAudio(string discId)
    {
        lock (_lock)
        {
            var entry = _albums.FirstOrDefault(a => string.Equals(a.DiscId, discId, StringComparison.Ordinal));
            if (entry == null)
                return;

            if (!string.IsNullOrWhiteSpace(entry.LocalFolderPath) && Directory.Exists(entry.LocalFolderPath))
            {
                try
                {
                    Directory.Delete(entry.LocalFolderPath, recursive: true);
                }
                catch { }
            }

            entry.IsSavedLocally = false;
            entry.LocalFolderPath = null;
            foreach (var t in entry.Tracks)
                t.LocalAudioPath = null;

            SaveInternal();
        }

        LibraryChanged?.Invoke();
    }

    public void RemoveAlbumRecord(string discId, bool deleteFilesToo)
    {
        lock (_lock)
        {
            var entry = _albums.FirstOrDefault(a => string.Equals(a.DiscId, discId, StringComparison.Ordinal));
            if (entry == null)
                return;

            if (deleteFilesToo && !string.IsNullOrWhiteSpace(entry.LocalFolderPath) && Directory.Exists(entry.LocalFolderPath))
            {
                try
                {
                    Directory.Delete(entry.LocalFolderPath, recursive: true);
                }
                catch { }
            }

            _albums.Remove(entry);
            SaveInternal();
        }

        LibraryChanged?.Invoke();
    }

    private void Load()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_catalogPath))
                {
                    string json = File.ReadAllText(_catalogPath);
                    _albums = JsonSerializer.Deserialize<List<LibraryAlbumEntry>>(json, JsonOptions) ?? new();

                    bool changed = false;
                    foreach (var a in _albums)
                    {
                        if (a.IsSavedLocally && !VerifyEntryFiles(a))
                        {
                            a.IsSavedLocally = false;
                            changed = true;
                        }
                    }
                    if (changed)
                        SaveInternal();
                }
            }
            catch
            {
                _albums = new();
            }
        }
    }

    private static bool VerifyEntryFiles(LibraryAlbumEntry entry)
    {
        if (entry.Tracks.Count == 0)
            return false;

        return entry.Tracks.Any(t => !string.IsNullOrWhiteSpace(t.LocalAudioPath) && File.Exists(t.LocalAudioPath));
    }

    private void SaveInternal()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_catalogPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(_catalogPath, JsonSerializer.Serialize(_albums, JsonOptions));
        }
        catch
        {
            // Ignore catalog save failures
        }
    }
}
