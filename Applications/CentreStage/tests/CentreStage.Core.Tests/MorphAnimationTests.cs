using System.Numerics;

namespace Atomic.CentreStage.Core.Tests;

public class MorphAnimationTests
{
    [Theory]
    [InlineData(4)]
    [InlineData(42)]
    public void WeightClipDeformsOneMeshInstanceAndResetRestoresItsDefaults(int targetCount)
    {
        float[] vertex = [0.5f, 0, 0];
        float[] normal = [0, 1, 0];
        float[] tangent = [1, 0, 0, -1];
        float[] delta = [1, 0, 0];
        float[] times = [0, 2];
        var values = new float[2 * targetCount];
        values[targetCount] = 1f;
        var defaults = new float[targetCount];
        defaults[0] = 0.25f;
        var overrides = new float[targetCount];
        overrides[0] = 0.75f;
        var data = vertex.Concat(normal).Concat(tangent).Concat(delta).Concat(times).Concat(values).ToArray();
        var binary = new byte[data.Length * sizeof(float)];
        Buffer.BlockCopy(data, 0, binary, 0, binary.Length);
        var manifest = new
        {
            asset = new { version = "2.0" },
            buffers = new[] { new { byteLength = binary.Length } },
            bufferViews = new[] { new { buffer = 0, byteLength = binary.Length } },
            accessors = new[]
            {
                new { bufferView = 0, byteOffset = 0, componentType = 5126, count = 1, type = "VEC3" },
                new { bufferView = 0, byteOffset = 12, componentType = 5126, count = 1, type = "VEC3" },
                new { bufferView = 0, byteOffset = 24, componentType = 5126, count = 1, type = "VEC4" },
                new { bufferView = 0, byteOffset = 40, componentType = 5126, count = 1, type = "VEC3" },
                new { bufferView = 0, byteOffset = 52, componentType = 5126, count = 2, type = "SCALAR" },
                new { bufferView = 0, byteOffset = 60, componentType = 5126, count = values.Length, type = "SCALAR" },
            },
            meshes = new[]
            {
                new
                {
                    weights = defaults,
                    primitives = new[]
                    {
                        new
                        {
                            attributes = new { POSITION = 0, NORMAL = 1, TANGENT = 2 },
                            targets = Enumerable.Repeat(new { POSITION = 3, NORMAL = 3, TANGENT = 3 }, targetCount),
                        },
                    },
                },
            },
            nodes = new object[] { new { mesh = 0 }, new { mesh = 0, weights = overrides } },
            animations = new[]
            {
                new
                {
                    samplers = new[] { new { input = 4, output = 5 } },
                    channels = new[] { new { sampler = 0, target = new { node = 1, path = "weights" } } },
                },
            },
        };

        var model = GltfModel.Load(GlbBuilder.Build(manifest, binary));
        var pose = new ScenePose(model);
        var source = Assert.Single(Assert.Single(model.Meshes).Primitives);
        var morph = new MorphGeometry(source);
        Assert.Equal(0.25f, pose.MorphWeights(0)[0]);
        Assert.True(morph.Apply(pose.MorphWeights(1)));
        Assert.Equal(new Vector3(1.25f, 0, 0), morph.Positions[0]);

        pose.Apply(Assert.Single(model.Animations), 1f);
        Assert.True(morph.Apply(pose.MorphWeights(1)));
        Assert.Equal(new Vector3(1, 0, 0), morph.Positions[0]);
        Assert.Equal(new Vector3(0.5f, 1, 0), morph.Normals![0]);
        Assert.Equal(new Vector4(1.5f, 0, 0, -1), morph.Tangents![0]);
        Assert.Equal(new Vector3(0.5f, 0, 0), source.Positions[0]);
        Assert.Equal(0.25f, pose.MorphWeights(0)[0]);
        Assert.False(morph.Apply(pose.MorphWeights(1)));

        pose.Reset();
        Assert.True(morph.Apply(pose.MorphWeights(1)));
        Assert.Equal(new Vector3(1.25f, 0, 0), morph.Positions[0]);
    }
}
