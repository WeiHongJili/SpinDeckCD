using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SpinDeckCD.Models;

namespace SpinDeckCD.Audio;

/// <summary>
/// Safe wrapper for Windows optical drives using DeviceIoControl (TOC, CD-TEXT, CDDA raw read, eject/load).
/// </summary>
public sealed class CdRomDrive : IDisposable
{
    private readonly object _handleLock = new();
    private SafeFileHandle? _handle;
    private string _driveLetter = string.Empty;

    public string DriveLetter => _driveLetter;

    public static List<string> GetOpticalDrives()
    {
        var drives = new List<string>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (d.DriveType == DriveType.CDRom)
                {
                    // Normalize to "D:" format
                    string letter = d.Name.TrimEnd('\\');
                    drives.Add(letter);
                }
            }
        }
        catch
        {
            // Ignore drive enumeration failures
        }
        return drives;
    }

    public bool Open(string driveLetter)
    {
        lock (_handleLock)
        {
            CloseInternal();
            _driveLetter = NormalizeDriveLetter(driveLetter);
            if (string.IsNullOrEmpty(_driveLetter))
                return false;

            string devicePath = $@"\\.\{_driveLetter}";
            var handle = CdDriveNative.CreateFile(
                devicePath,
                CdDriveNative.GENERIC_READ,
                CdDriveNative.FILE_SHARE_READ | CdDriveNative.FILE_SHARE_WRITE,
                IntPtr.Zero,
                CdDriveNative.OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                handle.Dispose();
                return false;
            }

            _handle = handle;
            return true;
        }
    }

    public bool IsDiscInserted()
    {
        lock (_handleLock)
        {
            if (_handle == null || _handle.IsInvalid || _handle.IsClosed)
                return false;

            return CdDriveNative.DeviceIoControl(
                _handle,
                CdDriveNative.IOCTL_STORAGE_CHECK_VERIFY,
                IntPtr.Zero, 0,
                IntPtr.Zero, 0,
                out _,
                IntPtr.Zero);
        }
    }

    public CdDiscInfo? ReadDiscInfo()
    {
        lock (_handleLock)
        {
            if (_handle == null || _handle.IsInvalid || _handle.IsClosed)
                return null;

            uint tocSize = (uint)Marshal.SizeOf<CdDriveNative.CDROM_TOC>();
            bool ok = CdDriveNative.DeviceIoControl(
                _handle,
                CdDriveNative.IOCTL_CDROM_READ_TOC,
                IntPtr.Zero, 0,
                out CdDriveNative.CDROM_TOC toc,
                tocSize,
                out _,
                IntPtr.Zero);

            if (!ok || toc.TrackData == null || toc.LastTrack < toc.FirstTrack)
                return null;

            int entryCount = (toc.LastTrack - toc.FirstTrack) + 2; // includes lead-out 0xAA
            entryCount = Math.Min(entryCount, toc.TrackData.Length);

            var rawTracks = new List<CdDriveNative.TRACK_DATA>();
            CdDriveNative.TRACK_DATA? leadOut = null;

            for (int i = 0; i < entryCount; i++)
            {
                var td = toc.TrackData[i];
                if (td.TrackNumber == 0xAA)
                {
                    leadOut = td;
                    break;
                }
                if (td.TrackNumber >= toc.FirstTrack && td.TrackNumber <= toc.LastTrack)
                {
                    rawTracks.Add(td);
                }
            }

            if (rawTracks.Count == 0 || leadOut == null)
                return null;

            var audioTracks = new List<CdTrackInfo>();
            var offsetsByNum = new Dictionary<int, int>();
            int? firstTrailingDataOffset = null;

            for (int i = 0; i < rawTracks.Count; i++)
            {
                var cur = rawTracks[i];
                if (cur.IsDataTrack)
                {
                    // Enhanced CD (CD-Extra): multisession data track after audio tracks
                    if (audioTracks.Count > 0 && firstTrailingDataOffset == null)
                    {
                        firstTrailingDataOffset = cur.FrameOffset;
                    }
                    continue;
                }

                int nextLba = (i + 1 < rawTracks.Count)
                    ? rawTracks[i + 1].Lba
                    : leadOut.Value.Lba;

                // If next track is a multisession data track, subtract the 11400-sector session gap
                if (i + 1 < rawTracks.Count && rawTracks[i + 1].IsDataTrack)
                {
                    nextLba = Math.Max(cur.Lba, nextLba - 11400);
                }

                var trackInfo = new CdTrackInfo
                {
                    TrackNumber = cur.TrackNumber,
                    StartLba = Math.Max(0, cur.Lba),
                    EndLba = Math.Max(cur.Lba, nextLba),
                    FrameOffset = cur.FrameOffset,
                    IsAudio = true
                };

                audioTracks.Add(trackInfo);
                offsetsByNum[cur.TrackNumber] = cur.FrameOffset;
            }

            if (audioTracks.Count == 0)
                return null;

            int firstAudio = audioTracks[0].TrackNumber;
            int lastAudio = audioTracks[^1].TrackNumber;
            int mbLeadOutOffset = firstTrailingDataOffset.HasValue
                ? firstTrailingDataOffset.Value - 11400
                : leadOut.Value.FrameOffset;

            string discId = DiscIdCalculator.ComputeDiscId(
                firstAudio, lastAudio, mbLeadOutOffset, offsetsByNum);
            string tocQuery = DiscIdCalculator.BuildTocQueryString(
                firstAudio, lastAudio, mbLeadOutOffset, offsetsByNum);

            var disc = new CdDiscInfo
            {
                DriveLetter = _driveLetter,
                IsLocalAlbum = false,
                FirstAudioTrack = firstAudio,
                LastAudioTrack = lastAudio,
                LeadOutOffset = mbLeadOutOffset,
                DiscId = discId,
                TocQueryString = tocQuery,
                Tracks = audioTracks,
                AlbumTitle = "Audio CD",
                MetadataSource = "TOC"
            };

            // Attempt offline CD-TEXT extraction (gracefully ignored if unsupported)
            TryApplyCdText(disc);

            return disc;
        }
    }

    public bool ReadAudioSectors(int startLba, int sectorCount, byte[] destinationBuffer, out int bytesRead)
    {
        bytesRead = 0;
        lock (_handleLock)
        {
            if (_handle == null || _handle.IsInvalid || _handle.IsClosed)
                return false;

            int requiredBytes = sectorCount * CdDriveNative.RAW_SECTOR_SIZE;
            if (destinationBuffer.Length < requiredBytes)
                return false;

            var readInfo = new CdDriveNative.RAW_READ_INFO
            {
                DiskOffset = (long)startLba * CdDriveNative.COOKED_SECTOR_SIZE,
                SectorCount = (uint)sectorCount,
                TrackMode = CdDriveNative.TRACK_MODE_CDDA
            };

            bool ok = CdDriveNative.DeviceIoControl(
                _handle,
                CdDriveNative.IOCTL_CDROM_RAW_READ,
                ref readInfo,
                (uint)Marshal.SizeOf<CdDriveNative.RAW_READ_INFO>(),
                destinationBuffer,
                (uint)requiredBytes,
                out uint returned,
                IntPtr.Zero);

            bytesRead = (int)returned;
            return ok && bytesRead > 0;
        }
    }

    public bool Eject()
    {
        lock (_handleLock)
        {
            if (_handle == null || _handle.IsInvalid || _handle.IsClosed)
                return false;

            return CdDriveNative.DeviceIoControl(
                _handle,
                CdDriveNative.IOCTL_STORAGE_EJECT_MEDIA,
                IntPtr.Zero, 0,
                IntPtr.Zero, 0,
                out _,
                IntPtr.Zero);
        }
    }

    public bool LoadTray()
    {
        lock (_handleLock)
        {
            if (_handle == null || _handle.IsInvalid || _handle.IsClosed)
                return false;

            return CdDriveNative.DeviceIoControl(
                _handle,
                CdDriveNative.IOCTL_STORAGE_LOAD_MEDIA,
                IntPtr.Zero, 0,
                IntPtr.Zero, 0,
                out _,
                IntPtr.Zero);
        }
    }

    private void TryApplyCdText(CdDiscInfo disc)
    {
        if (_handle == null || _handle.IsInvalid || _handle.IsClosed)
            return;

        try
        {
            var req = new CdDriveNative.CDROM_READ_TOC_EX
            {
                FormatAndFlags = CdDriveNative.CDROM_READ_TOC_EX_FORMAT_CDTEXT,
                SessionTrack = 0
            };

            byte[] buf = new byte[4 + 18 * 256];
            bool ok = CdDriveNative.DeviceIoControl(
                _handle,
                CdDriveNative.IOCTL_CDROM_READ_TOC_EX,
                ref req,
                (uint)Marshal.SizeOf<CdDriveNative.CDROM_READ_TOC_EX>(),
                buf,
                (uint)buf.Length,
                out uint bytesReturned,
                IntPtr.Zero);

            if (!ok || bytesReturned < 22)
                return;

            int dataLen = ((buf[0] << 8) | buf[1]) + 2;
            int limit = Math.Min((int)bytesReturned, dataLen);

            var titles = new Dictionary<int, string>();
            var performers = new Dictionary<int, string>();

            var currentText = new List<byte>();
            byte activePackType = 0;
            int activeTrack = 0;

            void FlushCurrent()
            {
                if (currentText.Count == 0)
                    return;

                string text = Encoding.Latin1.GetString(currentText.ToArray()).Trim();
                currentText.Clear();
                if (string.IsNullOrWhiteSpace(text))
                    return;

                if (activePackType == 0x80) // Title
                    titles[activeTrack] = text;
                else if (activePackType == 0x81) // Performer
                    performers[activeTrack] = text;
            }

            // CD-TEXT packs start at byte 4, each pack is 18 bytes:
            // [0]=packType, [1]=trackNumber (0=album), [2]=seq, [3]=block/charPos, [4..15]=12 chars, [16..17]=CRC
            for (int pos = 4; pos + 18 <= limit; pos += 18)
            {
                byte packType = buf[pos];
                byte trackNum = (byte)(buf[pos + 1] & 0x7F);
                byte blockInfo = buf[pos + 3];
                bool isDoubleByte = (blockInfo & 0x80) != 0;
                int blockNum = (blockInfo >> 4) & 0x07;

                // Only parse block 0 single-byte packs for clean ASCII/Latin1 CD-TEXT
                if (blockNum != 0 || isDoubleByte)
                    continue;

                if (packType != 0x80 && packType != 0x81)
                    continue;

                if (packType != activePackType)
                {
                    FlushCurrent();
                    activePackType = packType;
                    activeTrack = trackNum;
                }
                else if (currentText.Count == 0)
                {
                    activeTrack = trackNum;
                }

                for (int c = 0; c < 12; c++)
                {
                    byte ch = buf[pos + 4 + c];
                    if (ch == 0)
                    {
                        FlushCurrent();
                        activeTrack++;
                    }
                    else
                    {
                        currentText.Add(ch);
                    }
                }
            }
            FlushCurrent();

            bool foundAny = false;
            if (titles.TryGetValue(0, out string? albumTitle) && !string.IsNullOrWhiteSpace(albumTitle))
            {
                disc.AlbumTitle = albumTitle;
                foundAny = true;
            }
            if (performers.TryGetValue(0, out string? albumArtist) && !string.IsNullOrWhiteSpace(albumArtist))
            {
                disc.AlbumArtist = albumArtist;
                foundAny = true;
            }
            foreach (var trk in disc.Tracks)
            {
                if (titles.TryGetValue(trk.TrackNumber, out string? tTitle) && !string.IsNullOrWhiteSpace(tTitle))
                {
                    trk.Title = tTitle;
                    foundAny = true;
                }
                if (performers.TryGetValue(trk.TrackNumber, out string? tArtist) && !string.IsNullOrWhiteSpace(tArtist))
                {
                    trk.Artist = tArtist;
                    foundAny = true;
                }
            }

            if (foundAny)
                disc.MetadataSource = "CD-TEXT";
        }
        catch
        {
            // CD-TEXT is optional; ignore any drive/format errors
        }
    }

    private static string NormalizeDriveLetter(string driveLetter)
    {
        if (string.IsNullOrWhiteSpace(driveLetter))
            return string.Empty;
        string s = driveLetter.Trim().TrimEnd('\\');
        if (s.Length == 1)
            s += ":";
        return s.ToUpperInvariant();
    }

    private void CloseInternal()
    {
        if (_handle != null)
        {
            _handle.Dispose();
            _handle = null;
        }
    }

    public void Dispose()
    {
        lock (_handleLock)
        {
            CloseInternal();
        }
    }
}
