using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Morion.Graphics.Hardware.Interop;
using Morion.Graphics.Imaging;
using static Morion.Graphics.Hardware.D3D11Batch2DShaders;
using static Morion.Graphics.Hardware.Interop.D3D11BatchInterop;

namespace Morion.Graphics.Hardware;

internal sealed unsafe partial class D3D11Batch2DPipeline
{
    private bool EnsureInstanceBuffer(int minCount)
    {
        if (_instBuf != 0 && _instGpuCapacity >= minCount) return true;
        int cap = Math.Max(InitialInstanceCapacity, _instGpuCapacity);
        while (cap < minCount) cap *= 2;

        ComNative.ComRelease(_instSrv); _instSrv = 0;
        ComNative.ComRelease(_instBuf); _instBuf = 0;

        var desc = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)(cap * sizeof(DrawInstance)),
            Usage = D3D11_USAGE_DYNAMIC,
            BindFlags = D3D11_BIND_SHADER_RESOURCE,
            CPUAccessFlags = D3D11_CPU_ACCESS_WRITE,
            MiscFlags = D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
            StructureByteStride = (uint)sizeof(DrawInstance)
        };
        if (CreateBuffer(_d3dDevice, in desc, null, out _instBuf) < 0 || _instBuf == 0) return false;

        var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = DXGI_FORMAT_UNKNOWN,
            ViewDimension = D3D_SRV_DIMENSION_BUFFER,
            Param0 = 0,
            Param1 = (uint)cap
        };
        if (CreateShaderResourceView(_d3dDevice, _instBuf, &srvDesc, out _instSrv) < 0 || _instSrv == 0)
        {
            ComNative.ComRelease(_instBuf); _instBuf = 0;
            return false;
        }

        _instGpuCapacity = cap;
        _instSrvDirty = true;
        return true;
    }

    private bool EnsureStopBuffer(int minCount)
    {
        if (_stopBuf != 0 && _stopGpuCapacity >= minCount) return true;
        int cap = Math.Max(InitialStopCapacity, _stopGpuCapacity);
        while (cap < minCount) cap *= 2;

        ComNative.ComRelease(_stopSrv); _stopSrv = 0;
        ComNative.ComRelease(_stopBuf); _stopBuf = 0;

        var desc = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)(cap * sizeof(GradientStopGpu)),
            Usage = D3D11_USAGE_DYNAMIC,
            BindFlags = D3D11_BIND_SHADER_RESOURCE,
            CPUAccessFlags = D3D11_CPU_ACCESS_WRITE,
            MiscFlags = D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
            StructureByteStride = (uint)sizeof(GradientStopGpu)
        };
        if (CreateBuffer(_d3dDevice, in desc, null, out _stopBuf) < 0 || _stopBuf == 0) return false;

        var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = DXGI_FORMAT_UNKNOWN,
            ViewDimension = D3D_SRV_DIMENSION_BUFFER,
            Param0 = 0,
            Param1 = (uint)cap
        };
        if (CreateShaderResourceView(_d3dDevice, _stopBuf, &srvDesc, out _stopSrv) < 0 || _stopSrv == 0)
        {
            ComNative.ComRelease(_stopBuf); _stopBuf = 0;
            return false;
        }

        _stopGpuCapacity = cap;
        _stopSrvDirty = true;
        return true;
    }

    private bool EnsureScratchSlot(int index)
    {
        while (_scratchPool.Count <= index)
        {
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)_targetW,
                Height = (uint)_targetH,
                MipLevels = 1,
                ArraySize = 1,
                Format = _targetFormat,
                SampleCount = 1,
                Usage = D3D11_USAGE_DEFAULT,
                BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE
            };
            if (CreateTexture2D(_d3dDevice, in desc, null, out nint tex) < 0 || tex == 0) return false;
            if (CreateRenderTargetView(_d3dDevice, tex, 0, out nint rtv) < 0 || rtv == 0)
            {
                ComNative.ComRelease(tex);
                return false;
            }
            var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC
            {
                Format = _targetFormat,
                ViewDimension = D3D_SRV_DIMENSION_TEXTURE2D,
                Param0 = 0,
                Param1 = 1
            };
            if (CreateShaderResourceView(_d3dDevice, tex, &srvDesc, out nint srv) < 0 || srv == 0)
            {
                ComNative.ComRelease(rtv);
                ComNative.ComRelease(tex);
                return false;
            }
            _scratchPool.Add(new ScratchLayerTarget
            {
                Texture = tex,
                Rtv = rtv,
                Srv = srv,
                D2dBitmap = 0,
                Width = _targetW,
                Height = _targetH,
                Format = _targetFormat
            });
            _scratchBytes += (long)_targetW * _targetH * 4L;
            _memoryPressure.Update(_texCacheBytes + _scratchBytes);
        }
        return true;
    }

    private bool TryGetOrUploadTexture(RgbaImage img, out nint srv, out bool isPremul)
    {
        ref CachedTexture existing = ref CollectionsMarshal.GetValueRefOrNullRef(_texCache, img);
        if (!Unsafe.IsNullRef(ref existing))
        {
            existing.Stamp = ++_texStamp;
            srv = existing.Srv;
            isPremul = existing.IsPremul;
            return true;
        }

        if (_texCache.Count >= MaxCachedTextures)
        {
            EvictOldestTexture();
        }

        int w = img.Width;
        int h = img.Height;
        int byteLen = w * h * 4;
        bool premul = img.HasNonOpaqueAlpha;
        byte[]? rented = null;
        try
        {
            byte[] uploadBytes = img.RgbaPixels;
            if (premul)
            {
                rented = ArrayPool<byte>.Shared.Rent(byteLen);
                PremultiplyRgba(img.RgbaPixels, rented, w * h);
                uploadBytes = rented;
            }

            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)w,
                Height = (uint)h,
                MipLevels = 1,
                ArraySize = 1,
                Format = DXGI_FORMAT_R8G8B8A8_UNORM,
                SampleCount = 1,
                Usage = D3D11_USAGE_IMMUTABLE,
                BindFlags = D3D11_BIND_SHADER_RESOURCE
            };
            nint tex = 0;
            fixed (byte* pData = uploadBytes)
            {
                var init = new D3D11_SUBRESOURCE_DATA { pSysMem = (nint)pData, SysMemPitch = (uint)(w * 4) };
                if (CreateTexture2D(_d3dDevice, in desc, &init, out tex) < 0 || tex == 0)
                {
                    srv = 0;
                    isPremul = false;
                    return false;
                }
            }

            var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC
            {
                Format = DXGI_FORMAT_R8G8B8A8_UNORM,
                ViewDimension = D3D_SRV_DIMENSION_TEXTURE2D,
                Param0 = 0,
                Param1 = 1
            };
            if (CreateShaderResourceView(_d3dDevice, tex, &srvDesc, out srv) < 0 || srv == 0)
            {
                ComNative.ComRelease(tex);
                isPremul = false;
                return false;
            }

            _texCache[img] = new CachedTexture
            {
                Texture = tex,
                Srv = srv,
                IsPremul = premul,
                Stamp = ++_texStamp,
                ByteSize = byteLen
            };
            _texCacheBytes += byteLen;
            _memoryPressure.Update(_texCacheBytes + _scratchBytes);
            isPremul = premul;
            return true;
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private void EvictOldestTexture()
    {
        RgbaImage? victim = null;
        long oldest = long.MaxValue;
        foreach (KeyValuePair<RgbaImage, CachedTexture> kv in _texCache)
        {
            if (kv.Value.Srv == _pendingTexSrv) continue;
            if (kv.Value.Stamp < oldest)
            {
                oldest = kv.Value.Stamp;
                victim = kv.Key;
            }
        }
        if (victim is null) return;
        if (_texCache.Remove(victim, out CachedTexture evicted))
        {
            ComNative.ComRelease(evicted.Srv);
            ComNative.ComRelease(evicted.Texture);
            _texCacheBytes = Math.Max(0L, _texCacheBytes - evicted.ByteSize);
            _memoryPressure.Update(_texCacheBytes + _scratchBytes);
        }
    }

    private static void PremultiplyRgba(byte[] src, byte[] dst, int pixels)
    {
        int i = 0;
        ref byte srcRef = ref MemoryMarshal.GetArrayDataReference(src);
        ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(dst);
        if (Avx512F.IsSupported && pixels >= 16)
        {
            Vector512<uint> alphaMask = Vector512.Create(0xFF000000u);
            int lim = pixels - 15;
            for (; i < lim; i += 16)
            {
                int off = i << 2;
                Vector512<uint> v = Vector512.LoadUnsafe(ref Unsafe.As<byte, uint>(ref srcRef), (nuint)i);
                if (Vector512.EqualsAll(Avx512F.And(v, alphaMask), alphaMask))
                {
                    v.StoreUnsafe(ref Unsafe.As<byte, uint>(ref dstRef), (nuint)i);
                }
                else
                {
                    PremultiplyRgbaScalar(src, dst, off, off + 64);
                }
            }
        }
        if (i < pixels)
        {
            PremultiplyRgbaScalar(src, dst, i << 2, pixels << 2);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PremultiplyRgbaScalar(byte[] src, byte[] dst, int start, int end)
    {
        for (int i = start; i < end; i += 4)
        {
            byte a = src[i + 3];
            if (a == 255)
            {
                dst[i] = src[i]; dst[i + 1] = src[i + 1]; dst[i + 2] = src[i + 2]; dst[i + 3] = 255;
            }
            else if (a > 0)
            {
                dst[i] = (byte)(((src[i] * a) + 127) / 255);
                dst[i + 1] = (byte)(((src[i + 1] * a) + 127) / 255);
                dst[i + 2] = (byte)(((src[i + 2] * a) + 127) / 255);
                dst[i + 3] = a;
            }
            else
            {
                dst[i] = 0; dst[i + 1] = 0; dst[i + 2] = 0; dst[i + 3] = 0;
            }
        }
    }

    private void ReleaseScratchPool()
    {
        for (int i = 0; i < _scratchPool.Count; i++)
        {
            ScratchLayerTarget s = _scratchPool[i];
            ComNative.ComRelease(s.D2dBitmap);
            ComNative.ComRelease(s.Srv);
            ComNative.ComRelease(s.Rtv);
            ComNative.ComRelease(s.Texture);
        }
        _scratchPool.Clear();
        _layerStack.Clear();
        _scratchBytes = 0;
        _memoryPressure.Update(_texCacheBytes);
    }
}
