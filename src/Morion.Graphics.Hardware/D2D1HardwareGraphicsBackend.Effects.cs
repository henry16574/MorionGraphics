using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using Morion.Graphics.Hardware.Interop;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Hardware;

public sealed unsafe partial class D2D1HardwareGraphicsBackend
{
    private bool UploadToReusableEffectSourceBitmap(RgbaImage source, int w, int h)
    {
        int byteLen = w * h * 4;
        byte[] pBgra = ArrayPool<byte>.Shared.Rent(byteLen);
        try
        {
            ConvertStraightRgbaToPremulBgra(source.RgbaPixels, pBgra, w, h);
            fixed (byte* pData = pBgra)
            {
                if (_effectSrcBitmap == 0 || _effectSrcW != w || _effectSrcH != h)
                {
                    ComNative.ComRelease(_effectSrcBitmap);
                    _effectSrcBitmap = 0;
                    var props = new D2D1D3D11Interop.D2D1_BITMAP_PROPERTIES1(
                        new D2D1D3D11Interop.D2D1_PIXEL_FORMAT(D2D1D3D11Interop.DXGI_FORMAT_B8G8R8A8_UNORM, D2D1D3D11Interop.D2D1_ALPHA_MODE_PREMULTIPLIED),
                        96f, 96f, D2D1D3D11Interop.D2D1_BITMAP_OPTIONS_NONE, 0);
                    if (D2D1D3D11Interop.DcCreateBitmap(_d2dContext, new D2D1D3D11Interop.D2D1_SIZE_U((uint)w, (uint)h),
                        (nint)pData, (uint)(w * 4), in props, out _effectSrcBitmap) < 0 || _effectSrcBitmap == 0)
                        return false;
                    _effectSrcW = w;
                    _effectSrcH = h;
                    return true;
                }
                return D2D1D3D11Interop.BitmapCopyFromMemory(_effectSrcBitmap, 0, (nint)pData, (uint)(w * 4)) >= 0;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pBgra);
        }
    }

    private bool EnsureCachedEffect(in Guid clsid, ref nint effect, ref nint output)
    {
        if (effect != 0 && output != 0) return true;
        ComNative.ComRelease(output); output = 0;
        ComNative.ComRelease(effect); effect = 0;
        if (D2D1EffectsInterop.CreateEffect(_d2dContext, clsid, out effect) < 0 || effect == 0)
            return false;
        D2D1EffectsInterop.GetEffectOutput(effect, out output);
        if (output == 0)
        {
            ComNative.ComRelease(effect); effect = 0;
            return false;
        }
        return true;
    }

    /// <summary>透過 Direct2D GPU <c>CLSID_D2D1GaussianBlur</c> 對輸入影像套用硬體高斯模糊（重用快取之 GPU 點陣圖與 Effect 實例）。</summary>
    public bool TryApplyGpuGaussianBlur(RgbaImage source, float sigma, [NotNullWhen(true)] out RgbaImage? output)
    {
        ArgumentNullException.ThrowIfNull(source);
        output = null;
        byte[] rgba = GC.AllocateUninitializedArray<byte>(source.Width * source.Height * 4);
        if (!TryApplyGpuGaussianBlurInto(source, sigma, rgba)) return false;
        output = new RgbaImage(source.Width, source.Height, rgba, hasNonOpaqueAlpha: true);
        return true;
    }

    /// <summary>透過 Direct3D 11 HLSL 分離式濾鏡管線（大半徑自動回退 Direct2D GPU <c>CLSID_D2D1GaussianBlur</c>）執行硬體高斯模糊並直接讀回呼叫端緩衝區（零 LOH 配置）。</summary>
    public bool TryApplyGpuGaussianBlurInto(RgbaImage source, float sigma, byte[] destinationRgba)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destinationRgba);
        if (_disposed || _d2dContext == 0) return false;

        int w = source.Width, h = source.Height;
        if (destinationRgba.Length < checked(w * h * 4)) return false;

        float clampedSigma = MathF.Max(0f, sigma);
        if (clampedSigma <= D3D11FilterEffects.MaxSupportedBlurSigma)
        {
            EndD2dDrawingIfActive();
            _filterEffects ??= D3D11FilterEffects.TryCreate(_d3dDevice, _d3dContext);
            if (_filterEffects is not null && _filterEffects.TryApplyGaussianBlurInto(source, clampedSigma, destinationRgba))
            {
                _batchPipeline?.MarkStateDirty();
                return true;
            }
        }

        if (Width != w || Height != h) Resize(w, h);

        if (!UploadToReusableEffectSourceBitmap(source, w, h)) return false;
        if (!EnsureCachedEffect(D2D1EffectsInterop.CLSID_D2D1GaussianBlur, ref _gaussianBlurEffect, ref _gaussianBlurOutput))
            return false;

        uint border = D2D1EffectsInterop.D2D1_BORDER_MODE_HARD;
        D2D1EffectsInterop.SetEffectInput(_gaussianBlurEffect, 0, _effectSrcBitmap, invalidate: 1);
        if (D2D1EffectsInterop.SetEffectValue(_gaussianBlurEffect, D2D1EffectsInterop.D2D1_GAUSSIANBLUR_PROP_STANDARD_DEVIATION,
                D2D1EffectsInterop.D2D1_PROPERTY_TYPE_FLOAT, (byte*)&clampedSigma, sizeof(float)) < 0)
            return false;
        _ = D2D1EffectsInterop.SetEffectValue(_gaussianBlurEffect, D2D1EffectsInterop.D2D1_GAUSSIANBLUR_PROP_BORDER_MODE,
            D2D1EffectsInterop.D2D1_PROPERTY_TYPE_ENUM, (byte*)&border, sizeof(uint));

        _batchPipeline?.UnbindForExternalContext();
        if (_currentD2dTarget != _targetBitmap)
        {
            D2D1D3D11Interop.DcSetTarget(_d2dContext, _targetBitmap);
            _currentD2dTarget = _targetBitmap;
        }
        D2D1D3D11Interop.BeginDraw(_d2dContext);
        var identity = D2D1D3D11Interop.D2D1_MATRIX_3X2_F.Identity;
        D2D1D3D11Interop.SetTransform(_d2dContext, in identity);
        D2D1EffectsInterop.DrawImage(_d2dContext, _gaussianBlurOutput, compositeMode: D2D1EffectsInterop.D2D1_COMPOSITE_MODE_SOURCE_COPY);
        if (D2D1D3D11Interop.EndDraw(_d2dContext) < 0) return false;

        _batchPipeline?.MarkStateDirty();
        _cacheValid = false;
        _softwareHoldsFrame = false;
        _gpuHasFrame = true;
        return ReadbackGpuTargetInto(destinationRgba);
    }

    /// <summary>透過 Direct2D GPU <c>CLSID_D2D1ColorMatrix</c> 對輸入影像套用硬體 4×5 色彩矩陣（重用快取之 GPU 點陣圖與 Effect 實例）。</summary>
    public bool TryApplyGpuColorMatrix(RgbaImage source, ReadOnlySpan<float> matrix20, [NotNullWhen(true)] out RgbaImage? output)
    {
        ArgumentNullException.ThrowIfNull(source);
        output = null;
        byte[] rgba = GC.AllocateUninitializedArray<byte>(source.Width * source.Height * 4);
        if (!TryApplyGpuColorMatrixInto(source, matrix20, rgba)) return false;
        output = new RgbaImage(source.Width, source.Height, rgba, hasNonOpaqueAlpha: true);
        return true;
    }

    /// <summary>透過 Direct3D 11 HLSL 色彩矩陣管線（失敗時自動回退 Direct2D GPU <c>CLSID_D2D1ColorMatrix</c>）套用硬體 4×5 色彩矩陣並直接讀回呼叫端緩衝區（零 LOH 配置）。</summary>
    public bool TryApplyGpuColorMatrixInto(RgbaImage source, ReadOnlySpan<float> matrix20, byte[] destinationRgba)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destinationRgba);
        if (_disposed || _d2dContext == 0 || matrix20.Length != 20) return false;

        int w = source.Width, h = source.Height;
        if (destinationRgba.Length < checked(w * h * 4)) return false;

        EndD2dDrawingIfActive();
        _filterEffects ??= D3D11FilterEffects.TryCreate(_d3dDevice, _d3dContext);
        if (_filterEffects is not null && _filterEffects.TryApplyColorMatrixInto(source, matrix20, destinationRgba))
        {
            _batchPipeline?.MarkStateDirty();
            return true;
        }

        if (Width != w || Height != h) Resize(w, h);

        if (!UploadToReusableEffectSourceBitmap(source, w, h)) return false;
        if (!EnsureCachedEffect(D2D1EffectsInterop.CLSID_D2D1ColorMatrix, ref _colorMatrixEffect, ref _colorMatrixOutput))
            return false;

        // Skia Row-major 4x5 -> D2D_MATRIX_5X4_F (5 rows x 4 cols, column-vector transpose)
        float* d2dMat = stackalloc float[20];
        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < 4; c++)
                d2dMat[(c * 4) + r] = matrix20[(r * 5) + c];
        }
        d2dMat[16] = matrix20[4];
        d2dMat[17] = matrix20[9];
        d2dMat[18] = matrix20[14];
        d2dMat[19] = matrix20[19];

        D2D1EffectsInterop.SetEffectInput(_colorMatrixEffect, 0, _effectSrcBitmap, invalidate: 1);
        if (D2D1EffectsInterop.SetEffectValue(_colorMatrixEffect, D2D1EffectsInterop.D2D1_COLORMATRIX_PROP_COLOR_MATRIX,
                D2D1EffectsInterop.D2D1_PROPERTY_TYPE_MATRIX_5X4, (byte*)d2dMat, 80) < 0)
            return false;

        _batchPipeline?.UnbindForExternalContext();
        if (_currentD2dTarget != _targetBitmap)
        {
            D2D1D3D11Interop.DcSetTarget(_d2dContext, _targetBitmap);
            _currentD2dTarget = _targetBitmap;
        }
        D2D1D3D11Interop.BeginDraw(_d2dContext);
        var identity = D2D1D3D11Interop.D2D1_MATRIX_3X2_F.Identity;
        D2D1D3D11Interop.SetTransform(_d2dContext, in identity);
        D2D1EffectsInterop.DrawImage(_d2dContext, _colorMatrixOutput, compositeMode: D2D1EffectsInterop.D2D1_COMPOSITE_MODE_SOURCE_COPY);
        if (D2D1D3D11Interop.EndDraw(_d2dContext) < 0) return false;

        _batchPipeline?.MarkStateDirty();
        _cacheValid = false;
        _softwareHoldsFrame = false;
        _gpuHasFrame = true;
        return ReadbackGpuTargetInto(destinationRgba);
    }
}
