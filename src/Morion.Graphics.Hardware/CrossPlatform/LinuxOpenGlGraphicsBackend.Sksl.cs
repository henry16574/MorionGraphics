using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using static Morion.Graphics.Hardware.CrossPlatform.LinuxGlesNative;

namespace Morion.Graphics.Hardware.CrossPlatform;

public sealed unsafe partial class LinuxOpenGlGraphicsBackend
{
    /// <summary>在 Linux EGL + OpenGL ES 3.00 真實硬體 GPU 上編譯並執行 SkSL 著色器；若環境不支援或僅有軟體渲染器則回傳 false 由上層回退純軟體。</summary>
    public static bool TryExecuteSkslOnGpu(
        RuntimeShader shader,
        int width,
        int height,
        [NotNullWhen(true)] out RgbaImage? result,
        out string? error,
        float offsetX = 0f,
        float offsetY = 0f) =>
        TryExecuteSkslOnGles(shader, width, height, allowSoftwareRenderer: false, out result, out _, out error, offsetX, offsetY);

    /// <summary>於 Linux EGL + OpenGL ES 3.00 離屏表面執行 SkSL 著色器，並誠實回報是否為硬體 GPU 渲染器。</summary>
    internal static bool TryExecuteSkslOnGles(
        RuntimeShader shader,
        int width,
        int height,
        bool allowSoftwareRenderer,
        [NotNullWhen(true)] out RgbaImage? result,
        out bool isHardwareRenderer,
        out string? error,
        float offsetX = 0f,
        float offsetY = 0f)
    {
        result = null;
        isHardwareRenderer = false;
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid()) { error = "LINUX_OR_ANDROID_ONLY"; return false; }
        if (shader is null || width <= 0 || height <= 0) { error = "INVALID_ARGS"; return false; }
        if (!SkslCrossCompiler.TryTranspile(shader, SkslTargetLanguage.GlslEs300, out string fsGlsl, out List<string> uniforms, out error))
            return false;

        if (HardwareFeatureSwitches.EnableAndroid) AndroidNativeLibraryResolver.EnsureRegistered();

        nint surf = 0, ctx = 0;
        nint dpy = 0;
        nint prevDpy = eglGetCurrentDisplay();
        nint prevDraw = eglGetCurrentSurface(EGL_DRAW);
        nint prevRead = eglGetCurrentSurface(EGL_READ);
        nint prevCtx = eglGetCurrentContext();
        try
        {
            if (!LinuxEglContext.TryGetDisplay(out dpy)) { error = "EGL_INIT_FAILED"; return false; }
            _ = eglBindAPI(EGL_OPENGL_ES_API);

            int* cfgAttrRgba8 = stackalloc int[13]
            {
                EGL_SURFACE_TYPE, EGL_PBUFFER_BIT,
                EGL_RENDERABLE_TYPE, EGL_OPENGL_ES3_BIT,
                EGL_RED_SIZE, 8,
                EGL_GREEN_SIZE, 8,
                EGL_BLUE_SIZE, 8,
                EGL_ALPHA_SIZE, 8,
                EGL_NONE
            };
            nint cfg = 0;
            int numCfg = 0;
            if (eglChooseConfig(dpy, cfgAttrRgba8, &cfg, 1, out numCfg) == 0 || numCfg == 0 || cfg == 0)
            {
                cfgAttrRgba8[3] = EGL_OPENGL_ES2_BIT;
                if (eglChooseConfig(dpy, cfgAttrRgba8, &cfg, 1, out numCfg) == 0 || numCfg == 0 || cfg == 0)
                {
                    int* cfgAttr = stackalloc int[5] { EGL_SURFACE_TYPE, EGL_PBUFFER_BIT, EGL_RENDERABLE_TYPE, EGL_OPENGL_ES3_BIT, EGL_NONE };
                    if (eglChooseConfig(dpy, cfgAttr, &cfg, 1, out numCfg) == 0 || numCfg == 0 || cfg == 0)
                    {
                        cfgAttr[3] = EGL_OPENGL_ES2_BIT;
                        if (eglChooseConfig(dpy, cfgAttr, &cfg, 1, out numCfg) == 0 || numCfg == 0 || cfg == 0)
                        { error = "EGL_CONFIG_FAILED"; return false; }
                    }
                }
            }

            int* pbufAttr = stackalloc int[5] { EGL_WIDTH, width, EGL_HEIGHT, height, EGL_NONE };
            surf = eglCreatePbufferSurface(dpy, cfg, pbufAttr);
            int* ctxAttr = stackalloc int[3] { EGL_CONTEXT_CLIENT_VERSION, 3, EGL_NONE };
            ctx = eglCreateContext(dpy, cfg, 0, ctxAttr);
            if (surf == 0 || ctx == 0 || eglMakeCurrent(dpy, surf, surf, ctx) == 0)
            { error = "EGL_CONTEXT_FAILED"; return false; }

            bool isSoft = LinuxEglContext.IsSoftwareRendererName(GetGlString(GL_RENDERER));
            isHardwareRenderer = !isSoft;
            if (isSoft && !allowSoftwareRenderer)
            {
                error = "GLES_SOFTWARE_RENDERER";
                return false;
            }

            const string vsGlsl = "#version 300 es\nconst vec2 p[3]=vec2[3](vec2(-1.0,-1.0),vec2(3.0,-1.0),vec2(-1.0,3.0));void main(){gl_Position=vec4(p[gl_VertexID],0.0,1.0);}";
            uint vs = CompileGlesShader(GL_VERTEX_SHADER, vsGlsl);
            uint fs = CompileGlesShader(GL_FRAGMENT_SHADER, fsGlsl);
            if (vs == 0 || fs == 0)
            {
                if (vs != 0) glDeleteShader(vs);
                if (fs != 0) glDeleteShader(fs);
                error = "GLES_SHADER_COMPILE_FAILED";
                return false;
            }

            uint prog = glCreateProgram();
            glAttachShader(prog, vs);
            glAttachShader(prog, fs);
            glLinkProgram(prog);
            int linked = 0;
            glGetProgramiv(prog, GL_LINK_STATUS, &linked);
            glDeleteShader(vs);
            glDeleteShader(fs);
            if (linked == 0) { glDeleteProgram(prog); error = "GLES_PROGRAM_LINK_FAILED"; return false; }

            glUseProgram(prog);
            UploadUniform4f(prog, "_morion_rect\0"u8, offsetX, offsetY, width, height);
            for (int i = 0; i < uniforms.Count; i++)
            {
                string u = uniforms[i];
                byte[] nameZ = Encoding.UTF8.GetBytes("_u_" + u + "\0");
                if (shader.VecUniforms.TryGetValue(u, out ColorF vec))
                    UploadUniform4f(prog, nameZ, vec.R, vec.G, vec.B, vec.A);
                else if (shader.FloatUniforms.TryGetValue(u, out float flt))
                    UploadUniform4f(prog, nameZ, flt, 0f, 0f, 0f);
            }

            glViewport(0, 0, width, height);
            glDrawArrays(GL_TRIANGLES, 0, 3);
            byte[] rgba = new byte[width * height * 4];
            fixed (byte* pDst = rgba)
            {
                glReadPixels(0, 0, width, height, GL_RGBA, GL_UNSIGNED_BYTE, (nint)pDst);
            }
            glDeleteProgram(prog);
            FlipRgbaRowsVertically(rgba, width, height);
            result = new RgbaImage(width, height, rgba, RgbaImage.HasAnyNonOpaqueAlpha(rgba, width, height));
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            error = "GLES_EXECUTION_FAILED";
            return false;
        }
        finally
        {
            if (dpy != 0)
            {
                if (prevDpy != 0 && prevCtx != 0)
                    _ = eglMakeCurrent(prevDpy, prevDraw, prevRead, prevCtx);
                else
                    _ = eglMakeCurrent(dpy, 0, 0, 0);
                if (ctx != 0) _ = eglDestroyContext(dpy, ctx);
                if (surf != 0) _ = eglDestroySurface(dpy, surf);
            }
        }
    }

    /// <summary>將 OpenGL <c>glReadPixels</c>（由下而上）轉換為 Morion <see cref="RgbaImage"/>（由上而下）。</summary>
    internal static void FlipRgbaRowsVertically(byte[] rgba, int width, int height)
    {
        if (width <= 0 || height <= 1) return;
        int stride = width * 4;
        if (rgba.Length < stride * height) return;
        byte[] rowBuf = ArrayPool<byte>.Shared.Rent(stride);
        try
        {
            Span<byte> tmp = rowBuf.AsSpan(0, stride);
            for (int y = 0; y < height / 2; y++)
            {
                Span<byte> top = rgba.AsSpan(y * stride, stride);
                Span<byte> bot = rgba.AsSpan((height - 1 - y) * stride, stride);
                top.CopyTo(tmp);
                bot.CopyTo(top);
                tmp.CopyTo(bot);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rowBuf);
        }
    }

    private static uint CompileGlesShader(uint type, string source)
    {
        uint s = glCreateShader(type);
        if (s == 0) return 0;
        byte[] bytes = Encoding.UTF8.GetBytes(source + "\0");
        int len = bytes.Length - 1;
        fixed (byte* pSrc = bytes)
        {
            byte* arr = pSrc;
            glShaderSource(s, 1, &arr, &len);
        }
        glCompileShader(s);
        int ok = 0;
        glGetShaderiv(s, GL_COMPILE_STATUS, &ok);
        if (ok == 0) { glDeleteShader(s); return 0; }
        return s;
    }

    private static void UploadUniform4f(uint prog, ReadOnlySpan<byte> nameUtf8Z, float x, float y, float z, float w)
    {
        fixed (byte* pName = nameUtf8Z)
        {
            int loc = glGetUniformLocation(prog, pName);
            if (loc >= 0) glUniform4f(loc, x, y, z, w);
        }
    }
}
