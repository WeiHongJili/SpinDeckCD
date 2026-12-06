using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace TrayDeck.Audio;

public sealed class AudioFileMetadata
{
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public string Year { get; set; } = string.Empty;
    public int TrackNumber { get; set; }
    public byte[]? CoverBytes { get; set; }
    public string CoverExtension { get; set; } = ".jpg";
}

/// <summary>
/// Zero-dependency tag & embedded cover art reader for MP3 (ID3v2), FLAC (Vorbis Comment + Picture), and M4A/MP4 (iTunes atoms).
/// </summary>
public static class AudioTagReader
{
    private static readonly Regex LeadingTrackRegex = new(@"^\s*(\d{1,3})\s*[-._\s]+\s*(.+)$", RegexOptions.Compiled);

    public static AudioFileMetadata Read(string filePath)
    {
        var meta = new AudioFileMetadata();
        try
        {
            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);

            if (ext == ".mp3")
                ParseId3v2(fs, meta);
            else if (ext == ".flac")
                ParseFlac(fs, meta);
            else if (ext == ".m4a" || ext == ".mp4" || ext == ".aac")
                ParseMp4(fs, meta);
        }
        catch
        {
            // Gracefully fall back to filename parsing
        }

        // Clean filename fallback if Title or TrackNumber missing
        string rawName = Path.GetFileNameWithoutExtension(filePath);
        var m = LeadingTrackRegex.Match(rawName);
        if (m.Success)
        {
            if (meta.TrackNumber <= 0 && int.TryParse(m.Groups[1].Value, out int n))
                meta.TrackNumber = n;
            if (string.IsNullOrWhiteSpace(meta.Title))
                meta.Title = m.Groups[2].Value.Trim();
        }
        else if (string.IsNullOrWhiteSpace(meta.Title))
        {
            meta.Title = rawName.Trim();
        }

        return meta;
    }

    public static string? FindFolderCoverImage(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            return null;

        string[] preferred =
        {
            "cover.jpg", "cover.jpeg", "cover.png", "cover.webp",
            "folder.jpg", "folder.jpeg", "folder.png",
            "front.jpg", "front.png", "album.jpg", "album.png", "artwork.jpg", "artwork.png"
        };

        foreach (string name in preferred)
        {
            string p = Path.Combine(folderPath, name);
            if (File.Exists(p))
                return p;
        }

        try
        {
            return Directory.EnumerateFiles(folderPath)
                .FirstOrDefault(f =>
                {
                    string e = Path.GetExtension(f).ToLowerInvariant();
                    return e is ".jpg" or ".jpeg" or ".png" or ".webp";
                });
        }
        catch
        {
            return null;
        }
    }

    // ================= ID3v2 (MP3) =================

    private static void ParseId3v2(FileStream fs, AudioFileMetadata meta)
    {
        if (fs.Length < 10)
            return;

        byte[] hdr = new byte[10];
        if (fs.Read(hdr, 0, 10) < 10)
            return;
        if (hdr[0] != 'I' || hdr[1] != 'D' || hdr[2] != '3')
            return;

        byte majorVer = hdr[3];
        if (majorVer < 3 || majorVer > 4)
            return;

        int tagSize = ReadSyncSafeInt(hdr, 6);
        long tagEnd = Math.Min(fs.Length, 10 + tagSize);

        // Skip extended header if present
        if ((hdr[5] & 0x40) != 0 && fs.Position + 4 <= tagEnd)
        {
            byte[] extHdr = new byte[4];
            fs.Read(extHdr, 0, 4);
            int extSize = majorVer == 4 ? ReadSyncSafeInt(extHdr, 0) - 4 : BinaryPrimitives.ReadInt32BigEndian(extHdr);
            if (extSize > 0)
                fs.Seek(extSize, SeekOrigin.Current);
        }

        byte[] frameHdr = new byte[10];
        while (fs.Position + 10 <= tagEnd)
        {
            if (fs.Read(frameHdr, 0, 10) < 10)
                break;

            if (frameHdr[0] == 0)
                break;

            string frameId = Encoding.ASCII.GetString(frameHdr, 0, 4);
            int frameSize = majorVer == 4
                ? ReadSyncSafeInt(frameHdr, 4)
                : BinaryPrimitives.ReadInt32BigEndian(frameHdr.AsSpan(4, 4));

            if (frameSize <= 0 || fs.Position + frameSize > tagEnd)
                break;

            if (frameId is "TIT2" or "TPE1" or "TPE2" or "TALB" or "TRCK" or "TYER" or "TDRC" ||
                (frameId == "APIC" && meta.CoverBytes == null && frameSize < 8_000_000))
            {
                byte[] data = new byte[frameSize];
                if (fs.Read(data, 0, frameSize) < frameSize)
                    break;

                if (frameId == "APIC")
                {
                    ParseId3Apic(data, meta);
                }
                else
                {
                    string text = DecodeId3Text(data).Trim();
                    switch (frameId)
                    {
                        case "TIT2":
                            if (!string.IsNullOrWhiteSpace(text)) meta.Title = text;
                            break;
                        case "TPE1":
                            if (!string.IsNullOrWhiteSpace(text)) meta.Artist = text;
                            break;
                        case "TPE2":
                            if (string.IsNullOrWhiteSpace(meta.Artist) && !string.IsNullOrWhiteSpace(text)) meta.Artist = text;
                            break;
                        case "TALB":
                            if (!string.IsNullOrWhiteSpace(text)) meta.Album = text;
                            break;
                        case "TRCK":
                            string numPart = text.Split('/')[0].Trim();
                            if (int.TryParse(numPart, out int tn)) meta.TrackNumber = tn;
                            break;
                        case "TYER":
                        case "TDRC":
                            if (string.IsNullOrWhiteSpace(meta.Year) && text.Length >= 4) meta.Year = text[..4];
                            break;
                    }
                }
            }
            else
            {
                fs.Seek(frameSize, SeekOrigin.Current);
            }
        }
    }

    private static void ParseId3Apic(byte[] data, AudioFileMetadata meta)
    {
        if (data.Length < 10)
            return;

        byte enc = data[0];
        int pos = 1;

        // MIME type (null-terminated ASCII)
        int mimeEnd = Array.IndexOf(data, (byte)0, pos);
        if (mimeEnd < 0 || mimeEnd + 2 >= data.Length)
            return;

        string mime = Encoding.ASCII.GetString(data, pos, mimeEnd - pos).ToLowerInvariant();
        pos = mimeEnd + 1;
        pos++; // picture type byte

        // Description (null-terminated according to encoding)
        if (enc == 1 || enc == 2)
        {
            while (pos + 1 < data.Length && !(data[pos] == 0 && data[pos + 1] == 0))
                pos += 2;
            pos += 2;
        }
        else
        {
            int descEnd = Array.IndexOf(data, (byte)0, pos);
            if (descEnd < 0)
                return;
            pos = descEnd + 1;
        }

        if (pos < data.Length && data.Length - pos > 256)
        {
            byte[] img = new byte[data.Length - pos];
            Buffer.BlockCopy(data, pos, img, 0, img.Length);
            meta.CoverBytes = img;
            meta.CoverExtension = mime.Contains("png") ? ".png" : ".jpg";
        }
    }

    private static string DecodeId3Text(byte[] data)
    {
        if (data.Length <= 1)
            return string.Empty;

        byte enc = data[0];
        ReadOnlySpan<byte> payload = data.AsSpan(1);
        string s = enc switch
        {
            0 => Encoding.Latin1.GetString(payload),
            1 => DecodeUtf16WithBom(payload),
            2 => Encoding.BigEndianUnicode.GetString(payload),
            3 => Encoding.UTF8.GetString(payload),
            _ => Encoding.UTF8.GetString(payload)
        };
        return s.TrimEnd('\0').Trim();
    }

    private static string DecodeUtf16WithBom(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes[2..]);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes[2..]);
        return Encoding.Unicode.GetString(bytes);
    }

    private static int ReadSyncSafeInt(byte[] buf, int offset) =>
        ((buf[offset] & 0x7F) << 21) |
        ((buf[offset + 1] & 0x7F) << 14) |
        ((buf[offset + 2] & 0x7F) << 7) |
        (buf[offset + 3] & 0x7F);

    // ================= FLAC (Vorbis Comment + Picture) =================

    private static void ParseFlac(FileStream fs, AudioFileMetadata meta)
    {
        byte[] magic = new byte[4];
        if (fs.Read(magic, 0, 4) < 4 || Encoding.ASCII.GetString(magic) != "fLaC")
            return;

        byte[] hdr = new byte[4];
        while (fs.Position + 4 <= fs.Length)
        {
            if (fs.Read(hdr, 0, 4) < 4)
                break;

            bool isLast = (hdr[0] & 0x80) != 0;
            int blockType = hdr[0] & 0x7F;
            int blockLen = (hdr[1] << 16) | (hdr[2] << 8) | hdr[3];

            if (blockLen < 0 || fs.Position + blockLen > fs.Length)
                break;

            if (blockType == 4 && blockLen < 2_000_000) // VORBIS_COMMENT
            {
                byte[] data = new byte[blockLen];
                if (fs.Read(data, 0, blockLen) == blockLen)
                    ParseVorbisComments(data, meta);
            }
            else if (blockType == 6 && meta.CoverBytes == null && blockLen < 10_000_000) // PICTURE
            {
                byte[] data = new byte[blockLen];
                if (fs.Read(data, 0, blockLen) == blockLen)
                    ParseFlacPicture(data, meta);
            }
            else
            {
                fs.Seek(blockLen, SeekOrigin.Current);
            }

            if (isLast)
                break;
        }
    }

    private static void ParseVorbisComments(byte[] data, AudioFileMetadata meta)
    {
        int pos = 0;
        if (pos + 4 > data.Length) return;
        int vendorLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos, 4));
        pos += 4 + vendorLen;
        if (pos + 4 > data.Length) return;

        int count = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos, 4));
        pos += 4;

        for (int i = 0; i < count && pos + 4 <= data.Length; i++)
        {
            int len = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos, 4));
            pos += 4;
            if (len < 0 || pos + len > data.Length) break;

            string entry = Encoding.UTF8.GetString(data, pos, len);
            pos += len;

            int eq = entry.IndexOf('=');
            if (eq <= 0) continue;
            string key = entry[..eq].Trim().ToUpperInvariant();
            string val = entry[(eq + 1)..].Trim();
            if (string.IsNullOrWhiteSpace(val)) continue;

            switch (key)
            {
                case "TITLE": meta.Title = val; break;
                case "ARTIST": meta.Artist = val; break;
                case "ALBUMARTIST":
                    if (string.IsNullOrWhiteSpace(meta.Artist)) meta.Artist = val;
                    break;
                case "ALBUM": meta.Album = val; break;
                case "DATE":
                case "YEAR":
                    if (string.IsNullOrWhiteSpace(meta.Year) && val.Length >= 4) meta.Year = val[..4];
                    break;
                case "TRACKNUMBER":
                    if (int.TryParse(val.Split('/')[0].Trim(), out int tn)) meta.TrackNumber = tn;
                    break;
            }
        }
    }

    private static void ParseFlacPicture(byte[] data, AudioFileMetadata meta)
    {
        int pos = 4; // skip picture type
        if (pos + 4 > data.Length) return;
        int mimeLen = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(pos, 4));
        pos += 4;
        if (mimeLen < 0 || pos + mimeLen > data.Length) return;
        string mime = Encoding.ASCII.GetString(data, pos, mimeLen).ToLowerInvariant();
        pos += mimeLen;

        if (pos + 4 > data.Length) return;
        int descLen = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(pos, 4));
        pos += 4 + descLen + 16; // skip description + width/height/depth/colors

        if (pos + 4 > data.Length) return;
        int imgLen = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(pos, 4));
        pos += 4;

        if (imgLen > 256 && pos + imgLen <= data.Length)
        {
            byte[] img = new byte[imgLen];
            Buffer.BlockCopy(data, pos, img, 0, imgLen);
            meta.CoverBytes = img;
            meta.CoverExtension = mime.Contains("png") ? ".png" : ".jpg";
        }
    }

    // ================= M4A / MP4 (iTunes ilst atoms) =================

    private static void ParseMp4(FileStream fs, AudioFileMetadata meta)
    {
        ScanMp4Boxes(fs, 0, fs.Length, meta, depth: 0);
    }

    private static void ScanMp4Boxes(FileStream fs, long start, long end, AudioFileMetadata meta, int depth)
    {
        if (depth > 8)
            return;

        long pos = start;
        byte[] hdr = new byte[8];
        while (pos + 8 <= end)
        {
            fs.Seek(pos, SeekOrigin.Begin);
            if (fs.Read(hdr, 0, 8) < 8)
                break;

            long size = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0, 4));
            string type = Encoding.Latin1.GetString(hdr, 4, 4);
            long headerSize = 8;

            if (size == 1)
            {
                byte[] ext = new byte[8];
                if (fs.Read(ext, 0, 8) < 8) break;
                size = BinaryPrimitives.ReadInt64BigEndian(ext);
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = end - pos;
            }

            if (size < headerSize || pos + size > end)
                break;

            long payloadStart = pos + headerSize;
            long boxEnd = pos + size;

            if (type is "moov" or "udta" or "ilst")
            {
                ScanMp4Boxes(fs, payloadStart, boxEnd, meta, depth + 1);
            }
            else if (type == "meta")
            {
                // FullBox: 4 bytes version/flags before child boxes
                if (payloadStart + 4 < boxEnd)
                    ScanMp4Boxes(fs, payloadStart + 4, boxEnd, meta, depth + 1);
            }
            else if (type is "\u00A9nam" or "\u00A9ART" or "aART" or "\u00A9alb" or "\u00A9day" or "trkn" or "covr")
            {
                ReadMp4IlstItem(fs, type, payloadStart, boxEnd, meta);
            }

            pos = boxEnd;
        }
    }

    private static void ReadMp4IlstItem(FileStream fs, string atomType, long start, long end, AudioFileMetadata meta)
    {
        long pos = start;
        byte[] hdr = new byte[8];
        while (pos + 8 <= end)
        {
            fs.Seek(pos, SeekOrigin.Begin);
            if (fs.Read(hdr, 0, 8) < 8) break;
            long size = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0, 4));
            string subType = Encoding.Latin1.GetString(hdr, 4, 4);
            if (size < 16 || pos + size > end) break;

            if (subType == "data")
            {
                // data atom: 8-byte hdr + 4-byte type indicator + 4-byte locale + payload
                byte[] metaHdr = new byte[8];
                if (fs.Read(metaHdr, 0, 8) < 8) break;
                uint dataType = BinaryPrimitives.ReadUInt32BigEndian(metaHdr.AsSpan(0, 4));
                int payloadLen = (int)(size - 16);
                if (payloadLen <= 0 || payloadLen > 10_000_000) break;

                byte[] payload = new byte[payloadLen];
                if (fs.Read(payload, 0, payloadLen) < payloadLen) break;

                if (atomType == "covr" && meta.CoverBytes == null && payloadLen > 256)
                {
                    meta.CoverBytes = payload;
                    meta.CoverExtension = dataType == 14 ? ".png" : ".jpg";
                }
                else if (atomType == "trkn" && payloadLen >= 4)
                {
                    meta.TrackNumber = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(2, 2));
                }
                else
                {
                    string text = Encoding.UTF8.GetString(payload).Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        switch (atomType)
                        {
                            case "\u00A9nam": meta.Title = text; break;
                            case "\u00A9ART": meta.Artist = text; break;
                            case "aART":
                                if (string.IsNullOrWhiteSpace(meta.Artist)) meta.Artist = text;
                                break;
                            case "\u00A9alb": meta.Album = text; break;
                            case "\u00A9day":
                                if (string.IsNullOrWhiteSpace(meta.Year) && text.Length >= 4) meta.Year = text[..4];
                                break;
                        }
                    }
                }
                break;
            }
            pos += size;
        }
    }
}
