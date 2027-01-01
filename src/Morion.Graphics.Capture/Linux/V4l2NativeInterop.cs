using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Morion.Graphics.Capture;

/// <summary>
/// 零第三方相依 Linux V4L2 libc 互操作封裝（純 <see cref="LibraryImportAttribute"/>，NativeAOT 相容）。
/// </summary>
[SupportedOSPlatform("linux")]
internal static unsafe partial class V4l2NativeInterop
{
    public const int ORdOnly = 0x0000;
    public const int ORdWr = 0x0002;
    public const int ONonBlock = 0x0800;

    public const int ProtRead = 0x1;
    public const int ProtWrite = 0x2;
    public const int MapShared = 0x01;
    public static readonly nint MapFailed = -1;

    public const short PollIn = 0x0001;
    public const uint V4l2BufTypeVideoCapture = 1;
    public const uint V4l2MemoryMmap = 1;
    public const uint V4l2CapVideoCapture = 0x00000001;
    public const uint V4l2FieldAny = 0;

    public const uint V4l2PixFmtYuyv = ('Y') | ((uint)'U' << 8) | ((uint)'Y' << 16) | ((uint)'V' << 24);
    public const uint V4l2PixFmtNv12 = ('N') | ((uint)'V' << 8) | ((uint)'1' << 16) | ((uint)'2' << 24);
    public const uint V4l2PixFmtMjpeg = ('M') | ((uint)'J' << 8) | ((uint)'P' << 16) | ((uint)'G' << 24);

    // Linux videodev2.h control IDs (V4L2_CID_BASE / V4L2_CID_CAMERA_CLASS_BASE).
    public const uint CidBrightness = 0x00980900;
    public const uint CidContrast = 0x00980901;
    public const uint CidSaturation = 0x00980902;
    public const uint CidGain = 0x00980913;
    public const uint CidWhiteBalanceTemperature = 0x0098091A;
    public const uint CidExposureAuto = 0x009A0901;
    public const uint CidExposureAbsolute = 0x009A0902;
    public const uint CidFocusAbsolute = 0x009A090A;
    public const uint CidFocusAuto = 0x009A090C;
    public const uint CidZoomAbsolute = 0x009A090D;

    // V4L2_EXPOSURE_AUTO = 0, V4L2_EXPOSURE_MANUAL = 1
    public const int V4l2ExposureAuto = 0;
    public const int V4l2ExposureManual = 1;

    private const uint IocWrite = 1u;
    private const uint IocRead = 2u;
    private const uint IocReadWrite = IocRead | IocWrite;
    private const uint V4l2Type = 'V';

    public static readonly nuint VidiocQueryCap = Ioc(IocRead, V4l2Type, 0, (uint)sizeof(V4l2Capability));
    public static readonly nuint VidiocGetFmt = Ioc(IocReadWrite, V4l2Type, 4, (uint)sizeof(V4l2Format));
    public static readonly nuint VidiocSetFmt = Ioc(IocReadWrite, V4l2Type, 5, (uint)sizeof(V4l2Format));
    public static readonly nuint VidiocReqBufs = Ioc(IocReadWrite, V4l2Type, 8, (uint)sizeof(V4l2RequestBuffers));
    public static readonly nuint VidiocQueryBuf = Ioc(IocReadWrite, V4l2Type, 9, (uint)sizeof(V4l2Buffer));
    public static readonly nuint VidiocQBuf = Ioc(IocReadWrite, V4l2Type, 15, (uint)sizeof(V4l2Buffer));
    public static readonly nuint VidiocDQBuf = Ioc(IocReadWrite, V4l2Type, 17, (uint)sizeof(V4l2Buffer));
    public static readonly nuint VidiocStreamOn = Ioc(IocWrite, V4l2Type, 18, sizeof(int));
    public static readonly nuint VidiocStreamOff = Ioc(IocWrite, V4l2Type, 19, sizeof(int));
    public static readonly nuint VidiocSetParm = Ioc(IocReadWrite, V4l2Type, 22, (uint)sizeof(V4l2StreamParm));
    public static readonly nuint VidiocGetCtrl = Ioc(IocReadWrite, V4l2Type, 27, (uint)sizeof(V4l2Control));
    public static readonly nuint VidiocSetCtrl = Ioc(IocReadWrite, V4l2Type, 28, (uint)sizeof(V4l2Control));

    private static nuint Ioc(uint dir, uint type, uint nr, uint size) =>
        ((nuint)dir << 30) | ((nuint)size << 16) | ((nuint)type << 8) | nr;

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int Open(string pathname, int flags);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    public static partial int Close(int fd);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    public static partial int Ioctl(int fd, nuint request, void* arg);

    [LibraryImport("libc", EntryPoint = "mmap", SetLastError = true)]
    public static partial nint Mmap(nint addr, nuint length, int prot, int flags, int fd, nint offset);

    [LibraryImport("libc", EntryPoint = "munmap", SetLastError = true)]
    public static partial int Munmap(nint addr, nuint length);

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    public static partial int Poll(V4l2PollFd* fds, nuint nfds, int timeoutMs);

    public static string ReadNullTerminatedAscii(byte* ptr, int maxLen)
    {
        int len = 0;
        while (len < maxLen && ptr[len] != 0)
        {
            len++;
        }

        return len == 0 ? string.Empty : Encoding.UTF8.GetString(new ReadOnlySpan<byte>(ptr, len));
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct V4l2PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct V4l2Capability
    {
        public fixed byte Driver[16];
        public fixed byte Card[32];
        public fixed byte BusInfo[32];
        public uint Version;
        public uint Capabilities;
        public uint DeviceCaps;
        public fixed uint Reserved[3];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct V4l2PixFormat
    {
        public uint Width;
        public uint Height;
        public uint PixelFormat;
        public uint Field;
        public uint BytesPerLine;
        public uint SizeImage;
        public uint ColorSpace;
        public uint Priv;
        public uint Flags;
        public uint YcbcrEnc;
        public uint Quantization;
        public uint XferFunc;
    }

    // LP64 Linux v4l2_format layout (union aligned to 8 bytes due to pointer member in v4l2_window).
    [StructLayout(LayoutKind.Explicit, Size = 208)]
    internal struct V4l2Format
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public V4l2PixFormat Pix;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct V4l2RequestBuffers
    {
        public uint Count;
        public uint Type;
        public uint Memory;
        public uint Capabilities;
        public byte Flags;
        public byte Reserved0;
        public byte Reserved1;
        public byte Reserved2;
    }

    // LP64 Linux v4l2_buffer layout (88 bytes).
    [StructLayout(LayoutKind.Explicit, Size = 88)]
    internal struct V4l2Buffer
    {
        [FieldOffset(0)] public uint Index;
        [FieldOffset(4)] public uint Type;
        [FieldOffset(8)] public uint BytesUsed;
        [FieldOffset(12)] public uint Flags;
        [FieldOffset(16)] public uint Field;
        [FieldOffset(56)] public uint Sequence;
        [FieldOffset(60)] public uint Memory;
        [FieldOffset(64)] public nuint OffsetOrUserPtr;
        [FieldOffset(72)] public uint Length;
        [FieldOffset(76)] public uint Reserved2;
        [FieldOffset(80)] public int RequestFd;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct V4l2Control
    {
        public uint Id;
        public int Value;
    }

    [StructLayout(LayoutKind.Explicit, Size = 204)]
    internal struct V4l2StreamParm
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(4)] public uint Capability;
        [FieldOffset(8)] public uint CaptureMode;
        [FieldOffset(12)] public uint TimePerFrameNumerator;
        [FieldOffset(16)] public uint TimePerFrameDenominator;
    }
}
