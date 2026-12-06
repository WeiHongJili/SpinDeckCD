using System.Security.Cryptography;
using System.Text;

namespace SpinDeckCD.Audio;

/// <summary>
/// Computes MusicBrainz DiscID and fuzzy TOC strings according to the official MusicBrainz specification.
/// </summary>
public static class DiscIdCalculator
{
    /// <summary>
    /// Computes the MusicBrainz DiscID from track frame offsets (MSF frames = LBA + 150).
    /// </summary>
    /// <param name="firstTrack">First audio track number (typically 1).</param>
    /// <param name="lastTrack">Last audio track number (1..99).</param>
    /// <param name="leadOutOffset">Lead-out frame offset (MSF frames).</param>
    /// <param name="trackOffsetsByNumber">Map of track number (1..99) -> frame offset (MSF frames).</param>
    public static string ComputeDiscId(
        int firstTrack,
        int lastTrack,
        int leadOutOffset,
        IReadOnlyDictionary<int, int> trackOffsetsByNumber)
    {
        var sb = new StringBuilder(804);
        sb.Append(firstTrack.ToString("X2"));
        sb.Append(lastTrack.ToString("X2"));
        sb.Append(leadOutOffset.ToString("X8"));

        for (int trackNum = 1; trackNum <= 99; trackNum++)
        {
            if (trackNum >= firstTrack && trackNum <= lastTrack &&
                trackOffsetsByNumber.TryGetValue(trackNum, out int offset))
            {
                sb.Append(offset.ToString("X8"));
            }
            else
            {
                sb.Append("00000000");
            }
        }

        byte[] ascii = Encoding.ASCII.GetBytes(sb.ToString());
        byte[] sha1 = SHA1.HashData(ascii);
        string b64 = Convert.ToBase64String(sha1);

        // MusicBrainz URL-safe Base64 alphabet
        return b64.Replace('+', '.').Replace('/', '_').Replace('=', '-');
    }

    /// <summary>
    /// Builds the MusicBrainz TOC query parameter string for fuzzy lookup fallback.
    /// Format: "{firstTrack}+{lastTrack}+{leadOutOffset}+{t1}+{t2}+..."
    /// </summary>
    public static string BuildTocQueryString(
        int firstTrack,
        int lastTrack,
        int leadOutOffset,
        IReadOnlyDictionary<int, int> trackOffsetsByNumber)
    {
        var parts = new List<string>(3 + (lastTrack - firstTrack + 1))
        {
            firstTrack.ToString(),
            lastTrack.ToString(),
            leadOutOffset.ToString()
        };

        for (int trackNum = firstTrack; trackNum <= lastTrack; trackNum++)
        {
            int offset = trackOffsetsByNumber.TryGetValue(trackNum, out int val) ? val : 0;
            parts.Add(offset.ToString());
        }

        return string.Join('+', parts);
    }
}
