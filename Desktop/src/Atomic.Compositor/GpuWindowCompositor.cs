using Atomic.Desktop.Drm;

namespace Atomic.Desktop.Compositor;

/// <summary>
/// Composites ordinary opaque GPU-backed windows into GBM scanout buffers.
/// The software renderer supplies the background, chrome and other windows.
/// </summary>
internal sealed class GpuWindowCompositor(DrmDevice device, DmaBufReader reader, int width, int height) : IDisposable
{
    private readonly GpuScanoutBuffer[] _buffers = new GpuScanoutBuffer[2];
    private readonly List<GpuWindow> _windows = [];
    private readonly List<DamageRect> _softwareRegions = [];
    private readonly RectList _uncovered = new();
    private byte[]? _pointerScratch;
    private byte[] _cursor = [];

    internal static GpuWindowCompositor? TryCreate(DrmDevice device, DmaBufReader reader, int width, int height)
    {
        var compositor = new GpuWindowCompositor(device, reader, width, height);
        try
        {
            for (var index = 0; index < compositor._buffers.Length; index++)
            {
                compositor._buffers[index] = reader.CreateScanout(device, width, height);
            }

            return compositor;
        }
        catch (Exception error) when (error is InvalidOperationException or DrmException or EntryPointNotFoundException or DllNotFoundException)
        {
            compositor.Dispose();
            Console.Error.WriteLine($"atomic: GPU scanout unavailable: {error.Message}");
            return null;
        }
    }

    internal uint Render(int back, Scene scene, byte[] software, long frame)
    {
        if (!scene.AllowsGpuWindows)
        {
            return 0;
        }

        try
        {
            scene.CollectGpuWindows(width, height, _windows);
            if (_windows.Count == 0)
            {
                return 0;
            }

            _uncovered.Reset(DamageRect.For(width, height));
            foreach (var window in _windows)
            {
                _uncovered.Subtract(window.Clip);
                if (_uncovered.Overflowed)
                {
                    return 0;
                }
            }

            var stride = width * 4;
            _softwareRegions.Clear();
            for (var index = 0; index < _uncovered.Count; index++)
            {
                var region = _uncovered[index];
                scene.RenderRegion(software, width, height, stride, frame, region, includePointer: false);
                _softwareRegions.Add(region);
            }

            _pointerScratch ??= GC.AllocateUninitializedArray<byte>(stride * height);
            var pointer = scene.PaintGpuPointer(_pointerScratch, ref _cursor, width, height);
            if (!scene.AllowsGpuWindows)
            {
                return 0;
            }

            if (!reader.PaintWindows(_buffers[back], width, height, _windows, _softwareRegions, software, pointer, _cursor))
            {
                throw new InvalidOperationException("GPU window rendering failed");
            }

            return _buffers[back].Id;
        }
        finally
        {
            foreach (var window in _windows)
            {
                window.Image.Release();
            }

            _windows.Clear();
        }
    }

    internal byte[] ReadFront(int index) => reader.ReadScanout(_buffers[index], width, height)
        ?? throw new InvalidOperationException("could not capture the GPU framebuffer");

    public void Dispose()
    {
        for (var index = 0; index < _buffers.Length; index++)
        {
            var buffer = _buffers[index];
            if (buffer.Id == 0)
            {
                continue;
            }

            try
            {
                device.RemoveFramebuffer(buffer.Id);
            }
            catch (DrmException)
            {
                // The card or framebuffer may have gone away.
            }

            reader.DestroyScanout(buffer);
            _buffers[index] = default;
        }
    }
}
