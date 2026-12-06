using System.Runtime.InteropServices;

namespace TrayDeck.Audio;

/// <summary>
/// Zero-dependency Windows Media Foundation audio decoder.
/// Decodes MP3, FLAC, M4A/AAC, WAV, WMA (and any MF-supported format) into 44.1kHz 16-bit stereo PCM.
/// </summary>
public sealed class MediaFoundationAudioReader : IDisposable
{
    private const uint MF_VERSION = 0x00020070;
    private const uint MFSTARTUP_NOSOCKET = 0x1;
    private const uint MF_SOURCE_READER_FIRST_AUDIO_STREAM = 0xFFFFFFFD;
    private const uint MF_SOURCE_READER_ALL_STREAMS = 0xFFFFFFFE;
    private const uint MF_SOURCE_READER_MEDIASOURCE = 0xFFFFFFFF;
    private const uint MF_SOURCE_READERF_ENDOFSTREAM = 0x00000002;

    private static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    private static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    private static readonly Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    private static readonly Guid MF_MT_AUDIO_BLOCK_ALIGNMENT = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    private static readonly Guid MF_MT_AUDIO_AVG_BYTES_PER_SECOND = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");

    private static readonly Guid MFMediaType_Audio = new("73647561-0000-0010-8000-00aa00389b71");
    private static readonly Guid MFAudioFormat_PCM = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid MF_PD_DURATION = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");
    private static readonly Guid GUID_NULL = Guid.Empty;

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public long hVal;
        [FieldOffset(8)] public ulong uhVal;
    }

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MFCreateSourceReaderFromURL(
        string pwszURL,
        IntPtr pAttributes,
        out IMFSourceReader ppSourceReader);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3")]
    private interface IMFAttributes
    {
        void GetItem(ref Guid guidKey, IntPtr pValue);
        void GetItemType(ref Guid guidKey, out int pType);
        void CompareItem(ref Guid guidKey, IntPtr Value, out bool pbResult);
        void Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        void GetUINT32(ref Guid guidKey, out uint punValue);
        void GetUINT64(ref Guid guidKey, out ulong punValue);
        void GetDouble(ref Guid guidKey, out double pfValue);
        void GetGUID(ref Guid guidKey, out Guid pguidValue);
        void GetStringLength(ref Guid guidKey, out uint pcchLength);
        void GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, IntPtr pcchLength);
        void GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        void GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        void GetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize, IntPtr pcbBlobSize);
        void GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        void GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        void SetItem(ref Guid guidKey, IntPtr Value);
        void DeleteItem(ref Guid guidKey);
        void DeleteAllItems();
        void SetUINT32(ref Guid guidKey, uint unValue);
        void SetUINT64(ref Guid guidKey, ulong unValue);
        void SetDouble(ref Guid guidKey, double fValue);
        void SetGUID(ref Guid guidKey, ref Guid guidValue);
        void SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        void SetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
        void SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        void LockStore();
        void UnlockStore();
        void GetCount(out uint pcItems);
        void GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        void CopyAllItems(IMFAttributes pDest);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555")]
    private interface IMFMediaType : IMFAttributes
    {
        new void GetItem(ref Guid guidKey, IntPtr pValue);
        new void GetItemType(ref Guid guidKey, out int pType);
        new void CompareItem(ref Guid guidKey, IntPtr Value, out bool pbResult);
        new void Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        new void GetUINT32(ref Guid guidKey, out uint punValue);
        new void GetUINT64(ref Guid guidKey, out ulong punValue);
        new void GetDouble(ref Guid guidKey, out double pfValue);
        new void GetGUID(ref Guid guidKey, out Guid pguidValue);
        new void GetStringLength(ref Guid guidKey, out uint pcchLength);
        new void GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, IntPtr pcchLength);
        new void GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        new void GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        new void GetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize, IntPtr pcbBlobSize);
        new void GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        new void GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        new void SetItem(ref Guid guidKey, IntPtr Value);
        new void DeleteItem(ref Guid guidKey);
        new void DeleteAllItems();
        new void SetUINT32(ref Guid guidKey, uint unValue);
        new void SetUINT64(ref Guid guidKey, ulong unValue);
        new void SetDouble(ref Guid guidKey, double fValue);
        new void SetGUID(ref Guid guidKey, ref Guid guidValue);
        new void SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        new void SetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
        new void SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        new void LockStore();
        new void UnlockStore();
        new void GetCount(out uint pcItems);
        new void GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        new void CopyAllItems(IMFAttributes pDest);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4")]
    private interface IMFSample : IMFAttributes
    {
        new void GetItem(ref Guid guidKey, IntPtr pValue);
        new void GetItemType(ref Guid guidKey, out int pType);
        new void CompareItem(ref Guid guidKey, IntPtr Value, out bool pbResult);
        new void Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        new void GetUINT32(ref Guid guidKey, out uint punValue);
        new void GetUINT64(ref Guid guidKey, out ulong punValue);
        new void GetDouble(ref Guid guidKey, out double pfValue);
        new void GetGUID(ref Guid guidKey, out Guid pguidValue);
        new void GetStringLength(ref Guid guidKey, out uint pcchLength);
        new void GetString(ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, IntPtr pcchLength);
        new void GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        new void GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        new void GetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize, IntPtr pcbBlobSize);
        new void GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        new void GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        new void SetItem(ref Guid guidKey, IntPtr Value);
        new void DeleteItem(ref Guid guidKey);
        new void DeleteAllItems();
        new void SetUINT32(ref Guid guidKey, uint unValue);
        new void SetUINT64(ref Guid guidKey, ulong unValue);
        new void SetDouble(ref Guid guidKey, double fValue);
        new void SetGUID(ref Guid guidKey, ref Guid guidValue);
        new void SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        new void SetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
        new void SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        new void LockStore();
        new void UnlockStore();
        new void GetCount(out uint pcItems);
        new void GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        new void CopyAllItems(IMFAttributes pDest);

        void GetSampleFlags(out uint pdwSampleFlags);
        void SetSampleFlags(uint dwSampleFlags);
        void GetSampleTime(out long phnsSampleTime);
        void SetSampleTime(long hnsSampleTime);
        void GetSampleDuration(out long phnsSampleDuration);
        void SetSampleDuration(long hnsSampleDuration);
        void GetBufferCount(out uint pdwBufferCount);
        void GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
        void ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("045fa593-8799-42b8-bc8d-8968c6453507")]
    private interface IMFMediaBuffer
    {
        void Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        void Unlock();
        void GetCurrentLength(out uint pcbCurrentLength);
        void SetCurrentLength(uint cbCurrentLength);
        void GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993")]
    private interface IMFSourceReader
    {
        void GetStreamSelection(uint dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] out bool pfSelected);
        void SetStreamSelection(uint dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] bool fSelected);
        void GetNativeMediaType(uint dwStreamIndex, uint dwMediaTypeIndex, out IMFMediaType ppMediaType);
        void GetCurrentMediaType(uint dwStreamIndex, out IMFMediaType ppMediaType);
        void SetCurrentMediaType(uint dwStreamIndex, IntPtr pdwReserved, IMFMediaType pMediaType);
        void SetCurrentPosition(ref Guid guidTimeFormat, ref PROPVARIANT varPosition);
        [PreserveSig]
        int ReadSample(
            uint dwStreamIndex,
            uint dwControlFlags,
            out uint pdwActualStreamIndex,
            out uint pdwStreamFlags,
            out long pllTimestamp,
            out IMFSample? ppSample);
        void Flush(uint dwStreamIndex);
        void GetServiceForStream(uint dwStreamIndex, ref Guid guidService, ref Guid riid, out IntPtr ppvObject);
        [PreserveSig]
        int GetPresentationAttribute(uint dwStreamIndex, ref Guid guidAttribute, out PROPVARIANT pvarAttribute);
    }

    public static readonly string[] SupportedExtensions =
    {
        ".mp3", ".flac", ".m4a", ".aac", ".wav", ".wma", ".ogg"
    };

    private static readonly object StartupLock = new();
    private static bool _mfInitialized;

    private IMFSourceReader? _reader;
    private byte[] _leftover = Array.Empty<byte>();
    private int _leftoverOffset;
    private int _leftoverCount;
    private bool _eof;
    private bool _disposed;

    public TimeSpan Duration { get; private set; }
    public int TotalSectors => Math.Max(1, (int)Math.Round(Duration.TotalSeconds * 75.0));

    public static bool IsSupportedFile(string path)
    {
        string ext = System.IO.Path.GetExtension(path);
        return SupportedExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase));
    }

    private static void EnsureMfStarted()
    {
        lock (StartupLock)
        {
            if (!_mfInitialized)
            {
                int hr = MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET);
                Marshal.ThrowExceptionForHR(hr);
                _mfInitialized = true;
            }
        }
    }

    public static TimeSpan ProbeDuration(string filePath)
    {
        try
        {
            using var reader = new MediaFoundationAudioReader(filePath);
            return reader.Duration;
        }
        catch
        {
            return TimeSpan.Zero;
        }
    }

    public MediaFoundationAudioReader(string filePath)
    {
        EnsureMfStarted();

        int hr = MFCreateSourceReaderFromURL(filePath, IntPtr.Zero, out var reader);
        Marshal.ThrowExceptionForHR(hr);
        _reader = reader;

        try
        {
            _reader.SetStreamSelection(MF_SOURCE_READER_ALL_STREAMS, false);
            _reader.SetStreamSelection(MF_SOURCE_READER_FIRST_AUDIO_STREAM, true);

            hr = MFCreateMediaType(out var outType);
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                Guid majorKey = MF_MT_MAJOR_TYPE;
                Guid majorVal = MFMediaType_Audio;
                outType.SetGUID(ref majorKey, ref majorVal);

                Guid subKey = MF_MT_SUBTYPE;
                Guid subVal = MFAudioFormat_PCM;
                outType.SetGUID(ref subKey, ref subVal);

                Guid chKey = MF_MT_AUDIO_NUM_CHANNELS;
                outType.SetUINT32(ref chKey, 2);

                Guid srKey = MF_MT_AUDIO_SAMPLES_PER_SECOND;
                outType.SetUINT32(ref srKey, 44100);

                Guid bpsKey = MF_MT_AUDIO_BITS_PER_SAMPLE;
                outType.SetUINT32(ref bpsKey, 16);

                Guid alignKey = MF_MT_AUDIO_BLOCK_ALIGNMENT;
                outType.SetUINT32(ref alignKey, 4);

                Guid avgKey = MF_MT_AUDIO_AVG_BYTES_PER_SECOND;
                outType.SetUINT32(ref avgKey, 44100 * 4);

                _reader.SetCurrentMediaType(MF_SOURCE_READER_FIRST_AUDIO_STREAM, IntPtr.Zero, outType);
            }
            finally
            {
                Marshal.ReleaseComObject(outType);
            }

            // Read total duration (100-nanosecond ticks)
            Guid durKey = MF_PD_DURATION;
            if (_reader.GetPresentationAttribute(MF_SOURCE_READER_MEDIASOURCE, ref durKey, out var prop) == 0)
            {
                try
                {
                    // VT_UI8 (21) or VT_I8 (20)
                    if (prop.vt == 21)
                        Duration = TimeSpan.FromTicks((long)prop.uhVal);
                    else if (prop.vt == 20 && prop.hVal > 0)
                        Duration = TimeSpan.FromTicks(prop.hVal);
                }
                finally
                {
                    PropVariantClear(ref prop);
                }
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Seek(TimeSpan position)
    {
        if (_reader == null || _disposed)
            return;

        long ticks = Math.Max(0, position.Ticks);
        Guid fmt = GUID_NULL;
        var prop = new PROPVARIANT
        {
            vt = 20, // VT_I8
            hVal = ticks
        };

        _reader.SetCurrentPosition(ref fmt, ref prop);
        _leftoverOffset = 0;
        _leftoverCount = 0;
        _eof = false;
    }

    /// <summary>
    /// Reads decoded 44.1kHz 16-bit stereo PCM bytes into buffer. Returns 0 at end of stream.
    /// </summary>
    public int ReadPcm(byte[] destination, int requestedBytes)
    {
        if (_reader == null || _disposed)
            return 0;

        int maxBytes = Math.Min(destination.Length, requestedBytes) & ~3;
        int written = 0;

        while (written < maxBytes)
        {
            if (_leftoverCount > 0)
            {
                int copy = Math.Min(_leftoverCount, maxBytes - written);
                Buffer.BlockCopy(_leftover, _leftoverOffset, destination, written, copy);
                _leftoverOffset += copy;
                _leftoverCount -= copy;
                written += copy;
                continue;
            }

            if (_eof)
                break;

            int hr = _reader.ReadSample(
                MF_SOURCE_READER_FIRST_AUDIO_STREAM,
                0,
                out _,
                out uint flags,
                out _,
                out var sample);

            if (hr != 0)
            {
                _eof = true;
                break;
            }

            if ((flags & MF_SOURCE_READERF_ENDOFSTREAM) != 0)
            {
                _eof = true;
            }

            if (sample == null)
            {
                if (_eof)
                    break;
                continue;
            }

            try
            {
                sample.ConvertToContiguousBuffer(out var mediaBuf);
                try
                {
                    mediaBuf.Lock(out IntPtr ptr, out _, out uint curLen);
                    try
                    {
                        int len = (int)curLen;
                        if (len > 0)
                        {
                            int need = maxBytes - written;
                            if (len <= need)
                            {
                                Marshal.Copy(ptr, destination, written, len);
                                written += len;
                            }
                            else
                            {
                                Marshal.Copy(ptr, destination, written, need);
                                written += need;

                                int rem = len - need;
                                if (_leftover.Length < rem)
                                    _leftover = new byte[rem];
                                Marshal.Copy(IntPtr.Add(ptr, need), _leftover, 0, rem);
                                _leftoverOffset = 0;
                                _leftoverCount = rem;
                            }
                        }
                    }
                    finally
                    {
                        mediaBuf.Unlock();
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(mediaBuf);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(sample);
            }
        }

        return written & ~3;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_reader != null)
        {
            try { Marshal.ReleaseComObject(_reader); } catch { }
            _reader = null;
        }
    }
}
