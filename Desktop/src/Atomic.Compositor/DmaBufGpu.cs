using System.Runtime.InteropServices;
using Atomic.Desktop.Drm;
using Microsoft.Win32.SafeHandles;

namespace Atomic.Desktop.Compositor;

internal sealed class GpuWindowImage(DmaBufReader reader, uint texture, int width, int height, bool invertY)
{
    private int _references = 1;

    internal uint Texture => texture;
    internal int Width => width;
    internal int Height => height;
    internal bool InvertY => invertY;

    // Called while the surface still owns a reference.
    internal void Acquire() => Interlocked.Increment(ref _references);

    internal void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0)
        {
            reader.DeleteWindowTexture(texture);
        }
    }

    internal byte[]? Read() => reader.ReadWindowTexture(this);
}

internal readonly record struct GpuWindow(GpuWindowImage Image, DamageRect Bounds, DamageRect Clip);
internal readonly record struct GpuScanoutBuffer(uint Id, nint Bo, uint Texture, uint Fbo);

internal sealed unsafe partial class DmaBufReader
{
    private uint _windowProgram;
    private uint _uploadTexture;
    private uint _quadBuffer;
    private int _positionAttribute;
    private int _texCoordAttribute;
    private int _cpuPixelsUniform;
    private int _opaqueUniform;
    private byte[] _uploadPixels = [];

    internal GpuWindowImage? Snapshot(nint image, int width, int height, bool invertY)
    {
        lock (_gate)
        {
            if (_disposed || eglMakeCurrent(_display, 0, 0, _context) == 0)
            {
                return null;
            }

            uint input = 0;
            uint target = 0;
            uint framebuffer = 0;
            try
            {
                glGenTextures(1, &input);
                glBindTexture(Texture2D, input);
                _bindImage(Texture2D, image);
                SetTextureParameters();

                glGenTextures(1, &target);
                glBindTexture(Texture2D, target);
                SetTextureParameters();
                glTexImage2D(Texture2D, 0, (int)Rgba, width, height, 0, Rgba, UnsignedByte, null);
                framebuffer = AttachTexture(target);
                if (glCheckFramebufferStatus(Framebuffer) != 0x8CD5)
                {
                    return null;
                }

                BeginQuads(framebuffer, width, height);
                DrawTexture(input, DamageRect.For(width, height), width, height, invertY: false, cpuPixels: false, opaque: false);
                // The client may reuse the source as soon as we send release.
                glFinish();
                if (glGetError() != 0)
                {
                    return null;
                }

                var snapshot = new GpuWindowImage(this, target, width, height, invertY);
                target = 0;
                return snapshot;
            }
            finally
            {
                glDeleteFramebuffers(1, &framebuffer);
                glDeleteTextures(1, &input);
                if (target != 0)
                {
                    glDeleteTextures(1, &target);
                }

                eglMakeCurrent(_display, 0, 0, 0);
            }
        }
    }

    internal byte[]? ReadWindowTexture(GpuWindowImage image)
    {
        lock (_gate)
        {
            if (_disposed || eglMakeCurrent(_display, 0, 0, _context) == 0)
            {
                return null;
            }

            var framebuffer = AttachTexture(image.Texture);
            try
            {
                return glCheckFramebufferStatus(Framebuffer) == 0x8CD5
                    ? ReadBoundFramebuffer(image.Width, image.Height, image.InvertY, null)
                    : null;
            }
            finally
            {
                glDeleteFramebuffers(1, &framebuffer);
                eglMakeCurrent(_display, 0, 0, 0);
            }
        }
    }

    internal void DeleteWindowTexture(uint texture)
    {
        lock (_gate)
        {
            if (!_disposed && eglMakeCurrent(_display, 0, 0, _context) != 0)
            {
                glDeleteTextures(1, &texture);
                eglMakeCurrent(_display, 0, 0, 0);
            }
        }
    }

    internal GpuScanoutBuffer CreateScanout(DrmDevice device, int width, int height)
    {
        lock (_gate)
        {
            if (_disposed || eglMakeCurrent(_display, 0, 0, _context) == 0)
            {
                throw EglError("GPU compositor context binding");
            }

            nint bo = 0;
            nint image = 0;
            uint texture = 0;
            uint framebuffer = 0;
            try
            {
                EnsureWindowProgram();
                bo = gbm_bo_create(_gbm, (uint)width, (uint)height, Xrgb8888, (1 << 0) | (1 << 2));
                if (bo == 0 || gbm_bo_get_plane_count(bo) != 1 || gbm_bo_get_fd(bo) is not (>= 0 and var fd))
                {
                    throw new InvalidOperationException("GBM could not allocate a single-plane GPU scanout buffer");
                }

                using var handle = new SafeFileHandle(fd, ownsHandle: true);
                var plane = new DmaBufPlane(fd, gbm_bo_get_offset(bo, 0), gbm_bo_get_stride(bo), gbm_bo_get_modifier(bo));
                image = Import(width, height, Xrgb8888, plane);
                if (image == 0)
                {
                    throw EglError("GPU scanout image import");
                }

                glGenTextures(1, &texture);
                glBindTexture(Texture2D, texture);
                _bindImage(Texture2D, image);
                framebuffer = AttachTexture(texture);
                if (glCheckFramebufferStatus(Framebuffer) != 0x8CD5 || glGetError() != 0)
                {
                    throw new InvalidOperationException("GPU scanout texture is not renderable");
                }

                var id = device.AddDmaBufFramebuffer((uint)width, (uint)height, Xrgb8888,
                    plane.Fd, plane.Stride, plane.Offset, plane.Modifier);
                var output = new GpuScanoutBuffer(id, bo, texture, framebuffer);
                bo = 0;
                texture = framebuffer = 0;
                return output;
            }
            finally
            {
                if (image != 0) { _destroyImage(_display, image); }
                if (framebuffer != 0) { glDeleteFramebuffers(1, &framebuffer); }
                if (texture != 0) { glDeleteTextures(1, &texture); }
                if (bo != 0) { gbm_bo_destroy(bo); }
                eglMakeCurrent(_display, 0, 0, 0);
            }
        }
    }

    internal void DestroyScanout(GpuScanoutBuffer buffer)
    {
        lock (_gate)
        {
            if (!_disposed && eglMakeCurrent(_display, 0, 0, _context) != 0)
            {
                var framebuffer = buffer.Fbo;
                var texture = buffer.Texture;
                glDeleteFramebuffers(1, &framebuffer);
                glDeleteTextures(1, &texture);
                eglMakeCurrent(_display, 0, 0, 0);
            }
            gbm_bo_destroy(buffer.Bo);
        }
    }

    internal byte[]? ReadScanout(GpuScanoutBuffer output, int width, int height)
    {
        lock (_gate)
        {
            if (_disposed || eglMakeCurrent(_display, 0, 0, _context) == 0)
            {
                return null;
            }

            try
            {
                glBindFramebuffer(Framebuffer, output.Fbo);
                return ReadBoundFramebuffer(width, height, invertY: false, reusable: null);
            }
            finally
            {
                glBindFramebuffer(Framebuffer, 0);
                eglMakeCurrent(_display, 0, 0, 0);
            }
        }
    }

    internal bool PaintWindows(GpuScanoutBuffer output, int width, int height, IReadOnlyList<GpuWindow> windows,
        IReadOnlyList<DamageRect> softwareRegions, byte[] software, DamageRect cursor, byte[] cursorPixels)
    {
        lock (_gate)
        {
            if (_disposed || eglMakeCurrent(_display, 0, 0, _context) == 0)
            {
                return false;
            }

            try
            {
                BeginQuads(output.Fbo, width, height);
                glEnable(0x0C11); // GL_SCISSOR_TEST
                foreach (var window in windows)
                {
                    glScissor(window.Clip.X, window.Clip.Y, window.Clip.W, window.Clip.H);
                    DrawTexture(window.Image.Texture, window.Bounds, width, height, window.Image.InvertY, cpuPixels: false, opaque: true);
                }

                glDisable(0x0C11);
                foreach (var region in softwareRegions)
                {
                    Upload(region, software, width, region.Y * width * 4 + region.X * 4);
                    DrawTexture(_uploadTexture, region, width, height, invertY: false, cpuPixels: true, opaque: true);
                }

                if (!cursor.IsEmpty)
                {
                    Upload(cursor, cursorPixels, cursor.W, 0);
                    glEnable(0x0BE2);
                    glBlendFunc(1, 0x0303); // premultiplied source-over
                    DrawTexture(_uploadTexture, cursor, width, height, invertY: false, cpuPixels: true, opaque: false);
                    glDisable(0x0BE2);
                }

                // Complete rendering before handing the GBM buffer to KMS.
                glFinish();
                return glGetError() == 0;
            }
            finally
            {
                glBindFramebuffer(Framebuffer, 0);
                eglMakeCurrent(_display, 0, 0, 0);
            }
        }
    }

    private void BeginQuads(uint framebuffer, int width, int height)
    {
        glBindFramebuffer(Framebuffer, framebuffer);
        glViewport(0, 0, width, height);
        glUseProgram(_windowProgram);
        glBindBuffer(0x8892, _quadBuffer);
        glEnableVertexAttribArray((uint)_positionAttribute);
        glEnableVertexAttribArray((uint)_texCoordAttribute);
        glVertexAttribPointer((uint)_positionAttribute, 2, 0x1406, 0, 16, 0);
        glVertexAttribPointer((uint)_texCoordAttribute, 2, 0x1406, 0, 16, 8);
        glDisable(0x0BE2); // GL_BLEND
        glDisable(0x0C11); // GL_SCISSOR_TEST
    }

    private void Upload(DamageRect region, byte[] pixels, int sourceWidth, int offset)
    {
        glBindTexture(Texture2D, _uploadTexture);
        if (region.W != sourceWidth)
        {
            var rowBytes = region.W * 4;
            var length = rowBytes * region.H;
            if (_uploadPixels.Length < length)
            {
                _uploadPixels = GC.AllocateUninitializedArray<byte>(length);
            }

            for (var row = 0; row < region.H; row++)
            {
                pixels.AsSpan(offset + row * sourceWidth * 4, rowBytes).CopyTo(_uploadPixels.AsSpan(row * rowBytes, rowBytes));
            }
            pixels = _uploadPixels;
            offset = 0;
        }

        fixed (byte* source = pixels)
        {
            glTexImage2D(Texture2D, 0, (int)Rgba, region.W, region.H, 0, Rgba, UnsignedByte, source + offset);
        }
    }

    private void DrawTexture(uint texture, DamageRect rect, int width, int height, bool invertY, bool cpuPixels, bool opaque)
    {
        glBindTexture(Texture2D, texture);
        glUniform1i(_cpuPixelsUniform, cpuPixels ? 1 : 0);
        glUniform1i(_opaqueUniform, opaque ? 1 : 0);
        var left = 2f * rect.X / width - 1f;
        var right = 2f * (rect.X + rect.W) / width - 1f;
        // KMS takes the top scanline from the first row of the GBM image.
        var top = 2f * rect.Y / height - 1f;
        var bottom = 2f * (rect.Y + rect.H) / height - 1f;
        var t0 = invertY ? 1f : 0f;
        var t1 = 1f - t0;
        float* vertices = stackalloc float[] { left, top, 0, t0, right, top, 1, t0, left, bottom, 0, t1, right, bottom, 1, t1 };
        glBufferData(0x8892, 16 * sizeof(float), vertices, 0x88E0);
        glDrawArrays(0x0005, 0, 4);
    }

    private void EnsureWindowProgram()
    {
        if (_windowProgram != 0)
        {
            return;
        }

        const string vertex = """
            attribute vec2 position;
            attribute vec2 texCoord;
            varying vec2 uv;
            void main() { gl_Position = vec4(position, 0., 1.); uv = texCoord; }
            """;
        const string fragment = """
            precision highp float;
            varying vec2 uv;
            uniform sampler2D image;
            uniform bool cpuPixels;
            uniform bool opaque;
            void main() {
                vec4 pixel = texture2D(image, uv);
                if (cpuPixels) pixel = pixel.bgra;
                if (opaque) pixel.a = 1.;
                gl_FragColor = pixel;
            }
            """;
        var vs = CompileShader(0x8B31, vertex);
        uint fs = 0;
        uint program = 0;
        try
        {
            fs = CompileShader(0x8B30, fragment);
            program = glCreateProgram();
            glAttachShader(program, vs);
            glAttachShader(program, fs);
            glLinkProgram(program);
            glGetProgramiv(program, 0x8B82, out var linked);
            if (linked == 0)
            {
                throw new InvalidOperationException("GPU compositor shader link failed");
            }

            _positionAttribute = glGetAttribLocation(program, "position");
            _texCoordAttribute = glGetAttribLocation(program, "texCoord");
            _cpuPixelsUniform = glGetUniformLocation(program, "cpuPixels");
            _opaqueUniform = glGetUniformLocation(program, "opaque");
            uint upload = 0;
            uint quad = 0;
            glGenTextures(1, &upload);
            glBindTexture(Texture2D, upload);
            SetTextureParameters();
            glGenBuffers(1, &quad);
            _uploadTexture = upload;
            _quadBuffer = quad;
            _windowProgram = program;
            program = 0;
        }
        finally
        {
            glDeleteShader(vs);
            if (fs != 0) { glDeleteShader(fs); }
            if (program != 0) { glDeleteProgram(program); }
        }
    }

    private static uint CompileShader(uint kind, string source)
    {
        var shader = glCreateShader(kind);
        var bytes = System.Text.Encoding.UTF8.GetBytes(source);
        var length = bytes.Length;
        fixed (byte* data = bytes)
        {
            var pointer = data;
            glShaderSource(shader, 1, &pointer, &length);
        }
        glCompileShader(shader);
        glGetShaderiv(shader, 0x8B81, out var compiled);
        if (compiled == 0)
        {
            glDeleteShader(shader);
            throw new InvalidOperationException("GPU compositor shader compilation failed");
        }

        return shader;
    }

    private static uint AttachTexture(uint texture)
    {
        uint framebuffer = 0;
        glGenFramebuffers(1, &framebuffer);
        glBindFramebuffer(Framebuffer, framebuffer);
        glFramebufferTexture2D(Framebuffer, ColorAttachment, Texture2D, texture, 0);
        return framebuffer;
    }

    private static void SetTextureParameters()
    {
        glTexParameteri(Texture2D, 0x2800, 0x2600);
        glTexParameteri(Texture2D, 0x2801, 0x2600);
        glTexParameteri(Texture2D, 0x2802, 0x812F);
        glTexParameteri(Texture2D, 0x2803, 0x812F);
    }

    [DllImport(Gles)] private static extern void glTexImage2D(uint target, int level, int format, int width, int height, int border, uint sourceFormat, uint type, byte* pixels);
    [DllImport(Gles)] private static extern void glTexParameteri(uint target, uint parameter, int value);
    [DllImport(Gles)] private static extern void glFinish();
    [DllImport(Gles)] private static extern void glViewport(int x, int y, int width, int height);
    [DllImport(Gles)] private static extern void glScissor(int x, int y, int width, int height);
    [DllImport(Gles)] private static extern void glEnable(uint capability);
    [DllImport(Gles)] private static extern void glDisable(uint capability);
    [DllImport(Gles)] private static extern void glBlendFunc(uint source, uint destination);
    [DllImport(Gles)] private static extern uint glCreateShader(uint type);
    [DllImport(Gles)] private static extern void glShaderSource(uint shader, int count, byte** sources, int* lengths);
    [DllImport(Gles)] private static extern void glCompileShader(uint shader);
    [DllImport(Gles)] private static extern void glGetShaderiv(uint shader, uint attribute, out int value);
    [DllImport(Gles)] private static extern void glDeleteShader(uint shader);
    [DllImport(Gles)] private static extern uint glCreateProgram();
    [DllImport(Gles)] private static extern void glAttachShader(uint program, uint shader);
    [DllImport(Gles)] private static extern void glLinkProgram(uint program);
    [DllImport(Gles)] private static extern void glGetProgramiv(uint program, uint attribute, out int value);
    [DllImport(Gles)] private static extern void glDeleteProgram(uint program);
    [DllImport(Gles)] private static extern void glUseProgram(uint program);
    [DllImport(Gles)] private static extern int glGetAttribLocation(uint program, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Gles)] private static extern int glGetUniformLocation(uint program, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Gles)] private static extern void glUniform1i(int location, int value);
    [DllImport(Gles)] private static extern void glGenBuffers(int count, uint* buffers);
    [DllImport(Gles)] private static extern void glBindBuffer(uint target, uint buffer);
    [DllImport(Gles)] private static extern void glBufferData(uint target, nint size, void* data, uint usage);
    [DllImport(Gles)] private static extern void glEnableVertexAttribArray(uint index);
    [DllImport(Gles)] private static extern void glVertexAttribPointer(uint index, int size, uint type, byte normalized, int stride, nint offset);
    [DllImport(Gles)] private static extern void glDrawArrays(uint mode, int first, int count);
}
