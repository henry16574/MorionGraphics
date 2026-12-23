using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Morion.Graphics.Hardware.Interop;

[SupportedOSPlatform("windows")]
internal static unsafe class D2D1D3D11Interop
{
    public static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    public static readonly Guid IID_ID2D1Factory1 = new("bb12d362-daee-4b9a-aa1d-14ba401cfa1f");

    public const int D3D_DRIVER_TYPE_HARDWARE = 1;
    public const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    public const uint D3D11_SDK_VERSION = 7;

    public const int D2D1_FACTORY_TYPE_MULTI_THREADED = 1;

    public const uint DXGI_FORMAT_R8G8B8A8_UNORM = 28;
    public const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;

    public const uint D2D1_ALPHA_MODE_PREMULTIPLIED = 1;
    public const uint D2D1_ALPHA_MODE_IGNORE = 3;

    public const uint D2D1_BITMAP_OPTIONS_NONE = 0x00;
    public const uint D2D1_BITMAP_OPTIONS_TARGET = 0x01;
    public const uint D2D1_BITMAP_OPTIONS_CANNOT_DRAW = 0x02;
    public const uint D2D1_BITMAP_OPTIONS_CPU_READ = 0x04;

    public const uint D2D1_MAP_OPTIONS_READ = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_SIZE_U(uint width, uint height)
    {
        public uint Width = width;
        public uint Height = height;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_POINT_2F(float x, float y)
    {
        public float X = x;
        public float Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_RECT_F(float left, float top, float right, float bottom)
    {
        public float Left = left;
        public float Top = top;
        public float Right = right;
        public float Bottom = bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_ROUNDED_RECT(D2D1_RECT_F rect, float rx, float ry)
    {
        public D2D1_RECT_F Rect = rect;
        public float RadiusX = rx;
        public float RadiusY = ry;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_ELLIPSE(D2D1_POINT_2F center, float rx, float ry)
    {
        public D2D1_POINT_2F Point = center;
        public float RadiusX = rx;
        public float RadiusY = ry;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_COLOR_F(float r, float g, float b, float a)
    {
        public float R = r;
        public float G = g;
        public float B = b;
        public float A = a;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_MATRIX_3X2_F(float m11, float m12, float m21, float m22, float dx, float dy)
    {
        public float M11 = m11;
        public float M12 = m12;
        public float M21 = m21;
        public float M22 = m22;
        public float Dx = dx;
        public float Dy = dy;

        public static D2D1_MATRIX_3X2_F Identity => new(1f, 0f, 0f, 1f, 0f, 0f);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_PIXEL_FORMAT(uint format, uint alphaMode)
    {
        public uint Format = format;
        public uint AlphaMode = alphaMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_BITMAP_PROPERTIES1(D2D1_PIXEL_FORMAT pixelFormat, float dpiX, float dpiY, uint bitmapOptions, nint colorContext)
    {
        public D2D1_PIXEL_FORMAT PixelFormat = pixelFormat;
        public float DpiX = dpiX;
        public float DpiY = dpiY;
        public uint BitmapOptions = bitmapOptions;
        public nint ColorContext = colorContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_MAPPED_RECT
    {
        public uint Pitch;
        public nint Bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_GRADIENT_STOP(float position, D2D1_COLOR_F color)
    {
        public float Position = position;
        public D2D1_COLOR_F Color = color;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_LINEAR_GRADIENT_BRUSH_PROPERTIES(D2D1_POINT_2F start, D2D1_POINT_2F end)
    {
        public D2D1_POINT_2F StartPoint = start;
        public D2D1_POINT_2F EndPoint = end;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_RADIAL_GRADIENT_BRUSH_PROPERTIES(D2D1_POINT_2F center, D2D1_POINT_2F offset, float rx, float ry)
    {
        public D2D1_POINT_2F Center = center;
        public D2D1_POINT_2F GradientOriginOffset = offset;
        public float RadiusX = rx;
        public float RadiusY = ry;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_BEZIER_SEGMENT(D2D1_POINT_2F p1, D2D1_POINT_2F p2, D2D1_POINT_2F p3)
    {
        public D2D1_POINT_2F Point1 = p1;
        public D2D1_POINT_2F Point2 = p2;
        public D2D1_POINT_2F Point3 = p3;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_QUADRATIC_BEZIER_SEGMENT(D2D1_POINT_2F p1, D2D1_POINT_2F p2)
    {
        public D2D1_POINT_2F Point1 = p1;
        public D2D1_POINT_2F Point2 = p2;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D2D1_LAYER_PARAMETERS
    {
        public D2D1_RECT_F ContentBounds;
        public nint GeometricMask;
        public uint MaskAntialiasMode;
        public D2D1_MATRIX_3X2_F MaskTransform;
        public float Opacity;
        public nint OpacityBrush;
        public uint LayerOptions;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DXGI_ADAPTER_DESC
    {
        public fixed char Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
    }

    public static string ReadAdapterDescription(nint dxgiDevice)
    {
        nint* v = *(nint**)dxgiDevice;
        nint adapter = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)v[7])(dxgiDevice, &adapter);
        if (hr < 0 || adapter == 0) return "Direct3D 11 Hardware GPU";
        try
        {
            nint* av = *(nint**)adapter;
            DXGI_ADAPTER_DESC desc;
            if (((delegate* unmanaged[Stdcall]<nint, DXGI_ADAPTER_DESC*, int>)av[8])(adapter, &desc) >= 0)
            {
                return new string(desc.Description).TrimEnd('\0');
            }
            return "Direct3D 11 Hardware GPU";
        }
        finally
        {
            ComNative.ComRelease(adapter);
        }
    }

    // Factory & Device
    public static int FactoryCreatePathGeometry(nint factory, out nint pathGeo)
    {
        nint* v = *(nint**)factory;
        fixed (nint* pOut = &pathGeo)
            return ((delegate* unmanaged[Stdcall]<nint, nint*, int>)v[10])(factory, pOut);
    }

    public static int Factory1CreateDevice(nint factory1, nint dxgiDevice, out nint d2dDevice)
    {
        nint* v = *(nint**)factory1;
        fixed (nint* pOut = &d2dDevice)
            return ((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)v[17])(factory1, dxgiDevice, pOut);
    }

    public static int DeviceCreateDeviceContext(nint d2dDevice, uint options, out nint dc)
    {
        nint* v = *(nint**)d2dDevice;
        fixed (nint* pOut = &dc)
            return ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)v[4])(d2dDevice, options, pOut);
    }

    // DeviceContext / Bitmap1
    public static int DcCreateBitmap(nint dc, D2D1_SIZE_U size, nint srcData, uint pitch, in D2D1_BITMAP_PROPERTIES1 props, out nint bmp)
    {
        nint* v = *(nint**)dc;
        fixed (D2D1_BITMAP_PROPERTIES1* pProps = &props)
        fixed (nint* pBmp = &bmp)
            return ((delegate* unmanaged[Stdcall]<nint, D2D1_SIZE_U, nint, uint, D2D1_BITMAP_PROPERTIES1*, nint*, int>)v[57])(dc, size, srcData, pitch, pProps, pBmp);
    }

    public static void DcSetTarget(nint dc, nint targetImage)
    {
        nint* v = *(nint**)dc;
        ((delegate* unmanaged[Stdcall]<nint, nint, void>)v[74])(dc, targetImage);
    }

    public static int BitmapCopyFromBitmap(nint dstBmp, nint dstPoint, nint srcBmp, nint srcRect)
    {
        nint* v = *(nint**)dstBmp;
        return ((delegate* unmanaged[Stdcall]<nint, nint, nint, nint, int>)v[8])(dstBmp, dstPoint, srcBmp, srcRect);
    }

    // ID2D1Bitmap::CopyFromMemory = vtable[10]
    public static int BitmapCopyFromMemory(nint dstBmp, nint dstRect, nint srcData, uint pitch)
    {
        nint* v = *(nint**)dstBmp;
        return ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, int>)v[10])(dstBmp, dstRect, srcData, pitch);
    }

    public static int Bitmap1Map(nint bmp1, uint options, out D2D1_MAPPED_RECT mapped)
    {
        nint* v = *(nint**)bmp1;
        fixed (D2D1_MAPPED_RECT* pMap = &mapped)
            return ((delegate* unmanaged[Stdcall]<nint, uint, D2D1_MAPPED_RECT*, int>)v[14])(bmp1, options, pMap);
    }

    public static int Bitmap1Unmap(nint bmp1)
    {
        nint* v = *(nint**)bmp1;
        return ((delegate* unmanaged[Stdcall]<nint, int>)v[15])(bmp1);
    }

    // RenderTarget drawing ops
    public static void BeginDraw(nint dc) => ((delegate* unmanaged[Stdcall]<nint, void>)(*(nint**)dc)[48])(dc);
    public static int Flush(nint dc) => ((delegate* unmanaged[Stdcall]<nint, ulong*, ulong*, int>)(*(nint**)dc)[42])(dc, null, null);
    public static int EndDraw(nint dc) => ((delegate* unmanaged[Stdcall]<nint, ulong*, ulong*, int>)(*(nint**)dc)[49])(dc, null, null);
    public static void Clear(nint dc, in D2D1_COLOR_F color)
    {
        fixed (D2D1_COLOR_F* pc = &color)
            ((delegate* unmanaged[Stdcall]<nint, D2D1_COLOR_F*, void>)(*(nint**)dc)[47])(dc, pc);
    }

    public static void SetTransform(nint dc, in D2D1_MATRIX_3X2_F xf)
    {
        fixed (D2D1_MATRIX_3X2_F* px = &xf)
            ((delegate* unmanaged[Stdcall]<nint, D2D1_MATRIX_3X2_F*, void>)(*(nint**)dc)[30])(dc, px);
    }

    public static void PushAxisAlignedClip(nint dc, in D2D1_RECT_F rect)
    {
        fixed (D2D1_RECT_F* pr = &rect)
            ((delegate* unmanaged[Stdcall]<nint, D2D1_RECT_F*, uint, void>)(*(nint**)dc)[45])(dc, pr, 0);
    }

    public static void PopAxisAlignedClip(nint dc) => ((delegate* unmanaged[Stdcall]<nint, void>)(*(nint**)dc)[46])(dc);

    public static void PushLayer(nint dc, in D2D1_LAYER_PARAMETERS lp)
    {
        fixed (D2D1_LAYER_PARAMETERS* pl = &lp)
            ((delegate* unmanaged[Stdcall]<nint, D2D1_LAYER_PARAMETERS*, nint, void>)(*(nint**)dc)[40])(dc, pl, 0);
    }

    public static void PopLayer(nint dc) => ((delegate* unmanaged[Stdcall]<nint, void>)(*(nint**)dc)[41])(dc);

    public static int CreateSolidColorBrush(nint dc, in D2D1_COLOR_F color, out nint brush)
    {
        fixed (D2D1_COLOR_F* pc = &color)
        fixed (nint* pb = &brush)
            return ((delegate* unmanaged[Stdcall]<nint, D2D1_COLOR_F*, nint, nint*, int>)(*(nint**)dc)[8])(dc, pc, 0, pb);
    }

    public static int CreateGradientStopCollection(nint dc, D2D1_GRADIENT_STOP* stops, uint count, out nint col)
    {
        fixed (nint* pCol = &col)
            return ((delegate* unmanaged[Stdcall]<nint, D2D1_GRADIENT_STOP*, uint, uint, uint, nint*, int>)(*(nint**)dc)[9])(dc, stops, count, 0, 0, pCol);
    }

    public static int CreateLinearGradientBrush(nint dc, in D2D1_LINEAR_GRADIENT_BRUSH_PROPERTIES props, nint stopCol, out nint brush)
    {
        fixed (D2D1_LINEAR_GRADIENT_BRUSH_PROPERTIES* pp = &props)
        fixed (nint* pb = &brush)
            return ((delegate* unmanaged[Stdcall]<nint, D2D1_LINEAR_GRADIENT_BRUSH_PROPERTIES*, nint, nint, nint*, int>)(*(nint**)dc)[10])(dc, pp, 0, stopCol, pb);
    }

    public static int CreateRadialGradientBrush(nint dc, in D2D1_RADIAL_GRADIENT_BRUSH_PROPERTIES props, nint stopCol, out nint brush)
    {
        fixed (D2D1_RADIAL_GRADIENT_BRUSH_PROPERTIES* pp = &props)
        fixed (nint* pb = &brush)
            return ((delegate* unmanaged[Stdcall]<nint, D2D1_RADIAL_GRADIENT_BRUSH_PROPERTIES*, nint, nint, nint*, int>)(*(nint**)dc)[11])(dc, pp, 0, stopCol, pb);
    }

    public static void DrawLine(nint dc, D2D1_POINT_2F p0, D2D1_POINT_2F p1, nint brush, float strokeWidth) =>
        ((delegate* unmanaged[Stdcall]<nint, D2D1_POINT_2F, D2D1_POINT_2F, nint, float, nint, void>)(*(nint**)dc)[15])(dc, p0, p1, brush, strokeWidth, 0);

    public static void DrawRectangle(nint dc, in D2D1_RECT_F rect, nint brush, float strokeWidth)
    {
        fixed (D2D1_RECT_F* pr = &rect)
            ((delegate* unmanaged[Stdcall]<nint, D2D1_RECT_F*, nint, float, nint, void>)(*(nint**)dc)[16])(dc, pr, brush, strokeWidth, 0);
    }

    public static void FillRectangle(nint dc, in D2D1_RECT_F rect, nint brush)
    {
        fixed (D2D1_RECT_F* pr = &rect)
            ((delegate* unmanaged[Stdcall]<nint, D2D1_RECT_F*, nint, void>)(*(nint**)dc)[17])(dc, pr, brush);
    }

    public static void DrawRoundedRectangle(nint dc, in D2D1_ROUNDED_RECT rr, nint brush, float strokeWidth)
    {
        fixed (D2D1_ROUNDED_RECT* pr = &rr)
            ((delegate* unmanaged[Stdcall]<nint, D2D1_ROUNDED_RECT*, nint, float, nint, void>)(*(nint**)dc)[18])(dc, pr, brush, strokeWidth, 0);
    }

    public static void FillRoundedRectangle(nint dc, in D2D1_ROUNDED_RECT rr, nint brush)
    {
        fixed (D2D1_ROUNDED_RECT* pr = &rr)
            ((delegate* unmanaged[Stdcall]<nint, D2D1_ROUNDED_RECT*, nint, void>)(*(nint**)dc)[19])(dc, pr, brush);
    }

    public static void DrawEllipse(nint dc, in D2D1_ELLIPSE el, nint brush, float strokeWidth)
    {
        fixed (D2D1_ELLIPSE* pe = &el)
            ((delegate* unmanaged[Stdcall]<nint, D2D1_ELLIPSE*, nint, float, nint, void>)(*(nint**)dc)[20])(dc, pe, brush, strokeWidth, 0);
    }

    public static void FillEllipse(nint dc, in D2D1_ELLIPSE el, nint brush)
    {
        fixed (D2D1_ELLIPSE* pe = &el)
            ((delegate* unmanaged[Stdcall]<nint, D2D1_ELLIPSE*, nint, void>)(*(nint**)dc)[21])(dc, pe, brush);
    }

    public static void DrawGeometry(nint dc, nint geo, nint brush, float strokeWidth) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, float, nint, void>)(*(nint**)dc)[22])(dc, geo, brush, strokeWidth, 0);

    public static void FillGeometry(nint dc, nint geo, nint brush) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, nint, void>)(*(nint**)dc)[23])(dc, geo, brush, 0);

    public static void DrawBitmap(nint dc, nint bmp, in D2D1_RECT_F dst, float opacity, uint interpMode, in D2D1_RECT_F src)
    {
        fixed (D2D1_RECT_F* pd = &dst)
        fixed (D2D1_RECT_F* ps = &src)
            ((delegate* unmanaged[Stdcall]<nint, nint, D2D1_RECT_F*, float, uint, D2D1_RECT_F*, void>)(*(nint**)dc)[26])(dc, bmp, pd, opacity, interpMode, ps);
    }

    // PathGeometry & Sink
    public static int PathGeometryOpen(nint pathGeo, out nint sink)
    {
        fixed (nint* ps = &sink)
            return ((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)pathGeo)[17])(pathGeo, ps);
    }

    public static void SinkSetFillMode(nint sink, uint fillMode) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, void>)(*(nint**)sink)[3])(sink, fillMode);

    public static void SinkBeginFigure(nint sink, D2D1_POINT_2F start, uint figureBegin) =>
        ((delegate* unmanaged[Stdcall]<nint, D2D1_POINT_2F, uint, void>)(*(nint**)sink)[5])(sink, start, figureBegin);

    public static void SinkEndFigure(nint sink, uint figureEnd) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, void>)(*(nint**)sink)[8])(sink, figureEnd);

    public static int SinkClose(nint sink) =>
        ((delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)sink)[9])(sink);

    public static void SinkAddLine(nint sink, D2D1_POINT_2F pt) =>
        ((delegate* unmanaged[Stdcall]<nint, D2D1_POINT_2F, void>)(*(nint**)sink)[10])(sink, pt);

    public static void SinkAddBezier(nint sink, in D2D1_BEZIER_SEGMENT seg)
    {
        fixed (D2D1_BEZIER_SEGMENT* ps = &seg)
            ((delegate* unmanaged[Stdcall]<nint, D2D1_BEZIER_SEGMENT*, void>)(*(nint**)sink)[11])(sink, ps);
    }

    public static void SinkAddQuadraticBezier(nint sink, in D2D1_QUADRATIC_BEZIER_SEGMENT seg)
    {
        fixed (D2D1_QUADRATIC_BEZIER_SEGMENT* ps = &seg)
            ((delegate* unmanaged[Stdcall]<nint, D2D1_QUADRATIC_BEZIER_SEGMENT*, void>)(*(nint**)sink)[12])(sink, ps);
    }
}
