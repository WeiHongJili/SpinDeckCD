using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TrayDeck.Audio;
using TrayDeck.Models;

namespace TrayDeck.Services;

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
            "TrayDeck");
        Directory.CreateDirectory(appDir);
        _catalogPath = Path.Combine(appDir, "library.json");

        string myMusic = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
        if (string.IsNullOrWhiteSpace(myMusic))
            myMusic = appDir;

        _musicRoot = Path.Combine(myMusic, "TrayDeck");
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

    /// <summary>
    /// Imports a folder containing local audio files (MP3, FLAC, M4A, WAV, WMA, etc.) as an album in the Library.
    /// Does not duplicate the original files; extracts tags and cover art automatically.
    /// </summary>
    public LibraryAlbumEntry? ImportLocalFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            return null;

        var files = Directory.EnumerateFiles(folderPath, "*.*", SearchOption.TopDirectoryOnly)
            .Where(MediaFoundationAudioReader.IsSupportedFile)
            .ToList();

        if (files.Count == 0)
        {
            // Also check one level down if user picked a parent folder
            files = Directory.EnumerateFiles(folderPath, "*.*", SearchOption.AllDirectories)
                .Where(MediaFoundationAudioReader.IsSupportedFile)
                .ToList();
        }

        if (files.Count == 0)
            return null;

        string folderName = new DirectoryInfo(folderPath).Name;
        return ImportLocalFilesInternal(files, folderPath, folderName);
    }

    /// <summary>
    /// Imports one or more local audio files as an album/playlist entry in the Library.
    /// </summary>
    public LibraryAlbumEntry? ImportLocalFiles(IReadOnlyList<string> filePaths, string? customAlbumTitle = null)
    {
        var valid = filePaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p) && MediaFoundationAudioReader.IsSupportedFile(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (valid.Count == 0)
            return null;

        string? commonDir = Path.GetDirectoryName(valid[0]);
        bool sameDir = !string.IsNullOrWhiteSpace(commonDir) &&
                       valid.All(p => string.Equals(Path.GetDirectoryName(p), commonDir, StringComparison.OrdinalIgnoreCase));

        string fallbackTitle = !string.IsNullOrWhiteSpace(customAlbumTitle)
            ? customAlbumTitle
            : (valid.Count == 1
                ? Path.GetFileNameWithoutExtension(valid[0])
                : (sameDir && !string.IsNullOrWhiteSpace(commonDir)
                    ? new DirectoryInfo(commonDir).Name
                    : $"本機播放清單 ({valid.Count} 首)"));

        return ImportLocalFilesInternal(valid, sameDir ? commonDir : null, fallbackTitle);
    }

    /// <summary>
    /// Handles drag-and-drop of any mix of folders and audio files. Returns all newly imported/updated albums.
    /// </summary>
    public List<LibraryAlbumEntry> ImportDroppedPaths(IEnumerable<string> paths)
    {
        var imported = new List<LibraryAlbumEntry>();
        var looseFiles = new List<string>();

        foreach (string p in paths)
        {
            if (Directory.Exists(p))
            {
                var entry = ImportLocalFolder(p);
                if (entry != null)
                    imported.Add(entry);
            }
            else if (File.Exists(p) && MediaFoundationAudioReader.IsSupportedFile(p))
            {
                looseFiles.Add(p);
            }
        }

        if (looseFiles.Count > 0)
        {
            var entry = ImportLocalFiles(looseFiles);
            if (entry != null)
                imported.Add(entry);
        }

        return imported;
    }

    private LibraryAlbumEntry ImportLocalFilesInternal(List<string> filePaths, string? folderPath, string fallbackAlbumTitle)
    {
        var parsedItems = new List<(string path, AudioFileMetadata tag, int sectors)>(filePaths.Count);
        byte[]? embeddedCover = null;
        string embeddedCoverExt = ".jpg";

        foreach (string file in filePaths)
        {
            var tag = AudioTagReader.Read(file);
            if (embeddedCover == null && tag.CoverBytes != null && tag.CoverBytes.Length > 256)
            {
                embeddedCover = tag.CoverBytes;
                embeddedCoverExt = tag.CoverExtension;
            }

            TimeSpan dur = MediaFoundationAudioReader.ProbeDuration(file);
            int sectors = Math.Max(75, (int)Math.Round(dur.TotalSeconds * 75.0));
            parsedItems.Add((file, tag, sectors));
        }

        // Sort cleanly by embedded TrackNumber (if present), then by filename
        parsedItems.Sort((a, b) =>
        {
            int ta = a.tag.TrackNumber > 0 ? a.tag.TrackNumber : int.MaxValue;
            int tb = b.tag.TrackNumber > 0 ? b.tag.TrackNumber : int.MaxValue;
            int cmp = ta.CompareTo(tb);
            if (cmp != 0) return cmp;
            return StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a.path), Path.GetFileName(b.path));
        });

        // Infer album title, artist, year, and format badge from tags
        string albumTitle = parsedItems.Select(x => x.tag.Album).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))
                            ?? fallbackAlbumTitle;
        string albumArtist = parsedItems.Select(x => x.tag.Artist).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))
                             ?? string.Empty;
        string year = parsedItems.Select(x => x.tag.Year).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))
                      ?? string.Empty;

        string extBadge = parsedItems
            .Select(x => Path.GetExtension(x.path).TrimStart('.').ToUpperInvariant())
            .GroupBy(e => e)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .FirstOrDefault() ?? "AUDIO";

        // Stable deterministic ID so re-importing the same folder updates cleanly
        string idKey = !string.IsNullOrWhiteSpace(folderPath)
            ? "DIR:" + Path.GetFullPath(folderPath).ToLowerInvariant()
            : "FILES:" + string.Join("|", parsedItems.Select(x => Path.GetFullPath(x.path).ToLowerInvariant()));
        string hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(idKey)))[..16];
        string discId = "LOCAL_" + hash;

        // Resolve cover art: embedded tag cover -> folder cover.jpg/png
        string? coverPath = null;
        if (embeddedCover != null)
        {
            try
            {
                string cacheDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "TrayDeck",
                    "cache",
                    discId);
                Directory.CreateDirectory(cacheDir);
                string target = Path.Combine(cacheDir, "cover" + embeddedCoverExt);
                File.WriteAllBytes(target, embeddedCover);
                coverPath = target;
            }
            catch { }
        }
        if (coverPath == null && !string.IsNullOrWhiteSpace(folderPath))
        {
            coverPath = AudioTagReader.FindFolderCoverImage(folderPath);
        }

        var tracks = new List<LibraryTrackEntry>(parsedItems.Count);
        for (int i = 0; i < parsedItems.Count; i++)
        {
            var item = parsedItems[i];
            tracks.Add(new LibraryTrackEntry
            {
                TrackNumber = i + 1,
                Title = item.tag.Title,
                Artist = string.IsNullOrWhiteSpace(item.tag.Artist) ? albumArtist : item.tag.Artist,
                SectorCount = item.sectors,
                LocalAudioPath = item.path
            });
        }

        LibraryAlbumEntry result;
        lock (_lock)
        {
            var existing = _albums.FirstOrDefault(a => string.Equals(a.DiscId, discId, StringComparison.Ordinal));
            if (existing == null)
            {
                existing = new LibraryAlbumEntry
                {
                    DiscId = discId,
                    AddedAt = DateTimeOffset.UtcNow
                };
                _albums.Add(existing);
            }

            existing.AlbumTitle = albumTitle;
            existing.AlbumArtist = albumArtist;
            existing.ReleaseYear = year;
            existing.MetadataSource = extBadge;
            existing.LocalFolderPath = folderPath ?? Path.GetDirectoryName(parsedItems[0].path);
            existing.IsSavedLocally = true;
            existing.IsImportedLocal = true;
            existing.LastPlayedAt = DateTimeOffset.UtcNow;
            if (!string.IsNullOrWhiteSpace(coverPath) && File.Exists(coverPath))
                existing.CoverArtPath = coverPath;
            existing.Tracks = tracks;

            SaveInternal();
            result = existing;
        }

        LibraryChanged?.Invoke();
        return result;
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
                TimeSpan dur = MediaFoundationAudioReader.ProbeDuration(t.LocalAudioPath);
                if (dur > TimeSpan.Zero)
                {
                    sectors = (int)Math.Max(75, Math.Round(dur.TotalSeconds * 75.0));
                }
                else
                {
                    long len = new FileInfo(t.LocalAudioPath).Length;
                    sectors = (int)Math.Max(1, (len - 44) / CdDriveNative.RAW_SECTOR_SIZE);
                }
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
            DriveLetter = entry.IsImportedLocal ? "FILE" : "LIB",
            IsLocalAlbum = true,
            LocalFolderPath = entry.LocalFolderPath,
            DiscId = entry.DiscId,
            FirstAudioTrack = tracks.Count > 0 ? tracks[0].TrackNumber : 1,
            LastAudioTrack = tracks.Count > 0 ? tracks[^1].TrackNumber : 0,
            LeadOutOffset = runningLba + 150,
            AlbumTitle = entry.AlbumTitle,
            AlbumArtist = entry.AlbumArtist,
            ReleaseYear = entry.ReleaseYear,
            MetadataSource = entry.IsImportedLocal
                ? (string.IsNullOrWhiteSpace(entry.MetadataSource) ? "LOCAL" : entry.MetadataSource)
                : "LOCAL WAV",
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
                    "TrayDeck",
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

            // Never delete original user files for imported local music — only remove the library entry
            if (entry.IsImportedLocal)
            {
                _albums.Remove(entry);
                SaveInternal();
            }
            else
            {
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
