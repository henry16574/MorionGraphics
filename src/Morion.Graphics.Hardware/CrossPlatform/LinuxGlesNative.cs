using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Morion.Graphics.Hardware.CrossPlatform;

/// <summary>Linux / Android EGL 1.4 + OpenGL ES 3.0 原生互通層（<c>libEGL.so.1</c> / <c>libGLESv2.so.2</c>；Android 透過 Resolver 映射為 <c>libEGL.so</c> / <c>libGLESv3.so</c>，全部使用 NativeAOT 相容之 <c>[LibraryImport]</c>）。</summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("android")]
internal static unsafe partial class LinuxGlesNative
{
    internal const string EglLib = "libEGL.so.1";
    internal const string GlesLib = "libGLESv2.so.2";

    internal const int EGL_SURFACE_TYPE = 0x3033;
    internal const int EGL_PBUFFER_BIT = 0x0001;
    internal const int EGL_RENDERABLE_TYPE = 0x3040;
    internal const int EGL_OPENGL_ES2_BIT = 0x0004;
    internal const int EGL_OPENGL_ES3_BIT = 0x0040;
    internal const int EGL_NONE = 0x3038;
    internal const int EGL_WIDTH = 0x3057;
    internal const int EGL_HEIGHT = 0x3056;
    internal const int EGL_CONTEXT_CLIENT_VERSION = 0x3098;
    internal const int EGL_OPENGL_ES_API = 0x30A0;
    internal const int EGL_BLUE_SIZE = 0x3022;
    internal const int EGL_GREEN_SIZE = 0x3023;
    internal const int EGL_RED_SIZE = 0x3024;
    internal const int EGL_ALPHA_SIZE = 0x3021;
    internal const int EGL_READ = 0x305A;
    internal const int EGL_DRAW = 0x3059;

    internal const uint GL_VERTEX_SHADER = 0x8B31;
    internal const uint GL_FRAGMENT_SHADER = 0x8B30;
    internal const uint GL_COMPILE_STATUS = 0x8B81;
    internal const uint GL_LINK_STATUS = 0x8B82;
    internal const uint GL_INFO_LOG_LENGTH = 0x8B84;
    internal const uint GL_TRIANGLES = 0x0004;
    internal const uint GL_TRIANGLE_STRIP = 0x0005;
    internal const uint GL_RGBA = 0x1908;
    internal const uint GL_RGBA8 = 0x8058;
    internal const uint GL_UNSIGNED_BYTE = 0x1401;
    internal const uint GL_FRAMEBUFFER = 0x8D40;
    internal const uint GL_RENDERBUFFER = 0x8D41;
    internal const uint GL_COLOR_ATTACHMENT0 = 0x8CE0;
    internal const uint GL_FRAMEBUFFER_COMPLETE = 0x8CD5;
    internal const uint GL_TEXTURE_2D = 0x0DE1;
    internal const uint GL_TEXTURE0 = 0x84C0;
    internal const uint GL_TEXTURE_MIN_FILTER = 0x2801;
    internal const uint GL_TEXTURE_MAG_FILTER = 0x2800;
    internal const uint GL_TEXTURE_WRAP_S = 0x2802;
    internal const uint GL_TEXTURE_WRAP_T = 0x2803;
    internal const int GL_LINEAR = 0x2601;
    internal const int GL_CLAMP_TO_EDGE = 0x812F;
    internal const uint GL_BLEND = 0x0BE2;
    internal const uint GL_SCISSOR_TEST = 0x0C11;
    internal const uint GL_ONE = 1;
    internal const uint GL_ONE_MINUS_SRC_ALPHA = 0x0303;
    internal const uint GL_COLOR_BUFFER_BIT = 0x00004000;
    internal const uint GL_UNPACK_ALIGNMENT = 0x0CF5;
    internal const uint GL_VENDOR = 0x1F00;
    internal const uint GL_RENDERER = 0x1F01;
    internal const uint GL_VERSION = 0x1F02;

    [LibraryImport(EglLib)] internal static partial nint eglGetDisplay(nint displayId);
    [LibraryImport(EglLib)] internal static partial int eglInitialize(nint dpy, out int major, out int minor);
    [LibraryImport(EglLib)] internal static partial int eglBindAPI(int api);
    [LibraryImport(EglLib)] internal static partial int eglChooseConfig(nint dpy, int* attribList, nint* configs, int configSize, out int numConfig);
    [LibraryImport(EglLib)] internal static partial nint eglCreatePbufferSurface(nint dpy, nint config, int* attribList);
    [LibraryImport(EglLib)] internal static partial nint eglCreateContext(nint dpy, nint config, nint shareContext, int* attribList);
    [LibraryImport(EglLib)] internal static partial int eglMakeCurrent(nint dpy, nint draw, nint read, nint ctx);
    [LibraryImport(EglLib)] internal static partial nint eglGetCurrentDisplay();
    [LibraryImport(EglLib)] internal static partial nint eglGetCurrentSurface(int readdraw);
    [LibraryImport(EglLib)] internal static partial nint eglGetCurrentContext();
    [LibraryImport(EglLib)] internal static partial int eglDestroySurface(nint dpy, nint surface);
    [LibraryImport(EglLib)] internal static partial int eglDestroyContext(nint dpy, nint ctx);
    [LibraryImport(EglLib)] internal static partial int eglGetError();

    [LibraryImport(GlesLib)] internal static partial uint glCreateShader(uint type);
    [LibraryImport(GlesLib)] internal static partial void glDeleteShader(uint shader);
    [LibraryImport(GlesLib)] internal static partial void glShaderSource(uint shader, int count, byte** stringPtr, int* length);
    [LibraryImport(GlesLib)] internal static partial void glCompileShader(uint shader);
    [LibraryImport(GlesLib)] internal static partial void glGetShaderiv(uint shader, uint pname, int* param);
    [LibraryImport(GlesLib)] internal static partial void glGetShaderInfoLog(uint shader, int bufSize, int* length, byte* infoLog);
    [LibraryImport(GlesLib)] internal static partial uint glCreateProgram();
    [LibraryImport(GlesLib)] internal static partial void glDeleteProgram(uint program);
    [LibraryImport(GlesLib)] internal static partial void glAttachShader(uint program, uint shader);
    [LibraryImport(GlesLib)] internal static partial void glLinkProgram(uint program);
    [LibraryImport(GlesLib)] internal static partial void glGetProgramiv(uint program, uint pname, int* param);
    [LibraryImport(GlesLib)] internal static partial void glUseProgram(uint program);
    [LibraryImport(GlesLib)] internal static partial int glGetUniformLocation(uint program, byte* name);
    [LibraryImport(GlesLib)] internal static partial void glUniform1i(int location, int v0);
    [LibraryImport(GlesLib)] internal static partial void glUniform1f(int location, float v0);
    [LibraryImport(GlesLib)] internal static partial void glUniform2f(int location, float v0, float v1);
    [LibraryImport(GlesLib)] internal static partial void glUniform4f(int location, float v0, float v1, float v2, float v3);
    [LibraryImport(GlesLib)] internal static partial void glUniform1fv(int location, int count, float* value);
    [LibraryImport(GlesLib)] internal static partial void glUniform4fv(int location, int count, float* value);
    [LibraryImport(GlesLib)] internal static partial void glViewport(int x, int y, int width, int height);
    [LibraryImport(GlesLib)] internal static partial void glDrawArrays(uint mode, int first, int count);
    [LibraryImport(GlesLib)] internal static partial void glReadPixels(int x, int y, int width, int height, uint format, uint type, nint pixels);
    [LibraryImport(GlesLib)] internal static partial void glGenFramebuffers(int n, uint* ids);
    [LibraryImport(GlesLib)] internal static partial void glDeleteFramebuffers(int n, uint* ids);
    [LibraryImport(GlesLib)] internal static partial void glBindFramebuffer(uint target, uint framebuffer);
    [LibraryImport(GlesLib)] internal static partial void glGenRenderbuffers(int n, uint* ids);
    [LibraryImport(GlesLib)] internal static partial void glDeleteRenderbuffers(int n, uint* ids);
    [LibraryImport(GlesLib)] internal static partial void glBindRenderbuffer(uint target, uint renderbuffer);
    [LibraryImport(GlesLib)] internal static partial void glRenderbufferStorage(uint target, uint internalFormat, int width, int height);
    [LibraryImport(GlesLib)] internal static partial void glFramebufferRenderbuffer(uint target, uint attachment, uint renderbufferTarget, uint renderbuffer);
    [LibraryImport(GlesLib)] internal static partial uint glCheckFramebufferStatus(uint target);
    [LibraryImport(GlesLib)] internal static partial void glGenTextures(int n, uint* ids);
    [LibraryImport(GlesLib)] internal static partial void glDeleteTextures(int n, uint* ids);
    [LibraryImport(GlesLib)] internal static partial void glBindTexture(uint target, uint texture);
    [LibraryImport(GlesLib)] internal static partial void glActiveTexture(uint texture);
    [LibraryImport(GlesLib)] internal static partial void glTexParameteri(uint target, uint pname, int param);
    [LibraryImport(GlesLib)] internal static partial void glTexImage2D(uint target, int level, int internalFormat, int width, int height, int border, uint format, uint type, nint pixels);
    [LibraryImport(GlesLib)] internal static partial void glPixelStorei(uint pname, int param);
    [LibraryImport(GlesLib)] internal static partial void glEnable(uint cap);
    [LibraryImport(GlesLib)] internal static partial void glDisable(uint cap);
    [LibraryImport(GlesLib)] internal static partial void glBlendFunc(uint sfactor, uint dfactor);
    [LibraryImport(GlesLib)] internal static partial void glScissor(int x, int y, int width, int height);
    [LibraryImport(GlesLib)] internal static partial void glClearColor(float r, float g, float b, float a);
    [LibraryImport(GlesLib)] internal static partial void glClear(uint mask);
    [LibraryImport(GlesLib)] internal static partial void glFinish();
    [LibraryImport(GlesLib)] internal static partial byte* glGetString(uint name);

    /// <summary>讀取以 NUL 結尾之 <c>glGetString</c> 結果；失敗時回傳空字串。</summary>
    internal static string GetGlString(uint name)
    {
        byte* p = glGetString(name);
        return p == null ? string.Empty : Marshal.PtrToStringUTF8((nint)p) ?? string.Empty;
    }
}
