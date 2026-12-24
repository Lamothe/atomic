using System.Text.Json;

namespace Atomic3dViewer.Core.Tests;

public class ExternalImageTests
{
    [Fact]
    public void Load_PathResolvesEncodedExternalImagesAndBuffersRelativeToModel()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"atomic-3d-viewer-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(dir, "textures"));
        try
        {
            var imageBytes = new byte[] { 1, 2, 3, 4 };
            File.WriteAllBytes(Path.Combine(dir, "textures", "café image.png"), imageBytes);
            File.WriteAllBytes(Path.Combine(dir, "mesh.bin"), new byte[] { 5, 6, 7, 8 });
            var manifest = new
            {
                asset = new { version = "2.0" },
                buffers = new[] { new { uri = "mesh.bin", byteLength = 4 } },
                images = new[] { new { uri = "textures/caf%C3%A9%20image.png", mimeType = "image/png" } },
                samplers = new[] { new { wrapS = 33071 } },
                textures = new[] { new { source = 0, sampler = 0 } },
            };
            var modelPath = Path.Combine(dir, "model.gltf");
            File.WriteAllBytes(modelPath, JsonSerializer.SerializeToUtf8Bytes(manifest));

            var model = GltfModel.Load(modelPath);

            var texture = Assert.Single(model.Textures);
            Assert.Equal(imageBytes, texture.Data);
            Assert.Equal("image/png", texture.MimeType);
            Assert.Equal(33071, texture.WrapS);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_ExternalImageInGlbUsesSuppliedBaseDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"atomic-3d-viewer-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var data = new byte[] { 4, 3, 2, 1 };
            File.WriteAllBytes(Path.Combine(dir, "image.jpg"), data);
            var manifest = new
            {
                asset = new { version = "2.0" },
                images = new[] { new { uri = "image.jpg" } },
                textures = new[] { new { source = 0 } },
            };

            var model = GltfModel.Load(GlbBuilder.Build(manifest), dir);

            Assert.Equal(data, Assert.Single(model.Textures).Data);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_SharedExternalImageRetainsDistinctSamplersWithoutDuplicatingData()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"atomic-3d-viewer-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "image.png"), new byte[] { 1, 2, 3 });
            var manifest = new
            {
                asset = new { version = "2.0" },
                images = new[] { new { uri = "image.png" } },
                samplers = new[] { new { wrapS = 33071 }, new { wrapS = 10497 } },
                textures = new[] { new { source = 0, sampler = 0 }, new { source = 0, sampler = 1 } },
            };

            var model = GltfModel.Load(JsonSerializer.SerializeToUtf8Bytes(manifest), dir);

            Assert.Same(model.Textures[0].Data, model.Textures[1].Data);
            Assert.Equal(33071, model.Textures[0].WrapS);
            Assert.Equal(10497, model.Textures[1].WrapS);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_ExternalImageWithoutBaseDirectoryReportsProblem()
    {
        var manifest = new
        {
            asset = new { version = "2.0" },
            images = new[] { new { uri = "image.png" } },
            textures = new[] { new { source = 0 } },
        };

        var error = Assert.Throws<InvalidDataException>(() => GltfModel.Load(JsonSerializer.SerializeToUtf8Bytes(manifest)));
        Assert.Contains("Image #0", error.Message);
        Assert.Contains("no base directory", error.Message);
    }

    [Fact]
    public void Load_DataUriImageStillWorksWithoutBaseDirectory()
    {
        var manifest = new
        {
            asset = new { version = "2.0" },
            images = new[] { new { uri = "data:image/png;base64,AQIDBA==" } },
            textures = new[] { new { source = 0 } },
        };

        var texture = Assert.Single(GltfModel.Load(JsonSerializer.SerializeToUtf8Bytes(manifest)).Textures);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, texture.Data);
        Assert.Equal("image/png", texture.MimeType);
    }
}
