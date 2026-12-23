using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>
/// Android NDK <c>libjnigraphics.so</c> 原生互通層（API 30+ <c>AImageDecoder</c> 與 <c>AndroidBitmap_compress</c>；
/// 動畫 API 31+ 採執行期動態匯出查詢，確保 API 30 裝置絕不擲出 <see cref="EntryPointNotFoundException"/>）。
/// </summary>
[SupportedOSPlatform("android")]
[SupportedOSPlatform("linux")]
internal static unsafe partial class AndroidImageDecoderNative
{
    internal const string LibJniGraphics = "libjnigraphics.so";

    internal const int ResultSuccess = 0;
    internal const int ResultFinished = -10;

    internal const int BitmapFormatRgba8888 = 1;

    internal const uint BitmapFlagsAlphaPremul = 0;
    internal const uint BitmapFlagsAlphaOpaque = 1;
    internal const uint BitmapFlagsAlphaUnpremul = 2;

    internal const int CompressFormatJpeg = 0;
    internal const int CompressFormatPng = 1;
    internal const int CompressFormatWebPLossy = 3;
    internal const int CompressFormatWebPLossless = 4;

    internal const int DataSpaceSrgb = 142671872;

    [StructLayout(LayoutKind.Sequential)]
    internal struct AndroidBitmapInfo
    {
        public uint Width;
        public uint Height;
        public uint Stride;
        public int Format;
        public uint Flags;
    }

    internal readonly struct AnimatedExports
    {
        public readonly delegate* unmanaged[Cdecl]<nint, byte> IsAnimated;
        public readonly delegate* unmanaged[Cdecl]<nint, int> GetRepeatCount;
        public readonly delegate* unmanaged[Cdecl]<nint, int> AdvanceFrame;
        public readonly delegate* unmanaged[Cdecl]<nint> FrameInfoCreate;
        public readonly delegate* unmanaged[Cdecl]<nint, void> FrameInfoDelete;
        public readonly delegate* unmanaged[Cdecl]<nint, nint, int> GetFrameInfo;
        public readonly delegate* unmanaged[Cdecl]<nint, long> FrameInfoGetDuration;

        public AnimatedExports(
            delegate* unmanaged[Cdecl]<nint, byte> isAnimated,
            delegate* unmanaged[Cdecl]<nint, int> getRepeatCount,
            delegate* unmanaged[Cdecl]<nint, int> advanceFrame,
            delegate* unmanaged[Cdecl]<nint> frameInfoCreate,
            delegate* unmanaged[Cdecl]<nint, void> frameInfoDelete,
            delegate* unmanaged[Cdecl]<nint, nint, int> getFrameInfo,
            delegate* unmanaged[Cdecl]<nint, long> frameInfoGetDuration)
        {
            IsAnimated = isAnimated;
            GetRepeatCount = getRepeatCount;
            AdvanceFrame = advanceFrame;
            FrameInfoCreate = frameInfoCreate;
            FrameInfoDelete = frameInfoDelete;
            GetFrameInfo = getFrameInfo;
            FrameInfoGetDuration = frameInfoGetDuration;
        }
    }

    private static readonly Lock AnimatedExportsLock = new();
    private static bool _animatedProbed;
    private static bool _hasAnimatedExports;
    private static AnimatedExports _animatedExports;

    internal static bool TryLoadJniGraphics(out nint handle) =>
        NativeLibrary.TryLoad(LibJniGraphics, out handle);

    internal static bool TryGetAnimatedExports(out AnimatedExports exports)
    {
        if (!Volatile.Read(ref _animatedProbed))
        {
            lock (AnimatedExportsLock)
            {
                if (!_animatedProbed)
                {
                    bool found = false;
                    AnimatedExports resolved = default;
                    if (TryLoadJniGraphics(out nint lib) &&
                        NativeLibrary.TryGetExport(lib, "AImageDecoder_isAnimated", out nint pIsAnim) &&
                        NativeLibrary.TryGetExport(lib, "AImageDecoder_getRepeatCount", out nint pRepeat) &&
                        NativeLibrary.TryGetExport(lib, "AImageDecoder_advanceFrame", out nint pAdvance) &&
                        NativeLibrary.TryGetExport(lib, "AImageDecoderFrameInfo_create", out nint pInfoCreate) &&
                        NativeLibrary.TryGetExport(lib, "AImageDecoderFrameInfo_delete", out nint pInfoDelete) &&
                        NativeLibrary.TryGetExport(lib, "AImageDecoder_getFrameInfo", out nint pGetInfo) &&
                        NativeLibrary.TryGetExport(lib, "AImageDecoderFrameInfo_getDuration", out nint pGetDur))
                    {
                        resolved = new AnimatedExports(
                            (delegate* unmanaged[Cdecl]<nint, byte>)pIsAnim,
                            (delegate* unmanaged[Cdecl]<nint, int>)pRepeat,
                            (delegate* unmanaged[Cdecl]<nint, int>)pAdvance,
                            (delegate* unmanaged[Cdecl]<nint>)pInfoCreate,
                            (delegate* unmanaged[Cdecl]<nint, void>)pInfoDelete,
                            (delegate* unmanaged[Cdecl]<nint, nint, int>)pGetInfo,
                            (delegate* unmanaged[Cdecl]<nint, long>)pGetDur);
                        found = true;
                    }
                    _animatedExports = resolved;
                    _hasAnimatedExports = found;
                    Volatile.Write(ref _animatedProbed, true);
                }
            }
        }

        exports = _animatedExports;
        return _hasAnimatedExports;
    }

    [LibraryImport(LibJniGraphics)]
    internal static partial int AImageDecoder_createFromBuffer(void* buffer, nuint length, nint* outDecoder);

    [LibraryImport(LibJniGraphics)]
    internal static partial void AImageDecoder_delete(nint decoder);

    [LibraryImport(LibJniGraphics)]
    internal static partial nint AImageDecoder_getHeaderInfo(nint decoder);

    [LibraryImport(LibJniGraphics)]
    internal static partial int AImageDecoderHeaderInfo_getWidth(nint headerInfo);

    [LibraryImport(LibJniGraphics)]
    internal static partial int AImageDecoderHeaderInfo_getHeight(nint headerInfo);

    [LibraryImport(LibJniGraphics)]
    internal static partial int AImageDecoder_setAndroidBitmapFormat(nint decoder, int format);

    [LibraryImport(LibJniGraphics)]
    internal static partial int AImageDecoder_setUnpremultipliedRequired(nint decoder, [MarshalAs(UnmanagedType.U1)] bool unpremultipliedRequired);

    [LibraryImport(LibJniGraphics)]
    internal static partial nuint AImageDecoder_getMinimumStride(nint decoder);

    [LibraryImport(LibJniGraphics)]
    internal static partial int AImageDecoder_decodeImage(nint decoder, void* pixels, nuint stride, nuint size);

    [LibraryImport(LibJniGraphics)]
    internal static partial int AndroidBitmap_compress(
        AndroidBitmapInfo* info,
        int dataspace,
        void* pixels,
        int format,
        int quality,
        void* userContext,
        delegate* unmanaged[Cdecl]<void*, void*, nuint, byte> writeFunc);
}
