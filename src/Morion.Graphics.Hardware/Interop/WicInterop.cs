using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Morion.Graphics.Hardware.Interop;

[SupportedOSPlatform("windows")]
internal static unsafe class WicInterop
{
    public static readonly Guid CLSID_WICImagingFactory2 = new(0x317d06e8, 0x5f24, 0x433d, 0xbd, 0xf7, 0x79, 0xce, 0x68, 0xd8, 0xab, 0xc2);
    public static readonly Guid CLSID_WICImagingFactory = new(0xcacaf262, 0x9370, 0x4615, 0xa1, 0x3b, 0x9f, 0x55, 0x39, 0xda, 0x4c, 0x0a);
    public static readonly Guid IID_IWICImagingFactory2 = new("7B816B45-1996-4476-B132-DE9E247C8AF0");
    public static readonly Guid IID_IWICImagingFactory = new("ec5ec8a9-c395-4314-9c77-54d7a935ff70");

    public static readonly Guid GUID_ContainerFormatPng = new(0x1b7cfaf4, 0x713f, 0x473c, 0xbb, 0xcd, 0x61, 0x37, 0x42, 0x5f, 0xae, 0xaf);
    public static readonly Guid GUID_ContainerFormatJpeg = new(0x19e4a5aa, 0x5662, 0x4fc5, 0xa0, 0xc0, 0x17, 0x58, 0x02, 0x8e, 0x10, 0x57);
    public static readonly Guid GUID_ContainerFormatBmp = new(0x0af1d87e, 0xfcfe, 0x4188, 0xbd, 0xeb, 0xa7, 0x90, 0x64, 0x71, 0xcb, 0xe3);
    public static readonly Guid GUID_ContainerFormatGif = new(0x1f8a5601, 0x7d4d, 0x4cbd, 0x9c, 0x82, 0x1b, 0xc8, 0xd4, 0xee, 0xb9, 0xa5);
    public static readonly Guid GUID_ContainerFormatIco = new(0xa3a860c4, 0x338f, 0x4c17, 0x91, 0x9a, 0xfb, 0xa4, 0xb5, 0x62, 0x8f, 0x21);
    public static readonly Guid GUID_ContainerFormatWebp = new(0xe094b0e2, 0x67f2, 0x45b3, 0xb0, 0xea, 0x11, 0x53, 0x37, 0xca, 0x7c, 0xf3);

    public static readonly Guid GUID_WICPixelFormat32bppRGBA = new(0xf5c7ad2d, 0x6a8d, 0x43dd, 0xa7, 0xa8, 0xa2, 0x99, 0x35, 0x26, 0x1a, 0xe9);
    public static readonly Guid GUID_WICPixelFormat32bppPRGBA = new(0x3cc4a650, 0xa527, 0x4d37, 0xa9, 0x16, 0x31, 0x42, 0xc7, 0xeb, 0xed, 0xba);
    public static readonly Guid GUID_WICPixelFormat32bppBGRA = new(0x6fddc324, 0x4e03, 0x4bfe, 0xb1, 0x85, 0x3d, 0x77, 0x76, 0x8d, 0xc9, 0x0f);
    public static readonly Guid GUID_WICPixelFormat32bppPBGRA = new(0x6fddc324, 0x4e03, 0x4bfe, 0xb1, 0x85, 0x3d, 0x77, 0x76, 0x8d, 0xc9, 0x10);
    public static readonly Guid GUID_WICPixelFormat24bppBGR = new(0x6fddc324, 0x4e03, 0x4bfe, 0xb1, 0x85, 0x3d, 0x77, 0x76, 0x8d, 0xc9, 0x0c);

    public const uint WICDecodeMetadataCacheOnDemand = 0;
    public const uint WICBitmapInterpolationModeHighQualityCubic = 3;

    [StructLayout(LayoutKind.Sequential)]
    public struct WICRect
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROPBAG2
    {
        public uint dwType;
        public ushort vt;
        public ushort cfType;
        public uint dwHint;
        public nint pstrName;
        public Guid clsid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    public struct VARIANT_R4
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public float fltVal;
    }

    // IWICImagingFactory2 vtable slots
    public static int CreateDecoderFromStream(nint factory, nint stream, nint pGuidVendor, uint metadataOpts, out nint decoder)
    {
        nint* v = *(nint**)factory;
        fixed (nint* pDec = &decoder)
            return ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, nint*, int>)v[4])(factory, stream, pGuidVendor, metadataOpts, pDec);
    }

    public static int CreateEncoder(nint factory, in Guid containerFormat, nint pGuidVendor, out nint encoder)
    {
        nint* v = *(nint**)factory;
        fixed (Guid* pFmt = &containerFormat)
        fixed (nint* pEnc = &encoder)
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, nint, nint*, int>)v[8])(factory, pFmt, pGuidVendor, pEnc);
    }

    public static int CreateFormatConverter(nint factory, out nint converter)
    {
        nint* v = *(nint**)factory;
        fixed (nint* pConv = &converter)
            return ((delegate* unmanaged[Stdcall]<nint, nint*, int>)v[10])(factory, pConv);
    }

    public static int CreateBitmapScaler(nint factory, out nint scaler)
    {
        nint* v = *(nint**)factory;
        fixed (nint* pScaler = &scaler)
            return ((delegate* unmanaged[Stdcall]<nint, nint*, int>)v[11])(factory, pScaler);
    }

    public static int CreateBitmapClipper(nint factory, out nint clipper)
    {
        nint* v = *(nint**)factory;
        fixed (nint* pClip = &clipper)
            return ((delegate* unmanaged[Stdcall]<nint, nint*, int>)v[12])(factory, pClip);
    }

    public static int CreateStream(nint factory, out nint stream)
    {
        nint* v = *(nint**)factory;
        fixed (nint* pStm = &stream)
            return ((delegate* unmanaged[Stdcall]<nint, nint*, int>)v[14])(factory, pStm);
    }

    public static int CreateImageEncoder(nint factory2, nint d2dDevice, out nint imageEncoder)
    {
        nint* v = *(nint**)factory2;
        fixed (nint* pOut = &imageEncoder)
            return ((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)v[28])(factory2, d2dDevice, pOut);
    }

    // IWICStream
    public static int StreamInitializeFromMemory(nint wicStream, byte* buffer, uint size)
    {
        nint* v = *(nint**)wicStream;
        return ((delegate* unmanaged[Stdcall]<nint, byte*, uint, int>)v[16])(wicStream, buffer, size);
    }

    // IWICBitmapDecoder
    public static int DecoderGetFrameCount(nint decoder, out uint count)
    {
        nint* v = *(nint**)decoder;
        fixed (uint* pCnt = &count)
            return ((delegate* unmanaged[Stdcall]<nint, uint*, int>)v[12])(decoder, pCnt);
    }

    public static int DecoderGetFrame(nint decoder, uint index, out nint frame)
    {
        nint* v = *(nint**)decoder;
        fixed (nint* pFrame = &frame)
            return ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)v[13])(decoder, index, pFrame);
    }

    // IWICBitmapSource
    public static int SourceGetSize(nint source, out uint width, out uint height)
    {
        nint* v = *(nint**)source;
        fixed (uint* pw = &width)
        fixed (uint* ph = &height)
            return ((delegate* unmanaged[Stdcall]<nint, uint*, uint*, int>)v[3])(source, pw, ph);
    }

    public static int SourceCopyPixels(nint source, WICRect* prc, uint stride, uint bufferSize, byte* buffer)
    {
        nint* v = *(nint**)source;
        return ((delegate* unmanaged[Stdcall]<nint, WICRect*, uint, uint, byte*, int>)v[7])(source, prc, stride, bufferSize, buffer);
    }

    // IWICFormatConverter
    public static int ConverterInitialize(nint conv, nint source, in Guid dstFormat, int dither, nint palette, double alphaThresh, int paletteTranslate)
    {
        nint* v = *(nint**)conv;
        fixed (Guid* pFmt = &dstFormat)
            return ((delegate* unmanaged[Stdcall]<nint, nint, Guid*, int, nint, double, int, int>)v[8])(conv, source, pFmt, dither, palette, alphaThresh, paletteTranslate);
    }

    // IWICBitmapScaler
    public static int ScalerInitialize(nint scaler, nint source, uint width, uint height, uint mode)
    {
        nint* v = *(nint**)scaler;
        return ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, int>)v[8])(scaler, source, width, height, mode);
    }

    // IWICBitmapClipper
    public static int ClipperInitialize(nint clipper, nint source, in WICRect rect)
    {
        nint* v = *(nint**)clipper;
        fixed (WICRect* pr = &rect)
            return ((delegate* unmanaged[Stdcall]<nint, nint, WICRect*, int>)v[8])(clipper, source, pr);
    }

    // IWICBitmapEncoder
    public static int EncoderInitialize(nint encoder, nint stream, uint cacheOption)
    {
        nint* v = *(nint**)encoder;
        return ((delegate* unmanaged[Stdcall]<nint, nint, uint, int>)v[3])(encoder, stream, cacheOption);
    }

    public static int EncoderCreateNewFrame(nint encoder, out nint frameEncode, out nint propBag2)
    {
        nint* v = *(nint**)encoder;
        fixed (nint* pf = &frameEncode)
        fixed (nint* pb = &propBag2)
            return ((delegate* unmanaged[Stdcall]<nint, nint*, nint*, int>)v[10])(encoder, pf, pb);
    }

    public static int EncoderCommit(nint encoder)
    {
        nint* v = *(nint**)encoder;
        return ((delegate* unmanaged[Stdcall]<nint, int>)v[11])(encoder);
    }

    // IWICBitmapFrameEncode
    public static int FrameEncodeInitialize(nint frame, nint propBag2)
    {
        nint* v = *(nint**)frame;
        return ((delegate* unmanaged[Stdcall]<nint, nint, int>)v[3])(frame, propBag2);
    }

    public static int FrameEncodeSetSize(nint frame, uint width, uint height)
    {
        nint* v = *(nint**)frame;
        return ((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)v[4])(frame, width, height);
    }

    public static int FrameEncodeSetPixelFormat(nint frame, ref Guid pixelFormat)
    {
        nint* v = *(nint**)frame;
        fixed (Guid* pf = &pixelFormat)
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, int>)v[6])(frame, pf);
    }

    public static int FrameEncodeWritePixels(nint frame, uint lineCount, uint stride, uint bufferSize, byte* pixels)
    {
        nint* v = *(nint**)frame;
        return ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, byte*, int>)v[10])(frame, lineCount, stride, bufferSize, pixels);
    }

    public static int FrameEncodeCommit(nint frame)
    {
        nint* v = *(nint**)frame;
        return ((delegate* unmanaged[Stdcall]<nint, int>)v[12])(frame);
    }

    // IWICImageEncoder
    public static int ImageEncoderWriteFrame(nint imageEncoder, nint d2dImage, nint frameEncode, nint pImageParams)
    {
        nint* v = *(nint**)imageEncoder;
        return ((delegate* unmanaged[Stdcall]<nint, nint, nint, nint, int>)v[3])(imageEncoder, d2dImage, frameEncode, pImageParams);
    }

    // IPropertyBag2::Write (slot 4)
    public static int PropBagWriteFloat(nint propBag, string propName, float value)
    {
        if (propBag == 0) return -1;
        nint* v = *(nint**)propBag;
        fixed (char* pName = propName)
        {
            var bag = new PROPBAG2 { pstrName = (nint)pName };
            var varVal = new VARIANT_R4 { vt = 4 /* VT_R4 */, fltVal = value };
            return ((delegate* unmanaged[Stdcall]<nint, uint, PROPBAG2*, VARIANT_R4*, int>)v[4])(propBag, 1, &bag, &varVal);
        }
    }
}
