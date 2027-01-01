using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Morion.Graphics.Views.Native;

/// <summary>
/// Linux X11 (<c>libX11.so.6</c>) 原生函式與結構宣告（純 <see cref="LibraryImportAttribute"/>，無託管委派跨邊界）。
/// </summary>
[SupportedOSPlatform("linux")]
internal static partial class X11NativeInterop
{
    internal const string LibX11 = "libX11.so.6";

    internal const int ZPixmap = 2;

    internal const int KeyPress = 2;
    internal const int ButtonPress = 4;
    internal const int ButtonRelease = 5;
    internal const int MotionNotify = 6;

    internal const nint KeyPressMask = 1 << 0;
    internal const nint ButtonPressMask = 1 << 2;
    internal const nint ButtonReleaseMask = 1 << 3;
    internal const nint PointerMotionMask = 1 << 6;
    internal const nint ExposureMask = 1 << 15;
    internal const nint StructureNotifyMask = 1 << 17;

    internal const uint ShiftMask = 1u << 0;
    internal const uint ControlMask = 1u << 2;
    internal const uint Mod1Mask = 1u << 3;

    internal const int ButtonLeft = 1;
    internal const int ButtonMiddle = 2;
    internal const int ButtonRight = 3;
    internal const int ButtonWheelUp = 4;
    internal const int ButtonWheelDown = 5;

    /// <summary>X11 <c>XImage</c> 對應結構（LP64 / ILP32 相容）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct XImage
    {
        public int Width;
        public int Height;
        public int XOffset;
        public int Format;
        public nint Data;
        public int ByteOrder;
        public int BitmapUnit;
        public int BitmapBitOrder;
        public int BitmapPad;
        public int Depth;
        public int BytesPerLine;
        public int BitsPerPixel;
        public nuint RedMask;
        public nuint GreenMask;
        public nuint BlueMask;
        public nint ObData;
        public nint FuncCreateImage;
        public nint FuncDestroyImage;
        public nint FuncGetPixel;
        public nint FuncPutPixel;
        public nint FuncSubImage;
        public nint FuncAddPixel;
    }

    [LibraryImport(LibX11, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial nint XOpenDisplay(string? displayName);

    [LibraryImport(LibX11)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial int XDefaultScreen(nint display);

    [LibraryImport(LibX11)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial nuint XRootWindow(nint display, int screenNumber);

    [LibraryImport(LibX11)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial nuint XCreateSimpleWindow(
        nint display,
        nuint parent,
        int x,
        int y,
        uint width,
        uint height,
        uint borderWidth,
        nuint border,
        nuint background);

    [LibraryImport(LibX11, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial int XStoreName(nint display, nuint window, string windowName);

    [LibraryImport(LibX11)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial int XMoveWindow(nint display, nuint window, int x, int y);

    [LibraryImport(LibX11)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial int XResizeWindow(nint display, nuint window, uint width, uint height);

    [LibraryImport(LibX11)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial int XSelectInput(nint display, nuint window, nint eventMask);

    [LibraryImport(LibX11)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial int XMapWindow(nint display, nuint window);

    [LibraryImport(LibX11)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial int XUnmapWindow(nint display, nuint window);

    [LibraryImport(LibX11)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial nint XDefaultGC(nint display, int screenNumber);

    [LibraryImport(LibX11)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial nint XDefaultVisual(nint display, int screenNumber);

    [LibraryImport(LibX11)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial int XDefaultDepth(nint display, int screenNumber);

    [LibraryImport(LibX11)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial nint XCreateImage(
        nint display,
        nint visual,
        uint depth,
        int format,
        int offset,
        nint data,
        uint width,
        uint height,
        int bitmapPad,
        int bytesPerLine);

    [LibraryImport(LibX11)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial int XPutImage(
        nint display,
        nuint drawable,
        nint gc,
        nint image,
        int srcX,
        int srcY,
        int destX,
        int destY,
        uint width,
        uint height);

    [LibraryImport(LibX11)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial int XPending(nint display);

    [LibraryImport(LibX11)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial int XNextEvent(nint display, nint eventReturn);

    [LibraryImport(LibX11)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial int XDestroyWindow(nint display, nuint window);

    [LibraryImport(LibX11)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial int XCloseDisplay(nint display);

    [LibraryImport(LibX11)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    internal static partial int XFree(nint data);
}
