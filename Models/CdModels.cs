namespace TrayDeck.Models;

public enum PlaybackState
{
    NoDisc,
    Stopped,
    Playing,
    Paused,
    Loading,
    Ripping
}

public enum RepeatMode
{
    Off,
    All,
    One
}

public enum LcdTheme
{
    ClassicGreen,
    WarmAmber,
    IceCyan
}

public sealed class CdTrackInfo
{
    public int TrackNumber { get; set; }
    public int StartLba { get; set; }
    public int EndLba { get; set; }
    public int FrameOffset { get; set; } // MSF frames = StartLba + 150
    public bool IsAudio { get; set; } = true;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string? LocalAudioPath { get; set; }

    public int SectorCount => Math.Max(0, EndLba - StartLba);
    public TimeSpan Duration => TimeSpan.FromSeconds(SectorCount / 75.0);

    public string DisplayTitle => string.IsNullOrWhiteSpace(Title)
        ? $"Track {TrackNumber:D2}"
        : Title;

    public string DurationText => $"{(int)Duration.TotalMinutes:D2}:{Duration.Seconds:D2}";
}

public sealed class CdDiscInfo
{
    public string DriveLetter { get; set; } = string.Empty;
    public bool IsLocalAlbum { get; set; }
    public string? LocalFolderPath { get; set; }
    public int FirstAudioTrack { get; set; }
    public int LastAudioTrack { get; set; }
    public int LeadOutOffset { get; set; }
    public string DiscId { get; set; } = string.Empty;
    public string TocQueryString { get; set; } = string.Empty;
    public List<CdTrackInfo> Tracks { get; set; } = new();

    public string AlbumTitle { get; set; } = "Audio CD";
    public string AlbumArtist { get; set; } = string.Empty;
    public string ReleaseYear { get; set; } = string.Empty;
    public string MetadataSource { get; set; } = string.Empty;
    public string? CoverArtPath { get; set; }

    public TimeSpan TotalDuration =>
        TimeSpan.FromSeconds(Tracks.Sum(t => t.SectorCount) / 75.0);
}

public sealed class CachedDiscMetadata
{
    public string DiscId { get; set; } = string.Empty;
    public string AlbumTitle { get; set; } = string.Empty;
    public string AlbumArtist { get; set; } = string.Empty;
    public string ReleaseYear { get; set; } = string.Empty;
    public string ReleaseMbid { get; set; } = string.Empty;
    public string MetadataSource { get; set; } = string.Empty;
    public Dictionary<int, string> TrackTitles { get; set; } = new();
    public Dictionary<int, string> TrackArtists { get; set; } = new();
    public bool NotFoundOnServer { get; set; }
    public DateTimeOffset FetchedAt { get; set; }
}

public sealed class LibraryTrackEntry
{
    public int TrackNumber { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public int SectorCount { get; set; }
    public string? LocalAudioPath { get; set; }

    public string DisplayTitle => string.IsNullOrWhiteSpace(Title)
        ? $"Track {TrackNumber:D2}"
        : Title;

    public TimeSpan Duration => TimeSpan.FromSeconds(SectorCount / 75.0);
    public string DurationText => $"{(int)Duration.TotalMinutes:D2}:{Duration.Seconds:D2}";
}

public sealed class LibraryAlbumEntry
{
    public string DiscId { get; set; } = string.Empty;
    public string AlbumTitle { get; set; } = "Audio CD";
    public string AlbumArtist { get; set; } = string.Empty;
    public string ReleaseYear { get; set; } = string.Empty;
    public string MetadataSource { get; set; } = string.Empty;
    public string? CoverArtPath { get; set; }
    public string? LocalFolderPath { get; set; }
    public bool IsSavedLocally { get; set; }
    public bool IsImportedLocal { get; set; }
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastPlayedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<LibraryTrackEntry> Tracks { get; set; } = new();

    public TimeSpan TotalDuration => TimeSpan.FromSeconds(Tracks.Sum(t => t.SectorCount) / 75.0);
    public string TotalDurationText => $"{(int)TotalDuration.TotalMinutes:D2}:{TotalDuration.Seconds:D2}";
}

public sealed class RipProgressInfo
{
    public int CurrentTrackIndex { get; init; }
    public int TotalTracks { get; init; }
    public string TrackTitle { get; init; } = string.Empty;
    public double OverallProgress01 { get; init; }
}
