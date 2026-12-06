using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SpinDeckCD.Audio;

internal static class CdDriveNative
{
    public const uint GENERIC_READ = 0x80000000;
    public const uint FILE_SHARE_READ = 0x00000001;
    public const uint FILE_SHARE_WRITE = 0x00000002;
    public const uint OPEN_EXISTING = 3;

    public const uint IOCTL_CDROM_READ_TOC = 0x00024000;
    public const uint IOCTL_CDROM_RAW_READ = 0x0002403E;
    public const uint IOCTL_CDROM_READ_TOC_EX = 0x00024054;
    public const uint IOCTL_STORAGE_CHECK_VERIFY = 0x002D4800;
    public const uint IOCTL_STORAGE_EJECT_MEDIA = 0x002D4808;
    public const uint IOCTL_STORAGE_LOAD_MEDIA = 0x002D480C;

    public const byte CDROM_READ_TOC_EX_FORMAT_CDTEXT = 0x05;

    public const uint TRACK_MODE_CDDA = 2;
    public const int RAW_SECTOR_SIZE = 2352;
    public const int COOKED_SECTOR_SIZE = 2048;
    public const int SECTORS_PER_SECOND = 75;

    [StructLayout(LayoutKind.Sequential)]
    public struct TRACK_DATA
    {
        public byte Reserved;
        public byte ControlAdr; // Low 4 bits = Control, High 4 bits = Adr
        public byte TrackNumber;
        public byte Reserved1;
        public byte Addr0;
        public byte Addr1; // Minutes (MSF)
        public byte Addr2; // Seconds (MSF)
        public byte Addr3; // Frames  (MSF)

        public bool IsDataTrack => (ControlAdr & 0x04) != 0;
        public int FrameOffset => ((Addr1 * 60) + Addr2) * SECTORS_PER_SECOND + Addr3;
        public int Lba => FrameOffset - 150;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CDROM_TOC
    {
        public byte Length0;
        public byte Length1;
        public byte FirstTrack;
        public byte LastTrack;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 100)]
        public TRACK_DATA[] TrackData;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CDROM_READ_TOC_EX
    {
        public byte FormatAndFlags; // Low 4 bits = Format, bit 7 = Msf
        public byte SessionTrack;
        public byte Reserved2;
        public byte Reserved3;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RAW_READ_INFO
    {
        public long DiskOffset; // LBA * 2048L
        public uint SectorCount;
        public uint TrackMode;  // 2 = CDDA
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern SafeFileHandle CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref RAW_READ_INFO lpInBuffer,
        uint nInBufferSize,
        [Out] byte[] lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref CDROM_READ_TOC_EX lpInBuffer,
        uint nInBufferSize,
        [Out] byte[] lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        out CDROM_TOC lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);
}
