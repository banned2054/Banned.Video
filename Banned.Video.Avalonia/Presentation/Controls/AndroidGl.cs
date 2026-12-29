using Avalonia.OpenGL;
using System.Runtime.InteropServices;

namespace Banned.Video.Avalonia.Presentation.Controls;

/// <summary>
///     <para>共享合成与探针共用的 GLES 状态和采样程序。</para>
///     <para>GLES state and sampling program shared by composition and the probe.</para>
/// </summary>
internal static class AndroidGl
{
    private const int Texture = 0x0DE1;

    /// <summary>
    ///     <para>在调用任何 ES 3 入口前核对上下文并返回纹理上限。</para>
    ///     <para>Checks the context before any ES 3 calls and returns the texture limit.</para>
    /// </summary>
    internal static int Validate(GlInterface gl, GlVersion profile)
    {
        string? version = gl.GetString(0x1F02);
        const string prefix = "OpenGL ES ";
        if (profile.Type != GlProfileType.OpenGLES ||
            version is null ||
            !version.StartsWith(prefix, StringComparison.Ordinal) ||
            version.Length <= prefix.Length ||
            version[prefix.Length] is < '3' or > '9')
            throw new NotSupportedException($"GLES 3.0 required ({version})");

        gl.GetIntegerv(0x0D33, out int limit);
        if (limit < 8) throw new NotSupportedException($"GL_MAX_TEXTURE_SIZE={limit}");
        return limit;
    }

    /// <summary>
    ///     <para>创建全屏采样程序，调用方负责清理部分初始化的程序。</para>
    ///     <para>Creates the sampling program, leaving partial cleanup to the caller.</para>
    /// </summary>
    internal static void CreateProgram(GlInterface gl, out int program)
    {
        program = gl.CreateProgram();
        AddShader(gl, program, 0x8B31, """
            #version 300 es
            out highp vec2 uv;
            void main() {
                vec2 p = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2);
                uv = vec2(p.x, 1.0 - p.y);
                gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
            }
            """);
        AddShader(gl, program, 0x8B30, """
            #version 300 es
            precision highp float;
            in highp vec2 uv;
            uniform sampler2D source;
            out vec4 color;
            void main() { color = texture(source, uv); }
            """);
        if (gl.LinkProgramAndGetError(program) is { Length: > 0 } message)
            throw new InvalidOperationException(message);
    }

    /// <summary>
    ///     <para>将着色器附着至程序并交由程序保留引用。</para>
    ///     <para>Attaches a shader and leaves the reference with the program.</para>
    /// </summary>
    private static void AddShader(GlInterface gl, int program, int type, string source)
    {
        int shader = gl.CreateShader(type);
        try
        {
            if (gl.CompileShaderAndGetError(shader, source) is { Length: > 0 } message)
                throw new InvalidOperationException(message);
            gl.AttachShader(program, shader);
        }
        finally
        {
            gl.DeleteShader(shader);
        }
    }

    /// <summary>
    ///     <para>记录首个 GL 错误所属的步骤。</para>
    ///     <para>Identifies the step reporting the first GL error.</para>
    /// </summary>
    internal static void Check(GlInterface gl, string stage)
    {
        int error = gl.GetError();
        if (error != 0) throw new InvalidOperationException($"{stage}: GL 0x{error:X}");
    }

    /// <summary>
    ///     <para>保存控件改变的上下文状态，在失败路径也恢复宿主绑定。</para>
    ///     <para>Saves the context state changed by the control and restores host bindings even on failure.</para>
    /// </summary>
    internal readonly ref struct DrawState
    {
        private readonly GlInterface _gl;
        private readonly int _active, _bound, _program, _read, _draw;
        private readonly int _packBuffer, _unpackBuffer, _sampler;
        private readonly int _packAlignment, _packRowLength, _packSkipRows, _packSkipPixels;
        private readonly int _scissor, _blend, _depth, _stencil, _cull, _discard;
        private readonly Viewport _mask;
        private readonly Viewport _viewport;
        private readonly ClearColor _clear;

        [StructLayout(LayoutKind.Sequential)]
        private readonly record struct Viewport(int X, int Y, int Width, int Height);

        [StructLayout(LayoutKind.Sequential)]
        private readonly record struct ClearColor(float R, float G, float B, float A);

        [DllImport("libGLESv3.so")]
        private static extern void glGetIntegerv(int name, out Viewport value);

        [DllImport("libGLESv3.so")]
        private static extern void glBindSampler(int unit, int sampler);

        [DllImport("libGLESv3.so")]
        private static extern void glPixelStorei(int name, int value);

        [DllImport("libGLESv3.so")]
        private static extern void glColorMask(byte red, byte green, byte blue, byte alpha);

        [DllImport("libGLESv3.so")]
        private static extern void glGetFloatv(int name, out ClearColor value);

        /// <summary>
        ///     <para>保存绘制和读取目标并选中采样单元零。</para>
        ///     <para>Saves draw and read targets and selects texture unit zero.</para>
        /// </summary>
        internal DrawState(GlInterface gl)
        {
            _gl = gl;
            glGetIntegerv(0x0BA2, out _viewport);
            glGetFloatv(0x0C22, out _clear);
            gl.GetIntegerv(0x8B8D, out _program);
            gl.GetIntegerv(0x8CAA, out _read);
            gl.GetIntegerv(0x8CA6, out _draw);
            gl.GetIntegerv(0x84E0, out _active);
            gl.GetIntegerv(0x88ED, out _packBuffer);
            gl.GetIntegerv(0x88EF, out _unpackBuffer);
            glGetIntegerv(0x0C23, out _mask);
            gl.GetIntegerv(0x0D05, out _packAlignment);
            gl.GetIntegerv(0x0D02, out _packRowLength);
            gl.GetIntegerv(0x0D03, out _packSkipRows);
            gl.GetIntegerv(0x0D04, out _packSkipPixels);
            gl.GetIntegerv(0x0C11, out _scissor);
            gl.GetIntegerv(0x0BE2, out _blend);
            gl.GetIntegerv(0x0B71, out _depth);
            gl.GetIntegerv(0x0B90, out _stencil);
            gl.GetIntegerv(0x0B44, out _cull);
            gl.GetIntegerv(0x8C89, out _discard);
            gl.ActiveTexture(0x84C0);
            gl.GetIntegerv(0x8069, out _bound);
            gl.GetIntegerv(0x8919, out _sampler);
        }

        /// <summary>
        ///     <para>隔离宿主绘制和像素传输状态。</para>
        ///     <para>Isolates host drawing and pixel transfer state.</para>
        /// </summary>
        internal void Prepare()
        {
            glBindSampler(0, 0);
            _gl.BindBuffer(0x88EB, 0);
            _gl.BindBuffer(0x88EC, 0);
            glColorMask(1, 1, 1, 1);
            glPixelStorei(0x0D05, 1);
            glPixelStorei(0x0D02, 0);
            glPixelStorei(0x0D03, 0);
            glPixelStorei(0x0D04, 0);
            _gl.Disable(0x0C11);
            _gl.Disable(0x0BE2);
            _gl.Disable(0x0B71);
            _gl.Disable(0x0B90);
            _gl.Disable(0x0B44);
            _gl.Disable(0x8C89);
            Check(_gl, "draw state");
        }

        /// <summary>
        ///     <para>恢复进入绘制前的状态。</para>
        ///     <para>Restores the state preceding the draw.</para>
        /// </summary>
        public void Dispose()
        {
            glBindSampler(0, _sampler);
            _gl.BindBuffer(0x88EB, _packBuffer);
            _gl.BindBuffer(0x88EC, _unpackBuffer);
            glColorMask((byte)_mask.X, (byte)_mask.Y, (byte)_mask.Width, (byte)_mask.Height);
            glPixelStorei(0x0D05, _packAlignment);
            glPixelStorei(0x0D02, _packRowLength);
            glPixelStorei(0x0D03, _packSkipRows);
            glPixelStorei(0x0D04, _packSkipPixels);
            if (_scissor != 0) _gl.Enable(0x0C11);
            if (_blend != 0) _gl.Enable(0x0BE2);
            if (_depth != 0) _gl.Enable(0x0B71);
            if (_stencil != 0) _gl.Enable(0x0B90);
            if (_cull != 0) _gl.Enable(0x0B44);
            if (_discard != 0) _gl.Enable(0x8C89);
            _gl.BindTexture(Texture, _bound);
            _gl.ActiveTexture(_active);
            _gl.UseProgram(_program);
            _gl.BindFramebuffer(0x8CA8, _read);
            _gl.BindFramebuffer(0x8CA9, _draw);
            _gl.ClearColor(_clear.R, _clear.G, _clear.B, _clear.A);
            _gl.Viewport(_viewport.X, _viewport.Y, _viewport.Width, _viewport.Height);
        }
    }

}
