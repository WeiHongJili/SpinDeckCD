using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using SpinDeckCD.Models;

namespace SpinDeckCD.Services;

/// <summary>
/// Fetches album info, track names, and album cover art from MusicBrainz (exact DiscID) + Cover Art Archive
/// with automatic retries, progressive UI updates, fast iTunes Taiwan cover fallback, and local disk caching.
/// </summary>
public sealed class MetadataService : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _cacheRoot;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public MetadataService()
    {
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        _http.DefaultRequestHeaders.UserAgent.Clear();
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("SpinDeckCD/1.0.0 (https://github.com/WeiHongJili/SpinDeckCD)");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        _cacheRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SpinDeckCD",
            "cache");
        Directory.CreateDirectory(_cacheRoot);
    }

    public async Task<bool> PopulateDiscMetadataAsync(
        CdDiscInfo disc,
        bool forceRefresh = false,
        Action? onPartialUpdate = null,
        CancellationToken ct = default)
    {
        if (disc.IsLocalAlbum || string.IsNullOrWhiteSpace(disc.DiscId))
            return false;

        string discDir = Path.Combine(_cacheRoot, SanitizePath(disc.DiscId));
        string metaPath = Path.Combine(discDir, "metadata.json");
        string coverPath = Path.Combine(discDir, "cover.jpg");

        // 1. Try local cache first unless forceRefresh is requested
        if (!forceRefresh && File.Exists(metaPath))
        {
            try
            {
                string json = await File.ReadAllTextAsync(metaPath, ct);
                var cached = JsonSerializer.Deserialize<CachedDiscMetadata>(json, JsonOptions);
                if (cached != null)
                {
                    if (!cached.NotFoundOnServer)
                    {
                        bool hasCover = File.Exists(coverPath);
                        ApplyCachedMetadata(disc, cached, hasCover ? coverPath : null);
                        onPartialUpdate?.Invoke();

                        // If text metadata was cached without a cover, try grabbing cover in background
                        if (!hasCover)
                        {
                            string? lateCover = await FetchCoverWithFallbackAsync(
                                cached.ReleaseMbid, null, cached.AlbumArtist, cached.AlbumTitle, coverPath, ct);
                            if (lateCover != null)
                            {
                                disc.CoverArtPath = lateCover;
                                onPartialUpdate?.Invoke();
                            }
                        }
                        return true;
                    }

                    if (DateTimeOffset.UtcNow - cached.FetchedAt < TimeSpan.FromHours(6))
                        return false;
                }
            }
            catch
            {
                // Ignore corrupted cache
            }
        }

        // 2. Query MusicBrainz by EXACT DiscID with automatic retry on 503 / transient timeout
        try
        {
            string exactUrl = $"https://musicbrainz.org/ws/2/discid/{Uri.EscapeDataString(disc.DiscId)}?inc=recordings+artists+release-groups&fmt=json";
            var (statusCode, body) = await GetStringWithRetryAsync(exactUrl, maxAttempts: 3, ct);

            if (statusCode == HttpStatusCode.OK && !string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                var parsed = ParseMusicBrainzResponse(doc.RootElement, disc, out string? releaseMbid, out string? releaseGroupMbid);
                if (parsed != null)
                {
                    Directory.CreateDirectory(discDir);

                    // Stage A: Apply & persist album title + track names IMMEDIATELY (don't wait for slow cover CDN!)
                    await File.WriteAllTextAsync(metaPath, JsonSerializer.Serialize(parsed, JsonOptions), ct);
                    ApplyCachedMetadata(disc, parsed, File.Exists(coverPath) ? coverPath : null);
                    onPartialUpdate?.Invoke();

                    // Stage B: Download cover art (Cover Art Archive -> fast iTunes Taiwan 600x600 fallback)
                    string? savedCoverPath = await FetchCoverWithFallbackAsync(
                        releaseMbid, releaseGroupMbid, parsed.AlbumArtist, parsed.AlbumTitle, coverPath, ct);

                    if (savedCoverPath != null)
                    {
                        disc.CoverArtPath = savedCoverPath;
                        onPartialUpdate?.Invoke();
                    }

                    return true;
                }
            }

            // 3. Exact DiscID not found -> If CD-TEXT gave us Artist + Album, fetch official 600x600 cover art from iTunes (TW store)
            bool hasCdText = !string.IsNullOrWhiteSpace(disc.AlbumTitle) &&
                             !string.Equals(disc.AlbumTitle, "Audio CD", StringComparison.OrdinalIgnoreCase);

            if (hasCdText)
            {
                Directory.CreateDirectory(discDir);
                string? itunesCover = await TryFetchItunesCoverAsync(disc.AlbumArtist, disc.AlbumTitle, coverPath, ct);
                if (itunesCover != null)
                {
                    var cdTextMeta = new CachedDiscMetadata
                    {
                        DiscId = disc.DiscId,
                        AlbumTitle = disc.AlbumTitle,
                        AlbumArtist = disc.AlbumArtist,
                        ReleaseYear = disc.ReleaseYear,
                        MetadataSource = "CD-TEXT + Cover",
                        FetchedAt = DateTimeOffset.UtcNow
                    };
                    foreach (var trk in disc.Tracks)
                    {
                        if (!string.IsNullOrWhiteSpace(trk.Title))
                            cdTextMeta.TrackTitles[trk.TrackNumber] = trk.Title;
                        if (!string.IsNullOrWhiteSpace(trk.Artist))
                            cdTextMeta.TrackArtists[trk.TrackNumber] = trk.Artist;
                    }
                    await File.WriteAllTextAsync(metaPath, JsonSerializer.Serialize(cdTextMeta, JsonOptions), ct);
                    ApplyCachedMetadata(disc, cdTextMeta, itunesCover);
                    onPartialUpdate?.Invoke();
                    return true;
                }
            }

            if (statusCode == HttpStatusCode.NotFound)
            {
                SaveNotFoundCache(discDir, metaPath, disc.DiscId);
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    private async Task<(HttpStatusCode? status, string? body)> GetStringWithRetryAsync(
        string url,
        int maxAttempts,
        CancellationToken ct)
    {
        HttpStatusCode? lastStatus = null;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var resp = await _http.GetAsync(url, ct);
                lastStatus = resp.StatusCode;

                if (resp.IsSuccessStatusCode)
                {
                    return (resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
                }

                // 404 is definitive — no need to retry
                if (resp.StatusCode == HttpStatusCode.NotFound)
                    return (resp.StatusCode, null);

                // MusicBrainz 503 / 429 rate-limit -> short backoff and retry
                if (attempt < maxAttempts)
                {
                    await Task.Delay(1100 * attempt, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                if (attempt < maxAttempts)
                {
                    await Task.Delay(900 * attempt, ct);
                }
            }
        }
        return (lastStatus, null);
    }

    private async Task<string?> FetchCoverWithFallbackAsync(
        string? releaseMbid,
        string? releaseGroupMbid,
        string artist,
        string album,
        string coverPath,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(releaseMbid))
        {
            if (await TryDownloadCoverAsync($"https://coverartarchive.org/release/{releaseMbid}/front-500", coverPath, 9, ct))
                return coverPath;
        }
        if (!string.IsNullOrWhiteSpace(releaseGroupMbid))
        {
            if (await TryDownloadCoverAsync($"https://coverartarchive.org/release-group/{releaseGroupMbid}/front-500", coverPath, 9, ct))
                return coverPath;
        }

        // Fast Apple iTunes Taiwan CDN fallback (600x600 high-res cover)
        return await TryFetchItunesCoverAsync(artist, album, coverPath, ct);
    }

    private async Task<string?> TryFetchItunesCoverAsync(
        string artist,
        string album,
        string destinationPath,
        CancellationToken ct)
    {
        try
        {
            string query = $"{artist} {album}".Trim();
            if (string.IsNullOrWhiteSpace(query))
                return null;

            string url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(query)}&country=tw&entity=album&limit=5";
            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
                return null;

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var results) ||
                results.ValueKind != JsonValueKind.Array ||
                results.GetArrayLength() == 0)
            {
                return null;
            }

            string? bestArtUrl = null;
            foreach (var item in results.EnumerateArray())
            {
                if (!item.TryGetProperty("artworkUrl100", out var artEl))
                    continue;
                string? art = artEl.GetString();
                if (string.IsNullOrWhiteSpace(art))
                    continue;

                bestArtUrl = art.Replace("100x100bb", "600x600bb");
                break;
            }

            if (!string.IsNullOrWhiteSpace(bestArtUrl) &&
                await TryDownloadCoverAsync(bestArtUrl, destinationPath, 10, ct))
            {
                return destinationPath;
            }
        }
        catch
        {
            // Optional fallback
        }
        return null;
    }

    private static CachedDiscMetadata? ParseMusicBrainzResponse(
        JsonElement root,
        CdDiscInfo disc,
        out string? selectedReleaseMbid,
        out string? selectedReleaseGroupMbid)
    {
        selectedReleaseMbid = null;
        selectedReleaseGroupMbid = null;

        if (!root.TryGetProperty("releases", out JsonElement releasesEl) ||
            releasesEl.ValueKind != JsonValueKind.Array ||
            releasesEl.GetArrayLength() == 0)
        {
            return null;
        }

        JsonElement? bestRelease = null;
        JsonElement? bestMedium = null;
        int bestScore = int.MinValue;

        foreach (var rel in releasesEl.EnumerateArray())
        {
            if (!rel.TryGetProperty("media", out JsonElement mediaEl) || mediaEl.ValueKind != JsonValueKind.Array)
                continue;

            int releaseBonus = 0;
            if (rel.TryGetProperty("status", out var statusEl) &&
                string.Equals(statusEl.GetString(), "Official", StringComparison.OrdinalIgnoreCase))
            {
                releaseBonus += 20;
            }
            if (rel.TryGetProperty("cover-art-archive", out var caaEl) &&
                caaEl.TryGetProperty("front", out var frontEl) &&
                frontEl.ValueKind == JsonValueKind.True)
            {
                releaseBonus += 40;
            }

            foreach (var med in mediaEl.EnumerateArray())
            {
                bool matchedDiscId = false;
                if (med.TryGetProperty("discs", out var discsEl) && discsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var d in discsEl.EnumerateArray())
                    {
                        if (d.TryGetProperty("id", out var idEl) &&
                            string.Equals(idEl.GetString(), disc.DiscId, StringComparison.Ordinal))
                        {
                            matchedDiscId = true;
                            break;
                        }
                    }
                }

                if (!matchedDiscId)
                    continue;

                int score = releaseBonus + 100;
                int trackCount = med.TryGetProperty("track-count", out var tcEl) ? tcEl.GetInt32() : 0;
                if (trackCount == disc.Tracks.Count)
                    score += 50;
                else if (Math.Abs(trackCount - disc.Tracks.Count) <= 1)
                    score += 15;

                if (med.TryGetProperty("tracks", out var tracksEl) &&
                    tracksEl.ValueKind == JsonValueKind.Array &&
                    tracksEl.GetArrayLength() > 0)
                {
                    score += 30;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    bestRelease = rel;
                    bestMedium = med;
                }
            }
        }

        if (bestRelease == null || bestMedium == null)
            return null;

        var relObj = bestRelease.Value;
        var medObj = bestMedium.Value;

        selectedReleaseMbid = relObj.TryGetProperty("id", out var relIdEl) ? relIdEl.GetString() : null;
        if (relObj.TryGetProperty("release-group", out var rgEl) &&
            rgEl.TryGetProperty("id", out var rgIdEl))
        {
            selectedReleaseGroupMbid = rgIdEl.GetString();
        }

        string albumTitle = relObj.TryGetProperty("title", out var titleEl)
            ? (titleEl.GetString() ?? "Audio CD")
            : "Audio CD";

        string albumArtist = ExtractArtistCredit(relObj);
        string year = string.Empty;
        if (relObj.TryGetProperty("date", out var dateEl))
        {
            string? dateStr = dateEl.GetString();
            if (!string.IsNullOrWhiteSpace(dateStr) && dateStr.Length >= 4)
                year = dateStr[..4];
        }

        var meta = new CachedDiscMetadata
        {
            DiscId = disc.DiscId,
            AlbumTitle = albumTitle,
            AlbumArtist = albumArtist,
            ReleaseYear = year,
            ReleaseMbid = selectedReleaseMbid ?? string.Empty,
            MetadataSource = "MusicBrainz",
            FetchedAt = DateTimeOffset.UtcNow
        };

        if (medObj.TryGetProperty("tracks", out var medTracks) && medTracks.ValueKind == JsonValueKind.Array)
        {
            int fallbackPos = 1;
            foreach (var trk in medTracks.EnumerateArray())
            {
                int pos = trk.TryGetProperty("position", out var posEl) ? posEl.GetInt32() : fallbackPos;
                string? tTitle = trk.TryGetProperty("title", out var ttEl) ? ttEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(tTitle) &&
                    trk.TryGetProperty("recording", out var recEl) &&
                    recEl.TryGetProperty("title", out var recTitleEl))
                {
                    tTitle = recTitleEl.GetString();
                }

                string tArtist = ExtractArtistCredit(trk);
                if (string.IsNullOrWhiteSpace(tArtist) && trk.TryGetProperty("recording", out var rec2))
                {
                    tArtist = ExtractArtistCredit(rec2);
                }

                if (!string.IsNullOrWhiteSpace(tTitle))
                    meta.TrackTitles[pos] = tTitle;
                if (!string.IsNullOrWhiteSpace(tArtist))
                    meta.TrackArtists[pos] = tArtist;

                fallbackPos++;
            }
        }

        return meta;
    }

    private static string ExtractArtistCredit(JsonElement element)
    {
        if (!element.TryGetProperty("artist-credit", out var credits) || credits.ValueKind != JsonValueKind.Array)
            return string.Empty;

        var parts = new List<string>();
        foreach (var item in credits.EnumerateArray())
        {
            string name = item.TryGetProperty("name", out var nameEl)
                ? (nameEl.GetString() ?? string.Empty)
                : string.Empty;

            if (string.IsNullOrWhiteSpace(name) &&
                item.TryGetProperty("artist", out var artEl) &&
                artEl.TryGetProperty("name", out var artNameEl))
            {
                name = artNameEl.GetString() ?? string.Empty;
            }

            string joinPhrase = item.TryGetProperty("joinphrase", out var jpEl)
                ? (jpEl.GetString() ?? string.Empty)
                : string.Empty;

            if (!string.IsNullOrWhiteSpace(name))
                parts.Add(name + joinPhrase);
        }

        return string.Concat(parts).Trim();
    }

    private async Task<bool> TryDownloadCoverAsync(string url, string destinationPath, int timeoutSeconds, CancellationToken ct)
    {
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Accept.Clear();
            req.Headers.Accept.ParseAdd("image/*");

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token);
            if (!resp.IsSuccessStatusCode)
                return false;

            byte[] bytes = await resp.Content.ReadAsByteArrayAsync(linkedCts.Token);
            if (bytes.Length < 256)
                return false;

            await File.WriteAllBytesAsync(destinationPath, bytes, linkedCts.Token);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ApplyCachedMetadata(CdDiscInfo disc, CachedDiscMetadata meta, string? coverPath)
    {
        if (!string.IsNullOrWhiteSpace(meta.AlbumTitle))
            disc.AlbumTitle = meta.AlbumTitle;
        if (!string.IsNullOrWhiteSpace(meta.AlbumArtist))
            disc.AlbumArtist = meta.AlbumArtist;
        if (!string.IsNullOrWhiteSpace(meta.ReleaseYear))
            disc.ReleaseYear = meta.ReleaseYear;
        if (!string.IsNullOrWhiteSpace(meta.MetadataSource))
            disc.MetadataSource = meta.MetadataSource;
        if (!string.IsNullOrWhiteSpace(coverPath) && File.Exists(coverPath))
            disc.CoverArtPath = coverPath;

        foreach (var trk in disc.Tracks)
        {
            if (meta.TrackTitles.TryGetValue(trk.TrackNumber, out string? title) && !string.IsNullOrWhiteSpace(title))
                trk.Title = title;
            if (meta.TrackArtists.TryGetValue(trk.TrackNumber, out string? artist) && !string.IsNullOrWhiteSpace(artist))
                trk.Artist = artist;
            else if (string.IsNullOrWhiteSpace(trk.Artist) && !string.IsNullOrWhiteSpace(disc.AlbumArtist))
                trk.Artist = disc.AlbumArtist;
        }
    }

    private static void SaveNotFoundCache(string discDir, string metaPath, string discId)
    {
        try
        {
            Directory.CreateDirectory(discDir);
            var notFound = new CachedDiscMetadata
            {
                DiscId = discId,
                NotFoundOnServer = true,
                FetchedAt = DateTimeOffset.UtcNow
            };
            File.WriteAllText(metaPath, JsonSerializer.Serialize(notFound, JsonOptions));
        }
        catch
        {
            // Ignore cache write failures
        }
    }

    private static string SanitizePath(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name;
    }

    public void Dispose()
    {
        _http.Dispose();
    }
}
