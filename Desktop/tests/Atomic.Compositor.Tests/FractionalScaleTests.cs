using System.Runtime.InteropServices;
using Atomic.Desktop.Input;
using Atomic.Desktop.Protocol;
using Atomic.Desktop.Server;

namespace Atomic.Desktop.Compositor.Tests;

public sealed class FractionalScaleTests
{
    [Theory]
    [InlineData(125, 1536, 864)]
    [InlineData(150, 1280, 720)]
    public void LogicalSizeAndPointerMotionUseTheRequestedScale(int percentage, int logicalWidth, int logicalHeight)
    {
        var scale = new OutputScale(percentage);
        Assert.Equal((logicalWidth, logicalHeight), scale.LogicalSize(1920, 1080));
        Assert.Equal(2, scale.RasterScale);
        var scene = new Scene { Scale = scale.RasterScale, PresentationScalePercent = percentage, OutputSize = (logicalWidth, logicalHeight) };
        var seat = new SeatState();
        scene.Seat = seat;
        var input = new InputRouter(scene, seat, () => { });
        input.PlaceCursor(10, 10);
        for (var i = 0; i < percentage; i++)
        {
            input.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeX, 1));
        }
        Assert.Equal((110, 10), input.Cursor);
        input.MoveTouchscreenPointer(1, 1, 0);
        Assert.Equal((logicalWidth - 1, logicalHeight - 1), input.Cursor);
    }

    [Theory]
    [InlineData(125)]
    [InlineData(150)]
    public void FractionalDamageRepaintsOnlyTheAffectedPixelsAndMatchesAFullFrame(int percentage)
    {
        const int width = 101, height = 79;
        var (logicalWidth, logicalHeight) = new OutputScale(percentage).LogicalSize(width, height);
        var sampler = new FractionalScanout(width, height, logicalWidth * 2, logicalHeight * 2);
        var (rw, rh) = (sampler.RasterWidth, sampler.RasterHeight);
        var source = Enumerable.Range(0, rw * rh).Select(i => 0xFF000000u | (uint)(i * 137 & 0xFFFFFF)).ToArray();
        var partial = new uint[width * height];
        var full = DamageRect.For(width, height);
        sampler.Sample(MemoryMarshal.AsBytes(source.AsSpan()), MemoryMarshal.AsBytes(partial.AsSpan()), full);
        Assert.Equal(full, sampler.PhysicalRegion(DamageRect.For(rw, rh)));
        Assert.Equal(DamageRect.For(rw, rh), sampler.RasterRegion(full));

        // Exercise a non-aligned patch as well as the last column and row of an odd-sized mode.
        foreach (var patch in new[] { new DamageRect(9, 11, 7, 5), new DamageRect(rw - 4, rh - 2, 4, 2) })
        {
            for (var y = patch.Y; y < patch.Y + patch.H; y++)
            {
                source.AsSpan(y * rw + patch.X, patch.W).Fill(0xFFEFBF7Fu);
            }
            var expected = new uint[partial.Length];
            var bytes = MemoryMarshal.AsBytes(source.AsSpan());
            sampler.Sample(bytes, MemoryMarshal.AsBytes(expected.AsSpan()), full);
            var affected = sampler.PhysicalRegion(patch);
            Assert.True(affected.Area < full.Area / 4);
            // Only the raster portion necessary for this repaint is valid.
            var required = sampler.RasterRegion(affected);
            var scratch = new uint[source.Length];
            for (var y = required.Y; y < required.Y + required.H; y++)
            {
                var index = y * rw + required.X;
                source.AsSpan(index, required.W).CopyTo(scratch.AsSpan(index, required.W));
            }
            sampler.Sample(MemoryMarshal.AsBytes(scratch.AsSpan()), MemoryMarshal.AsBytes(partial.AsSpan()), affected);
            Assert.Equal(expected, partial);
        }
    }

    [Fact]
    public void ScaleChangeReflowsExistingWindowsAndPreservesPointerAndDashboard()
    {
        var shell = new Shell();
        var scene = new Scene { Shell = shell, OutputSize = (1920, 1080) };
        var seat = new SeatState();
        var factory = new CompositorHandlerFactory(scene, seat);
        using var server = new DisplayServer(Path.Combine(Path.GetTempPath(), $"atomic-live-scale-{Guid.NewGuid():N}"), factory.Globals, factory);
        server.Start();
        using var client = new TestClient(server.SocketPath);
        CompositorSessionTests.Handshake(client);
        var (_, file) = CompositorSessionTests.SetupShm(client);
        try
        {
            client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(7), WireArgument.String("xdg_wm_base"), WireArgument.UInt32(6), WireArgument.NewId(10));
            client.RegisterObject(10, "xdg_wm_base");
            client.SendRequest(4, "wl_compositor", "create_surface", WireArgument.NewId(8));
            client.RegisterObject(8, "wl_surface");
            client.SendRequest(10, "xdg_wm_base", "get_xdg_surface", WireArgument.NewId(11), WireArgument.Object(8));
            client.RegisterObject(11, "xdg_surface");
            client.SendRequest(11, "xdg_surface", "get_toplevel", WireArgument.NewId(12));
            client.RegisterObject(12, "xdg_toplevel");
            client.SendRequest(8, "wl_surface", "commit");
            var initial = client.ReadUntil(11, "configure");
            client.SendRequest(11, "xdg_surface", "ack_configure", WireArgument.UInt32(initial.Arguments[0].AsUInt32()));
            client.SendRequest(8, "wl_surface", "attach", WireArgument.Object(7), WireArgument.Int32(0), WireArgument.Int32(0));
            client.SendRequest(8, "wl_surface", "commit");
            var window = CompositorSessionTests.WaitFor(() => scene.Surfaces.SingleOrDefault(), surface => surface?.IsMapped == true)!;
            var input = new InputRouter(scene, seat, () => { }, shell);
            input.PlaceCursor(960, 540);
            shell.Dashboard.Open();
            var notified = false;
            input.SetOutputScale(new OutputScale(150), (1280, 720), () => notified = true);

            Assert.True(notified);
            Assert.Equal(150, scene.OutputScalePercent);
            Assert.Equal((1280, 720), scene.OutputSize);
            Assert.Equal((640, 360), input.Cursor);
            Assert.Equal(input.Cursor, scene.Cursor);
            Assert.Equal((uint)8, window.Id);
            Assert.Same(window, Assert.Single(scene.Surfaces));
            Assert.True(window.IsMapped);
            Assert.Equal(1280, window.Visible.W);
            Assert.True(shell.Dashboard.IsOpen);
            Assert.Equal(DashboardPage.Display, shell.Dashboard.Page);
            Assert.Equal(2, client.ReadUntil(8, "preferred_buffer_scale").Arguments[0].AsInt32());
            Assert.Equal(1280, client.ReadUntil(12, "configure").Arguments[0].AsInt32());
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public void OutputReportsLogicalGeometryAndTheModeForItsClient(uint version, bool xwayland)
    {
        var output = new OutputState(new OutputInfo(1920, 1080, 344, 222, 60000, 1, "eDP", "1920x1080", "eDP-1"));
        var factory = new CompositorHandlerFactory(new Scene(), new SeatState(), includeXwaylandProtocols: xwayland, outputState: output);
        using var server = new DisplayServer(Path.Combine(Path.GetTempPath(), $"atomic-scale-{Guid.NewGuid():N}"), factory.Globals, factory);
        server.Start();
        using var client = new TestClient(server.SocketPath);
        CompositorSessionTests.Handshake(client);
        Bind(5, "wl_output", 4, 50);
        var mode = client.ReadUntil(50, "mode");
        Assert.Equal(1920, mode.Arguments[1].AsInt32());
        Assert.Equal(1080, mode.Arguments[2].AsInt32());
        Assert.Equal(1, client.ReadUntil(50, "scale").Arguments[0].AsInt32());
        client.ReadUntil(50, "done");

        Bind(16, XdgOutputManager.Interface, version, 51);
        client.SendRequest(51, XdgOutputManager.Interface, "get_xdg_output", WireArgument.NewId(52), WireArgument.Object(50));
        client.RegisterObject(52, "zxdg_output_v1");
        var logical = client.ReadUntil(52, "logical_size");
        Assert.Equal(1920, logical.Arguments[0].AsInt32());
        Assert.Equal(1080, logical.Arguments[1].AsInt32());
        Assert.Equal("eDP-1", client.ReadUntil(52, "name").Arguments[0].AsString());
        client.ReadUntil(version == 3 ? 50u : 52u, "done");

        CheckScale(new OutputScale(125), 1536, 864, rasterChanged: true);
        CheckScale(new OutputScale(150), 1280, 720, rasterChanged: false);
        CheckScale(new OutputScale(100), 1920, 1080, rasterChanged: true);
        CheckScale(new OutputScale(125), 1536, 864, rasterChanged: true);

        // Newly bound clients get the same mode as clients already connected.
        Bind(5, "wl_output", 4, 53);
        var lateMode = client.ReadUntil(53, "mode");
        Assert.Equal(xwayland ? 3072 : 1920, lateMode.Arguments[1].AsInt32());
        Assert.Equal(xwayland ? 1728 : 1080, lateMode.Arguments[2].AsInt32());

        void CheckScale(OutputScale scale, int width, int height, bool rasterChanged)
        {
            output.SetScale(scale, (width, height));
            var changed = client.ReadEvent();
            Assert.Equal((52u, "logical_size"), (changed.ObjectId, client.EventName(changed)));
            Assert.Equal(width, changed.Arguments[0].AsInt32());
            Assert.Equal(height, changed.Arguments[1].AsInt32());
            if (version < 3) client.ReadUntil(52, "done");
            if (xwayland)
            {
                var updatedMode = client.ReadEvent();
                Assert.Equal((50u, "mode"), (updatedMode.ObjectId, client.EventName(updatedMode)));
                Assert.Equal(width * scale.RasterScale, updatedMode.Arguments[1].AsInt32());
                Assert.Equal(height * scale.RasterScale, updatedMode.Arguments[2].AsInt32());
            }
            if (rasterChanged) Assert.Equal(scale.RasterScale, client.ReadUntil(50, "scale").Arguments[0].AsInt32());
            var done = client.ReadEvent();
            Assert.Equal((50u, "done"), (done.ObjectId, client.EventName(done)));
        }

        void Bind(uint global, string name, uint requestedVersion, uint id)
        {
            client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(global), WireArgument.String(name),
                WireArgument.UInt32(requestedVersion), WireArgument.NewId(id));
            client.RegisterObject(id, name);
        }
    }
}
