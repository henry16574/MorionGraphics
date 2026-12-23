using System.Runtime.Versioning;
using Morion.Graphics.Imaging;
using static Morion.Graphics.Hardware.CrossPlatform.LinuxGlesNative;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>
/// Linux OpenGL ES 3.00 離屏 2D 管線：持有 RGBA8 Renderbuffer + FBO 與 SDF 著色器程式，所有方法必須在 EGL Context 為 current 的執行緒呼叫。
/// 框架緩衝區儲存預乘 Alpha，讀回時反預乘為與軟體後端一致之直通 Alpha RGBA。
/// </summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("android")]
internal sealed unsafe class LinuxGlesPipeline : IDisposable
{
    private readonly Dictionary<RgbaImage, uint> _frameTextures = new(ReferenceEqualityComparer.Instance);
    private readonly float[] _stopOffsets = new float[LinuxGlesShaderSource.MaxGradientStops];
    private readonly float[] _stopColors = new float[LinuxGlesShaderSource.MaxGradientStops * 4];
    private uint _program;
    private uint _fbo;
    private uint _rbo;
    private uint _overlayTexture;
    private bool _disposed;

    private readonly int _uKind, _uInv, _uInvT, _uRect, _uMisc, _uColor, _uLine, _uGb, _uGdir, _uSo, _uSc, _uSn, _uUv, _uTex, _uBox, _uView;

    internal LinuxGlesPipeline(int width, int height)
    {
        _program = BuildProgram();
        _uKind = Loc("u_kind\0"u8); _uInv = Loc("u_inv\0"u8); _uInvT = Loc("u_invT\0"u8); _uRect = Loc("u_rect\0"u8);
        _uMisc = Loc("u_misc\0"u8); _uColor = Loc("u_color\0"u8); _uLine = Loc("u_line\0"u8); _uGb = Loc("u_gb\0"u8);
        _uGdir = Loc("u_gdir\0"u8); _uSo = Loc("u_so\0"u8); _uSc = Loc("u_sc\0"u8); _uSn = Loc("u_sn\0"u8);
        _uUv = Loc("u_uv\0"u8); _uTex = Loc("u_tex\0"u8); _uBox = Loc("u_box\0"u8); _uView = Loc("u_view\0"u8);
        Resize(width, height);
    }

    internal int Width { get; private set; }
    internal int Height { get; private set; }

    /// <summary>（重新）配置與表面同尺寸的 RGBA8 Renderbuffer 與 FBO。</summary>
    internal void Resize(int width, int height)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        ReleaseFramebuffer();
        uint rbo = 0, fbo = 0;
        glGenRenderbuffers(1, &rbo);
        glBindRenderbuffer(GL_RENDERBUFFER, rbo);
        glRenderbufferStorage(GL_RENDERBUFFER, GL_RGBA8, Width, Height);
        glGenFramebuffers(1, &fbo);
        glBindFramebuffer(GL_FRAMEBUFFER, fbo);
        glFramebufferRenderbuffer(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_RENDERBUFFER, rbo);
        _rbo = rbo;
        _fbo = fbo;
        if (glCheckFramebufferStatus(GL_FRAMEBUFFER) != GL_FRAMEBUFFER_COMPLETE)
            throw new InvalidOperationException($"GLES framebuffer incomplete for {Width}x{Height}.");
    }

    /// <summary>綁定 FBO、設定預乘 Alpha 混合，並依 <paramref name="clearTarget"/> 決定是否清空畫面。</summary>
    internal void BeginFrame(bool clearTarget = true)
    {
        glBindFramebuffer(GL_FRAMEBUFFER, _fbo);
        glViewport(0, 0, Width, Height);
        glUseProgram(_program);
        glEnable(GL_BLEND);
        glBlendFunc(GL_ONE, GL_ONE_MINUS_SRC_ALPHA);
        glDisable(GL_SCISSOR_TEST);
        if (clearTarget)
        {
            glClearColor(0f, 0f, 0f, 0f);
            glClear(GL_COLOR_BUFFER_BIT);
        }
        glUniform2f(_uView, Width, Height);
    }

    /// <summary>結束單幀並釋放該幀建立之貼圖。</summary>
    internal void EndFrame()
    {
        glFinish();
        foreach (uint tex in _frameTextures.Values)
        {
            uint t = tex;
            glDeleteTextures(1, &t);
        }
        _frameTextures.Clear();
        glDisable(GL_SCISSOR_TEST);
    }

    /// <summary>設定整數像素剪裁矩形（<c>floor</c>/<c>ceil</c> 與軟體後端相同）；<c>null</c> 關閉剪裁。</summary>
    internal void SetScissor(RectF? clip)
    {
        if (clip is null) { glDisable(GL_SCISSOR_TEST); return; }
        RectF c = clip.Value;
        int x0 = Math.Clamp((int)MathF.Floor(c.Left), 0, Width);
        int y0 = Math.Clamp((int)MathF.Floor(c.Top), 0, Height);
        int x1 = Math.Clamp((int)MathF.Ceiling(c.Right), x0, Width);
        int y1 = Math.Clamp((int)MathF.Ceiling(c.Bottom), y0, Height);
        glEnable(GL_SCISSOR_TEST);
        glScissor(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>以指定色整面清除（忽略剪裁，與軟體後端 <c>Clear</c> 語意一致）。</summary>
    internal void Clear(Color color)
    {
        glDisable(GL_SCISSOR_TEST);
        float a = color.A / 255f;
        glClearColor(color.R / 255f * a, color.G / 255f * a, color.B / 255f * a, a);
        glClear(GL_COLOR_BUFFER_BIT);
    }

    internal void FillRoundRect(in Transform2D xf, RectF bounds, float radius, Color color, float alpha) =>
        DrawShape(LinuxGlesShaderSource.KindRoundRectFill, in xf, bounds, radius, 0f, color, alpha, 0f);

    internal void StrokeRoundRect(in Transform2D xf, RectF bounds, float radius, float strokeWidth, Color color, float alpha) =>
        DrawShape(LinuxGlesShaderSource.KindRoundRectStroke, in xf, bounds, radius, strokeWidth * 0.5f, color, alpha, 0f);

    internal void FillEllipse(in Transform2D xf, RectF bounds, Color color, float alpha) =>
        DrawShape(LinuxGlesShaderSource.KindEllipseFill, in xf, bounds, 0f, 0f, color, alpha, 0f);

    internal void StrokeEllipse(in Transform2D xf, RectF bounds, float strokeWidth, Color color, float alpha) =>
        DrawShape(LinuxGlesShaderSource.KindEllipseStroke, in xf, bounds, 0f, strokeWidth * 0.5f, color, alpha, 0f);

    internal void DrawLine(in Transform2D xf, PointF a, PointF b, float strokeWidth, StrokeCap cap, Color color, float alpha)
    {
        float hs = strokeWidth * 0.5f;
        float minX = MathF.Min(a.X, b.X) - hs, minY = MathF.Min(a.Y, b.Y) - hs;
        float maxX = MathF.Max(a.X, b.X) + hs, maxY = MathF.Max(a.Y, b.Y) + hs;
        var box = new RectF(minX, minY, maxX - minX, maxY - minY);
        glUniform4f(_uLine, a.X, a.Y, b.X, b.Y);
        DrawShape(LinuxGlesShaderSource.KindLine, in xf, box, 0f, hs, color, alpha, (float)(int)cap);
    }

    internal void FillLinearGradient(in Transform2D xf, RectF bounds, float radius, float angleDegrees, ReadOnlySpan<GradientStop> stops, float alpha)
    {
        int n = Math.Min(stops.Length, LinuxGlesShaderSource.MaxGradientStops);
        if (n == 0) return;
        for (int i = 0; i < n; i++)
        {
            Color sc = stops[i].Color;
            _stopOffsets[i] = stops[i].Offset;
            _stopColors[(i * 4) + 0] = sc.R / 255f;
            _stopColors[(i * 4) + 1] = sc.G / 255f;
            _stopColors[(i * 4) + 2] = sc.B / 255f;
            _stopColors[(i * 4) + 3] = sc.A / 255f;
        }
        fixed (float* po = _stopOffsets) glUniform1fv(_uSo, n, po);
        fixed (float* pc = _stopColors) glUniform4fv(_uSc, n, pc);
        glUniform1i(_uSn, n);
        float rad = angleDegrees * (MathF.PI / 180f);
        glUniform2f(_uGdir, MathF.Cos(rad), MathF.Sin(rad));
        glUniform4f(_uGb, bounds.X, bounds.Y, 1f / MathF.Max(1f, bounds.Width), 1f / MathF.Max(1f, bounds.Height));
        DrawShape(LinuxGlesShaderSource.KindLinearGradient, in xf, bounds, radius, 0f, Color.White, alpha, 0f);
    }

    internal void DrawImage(in Transform2D xf, RgbaImage image, RectF dest, RectF src, bool flipH, bool flipV, float alpha)
    {
        if (dest.IsEmpty || src.IsEmpty) return;
        uint tex = GetFrameTexture(image);
        BindTexture(tex);
        float iw = image.Width, ih = image.Height;
        float du = src.Width / iw, dv = src.Height / ih;
        float u0 = src.X / iw, v0 = src.Y / ih;
        if (flipH) { u0 += du; du = -du; }
        if (flipV) { v0 += dv; dv = -dv; }
        glUniform4f(_uUv, u0, v0, du, dv);
        DrawShape(LinuxGlesShaderSource.KindImage, in xf, dest, 0f, 0f, Color.White, alpha, 0f);
    }

    /// <summary>將軟體光柵產生之全畫面直通 Alpha RGBA 疊加層以預乘 Alpha 合成到 FBO（逐像素 1:1 取樣）。</summary>
    internal void DrawOverlay(byte[] rgba)
    {
        if (_overlayTexture == 0)
        {
            uint t = 0;
            glGenTextures(1, &t);
            _overlayTexture = t;
        }
        BindTexture(_overlayTexture);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, 0x2600 /* GL_NEAREST */);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, 0x2600);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
        glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
        fixed (byte* p = rgba)
            glTexImage2D(GL_TEXTURE_2D, 0, (int)GL_RGBA8, Width, Height, 0, GL_RGBA, GL_UNSIGNED_BYTE, (nint)p);
        glUniform4f(_uUv, 0f, 0f, 1f, 1f);
        var full = new RectF(0f, 0f, Width, Height);
        Transform2D identity = Transform2D.Identity;
        DrawShape(LinuxGlesShaderSource.KindImage, in identity, full, 0f, 0f, Color.White, 1f, 0f);
    }

    /// <summary>讀回 FBO 並反預乘為直通 Alpha RGBA（列序由上而下，因 NDC Y 與裝置 Y 同向）。</summary>
    internal void ReadPixels(byte[] destination)
    {
        glBindFramebuffer(GL_FRAMEBUFFER, _fbo);
        glPixelStorei(0x0D05 /* GL_PACK_ALIGNMENT */, 1);
        fixed (byte* p = destination)
            glReadPixels(0, 0, Width, Height, GL_RGBA, GL_UNSIGNED_BYTE, (nint)p);
        int len = Width * Height * 4;
        for (int i = 0; i < len; i += 4)
        {
            uint a = destination[i + 3];
            if (a == 255u) continue;
            if (a == 0u)
            {
                destination[i] = 0; destination[i + 1] = 0; destination[i + 2] = 0;
                continue;
            }
            uint half = a >> 1;
            destination[i] = (byte)Math.Min(255u, ((destination[i] * 255u) + half) / a);
            destination[i + 1] = (byte)Math.Min(255u, ((destination[i + 1] * 255u) + half) / a);
            destination[i + 2] = (byte)Math.Min(255u, ((destination[i + 2] * 255u) + half) / a);
        }
    }

    private void DrawShape(int kind, in Transform2D xf, RectF localBounds, float radius, float strokeHalf, Color color, float alpha, float cap)
    {
        if (!xf.TryInvert(out Transform2D inv)) return;
        float margin = strokeHalf + (1.5f / MathF.Max(1e-3f, MathF.Sqrt(MathF.Abs(xf.Determinant))));
        float x0 = localBounds.Left - margin, y0 = localBounds.Top - margin, x1 = localBounds.Right + margin, y1 = localBounds.Bottom + margin;
        PointF c0 = xf.TransformPoint(new PointF(x0, y0)), c1 = xf.TransformPoint(new PointF(x1, y0));
        PointF c2 = xf.TransformPoint(new PointF(x1, y1)), c3 = xf.TransformPoint(new PointF(x0, y1));
        float bx0 = MathF.Min(MathF.Min(c0.X, c1.X), MathF.Min(c2.X, c3.X));
        float by0 = MathF.Min(MathF.Min(c0.Y, c1.Y), MathF.Min(c2.Y, c3.Y));
        float bx1 = MathF.Max(MathF.Max(c0.X, c1.X), MathF.Max(c2.X, c3.X));
        float by1 = MathF.Max(MathF.Max(c0.Y, c1.Y), MathF.Max(c2.Y, c3.Y));
        if (bx1 <= 0f || by1 <= 0f || bx0 >= Width || by0 >= Height) return;

        float hx = localBounds.Width * 0.5f, hy = localBounds.Height * 0.5f;
        float r = Math.Clamp(radius, 0f, MathF.Min(hx, hy));
        float scale = MathF.Sqrt(MathF.Abs(xf.Determinant));
        glUniform1i(_uKind, kind);
        glUniform4f(_uInv, inv.M11, inv.M12, inv.M21, inv.M22);
        glUniform2f(_uInvT, inv.Tx, inv.Ty);
        glUniform4f(_uRect, localBounds.MidX, localBounds.MidY, hx, hy);
        glUniform4f(_uMisc, r, strokeHalf, scale, cap);
        glUniform4f(_uColor, color.R / 255f, color.G / 255f, color.B / 255f, (color.A / 255f) * alpha);
        glUniform4f(_uBox, bx0, by0, bx1, by1);
        glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);
    }

    private uint GetFrameTexture(RgbaImage image)
    {
        if (_frameTextures.TryGetValue(image, out uint existing)) return existing;
        uint tex = 0;
        glGenTextures(1, &tex);
        BindTexture(tex);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
        glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
        fixed (byte* p = image.RgbaPixels)
            glTexImage2D(GL_TEXTURE_2D, 0, (int)GL_RGBA8, image.Width, image.Height, 0, GL_RGBA, GL_UNSIGNED_BYTE, (nint)p);
        _frameTextures[image] = tex;
        return tex;
    }

    private void BindTexture(uint tex)
    {
        glActiveTexture(GL_TEXTURE0);
        glBindTexture(GL_TEXTURE_2D, tex);
        glUniform1i(_uTex, 0);
    }

    private int Loc(ReadOnlySpan<byte> nameZ)
    {
        fixed (byte* p = nameZ) return glGetUniformLocation(_program, p);
    }

    private static uint BuildProgram()
    {
        uint vs = Compile(GL_VERTEX_SHADER, LinuxGlesShaderSource.Vertex);
        uint fs = Compile(GL_FRAGMENT_SHADER, LinuxGlesShaderSource.Fragment);
        uint prog = glCreateProgram();
        glAttachShader(prog, vs);
        glAttachShader(prog, fs);
        glLinkProgram(prog);
        int linked = 0;
        glGetProgramiv(prog, GL_LINK_STATUS, &linked);
        glDeleteShader(vs);
        glDeleteShader(fs);
        if (linked == 0)
        {
            glDeleteProgram(prog);
            throw new InvalidOperationException("GLES 2D pipeline program link failed.");
        }
        return prog;
    }

    private static uint Compile(uint type, string source)
    {
        uint s = glCreateShader(type);
        byte[] bytes = LinuxGlesShaderSource.ToUtf8Z(source);
        int len = bytes.Length - 1;
        fixed (byte* pSrc = bytes)
        {
            byte* arr = pSrc;
            glShaderSource(s, 1, &arr, &len);
        }
        glCompileShader(s);
        int ok = 0;
        glGetShaderiv(s, GL_COMPILE_STATUS, &ok);
        if (ok == 0)
        {
            byte* log = stackalloc byte[1024];
            int logLen = 0;
            glGetShaderInfoLog(s, 1024, &logLen, log);
            string msg = System.Text.Encoding.UTF8.GetString(log, Math.Clamp(logLen, 0, 1023));
            glDeleteShader(s);
            throw new InvalidOperationException($"GLES shader compile failed: {msg}");
        }
        return s;
    }

    private void ReleaseFramebuffer()
    {
        if (_fbo != 0) { uint f = _fbo; glDeleteFramebuffers(1, &f); _fbo = 0; }
        if (_rbo != 0) { uint r = _rbo; glDeleteRenderbuffers(1, &r); _rbo = 0; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseFramebuffer();
        foreach (uint tex in _frameTextures.Values) { uint t = tex; glDeleteTextures(1, &t); }
        _frameTextures.Clear();
        if (_overlayTexture != 0) { uint t = _overlayTexture; glDeleteTextures(1, &t); _overlayTexture = 0; }
        if (_program != 0) { glDeleteProgram(_program); _program = 0; }
    }
}
