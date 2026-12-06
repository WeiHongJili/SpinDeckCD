using System.IO;
using System.Text;
using SpinDeckCD.Models;

namespace SpinDeckCD.Audio;

/// <summary>
/// Extracts Audio CD tracks directly to lossless 44.1kHz 16-bit stereo PCM WAV files.
/// </summary>
public static class CdRipper
{
    private const int SectorsPerBurst = 26;

    public static Task<Dictionary<int, string>> RipDiscToWavAsync(
        CdRomDrive drive,
        CdDiscInfo disc,
        string destinationFolder,
        IProgress<RipProgressInfo>? progress,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            Directory.CreateDirectory(destinationFolder);

            var savedPaths = new Dictionary<int, string>();
            long totalDiscSectors = Math.Max(1, disc.Tracks.Sum(t => (long)t.SectorCount));
            long completedSectors = 0;

            byte[] readBuf = new byte[SectorsPerBurst * CdDriveNative.RAW_SECTOR_SIZE];

            for (int i = 0; i < disc.Tracks.Count; i++)
            {
                ct.ThrowIfCancellationRequested();

                var track = disc.Tracks[i];
                string safeTitle = SanitizeFileName(track.DisplayTitle);
                string fileName = $"{track.TrackNumber:D2} - {safeTitle}.wav";
                string filePath = Path.Combine(destinationFolder, fileName);

                int trackSectors = track.SectorCount;
                long expectedDataBytes = (long)trackSectors * CdDriveNative.RAW_SECTOR_SIZE;
                long actualWrittenBytes = 0;

                try
                {
                    using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
                    WriteWavHeader(fs, (uint)Math.Min(expectedDataBytes, uint.MaxValue - 44));

                    int offset = 0;
                    while (offset < trackSectors)
                    {
                        ct.ThrowIfCancellationRequested();

                        int count = Math.Min(SectorsPerBurst, trackSectors - offset);
                        int absLba = track.StartLba + offset;

                        bool ok = drive.ReadAudioSectors(absLba, count, readBuf, out int bytesRead);
                        if (!ok || bytesRead <= 0)
                        {
                            // Retry up to 2 times for drive spin-up / scratch tolerance
                            for (int retry = 0; retry < 2 && (!ok || bytesRead <= 0); retry++)
                            {
                                Thread.Sleep(150);
                                ct.ThrowIfCancellationRequested();
                                ok = drive.ReadAudioSectors(absLba, count, readBuf, out bytesRead);
                            }
                        }

                        if (!ok || bytesRead <= 0)
                        {
                            throw new IOException($"無法讀取第 {track.TrackNumber} 首音軌 (LBA {absLba})");
                        }

                        fs.Write(readBuf, 0, bytesRead);
                        actualWrittenBytes += bytesRead;
                        offset += count;
                        completedSectors += count;

                        progress?.Report(new RipProgressInfo
                        {
                            CurrentTrackIndex = i + 1,
                            TotalTracks = disc.Tracks.Count,
                            TrackTitle = track.DisplayTitle,
                            OverallProgress01 = Math.Clamp((double)completedSectors / totalDiscSectors, 0.0, 1.0)
                        });
                    }

                    // Patch final exact byte size in WAV header
                    fs.Seek(0, SeekOrigin.Begin);
                    WriteWavHeader(fs, (uint)Math.Min(actualWrittenBytes, uint.MaxValue - 44));
                }
                catch
                {
                    // Clean up partial file on error or cancellation
                    try
                    {
                        if (File.Exists(filePath))
                            File.Delete(filePath);
                    }
                    catch { }
                    throw;
                }

                savedPaths[track.TrackNumber] = filePath;
            }

            // Copy cover art alongside saved WAV tracks if available
            if (!string.IsNullOrWhiteSpace(disc.CoverArtPath) && File.Exists(disc.CoverArtPath))
            {
                try
                {
                    string targetCover = Path.Combine(destinationFolder, "cover.jpg");
                    if (!string.Equals(disc.CoverArtPath, targetCover, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Copy(disc.CoverArtPath, targetCover, overwrite: true);
                    }
                }
                catch { }
            }

            return savedPaths;
        }, ct);
    }

    public static void WriteWavHeader(Stream stream, uint dataByteLength)
    {
        using var bw = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36u + dataByteLength);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));

        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16u);          // PCM chunk size
        bw.Write((ushort)1);    // AudioFormat = 1 (PCM)
        bw.Write((ushort)2);    // NumChannels = 2 (Stereo)
        bw.Write(44100u);       // SampleRate = 44100 Hz
        bw.Write(176400u);      // ByteRate = 44100 * 2 * 2
        bw.Write((ushort)4);    // BlockAlign = 4
        bw.Write((ushort)16);   // BitsPerSample = 16

        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataByteLength);
    }

    public static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Unknown";

        var sb = new StringBuilder(name.Length);
        char[] invalid = Path.GetInvalidFileNameChars();
        foreach (char c in name.Trim())
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }

        string cleaned = sb.ToString().Trim().TrimEnd('.');
        if (cleaned.Length > 72)
            cleaned = cleaned[..72].Trim();

        return string.IsNullOrWhiteSpace(cleaned) ? "Unknown" : cleaned;
    }
}
