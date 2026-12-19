using System.Numerics;
using System.Text;
using Silk.NET.Input;
using Silk.NET.Maths;
using Silk.NET.OpenGL;
using Silk.NET.Windowing;

namespace Atomic.CentreStage;

internal static class SplatScene
{
    // Input coordinates follow SHARP: X right, Y down, Z forward.
    internal static unsafe void Run(string path, string? capture)
    {
        var (data, focalRatio, aspect) = ReadPly(path);
        var count = data.Length / 13;
        var windowOptions = WindowOptions.Default with
        {
            WindowClass = Program.DesktopAppId,
            Size = new Vector2D<int>(1280, (int)MathF.Round(1280 / aspect)),
            Title = $"{Program.AppName} • {Path.GetFileName(path)} • WASD move · drag look · R reset",
            API = new GraphicsAPI(ContextAPI.OpenGL, ContextProfile.Core,
                ContextFlags.ForwardCompatible, new APIVersion(3, 3)),
            IsVisible = capture is null,
        };
        using var window = Window.Create(windowOptions);
        GL? gl = null;
        IInputContext? input = null;
        uint program = 0, vertices = 0, indices = 0, vao = 0;
        var eye = Vector3.Zero;
        float yaw = 0, pitch = 0;
        var lastMouse = Vector2.Zero;
        var drag = false;
        var order = new uint[count];
        var buckets = new int[count];
        var ends = new int[4096];
        var sortedForward = Vector3.Zero;

        window.Load += () =>
        {
            gl = window.CreateOpenGL();
            program = BuildProgram(gl);
            vao = gl.GenVertexArray();
            vertices = gl.GenBuffer();
            indices = gl.GenBuffer();
            gl.BindVertexArray(vao);
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, vertices);
            fixed (float* buffer = data)
                gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)data.Length * sizeof(float), buffer, BufferUsageARB.StaticDraw);
            int offset = 0;
            uint location = 0;
            foreach (var size in new[] { 3, 4, 3, 3 })
            {
                gl.EnableVertexAttribArray(location);
                gl.VertexAttribPointer(location++, size, VertexAttribPointerType.Float, false, 13 * sizeof(float), (void*)(offset * sizeof(float)));
                offset += size;
            }

            gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, indices);
            gl.Enable(EnableCap.Blend);
            gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            gl.ClearColor(0.025f, 0.025f, 0.03f, 1);
            if (capture is not null)
                return;

            input = window.CreateInput();
            foreach (var mouse in input.Mice)
            {
                mouse.MouseDown += (m, button) =>
                {
                    if (button == MouseButton.Left)
                    {
                        drag = true;
                        lastMouse = m.Position;
                    }
                };
                mouse.MouseUp += (_, button) => { if (button == MouseButton.Left) drag = false; };
                mouse.MouseMove += (m, position) =>
                {
                    if (!drag || !m.IsButtonPressed(MouseButton.Left))
                        return;
                    var delta = position - lastMouse;
                    lastMouse = position;
                    yaw += delta.X * 0.003f;
                    pitch = Math.Clamp(pitch + delta.Y * 0.003f, -1.55f, 1.55f);
                };
            }
            foreach (var keyboard in input.Keyboards)
                keyboard.KeyDown += (_, key, _) =>
                {
                    if (key == Key.R) { eye = Vector3.Zero; yaw = pitch = 0; }
                    if (key == Key.Escape) window.Close();
                };
        };

        window.Render += elapsed =>
        {
            if (gl is null)
                return;
            var forward = new Vector3(MathF.Sin(yaw) * MathF.Cos(pitch), MathF.Sin(pitch), MathF.Cos(yaw) * MathF.Cos(pitch));
            var right = new Vector3(MathF.Cos(yaw), 0, -MathF.Sin(yaw));
            var down = Vector3.Cross(forward, right);
            if (input?.Keyboards.FirstOrDefault() is { } keys)
            {
                int Axis(Key positive, Key negative) => (keys.IsKeyPressed(positive) ? 1 : 0) - (keys.IsKeyPressed(negative) ? 1 : 0);
                var motion = forward * Axis(Key.W, Key.S) + right * Axis(Key.D, Key.A) + Vector3.UnitY * Axis(Key.Q, Key.E);
                if (motion.LengthSquared() > 0)
                    eye += Vector3.Normalize(motion) * (keys.IsKeyPressed(Key.ShiftLeft) ? 1.0f : 0.35f) * (float)Math.Min(elapsed, 0.05);
            }
            if (forward != sortedForward)
            {
                SortBackToFront(data, forward, order, buckets, ends);
                fixed (uint* buffer = order)
                    gl.BufferData(BufferTargetARB.ElementArrayBuffer, (nuint)count * sizeof(uint), buffer, BufferUsageARB.DynamicDraw);
                sortedForward = forward;
            }
            var size = window.FramebufferSize;
            if (size.X <= 0 || size.Y <= 0)
                return;
            gl.Viewport(0, 0, (uint)size.X, (uint)size.Y);
            gl.Clear(ClearBufferMask.ColorBufferBit);
            gl.UseProgram(program);
            void Set(string name, Vector3 value) => gl.Uniform3(gl.GetUniformLocation(program, name), value.X, value.Y, value.Z);
            Set("eye", eye);
            Set("right", right);
            Set("down", down);
            Set("forward", forward);
            gl.Uniform2(gl.GetUniformLocation(program, "viewport"), (float)size.X, (float)size.Y);
            gl.Uniform1(gl.GetUniformLocation(program, "focal"), Math.Min(size.X, size.Y * aspect) * focalRatio);
            gl.DrawElements(PrimitiveType.Points, (uint)count, DrawElementsType.UnsignedInt, null);
            if (capture is not null)
            {
                Screenshot.SavePng(gl, capture, size.X, size.Y);
                window.Close();
            }
        };

        window.Closing += () =>
        {
            input?.Dispose();
            if (gl is null)
                return;
            gl.DeleteBuffer(indices);
            gl.DeleteBuffer(vertices);
            gl.DeleteVertexArray(vao);
            gl.DeleteProgram(program);
            gl.Dispose();
        };
        Console.WriteLine($"Loaded {count:N0} Gaussians from {path}");
        window.Run();
    }

    private static void SortBackToFront(float[] data, Vector3 direction, uint[] order, int[] buckets, int[] ends)
    {
        float Depth(int i) => direction.X * data[i * 13] + direction.Y * data[i * 13 + 1] + direction.Z * data[i * 13 + 2];
        float min = float.PositiveInfinity, max = float.NegativeInfinity;
        for (int i = 0; i < order.Length; i++)
        {
            var depth = Depth(i);
            min = Math.Min(min, depth);
            max = Math.Max(max, depth);
        }
        Array.Clear(ends);
        var scale = (ends.Length - 1) / Math.Max(max - min, 0.001f);
        for (int i = 0; i < order.Length; i++)
        {
            int bucket = Math.Clamp((int)((max - Depth(i)) * scale), 0, ends.Length - 1);
            buckets[i] = bucket;
            ends[bucket]++;
        }
        for (int i = 1; i < ends.Length; i++)
            ends[i] += ends[i - 1];
        for (int i = order.Length - 1; i >= 0; i--)
            order[--ends[buckets[i]]] = (uint)i;
    }

    private static (float[] Data, float FocalRatio, float Aspect) ReadPly(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        string Line()
        {
            var line = new StringBuilder();
            for (int n = 0; n < 4096; n++)
            {
                byte next = reader.ReadByte();
                if (next == '\n')
                    return line.ToString().Trim();
                line.Append((char)next);
            }
            throw new InvalidDataException("PLY header line is too long.");
        }
        if (Line() != "ply" || Line() != "format binary_little_endian 1.0")
            throw new InvalidDataException("Scene mode requires a binary little-endian Gaussian PLY.");

        var elements = new List<(string Name, int Count, List<(string Type, string Name)> Fields)>();
        for (int n = 0; ; n++)
        {
            if (n == 1024)
                throw new InvalidDataException("PLY header is too long.");
            var line = Line();
            if (line == "end_header")
                break;
            var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words is ["element", var name, var length] && int.TryParse(length, out var count) && count >= 0)
                elements.Add((name, count, []));
            else if (words is ["property", var type, var property] && elements.Count > 0)
                elements[^1].Fields.Add((type, property));
            else if (words is ["property", ..])
                throw new InvalidDataException("Scene mode supports scalar PLY properties only.");
        }
        if (elements.Count == 0 || elements[0].Name != "vertex")
            throw new InvalidDataException("The first PLY element must be vertex.");
        var vertex = elements[0];
        string[] required = ["x", "y", "z", "f_dc_0", "f_dc_1", "f_dc_2", "opacity", "scale_0", "scale_1", "scale_2", "rot_0", "rot_1", "rot_2", "rot_3"];
        var fields = required.Select(name => vertex.Fields.FindIndex(field => field == ("float", name) || field == ("float32", name))).ToArray();
        if (fields.Any(i => i < 0) || vertex.Count is < 1 or > 5_000_000 ||
            vertex.Fields.Any(field => field.Type is not ("float" or "float32")) ||
            (long)vertex.Count * vertex.Fields.Count * 4 > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException("Expected a Gaussian PLY with float positions, SH color, opacity, scale and rotation.");

        var row = new float[vertex.Fields.Count];
        var data = new float[vertex.Count * 13];
        int written = 0;
        for (int i = 0; i < vertex.Count; i++)
        {
            for (int j = 0; j < row.Length; j++)
                row[j] = reader.ReadSingle();
            var color = new Vector3(row[fields[3]], row[fields[4]], row[fields[5]]);
            var opacity = 1f / (1f + MathF.Exp(-row[fields[6]]));
            if (!(opacity >= 0.004f) || !float.IsFinite(row[fields[0]]) || !float.IsFinite(row[fields[1]]) ||
                !float.IsFinite(row[fields[2]]) || !float.IsFinite(color.LengthSquared()))
                continue;
            var q = new Quaternion(row[fields[11]], row[fields[12]], row[fields[13]], row[fields[10]]);
            if (!(q.LengthSquared() > 0) || !float.IsFinite(q.LengthSquared()))
                continue;
            var m = Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(q));
            var scale = new Vector3(MathF.Exp(row[fields[7]]), MathF.Exp(row[fields[8]]), MathF.Exp(row[fields[9]]));
            if (!float.IsFinite(scale.LengthSquared()))
                continue;
            var x = new Vector3(m.M11, m.M12, m.M13) * scale.X;
            var y = new Vector3(m.M21, m.M22, m.M23) * scale.Y;
            var z = new Vector3(m.M31, m.M32, m.M33) * scale.Z;
            Vector3 CovarianceColumn(float a, float b, float c) => x * a + y * b + z * c;
            var col0 = CovarianceColumn(x.X, y.X, z.X);
            var col1 = CovarianceColumn(x.Y, y.Y, z.Y);
            var col2 = CovarianceColumn(x.Z, y.Z, z.Z);
            foreach (float v in (ReadOnlySpan<float>)[row[fields[0]], row[fields[1]], row[fields[2]],
                0.5f + 0.2820948f * color.X, 0.5f + 0.2820948f * color.Y, 0.5f + 0.2820948f * color.Z, opacity,
                col0.X, col0.Y, col0.Z, col1.Y, col1.Z, col2.Z])
                data[written++] = v;
        }
        if (written == 0)
            throw new InvalidDataException("The PLY has no visible Gaussians.");
        Array.Resize(ref data, written);
        float focal = 0;
        uint width = 0, height = 0;
        foreach (var element in elements.Skip(1))
        {
            if (element.Name == "intrinsic" && element.Count == 9 && element.Fields.Count == 1 && element.Fields[0].Type == "float")
            {
                focal = reader.ReadSingle();
                reader.BaseStream.Seek(32, SeekOrigin.Current);
            }
            else if (element.Name == "image_size" && element.Count == 2 && element.Fields.Count == 1 && element.Fields[0].Type == "uint")
            {
                width = reader.ReadUInt32();
                height = reader.ReadUInt32();
                break;
            }
            else
            {
                int stride = element.Fields.Sum(field => field.Type switch
                {
                    "uchar" or "char" or "int8" or "uint8" => 1,
                    "ushort" or "short" or "int16" or "uint16" => 2,
                    "float" or "float32" or "int" or "uint" or "int32" or "uint32" => 4,
                    "double" or "float64" => 8,
                    _ => throw new InvalidDataException($"Unknown PLY scalar type '{field.Type}'."),
                });
                reader.BaseStream.Seek((long)stride * element.Count, SeekOrigin.Current);
            }
        }
        float aspect = width > 0 && height > 0 ? (float)width / height : 16f / 9f;
        return (data, width > 0 && float.IsFinite(focal) && focal > 0 ? focal / width : 0.85f, Math.Clamp(aspect, 0.5f, 4f));
    }

    private static uint BuildProgram(GL gl)
    {
        var program = gl.CreateProgram();
        foreach (var (type, source) in new[] { (ShaderType.VertexShader, Vertex), (ShaderType.GeometryShader, Geometry), (ShaderType.FragmentShader, Fragment) })
        {
            var shader = gl.CreateShader(type);
            gl.ShaderSource(shader, source);
            gl.CompileShader(shader);
            gl.GetShader(shader, ShaderParameterName.CompileStatus, out var status);
            if (status == 0)
                throw new InvalidOperationException(gl.GetShaderInfoLog(shader));
            gl.AttachShader(program, shader);
            gl.DeleteShader(shader);
        }
        gl.LinkProgram(program);
        gl.GetProgram(program, ProgramPropertyARB.LinkStatus, out var linked);
        if (linked == 0)
            throw new InvalidOperationException(gl.GetProgramInfoLog(program));
        return program;
    }

    private const string Vertex = """
        #version 330 core
        layout(location=0) in vec3 position;
        layout(location=1) in vec4 color;
        layout(location=2) in vec3 cov0;
        layout(location=3) in vec3 cov1;
        out vec4 rgba;
        out mat2 ellipse;
        uniform vec3 eye, right, down, forward;
        uniform vec2 viewport;
        uniform float focal;
        void main() {
            vec3 p = position - eye;
            float z = dot(p, forward);
            rgba = vec4(clamp(color.rgb, 0.0, 1.0), z > .01 ? color.a : 0.0);
            z = max(z, .01);
            vec2 center = vec2(dot(p,right), dot(p,down)) / z;
            gl_Position = vec4(center * focal * vec2(2,-2) / viewport, 0, 1);
            mat3 cov = mat3(cov0, vec3(cov0.y, cov1.xy), vec3(cov0.z, cov1.yz));
            vec3 dx = (right - center.x * forward) * focal / z;
            vec3 dy = (down - center.y * forward) * focal / z;
            float a = sqrt(max(.3, dot(dx, cov * dx) + .3));
            float b = dot(dy, cov * dx) / a;
            float c = sqrt(max(.3, dot(dy, cov * dy) + .3 - b*b));
            ellipse = mat2(vec2(a,b), vec2(0,c));
        }
        """;

    private const string Geometry = """
        #version 330 core
        layout(points) in;
        layout(triangle_strip, max_vertices=4) out;
        in vec4 rgba[];
        in mat2 ellipse[];
        flat out vec4 color;
        out vec2 uv;
        uniform vec2 viewport;
        void main() {
            if (rgba[0].a <= 0.0) return;
            for (int i = 0; i < 4; i++) {
                uv = vec2((i & 1) == 0 ? -3.0 : 3.0, (i & 2) == 0 ? -3.0 : 3.0);
                vec2 delta = ellipse[0] * uv * vec2(2,-2) / viewport;
                gl_Position = gl_in[0].gl_Position + vec4(delta,0,0);
                color = rgba[0];
                EmitVertex();
            }
            EndPrimitive();
        }
        """;

    private const string Fragment = """
        #version 330 core
        flat in vec4 color;
        in vec2 uv;
        out vec4 pixel;
        void main() {
            float r = dot(uv, uv);
            if (r > 9.0) discard;
            pixel = vec4(color.rgb, min(.99, color.a * exp(-.5*r)));
        }
        """;
}
