using System.Globalization;
using System.Numerics;
using System.Text;
using Atomic.CentreStage.Core.Schema;

namespace Atomic.CentreStage.Core;

public static class PlyModel
{
    private sealed record Field(string Name, string Type, string? CountType = null);
    private sealed record Element(string Name, int Count, List<Field> Fields);
    private sealed record Header(string Format, List<Element> Elements)
    {
        public Element? Vertices => Elements.Find(element => element.Name == "vertex");
        public Element? Faces => Elements.Find(element => element.Name == "face");
    }

    public static bool IsPly(string path) =>
        Path.GetExtension(path).Equals(".ply", StringComparison.OrdinalIgnoreCase);

    public static bool IsGaussian(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        var header = ReadHeader(reader);
        var fields = header.Vertices?.Fields;
        return fields is not null && header.Faces is not { Count: > 0 }
            && new[] { "x", "y", "z", "f_dc_0", "f_dc_1", "f_dc_2", "opacity",
                       "scale_0", "scale_1", "scale_2", "rot_0", "rot_1", "rot_2", "rot_3" }
                .All(name => fields.Exists(field => field.Name == name));
    }

    internal static GltfModel LoadMesh(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        var header = ReadHeader(reader);
        if (header.Vertices is not { Count: > 0 } vertices || header.Faces is not { Count: > 0 } faces)
            throw new InvalidDataException("PLY needs either Gaussian splat attributes or indexed triangle faces.");

        using var ascii = header.Format == "ascii" ? new StreamReader(reader.BaseStream, leaveOpen: true) : null;
        var positions = new List<Vector3>();
        var indices = new List<uint>();
        var colors = new List<Vector3>();
        var normals = new List<Vector3>();
        var minimum = new Vector3(float.PositiveInfinity);
        var maximum = new Vector3(float.NegativeInfinity);
        int Find(string name) => vertices.Fields.FindIndex(f => f.Name == name && f.CountType is null);
        int x = Find("x"), y = Find("y"), z = Find("z");
        int r = Find("red"), g = Find("green"), b = Find("blue");
        int nx = Find("nx"), ny = Find("ny"), nz = Find("nz");
        if (x < 0 || y < 0 || z < 0)
            throw new InvalidDataException("PLY vertices need x, y and z coordinates.");

        var vertexValues = new double[vertices.Fields.Count];
        foreach (var element in header.Elements)
        {
            for (int i = 0; i < element.Count; i++)
            {
                string[]? tokens = ascii is null ? null : (ascii.ReadLine() ?? throw new EndOfStreamException())
                    .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                int token = 0;
                double Read(string type) => tokens is null ? ReadBinary(reader, type) :
                    token < tokens.Length && double.TryParse(tokens[token++], NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                        ? value : throw new InvalidDataException("Invalid ASCII PLY value.");
                for (int j = 0; j < element.Fields.Count; j++)
                {
                    var field = element.Fields[j];
                    if (field.CountType is null)
                    {
                        double value = Read(field.Type);
                        if (element == vertices)
                            vertexValues[j] = value;
                        continue;
                    }
                    if (element == vertices)
                        throw new InvalidDataException("PLY mesh vertex properties must be scalar.");
                    double size = Read(field.CountType);
                    if (size != Math.Truncate(size) || size is < 0 or > 1_000_000 || !double.IsFinite(size))
                        throw new InvalidDataException("Invalid PLY list length.");
                    bool triangle = element == faces && field.Name is ("vertex_indices" or "vertex_index");
                    if (triangle && size != 3)
                        throw new InvalidDataException("PLY mesh faces must be triangulated.");
                    for (int k = 0; k < size; k++)
                    {
                        double index = Read(field.Type);
                        if (!triangle)
                            continue;
                        if (!double.IsFinite(index) || index != Math.Truncate(index) || index < 0 || index >= vertices.Count)
                            throw new InvalidDataException("PLY face refers to an invalid vertex index.");
                        indices.Add((uint)index);
                    }
                }
                if (element != vertices)
                    continue;
                Vector3 Values(int a, int b, int c) => new((float)vertexValues[a], (float)vertexValues[b], (float)vertexValues[c]);
                var position = Values(x, y, z);
                if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
                    throw new InvalidDataException("PLY vertex position is not finite.");
                positions.Add(position);
                minimum = Vector3.Min(minimum, position);
                maximum = Vector3.Max(maximum, position);
                if (r >= 0 && g >= 0 && b >= 0)
                    colors.Add(Vector3.Clamp(Values(r, g, b) / 255f, Vector3.Zero, Vector3.One));
                if (nx >= 0 && ny >= 0 && nz >= 0)
                    normals.Add(Values(nx, ny, nz));
            }
        }

        if (indices.Count == 0 || indices.Count / 3 != faces.Count)
            throw new InvalidDataException("PLY faces need a vertex_indices list.");
        if (normals.Count == 0)
        {
            var accumulated = new Vector3[positions.Count];
            for (int i = 0; i < indices.Count; i += 3)
            {
                int first = (int)indices[i], second = (int)indices[i + 1], third = (int)indices[i + 2];
                var normal = Vector3.Cross(positions[second] - positions[first], positions[third] - positions[first]);
                accumulated[first] += normal;
                accumulated[second] += normal;
                accumulated[third] += normal;
            }
            foreach (var normal in accumulated)
                normals.Add(float.IsFinite(normal.LengthSquared()) && normal.LengthSquared() > 0
                    ? Vector3.Normalize(normal) : Vector3.UnitY);
        }
        return BuildModel(positions, indices, colors, normals, minimum, maximum);
    }

    private static Header ReadHeader(BinaryReader reader)
    {
        string Line()
        {
            var bytes = new List<byte>();
            while (bytes.Count < 4096)
            {
                byte value = reader.ReadByte();
                if (value == '\n')
                    return Encoding.ASCII.GetString(bytes.ToArray()).Trim();
                bytes.Add(value);
            }
            throw new InvalidDataException("PLY header line is too long.");
        }

        if (Line() != "ply")
            throw new InvalidDataException("Missing PLY signature.");
        var format = Line();
        if (format is not ("format binary_little_endian 1.0" or "format ascii 1.0"))
            throw new InvalidDataException("Supported PLY encodings are ASCII and binary little-endian 1.0.");
        var elements = new List<Element>();
        for (int i = 0; i < 1024; i++)
        {
            var words = Line().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words is ["end_header"])
                return new Header(format.Split(' ')[1], elements);
            if (words is ["element", var name, var count] && int.TryParse(count, out int size) && size is >= 0 and <= 10_000_000)
                elements.Add(new Element(name, size, []));
            else if (elements.Count > 0 && words is ["property", "list", var countType, var itemType, var listName])
                elements[^1].Fields.Add(new Field(listName, itemType, countType));
            else if (elements.Count > 0 && words is ["property", var type, var field])
                elements[^1].Fields.Add(new Field(field, type));
            else if (words.Length > 0 && words[0] is not ("comment" or "obj_info"))
                throw new InvalidDataException("Invalid PLY header declaration.");
        }

        throw new InvalidDataException("PLY header is too long.");
    }

    private static double ReadBinary(BinaryReader reader, string type) => type switch
    {
        "char" or "int8" => reader.ReadSByte(),
        "uchar" or "uint8" => reader.ReadByte(),
        "short" or "int16" => reader.ReadInt16(),
        "ushort" or "uint16" => reader.ReadUInt16(),
        "int" or "int32" => reader.ReadInt32(),
        "uint" or "uint32" => reader.ReadUInt32(),
        "float" or "float32" => reader.ReadSingle(),
        "double" or "float64" => reader.ReadDouble(),
        _ => throw new InvalidDataException($"Unsupported PLY property type '{type}'."),
    };

    private static GltfModel BuildModel(List<Vector3> positions, List<uint> indices, List<Vector3> colors,
        List<Vector3> normals, Vector3 min, Vector3 max)
    {
        // Adapt the decoded PLY to the same runtime model and renderer used for glTF.
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        var views = new List<GltfBufferView>();
        var accessors = new List<GltfAccessor>();
        int AddAccessor(int component, int count, string type, Action write, float[]? minimum = null, float[]? maximum = null)
        {
            int offset = (int)data.Position;
            write();
            views.Add(new GltfBufferView { Buffer = 0, ByteOffset = offset, ByteLength = (int)data.Position - offset });
            accessors.Add(new GltfAccessor { BufferView = views.Count - 1, ComponentType = component, Count = count, Type = type, Min = minimum, Max = maximum });
            return accessors.Count - 1;
        }
        void WriteVectors(List<Vector3> values)
        {
            foreach (var v in values)
            {
                writer.Write(v.X);
                writer.Write(v.Y);
                writer.Write(v.Z);
            }
        }
        var attributes = new Dictionary<string, int>
        {
            ["POSITION"] = AddAccessor(5126, positions.Count, "VEC3", () => WriteVectors(positions),
                [min.X, min.Y, min.Z], [max.X, max.Y, max.Z]),
        };
        if (colors.Count > 0)
            attributes["COLOR_0"] = AddAccessor(5126, colors.Count, "VEC3", () => WriteVectors(colors));
        if (normals.Count > 0)
            attributes["NORMAL"] = AddAccessor(5126, normals.Count, "VEC3", () => WriteVectors(normals));
        int faces = AddAccessor(5125, indices.Count, "SCALAR", () =>
        {
            foreach (uint index in indices)
                writer.Write(index);
        });
        var root = new GltfRoot
        {
            Asset = new GltfAsset { Version = "2.0", Generator = "Centre Stage PLY importer" },
            Scene = 0,
            Scenes = [new GltfScene { Nodes = [0] }],
            Nodes = [new GltfNode { Mesh = 0 }],
            Meshes = [new GltfMesh { Primitives = [new GltfPrimitive { Attributes = attributes, Indices = faces, Material = 0 }] }],
            Materials = [new GltfMaterial { DoubleSided = true }],
            Buffers = [new GltfBuffer { ByteLength = (int)data.Length }],
            BufferViews = views,
            Accessors = accessors,
        };
        return GltfModel.LoadRoot(root, data.ToArray());
    }
}
