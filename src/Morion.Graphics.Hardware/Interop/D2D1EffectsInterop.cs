using System.Runtime.Versioning;

namespace Morion.Graphics.Hardware.Interop;

/// <summary>
/// Direct2D 1.1 Built-in GPU Effects COM vtable 包裝（Windows SDK 10.0.26100.0 <c>d2d1_1.h</c>）：
/// 支援 <c>CLSID_D2D1GaussianBlur</c> 與 <c>CLSID_D2D1ColorMatrix</c> 硬體著色器濾鏡。
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe class D2D1EffectsInterop
{
    public static readonly Guid CLSID_D2D1GaussianBlur = new("1feb6d69-2fe6-4ac9-8c58-1d7f93e7a6a5");
    public static readonly Guid CLSID_D2D1ColorMatrix = new("921f03d6-641c-47df-852d-b4bb6153ae11");

    public const uint D2D1_GAUSSIANBLUR_PROP_STANDARD_DEVIATION = 0;
    public const uint D2D1_GAUSSIANBLUR_PROP_BORDER_MODE = 2;
    public const uint D2D1_COLORMATRIX_PROP_COLOR_MATRIX = 0;

    public const uint D2D1_PROPERTY_TYPE_FLOAT = 5;
    public const uint D2D1_PROPERTY_TYPE_ENUM = 11;
    public const uint D2D1_PROPERTY_TYPE_MATRIX_5X4 = 17;

    public const uint D2D1_BORDER_MODE_SOFT = 0;
    public const uint D2D1_BORDER_MODE_HARD = 1;

    public const uint D2D1_INTERPOLATION_MODE_LINEAR = 1;
    public const uint D2D1_COMPOSITE_MODE_SOURCE_OVER = 0;
    public const uint D2D1_COMPOSITE_MODE_SOURCE_COPY = 10;

    // ID2D1DeviceContext::CreateEffect = vtable[63]
    public static int CreateEffect(nint d2dContext, in Guid effectId, out nint effect)
    {
        nint* v = *(nint**)d2dContext;
        fixed (Guid* pId = &effectId)
        fixed (nint* pEff = &effect)
        {
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)v[63])(d2dContext, pId, pEff);
        }
    }

    // ID2D1Properties::SetValue = vtable[9]
    public static int SetEffectValue(nint effect, uint index, uint propType, byte* data, uint dataSize)
    {
        nint* v = *(nint**)effect;
        return ((delegate* unmanaged[Stdcall]<nint, uint, uint, byte*, uint, int>)v[9])(effect, index, propType, data, dataSize);
    }

    // ID2D1Effect::SetInput = vtable[14]
    public static void SetEffectInput(nint effect, uint index, nint inputImage, int invalidate = 1)
    {
        nint* v = *(nint**)effect;
        ((delegate* unmanaged[Stdcall]<nint, uint, nint, int, void>)v[14])(effect, index, inputImage, invalidate);
    }

    // ID2D1Effect::GetOutput = vtable[18]
    public static void GetEffectOutput(nint effect, out nint outputImage)
    {
        nint* v = *(nint**)effect;
        fixed (nint* pOut = &outputImage)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint*, void>)v[18])(effect, pOut);
        }
    }

    // ID2D1DeviceContext::DrawImage = vtable[83]
    public static void DrawImage(
        nint d2dContext,
        nint image,
        D2D1D3D11Interop.D2D1_POINT_2F* targetOffset = null,
        D2D1D3D11Interop.D2D1_RECT_F* imageRect = null,
        uint interpolationMode = D2D1_INTERPOLATION_MODE_LINEAR,
        uint compositeMode = D2D1_COMPOSITE_MODE_SOURCE_OVER)
    {
        nint* v = *(nint**)d2dContext;
        ((delegate* unmanaged[Stdcall]<nint, nint, D2D1D3D11Interop.D2D1_POINT_2F*, D2D1D3D11Interop.D2D1_RECT_F*, uint, uint, void>)v[83])(
            d2dContext, image, targetOffset, imageRect, interpolationMode, compositeMode);
    }
}
