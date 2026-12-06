using System.Runtime.InteropServices;

namespace SpinDeckCD.Audio;

/// <summary>
/// Rock-solid Windows waveOut PCM player (44.1kHz, 16-bit, stereo) using ring buffers and OS event signaling.
/// </summary>
public sealed class WaveOutPlayer : IDisposable
{
    private const uint WAVE_MAPPER = unchecked((uint)-1);
    private const uint CALLBACK_EVENT = 0x00050000;
    private const uint WHDR_DONE = 0x00000001;
    private const uint WHDR_PREPARED = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")]
    private static extern uint waveOutOpen(
        out IntPtr phwo,
        uint uDeviceID,
        ref WAVEFORMATEX pwfx,
        IntPtr dwCallback,
        IntPtr dwInstance,
        uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern uint waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveOutReset(IntPtr hwo);

    [DllImport("winmm.dll")]
    private static extern uint waveOutPause(IntPtr hwo);

    [DllImport("winmm.dll")]
    private static extern uint waveOutRestart(IntPtr hwo);

    [DllImport("winmm.dll")]
    private static extern uint waveOutClose(IntPtr hwo);

    [DllImport("winmm.dll")]
    private static extern uint waveOutSetVolume(IntPtr hwo, uint dwVolume);

    private sealed class BufferSlot : IDisposable
    {
        public byte[] Data;
        public GCHandle DataHandle;
        public IntPtr HeaderPtr;
        public bool InFlight;

        public BufferSlot(int capacity)
        {
            Data = new byte[capacity];
            DataHandle = GCHandle.Alloc(Data, GCHandleType.Pinned);
            HeaderPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEHDR>());
            Marshal.StructureToPtr(new WAVEHDR
            {
                lpData = DataHandle.AddrOfPinnedObject(),
                dwBufferLength = (uint)capacity
            }, HeaderPtr, false);
        }

        public WAVEHDR ReadHeader() => Marshal.PtrToStructure<WAVEHDR>(HeaderPtr);

        public void WriteHeader(WAVEHDR hdr) => Marshal.StructureToPtr(hdr, HeaderPtr, false);

        public void Dispose()
        {
            if (HeaderPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(HeaderPtr);
                HeaderPtr = IntPtr.Zero;
            }
            if (DataHandle.IsAllocated)
            {
                DataHandle.Free();
            }
        }
    }

    private readonly object _stateLock = new();
    private readonly int _bufferCount;
    private readonly int _bufferCapacity;
    private readonly AutoResetEvent _bufferDoneEvent = new(false);

    private IntPtr _hWaveOut = IntPtr.Zero;
    private BufferSlot[]? _slots;
    private float _volume = 0.85f;
    private bool _muted;
    private bool _disposed;

    public float LeftLevel { get; private set; }
    public float RightLevel { get; private set; }

    public WaveOutPlayer(int bufferCount = 5, int bufferCapacityBytes = 12 * 2352)
    {
        _bufferCount = bufferCount;
        _bufferCapacity = bufferCapacityBytes;
    }

    public bool Open()
    {
        lock (_stateLock)
        {
            if (_hWaveOut != IntPtr.Zero)
                return true;

            var format = new WAVEFORMATEX
            {
                wFormatTag = 1, // PCM
                nChannels = 2,
                nSamplesPerSec = 44100,
                wBitsPerSample = 16,
                nBlockAlign = 4,
                nAvgBytesPerSec = 44100 * 4,
                cbSize = 0
            };

            uint res = waveOutOpen(
                out IntPtr hwo,
                WAVE_MAPPER,
                ref format,
                _bufferDoneEvent.SafeWaitHandle.DangerousGetHandle(),
                IntPtr.Zero,
                CALLBACK_EVENT);

            if (res != 0 || hwo == IntPtr.Zero)
                return false;

            _hWaveOut = hwo;
            _slots = new BufferSlot[_bufferCount];
            for (int i = 0; i < _bufferCount; i++)
            {
                _slots[i] = new BufferSlot(_bufferCapacity);
            }

            ApplyVolumeInternal();
            return true;
        }
    }

    public bool WritePcm(byte[] source, int byteCount, CancellationToken ct)
    {
        if (byteCount <= 0)
            return true;

        int offset = 0;
        while (offset < byteCount && !ct.IsCancellationRequested)
        {
            int chunk = Math.Min(byteCount - offset, _bufferCapacity);
            BufferSlot? slot = AcquireFreeSlot(ct);
            if (slot == null || ct.IsCancellationRequested)
                return false;

            Buffer.BlockCopy(source, offset, slot.Data, 0, chunk);
            UpdateLevels(slot.Data, chunk);

            lock (_stateLock)
            {
                if (_hWaveOut == IntPtr.Zero)
                    return false;

                uint hdrSize = (uint)Marshal.SizeOf<WAVEHDR>();
                var hdr = slot.ReadHeader();
                if ((hdr.dwFlags & WHDR_PREPARED) != 0)
                {
                    waveOutUnprepareHeader(_hWaveOut, slot.HeaderPtr, hdrSize);
                }

                hdr.lpData = slot.DataHandle.AddrOfPinnedObject();
                hdr.dwBufferLength = (uint)chunk;
                hdr.dwFlags = 0;
                hdr.dwLoops = 0;
                slot.WriteHeader(hdr);

                if (waveOutPrepareHeader(_hWaveOut, slot.HeaderPtr, hdrSize) != 0)
                    return false;

                slot.InFlight = true;
                if (waveOutWrite(_hWaveOut, slot.HeaderPtr, hdrSize) != 0)
                {
                    slot.InFlight = false;
                    return false;
                }
            }

            offset += chunk;
        }

        return !ct.IsCancellationRequested;
    }

    private BufferSlot? AcquireFreeSlot(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            lock (_stateLock)
            {
                if (_hWaveOut == IntPtr.Zero || _slots == null)
                    return null;

                foreach (var slot in _slots)
                {
                    if (!slot.InFlight)
                        return slot;

                    var hdr = slot.ReadHeader();
                    if ((hdr.dwFlags & WHDR_DONE) != 0)
                    {
                        slot.InFlight = false;
                        return slot;
                    }
                }
            }

            // Wait briefly for OS waveOut buffer completion event
            WaitHandle.WaitAny(new[] { _bufferDoneEvent, ct.WaitHandle }, 40);
        }

        return null;
    }

    public void Pause()
    {
        lock (_stateLock)
        {
            if (_hWaveOut != IntPtr.Zero)
                waveOutPause(_hWaveOut);
        }
        LeftLevel = 0;
        RightLevel = 0;
    }

    public void Resume()
    {
        lock (_stateLock)
        {
            if (_hWaveOut != IntPtr.Zero)
                waveOutRestart(_hWaveOut);
        }
    }

    public void Reset()
    {
        lock (_stateLock)
        {
            if (_hWaveOut != IntPtr.Zero)
            {
                waveOutReset(_hWaveOut);
                if (_slots != null)
                {
                    uint hdrSize = (uint)Marshal.SizeOf<WAVEHDR>();
                    foreach (var slot in _slots)
                    {
                        var hdr = slot.ReadHeader();
                        if ((hdr.dwFlags & WHDR_PREPARED) != 0)
                        {
                            waveOutUnprepareHeader(_hWaveOut, slot.HeaderPtr, hdrSize);
                        }
                        slot.InFlight = false;
                    }
                }
            }
        }
        LeftLevel = 0;
        RightLevel = 0;
        _bufferDoneEvent.Set();
    }

    public void SetVolume(float volume01, bool muted)
    {
        lock (_stateLock)
        {
            _volume = Math.Clamp(volume01, 0f, 1f);
            _muted = muted;
            ApplyVolumeInternal();
        }
    }

    private void ApplyVolumeInternal()
    {
        if (_hWaveOut == IntPtr.Zero)
            return;

        float effective = _muted ? 0f : _volume;
        // Perceptual curve (slight quadratic feel for smoother low-volume control)
        ushort level = (ushort)Math.Clamp((int)(Math.Pow(effective, 1.4) * 0xFFFF), 0, 0xFFFF);
        uint stereo = ((uint)level << 16) | level;
        waveOutSetVolume(_hWaveOut, stereo);
    }

    private void UpdateLevels(byte[] pcm, int length)
    {
        if (_muted || length < 4)
        {
            LeftLevel = 0;
            RightLevel = 0;
            return;
        }

        double sumSqL = 0;
        double sumSqR = 0;
        int samples = 0;
        // Sample every 8th stereo frame for low CPU overhead
        for (int i = 0; i + 3 < length; i += 32)
        {
            short l = (short)(pcm[i] | (pcm[i + 1] << 8));
            short r = (short)(pcm[i + 2] | (pcm[i + 3] << 8));
            double nl = l / 32768.0;
            double nr = r / 32768.0;
            sumSqL += nl * nl;
            sumSqR += nr * nr;
            samples++;
        }

        if (samples > 0)
        {
            float rmsL = (float)Math.Sqrt(sumSqL / samples);
            float rmsR = (float)Math.Sqrt(sumSqR / samples);
            // Boost slightly for appealing VU meter deflection
            LeftLevel = Math.Clamp(rmsL * 2.4f * _volume, 0f, 1f);
            RightLevel = Math.Clamp(rmsR * 2.4f * _volume, 0f, 1f);
        }
    }

    public void Close()
    {
        lock (_stateLock)
        {
            if (_hWaveOut != IntPtr.Zero)
            {
                waveOutReset(_hWaveOut);
                if (_slots != null)
                {
                    uint hdrSize = (uint)Marshal.SizeOf<WAVEHDR>();
                    foreach (var slot in _slots)
                    {
                        var hdr = slot.ReadHeader();
                        if ((hdr.dwFlags & WHDR_PREPARED) != 0)
                            waveOutUnprepareHeader(_hWaveOut, slot.HeaderPtr, hdrSize);
                        slot.Dispose();
                    }
                    _slots = null;
                }
                waveOutClose(_hWaveOut);
                _hWaveOut = IntPtr.Zero;
            }
        }
        LeftLevel = 0;
        RightLevel = 0;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Close();
        _bufferDoneEvent.Dispose();
    }
}
