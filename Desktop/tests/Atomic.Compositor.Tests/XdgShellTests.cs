using Atomic.Desktop.Input;
using Atomic.Desktop.Protocol;
using Atomic.Desktop.Server;

namespace Atomic.Desktop.Compositor.Tests;

/// <summary>
/// The xdg-shell window state machine: the configure → ack → map dance,
/// mapping rules and their protocol errors, window policy placement, and
/// popup positioning — all over a real socket.
/// </summary>
public class XdgShellTests
{
    private const int Width = CompositorSessionTests.Width;
    private const int Height = CompositorSessionTests.Height;

    // Object ids: surface 8, xdg_surface 11, toplevel 12, popup 13,
    // positioner 14, popup surface 15, popup xdg_surface 16.
    // Ordinary toplevels open maximised to the work area (the full output here).

    [Fact]
    public void Toplevel_FollowsTheConfigureAckMapDance()
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);

        // Initial commit: the role's configure first, then the serial. The
        // configure carries the work-area size and the maximized state.
        harness.Client.SendRequest(8, "wl_surface", "commit");
        var roleConfigure = harness.Client.ReadUntil(12, "configure");
        Assert.Equal(1920, roleConfigure.Arguments[0].AsInt32());
        Assert.Equal(1080, roleConfigure.Arguments[1].AsInt32());
        var states = roleConfigure.Arguments[2].AsArray().ToArray();
        Assert.Equal(BitConverter.GetBytes(1u), states); // maximized; activated follows focus
        var configure = harness.Client.ReadUntil(11, "configure");
        var serial = configure.Arguments[0].AsUInt32();

        // ack + buffer commit = mapped, filling the work area.
        harness.Client.SendRequest(11, "xdg_surface", "ack_configure", WireArgument.UInt32(serial));
        harness.CommitBuffer(8);
        var surface = CompositorSessionTests.WaitFor(() => harness.Scene.Surfaces.FirstOrDefault(), value => value is { IsMapped: true })!;
        Assert.Equal((0, 0), surface.Position);
        Assert.Equal(1920, surface.Width);
        Assert.Equal(1080, surface.Height);
        Assert.Equal(harness.Content, surface.Content);
    }

    [Theory]
    [InlineData(32, 32, 32, 32, true)]
    [InlineData(32, 32, 0, 0, false)]
    [InlineData(0, 0, 32, 32, false)]
    [InlineData(32, 0, 32, 0, false)]
    [InlineData(32, 32, 32, 64, false)]
    public void StandaloneWindow_FloatsOnlyWhenBothDimensionsAreFixed(
        int minWidth, int minHeight, int maxWidth, int maxHeight, bool fixedSize)
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);
        var client = harness.Client;
        client.SendRequest(12, "xdg_toplevel", "set_min_size", WireArgument.Int32(minWidth), WireArgument.Int32(minHeight));
        client.SendRequest(12, "xdg_toplevel", "set_max_size", WireArgument.Int32(maxWidth), WireArgument.Int32(maxHeight));
        client.SendRequest(8, "wl_surface", "commit");

        var configure = client.ReadUntil(12, "configure");
        Assert.Equal(fixedSize ? 0 : 1920, configure.Arguments[0].AsInt32());
        Assert.Equal(fixedSize ? 0 : 1080, configure.Arguments[1].AsInt32());
        Assert.Equal(fixedSize ? [] : BitConverter.GetBytes(1u), configure.Arguments[2].AsArray().ToArray());
        var serial = client.ReadUntil(11, "configure").Arguments[0].AsUInt32();
        client.SendRequest(11, "xdg_surface", "ack_configure", WireArgument.UInt32(serial));
        harness.CommitBuffer(8);
        harness.RoundTrip();

        var surface = Assert.Single(harness.Scene.Surfaces, surface => surface.Id == 8 && surface.IsMapped);
        Assert.Equal(fixedSize ? (944, 524, 32, 32) : (0, 0, 1920, 1080), surface.Visible);
        if (fixedSize)
        {
            Assert.Equal((1d, 1d), surface.XdgRole!.WindowScale);
        }
    }

    [Fact]
    public void MappedWindow_ReappliesPolicyWhenCommittedHintsFixOrReleaseItsSize()
    {
        using var harness = new Harness();
        var client = harness.Client;
        harness.CreateToplevel(8, 11, 12);
        var surface = harness.MapWindow(8, 11, 12);

        client.SendRequest(12, "xdg_toplevel", "set_max_size", WireArgument.Int32(32), WireArgument.Int32(32));
        client.SendRequest(12, "xdg_toplevel", "set_min_size", WireArgument.Int32(32), WireArgument.Int32(32));
        harness.RoundTrip();
        Assert.Equal((0, 0, 1920, 1080), surface.Visible);

        CommitAndAckConfigure(0, 0, []);
        Assert.Equal((944, 524, 32, 32), surface.Visible);

        client.SendRequest(12, "xdg_toplevel", "set_max_size", WireArgument.Int32(0), WireArgument.Int32(0));
        CommitAndAckConfigure(1920, 1080, BitConverter.GetBytes(1u));
        Assert.Equal((0, 0, 1920, 1080), surface.Visible);

        void CommitAndAckConfigure(int width, int height, byte[] states)
        {
            client.SendRequest(8, "wl_surface", "commit");
            var configure = client.ReadUntil(12, "configure");
            Assert.Equal(width, configure.Arguments[0].AsInt32());
            Assert.Equal(height, configure.Arguments[1].AsInt32());
            Assert.Equal(states, configure.Arguments[2].AsArray().ToArray());
            var serial = client.ReadUntil(11, "configure").Arguments[0].AsUInt32();
            client.SendRequest(11, "xdg_surface", "ack_configure", WireArgument.UInt32(serial));
            harness.RoundTrip();
        }
    }

    [Fact]
    public void Activation_RaisesAndRestoresAnExistingWindowInAnotherClient()
    {
        using var launcher = new Harness();
        using var app = new Harness(launcher);
        var seat = launcher.Scene.Seat!;
        seat.HasPointerDevice = true;
        launcher.CreateToplevel(8, 11, 12);
        var source = launcher.MapWindow(8, 11, 12);
        app.CreateToplevel(30, 31, 32);
        var window = app.MapWindow(30, 31, 32);
        launcher.Scene.Minimize(window);
        seat.SetKeyboardFocus(source, []);

        var client = launcher.Client;
        client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(4),
            WireArgument.String("wl_seat"), WireArgument.UInt32(7), WireArgument.NewId(20));
        client.RegisterObject(20, "wl_seat");
        client.SendRequest(20, "wl_seat", "get_pointer", WireArgument.NewId(21));
        client.RegisterObject(21, "wl_pointer");
        launcher.BindActivation();
        app.BindActivation();
        launcher.RoundTrip();

        seat.SendButton(source, 272, true, 1);
        var serial = client.ReadUntil(21, "button").Arguments[0].AsUInt32();
        seat.SendButton(source, 272, false, 2);

        OpenWithToken(RequestToken(24, serial + 100));
        Assert.Same(source, seat.KeyboardFocus);
        Assert.True(window.Hidden);

        var token = RequestToken(25, serial);
        OpenWithToken(token);
        Assert.Same(window, seat.KeyboardFocus);
        Assert.Same(window, launcher.Scene.TopmostVisible());
        Assert.False(window.Hidden);

        seat.SetKeyboardFocus(source, []);
        OpenWithToken(token);
        Assert.Same(source, seat.KeyboardFocus);

        string RequestToken(uint id, uint inputSerial)
        {
            client.SendRequest(23, "xdg_activation_v1", "get_activation_token", WireArgument.NewId(id));
            client.RegisterObject(id, "xdg_activation_token_v1");
            client.SendRequest(id, "xdg_activation_token_v1", "set_serial", WireArgument.UInt32(inputSerial), WireArgument.Object(20));
            client.SendRequest(id, "xdg_activation_token_v1", "set_surface", WireArgument.Object(8));
            client.SendRequest(id, "xdg_activation_token_v1", "commit");
            var result = client.ReadUntil(id, "done").Arguments[0].AsString();
            client.SendRequest(id, "xdg_activation_token_v1", "destroy");
            return result;
        }

        void OpenWithToken(string value)
        {
            app.Client.SendRequest(23, "xdg_activation_v1", "activate", WireArgument.String(value), WireArgument.Object(30));
            app.RoundTrip();
        }
    }

    [Fact]
    public void Resize_AcceptsAValidEdgeWithAnInputSerialOutsideTheEdgeEnum()
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(4),
            WireArgument.String("wl_seat"), WireArgument.UInt32(1), WireArgument.NewId(17));
        harness.Client.RegisterObject(17, "wl_seat");

        harness.Client.SendRequest(12, "xdg_toplevel", "resize",
            WireArgument.Object(17), WireArgument.UInt32(60), WireArgument.UInt32(10));
        harness.Client.SendRequest(1, "wl_display", "sync", WireArgument.NewId(18));
        harness.Client.RegisterObject(18, "wl_callback");
        harness.Client.ReadUntil(18, "done");

        harness.Client.SendRequest(12, "xdg_toplevel", "resize",
            WireArgument.Object(17), WireArgument.UInt32(10), WireArgument.UInt32(60));
        var error = harness.Client.ReadUntil(1, "error");
        Assert.Equal(12u, error.Arguments[0].AsObject());
        Assert.Equal(XdgErrors.InvalidResizeEdge, error.Arguments[1].AsUInt32());
    }

    [Theory]
    [InlineData(10u, 1)]
    [InlineData(5u, -1)]
    public void DialogResize_UsesThePointerPressAndKeepsTheOppositeCornerFixed(uint edge, int direction)
    {
        using var harness = new Harness();
        var client = harness.Client;
        var seat = harness.Scene.Seat!;
        seat.HasPointerDevice = true;
        var router = new InputRouter(harness.Scene, seat, () => { });
        harness.CreateToplevel(8, 11, 12);
        harness.MapWindow(8, 11, 12);
        harness.CreateToplevel(20, 21, 22);
        client.SendRequest(22, "xdg_toplevel", "set_parent", WireArgument.Object(12));
        client.SendRequest(22, "xdg_toplevel", "set_min_size", WireArgument.Int32(180), WireArgument.Int32(120));
        client.SendRequest(22, "xdg_toplevel", "set_max_size", WireArgument.Int32(360), WireArgument.Int32(260));
        var dialog = harness.MapWindow(20, 21, 22, (240, 180));
        client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(4),
            WireArgument.String("wl_seat"), WireArgument.UInt32(7), WireArgument.NewId(17));
        client.RegisterObject(17, "wl_seat");
        client.SendRequest(17, "wl_seat", "get_pointer", WireArgument.NewId(18));
        client.RegisterObject(18, "wl_pointer");
        harness.RoundTrip();

        var start = dialog.Visible;
        router.PlaceCursor(start.X + 16, start.Y + 16);
        Button(InputConstants.KeyPressed);
        var press = client.ReadUntil(18, "button").Arguments[0].AsUInt32();

        Resize(press + 100);
        harness.RoundTrip();
        Assert.Same(dialog, seat.PointerFocus);
        Resize(press);
        client.ReadUntil(18, "leave");
        AssertConfigure(240, 180, resizing: true);
        Assert.Null(seat.PointerFocus);

        // The drag cannot shrink past the minimum or grow past the maximum.
        Move(InputConstants.RelativeX, -direction * 110);
        AssertConfigure(180, 180, resizing: true);
        Move(InputConstants.RelativeY, -direction * 100);
        AssertConfigure(180, 120, resizing: true);
        Move(InputConstants.RelativeX, direction * 260);
        AssertConfigure(360, 120, resizing: true);
        Move(InputConstants.RelativeY, direction * 230);
        var configure = AssertConfigure(360, 260, resizing: true);

        client.SendRequest(21, "xdg_surface", "ack_configure", WireArgument.UInt32(configure));
        client.SendRequest(21, "xdg_surface", "set_window_geometry", WireArgument.Int32(0), WireArgument.Int32(0),
            WireArgument.Int32(350), WireArgument.Int32(250));
        client.SendRequest(20, "wl_surface", "commit");
        harness.RoundTrip();
        var position = direction > 0 ? (start.X, start.Y) : (start.X + start.W - 350, start.Y + start.H - 250);
        Assert.Equal((position.Item1, position.Item2, 350, 250), dialog.Visible);

        Button(InputConstants.KeyReleased);
        AssertConfigure(360, 260, resizing: false);
        Resize(press);
        harness.RoundTrip();
        Assert.Equal((position.Item1, position.Item2, 350, 250), dialog.Visible);

        void Resize(uint serial) => client.SendRequest(22, "xdg_toplevel", "resize",
            WireArgument.Object(17), WireArgument.UInt32(serial), WireArgument.UInt32(edge));

        void Button(int value) => router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.ButtonLeft, value));

        void Move(ushort axis, int distance) =>
            router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, axis, distance));

        uint AssertConfigure(int width, int height, bool resizing)
        {
            var message = client.ReadUntil(22, "configure");
            Assert.Equal(width, message.Arguments[0].AsInt32());
            Assert.Equal(height, message.Arguments[1].AsInt32());
            var states = message.Arguments[2].AsArray().ToArray().Chunk(4).Select(bytes => BitConverter.ToUInt32(bytes));
            Assert.Equal(resizing, states.Contains(3u));
            return client.ReadUntil(21, "configure").Arguments[0].AsUInt32();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DialogMove_FollowsTheTitleBarDragAndStaysInTheWorkArea(bool serverDecorated)
    {
        using var harness = new Harness(windowChrome: serverDecorated);
        var client = harness.Client;
        var seat = harness.Scene.Seat!;
        seat.HasPointerDevice = true;
        var router = new InputRouter(harness.Scene, seat, () => { }, harness.Scene.Shell);
        harness.CreateToplevel(8, 11, 12);
        var parent = harness.MapWindow(8, 11, 12);
        harness.CreateToplevel(20, 21, 22);
        client.SendRequest(22, "xdg_toplevel", "set_parent", WireArgument.Object(12));
        if (serverDecorated)
        {
            client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(14),
                WireArgument.String(XdgDecorationManager.Interface), WireArgument.UInt32(1), WireArgument.NewId(24));
            client.RegisterObject(24, XdgDecorationManager.Interface);
            client.SendRequest(24, XdgDecorationManager.Interface, "get_toplevel_decoration",
                WireArgument.NewId(25), WireArgument.Object(22));
            client.RegisterObject(25, "zxdg_toplevel_decoration_v1");
        }
        var dialog = harness.MapWindow(20, 21, 22, (240, 180));
        client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(4),
            WireArgument.String("wl_seat"), WireArgument.UInt32(7), WireArgument.NewId(17));
        client.RegisterObject(17, "wl_seat");
        client.SendRequest(17, "wl_seat", "get_pointer", WireArgument.NewId(18));
        client.RegisterObject(18, "wl_pointer");
        harness.RoundTrip();
        Assert.Equal(serverDecorated, dialog.XdgRole!.Toplevel!.HasTitleBar);

        var start = dialog.Visible;
        router.PlaceCursor(start.X + 16, start.Y + (serverDecorated ? -(WindowChrome.TitleBarHeight / 2) : 16));
        Button(InputConstants.KeyPressed);
        uint? press = null;
        if (!serverDecorated)
        {
            press = client.ReadUntil(18, "button").Arguments[0].AsUInt32();
            RequestMove(22, press.Value + 100);
            RequestMove(12, press.Value);
            harness.RoundTrip();
            Assert.Same(dialog, seat.PointerFocus);

            // Real client-side title bars usually start the move after the
            // pointer has crossed GTK's drag threshold.
            Move(InputConstants.RelativeX, 12);
            RequestMove(22, press.Value);
            client.ReadUntil(18, "leave");
            harness.RoundTrip();
            Assert.Equal((start.X + 12, start.Y, start.W, start.H), dialog.Visible);
        }

        Move(InputConstants.RelativeX, 72);
        Move(InputConstants.RelativeY, 53);
        var expected = (start.X + (serverDecorated ? 72 : 84), start.Y + 53, start.W, start.H);
        Assert.Equal(expected, dialog.Visible);
        client.SendRequest(20, "wl_surface", "commit");
        harness.RoundTrip();
        Assert.Equal(expected, dialog.Visible);

        Move(InputConstants.RelativeX, -1920);
        Move(InputConstants.RelativeY, -1080);
        var clamped = (0, serverDecorated ? WindowChrome.TitleBarHeight : 0, start.W, start.H);
        Assert.Equal(clamped, dialog.Visible);
        Button(InputConstants.KeyReleased);
        if (press is { } serial)
        {
            RequestMove(22, serial);
            harness.RoundTrip();
        }
        Move(InputConstants.RelativeX, 500);
        Move(InputConstants.RelativeY, 500);
        Assert.Equal(clamped, dialog.Visible);
        Assert.Equal((0, 0, 1920, 1080), parent.Visible);

        void RequestMove(uint toplevel, uint serial) => client.SendRequest(toplevel, "xdg_toplevel", "move",
            WireArgument.Object(17), WireArgument.UInt32(serial));

        void Button(int value) => router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.ButtonLeft, value));

        void Move(ushort axis, int distance) =>
            router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, axis, distance));
    }

    [Fact]
    public void Commit_WithoutRoleObject_ReportsNotConstructed()
    {
        using var harness = new Harness();
        harness.Client.SendRequest(4, "wl_compositor", "create_surface", WireArgument.NewId(8));
        harness.Client.RegisterObject(8, "wl_surface");
        harness.Client.SendRequest(10, "xdg_wm_base", "get_xdg_surface", WireArgument.NewId(11), WireArgument.Object(8));
        harness.Client.RegisterObject(11, "xdg_surface");
        harness.Client.SendRequest(8, "wl_surface", "commit");

        var error = harness.Client.ReadUntil(1, "error");
        Assert.Equal(11u, error.Arguments[0].AsObject());
        Assert.Equal(XdgErrors.NotConstructed, error.Arguments[1].AsUInt32());
    }

    [Fact]
    public void BufferAttachedBeforeAck_ReportsUnconfiguredBuffer()
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);
        harness.Client.SendRequest(8, "wl_surface", "commit");
        harness.Client.ReadUntil(11, "configure"); // never acked

        harness.CommitBuffer(8);

        var error = harness.Client.ReadUntil(1, "error");
        Assert.Equal(11u, error.Arguments[0].AsObject());
        Assert.Equal(XdgErrors.UnconfiguredBuffer, error.Arguments[1].AsUInt32());
    }

    [Fact]
    public void SecondRoleObject_ReportsAlreadyConstructed()
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);

        harness.Client.SendRequest(11, "xdg_surface", "get_toplevel", WireArgument.NewId(17));

        var error = harness.Client.ReadUntil(1, "error");
        Assert.Equal(11u, error.Arguments[0].AsObject());
        Assert.Equal(XdgErrors.AlreadyConstructed, error.Arguments[1].AsUInt32());
    }

    [Fact]
    public void AckUnknownSerial_ReportsInvalidSerial()
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);
        harness.Client.SendRequest(8, "wl_surface", "commit");
        harness.Client.ReadUntil(11, "configure");

        harness.Client.SendRequest(11, "xdg_surface", "ack_configure", WireArgument.UInt32(999));

        var error = harness.Client.ReadUntil(1, "error");
        Assert.Equal(11u, error.Arguments[0].AsObject());
        Assert.Equal(XdgErrors.InvalidSerial, error.Arguments[1].AsUInt32());
    }

    [Fact]
    public void WindowGeometry_ShiftsTheContentOrigin()
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);
        harness.Client.SendRequest(11, "xdg_surface", "set_window_geometry", WireArgument.Int32(4), WireArgument.Int32(6), WireArgument.Int32(20), WireArgument.Int32(20));

        var surface = harness.MapWindow(8, 11, 12);

        // The geometry rect (20×20 of the 32×32 content) fills the work
        // area: content scales by 1920/20 = 96 and 1080/20 = 54, and the
        // content origin is pulled back by the scaled geometry offset.
        Assert.Equal((0, 0), (surface.Visible.X, surface.Visible.Y));
        Assert.Equal((1920, 1080), (surface.Visible.W, surface.Visible.H));
        Assert.Equal((-4 * 96, -6 * 54), surface.Position);
        Assert.Equal((32 * 96, 32 * 54), (surface.Width, surface.Height));
    }

    [Theory]
    [InlineData("gcr-prompter")]
    [InlineData("zenity")]
    [InlineData("org.gnome.Zenity")]
    [InlineData("org.atomic.Uninstall")]
    [InlineData("org.atomic.ShellDialog")]
    [InlineData("xdg-desktop-portal-gtk")]
    public void StandalonePrompt_UsesItsNaturalSizeAndCentersAfterGeometryChanges(string appId)
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);
        harness.Client.SendRequest(12, "xdg_toplevel", "set_app_id", WireArgument.String(appId));
        harness.Client.SendRequest(8, "wl_surface", "commit");
        var configure = harness.Client.ReadUntil(12, "configure");
        Assert.Equal(0, configure.Arguments[0].AsInt32());
        Assert.Equal(0, configure.Arguments[1].AsInt32());
        Assert.True(configure.Arguments[2].AsArray().IsEmpty);
        var serial = harness.Client.ReadUntil(11, "configure").Arguments[0].AsUInt32();
        harness.Client.SendRequest(11, "xdg_surface", "ack_configure", WireArgument.UInt32(serial));
        harness.CommitBuffer(8);
        harness.RoundTrip();

        var prompt = harness.Scene.Surfaces.Single();
        Assert.Equal((944, 524, 32, 32), prompt.Visible);
        Assert.Equal((32, 32), (prompt.Width, prompt.Height));

        harness.Client.SendRequest(11, "xdg_surface", "set_window_geometry",
            WireArgument.Int32(2), WireArgument.Int32(1), WireArgument.Int32(24), WireArgument.Int32(12));
        harness.Client.SendRequest(8, "wl_surface", "commit");
        harness.RoundTrip();
        Assert.Equal((948, 534, 24, 12), prompt.Visible);
        Assert.Equal((946, 533), prompt.Position);
        Assert.Equal((32, 32), (prompt.Width, prompt.Height));
    }

    [Fact]
    public void ParentedDialog_UsesNaturalSizeAndReflowsWithTheOutput()
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);
        var parent = harness.MapWindow(8, 11, 12);
        harness.CreateToplevel(20, 21, 22);
        harness.Client.SendRequest(22, "xdg_toplevel", "set_parent", WireArgument.Object(12));
        harness.Client.SendRequest(20, "wl_surface", "commit");

        var configure = harness.Client.ReadUntil(22, "configure");
        Assert.Equal(0, configure.Arguments[0].AsInt32());
        Assert.Equal(0, configure.Arguments[1].AsInt32());
        Assert.True(configure.Arguments[2].AsArray().IsEmpty);
        var serial = harness.Client.ReadUntil(21, "configure").Arguments[0].AsUInt32();
        harness.Client.SendRequest(21, "xdg_surface", "ack_configure", WireArgument.UInt32(serial));
        harness.CommitBuffer(20);
        harness.RoundTrip();

        var dialog = Assert.Single(harness.Scene.Surfaces, surface => surface.Id == 20);
        Assert.Equal((944, 524, 32, 32), dialog.Visible);
        Assert.Equal((0, 0, 1920, 1080), parent.Visible);
        harness.Scene.OutputSize = (800, 600);
        dialog.XdgRole!.Reflow();
        Assert.Equal((384, 284, 32, 32), dialog.Visible);
    }

    [Fact]
    public void RaisingParent_BringsNestedDialogToFrontAndFocusesIt()
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);
        var parent = harness.MapWindow(8, 11, 12);

        harness.CreateToplevel(20, 21, 22);
        harness.Client.SendRequest(22, "xdg_toplevel", "set_parent", WireArgument.Object(12));
        var dialog = harness.MapWindow(20, 21, 22);

        harness.CreateToplevel(23, 24, 25);
        harness.Client.SendRequest(25, "xdg_toplevel", "set_parent", WireArgument.Object(22));
        var nested = harness.MapWindow(23, 24, 25);

        harness.CreateToplevel(26, 27, 28);
        var other = harness.MapWindow(26, 27, 28);
        var (x, y) = nested.Position;
        Assert.Same(other, harness.Scene.HitTest(x + 1, y + 1));

        var seat = harness.Scene.Seat!;
        harness.Scene.RaiseAndFocus(parent, seat, []);
        Assert.Same(nested, harness.Scene.HitTest(x + 1, y + 1));
        Assert.Same(nested, seat.KeyboardFocus);

        harness.Scene.Minimize(parent);
        Assert.False(dialog.IsInputVisible);
        Assert.Same(other, harness.Scene.HitTest(x + 1, y + 1));
        Assert.Same(other, seat.KeyboardFocus);

        harness.Scene.RaiseAndFocus(parent, seat, []);
        Assert.Same(nested, seat.KeyboardFocus);

        harness.Client.SendRequest(22, "xdg_toplevel", "destroy");
        harness.RoundTrip();
        Assert.Same(parent, nested.XdgRole!.Toplevel!.Parent!.Surface);
    }

    [Fact]
    public void NullBufferCommit_UnmapsAndRestartsTheDance()
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);
        var surface = harness.MapWindow(8, 11, 12);

        harness.Client.SendRequest(8, "wl_surface", "attach", WireArgument.Object(0), WireArgument.Int32(0), WireArgument.Int32(0));
        harness.Client.SendRequest(8, "wl_surface", "commit");
        harness.RoundTrip();
        Assert.False(surface.IsMapped);

        // Remapping repeats the dance: the next commit brings a fresh configure.
        harness.Client.SendRequest(8, "wl_surface", "commit");
        var configure = harness.Client.ReadUntil(11, "configure");
        harness.Client.SendRequest(11, "xdg_surface", "ack_configure", WireArgument.UInt32(configure.Arguments[0].AsUInt32()));
        harness.CommitBuffer(8);
        CompositorSessionTests.WaitFor(() => surface.IsMapped, value => value);
    }

    [Fact]
    public void XdgSurfaceDestroyBeforeRole_ReportsDefunctRoleObject()
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);

        harness.Client.SendRequest(11, "xdg_surface", "destroy");

        var error = harness.Client.ReadUntil(1, "error");
        Assert.Equal(11u, error.Arguments[0].AsObject());
        Assert.Equal(XdgErrors.DefunctRoleObject, error.Arguments[1].AsUInt32());
    }

    [Fact]
    public void WmBaseDestroyBeforeSurfaces_ReportsDefunctSurfaces()
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);

        harness.Client.SendRequest(10, "xdg_wm_base", "destroy");

        var error = harness.Client.ReadUntil(1, "error");
        Assert.Equal(10u, error.Arguments[0].AsObject());
        Assert.Equal(XdgErrors.DefunctSurfaces, error.Arguments[1].AsUInt32());
    }

    [Fact]
    public void SecondWindow_IsRaisedAboveTheFirst()
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);
        var first = harness.MapWindow(8, 11, 12);
        harness.CreateToplevel(20, 21, 22);
        var second = harness.MapWindow(20, 21, 22);

        // Both open maximised at the work-area origin; the newer one covers
        // the older, which is exactly how an always-fullscreen desktop
        // stacks. Order in the scene is the raise order.
        Assert.Equal(first.Position, second.Position);
        Assert.Equal((0, 0), second.Position);
        var surfaces = harness.Scene.Surfaces;
        Assert.Equal(8u, surfaces[surfaces.Count - 2].Id);
        Assert.Equal(20u, surfaces[^1].Id);
    }

    [Fact]
    public void Popup_PlacesAtAnchorRectPlusOffset()
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);
        var parent = harness.MapWindow(8, 11, 12, (1920, 1080));

        // Positioner: 50×40 at the parent's (10, 20) plus offset (3, 5).
        harness.Client.SendRequest(10, "xdg_wm_base", "create_positioner", WireArgument.NewId(14));
        harness.Client.RegisterObject(14, "xdg_positioner");
        harness.Client.SendRequest(14, "xdg_positioner", "set_size", WireArgument.Int32(50), WireArgument.Int32(40));
        harness.Client.SendRequest(14, "xdg_positioner", "set_anchor_rect", WireArgument.Int32(10), WireArgument.Int32(20), WireArgument.Int32(1), WireArgument.Int32(1));
        harness.Client.SendRequest(14, "xdg_positioner", "set_anchor", WireArgument.UInt32(5));
        harness.Client.SendRequest(14, "xdg_positioner", "set_gravity", WireArgument.UInt32(8));
        harness.Client.SendRequest(14, "xdg_positioner", "set_offset", WireArgument.Int32(3), WireArgument.Int32(5));

        harness.Client.SendRequest(4, "wl_compositor", "create_surface", WireArgument.NewId(15));
        harness.Client.RegisterObject(15, "wl_surface");
        harness.Client.SendRequest(10, "xdg_wm_base", "get_xdg_surface", WireArgument.NewId(16), WireArgument.Object(15));
        harness.Client.RegisterObject(16, "xdg_surface");
        harness.Client.SendRequest(16, "xdg_surface", "get_popup", WireArgument.NewId(13), WireArgument.Object(11), WireArgument.Object(14));
        harness.Client.RegisterObject(13, "xdg_popup");
        harness.Client.SendRequest(15, "wl_surface", "commit");

        // xdg_popup.configure x/y is relative to the parent window geometry.
        var roleConfigure = harness.Client.ReadUntil(13, "configure");
        Assert.Equal(10 + 3, roleConfigure.Arguments[0].AsInt32());
        Assert.Equal(20 + 5, roleConfigure.Arguments[1].AsInt32());
        Assert.Equal(50, roleConfigure.Arguments[2].AsInt32());
        Assert.Equal(40, roleConfigure.Arguments[3].AsInt32());

        var configure = harness.Client.ReadUntil(16, "configure");
        harness.Client.SendRequest(16, "xdg_surface", "ack_configure", WireArgument.UInt32(configure.Arguments[0].AsUInt32()));
        harness.Client.SendRequest(15, "wl_surface", "attach", WireArgument.Object(7), WireArgument.Int32(0), WireArgument.Int32(0));
        harness.Client.SendRequest(15, "wl_surface", "commit");
        var popup = CompositorSessionTests.WaitFor(() => harness.Scene.Surfaces.FirstOrDefault(s => s.Id == 15), value => value is { IsMapped: true })!;

        // Screen placement: parent window corner + anchor + offset.
        Assert.Equal((parent.Position.X + 10 + 3, parent.Position.Y + 20 + 5), popup.Position);
    }

    [Fact]
    public void ReusedPopup_StacksWithParentAfterRaise()
    {
        using var harness = new Harness();
        harness.CreatePopup(8, 11, 12, 13, 14, 15, 16);
        var parent = harness.MapWindow(8, 11, 12, (1920, 1080));
        var popup = harness.MapWindow(15, 16, 13);
        harness.Client.SendRequest(15, "wl_surface", "attach",
            WireArgument.Object(0), WireArgument.Int32(0), WireArgument.Int32(0));
        harness.Client.SendRequest(15, "wl_surface", "commit");
        harness.RoundTrip();
        Assert.False(popup.IsMapped);

        harness.Scene.Raise(parent);
        harness.MapWindow(15, 16, 13);
        var (x, y) = popup.Position;
        Assert.Same(popup, harness.Scene.HitTest(x + 1, y + 1));

        harness.CreateToplevel(17, 18, 19);
        var other = harness.MapWindow(17, 18, 19);
        Assert.Same(other, harness.Scene.HitTest(x + 1, y + 1));
    }

    [Fact]
    public void RoleDestroy_UnmapsTheWindow()
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);
        var surface = harness.MapWindow(8, 11, 12);
        Assert.True(surface.IsMapped);

        harness.Client.SendRequest(12, "xdg_toplevel", "destroy");
        harness.RoundTrip();

        Assert.False(surface.IsMapped);
        Assert.Null(surface.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecreatedXdgSurface_KeepsItsOriginalRole(bool changeRole)
    {
        using var harness = new Harness();
        harness.CreatePopup(8, 11, 12, 13, 14, 15, 16);
        harness.MapWindow(8, 11, 12);
        var popup = harness.MapWindow(15, 16, 13);

        harness.Client.SendRequest(13, "xdg_popup", "destroy");
        harness.Client.SendRequest(16, "xdg_surface", "destroy");
        harness.Client.SendRequest(15, "wl_surface", "attach", WireArgument.Object(0), WireArgument.Int32(0), WireArgument.Int32(0));
        harness.Client.SendRequest(15, "wl_surface", "commit");
        harness.RoundTrip();
        Assert.False(popup.IsMapped);

        harness.Client.SendRequest(10, "xdg_wm_base", "get_xdg_surface", WireArgument.NewId(20), WireArgument.Object(15));
        harness.Client.RegisterObject(20, "xdg_surface");
        if (changeRole)
        {
            harness.Client.SendRequest(20, "xdg_surface", "get_toplevel", WireArgument.NewId(21));
            var error = harness.Client.ReadUntil(1, "error");
            Assert.Equal(10u, error.Arguments[0].AsObject());
            Assert.Equal(XdgErrors.Role, error.Arguments[1].AsUInt32());
            Assert.Contains("cannot change", error.Arguments[2].AsString());
            return;
        }

        harness.Client.SendRequest(20, "xdg_surface", "get_popup", WireArgument.NewId(21), WireArgument.Object(11), WireArgument.Object(14));
        harness.Client.RegisterObject(21, "xdg_popup");
        Assert.Same(popup, harness.MapWindow(15, 20, 21));
    }

    [Fact]
    public void SurfaceDestroyBeforeRole_ReportsDefunctRoleObject()
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);

        harness.Client.SendRequest(8, "wl_surface", "destroy");

        var error = harness.Client.ReadUntil(1, "error");
        Assert.Equal(8u, error.Arguments[0].AsObject());
        Assert.Equal(SurfaceErrors.DefunctRoleObject, error.Arguments[1].AsUInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WmCapabilities_ArrivesBeforeTheFirstConfigure(bool windowChrome)
    {
        using var harness = new Harness(windowChrome: windowChrome);
        harness.CreateToplevel(8, 11, 12);

        harness.Client.SendRequest(8, "wl_surface", "commit");

        // The first two toplevel events must be capabilities, then configure.
        var capabilities = harness.NextEventOn(12);
        Assert.Equal("wm_capabilities", harness.Client.EventName(capabilities));

        byte[] supported = windowChrome
            ? [.. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(3u), .. BitConverter.GetBytes(4u)]
            : [.. BitConverter.GetBytes(3u), .. BitConverter.GetBytes(4u)];
        Assert.Equal(supported, capabilities.Arguments[0].AsArray().ToArray());

        var roleConfigure = harness.NextEventOn(12);
        Assert.Equal("configure", harness.Client.EventName(roleConfigure));
    }

    [Fact]
    public void BufferlessCommitAfterRoleDestroy_IsInert()
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);
        var surface = harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(12, "xdg_toplevel", "destroy");
        harness.RoundTrip();

        // Plain commits are inert; attaching a buffer is unconfigured.
        harness.Client.SendRequest(8, "wl_surface", "commit");
        harness.RoundTrip();
        Assert.False(surface.IsMapped);

        harness.CommitBuffer(8);
        var error = harness.Client.ReadUntil(1, "error");
        Assert.Equal(11u, error.Arguments[0].AsObject());
        Assert.Equal(XdgErrors.UnconfiguredBuffer, error.Arguments[1].AsUInt32());
    }

    [Fact]
    public void AckOutOfOrder_ReportsInvalidSerial()
    {
        using var harness = new Harness();
        harness.CreatePopup(8, 11, 12, 13, 14, 15, 16);
        harness.Client.SendRequest(15, "wl_surface", "commit");
        var first = harness.Client.ReadUntil(16, "configure");

        // A reposition emits a second configure pair before any ack.
        harness.Client.SendRequest(13, "xdg_popup", "reposition", WireArgument.Object(14), WireArgument.UInt32(7));
        var second = harness.Client.ReadUntil(16, "configure");

        // Acking the newer serial consumes the older one with it.
        harness.Client.SendRequest(16, "xdg_surface", "ack_configure", WireArgument.UInt32(second.Arguments[0].AsUInt32()));
        harness.Client.SendRequest(16, "xdg_surface", "ack_configure", WireArgument.UInt32(first.Arguments[0].AsUInt32()));

        var error = harness.Client.ReadUntil(1, "error");
        Assert.Equal(16u, error.Arguments[0].AsObject());
        Assert.Equal(XdgErrors.InvalidSerial, error.Arguments[1].AsUInt32());
    }

    [Fact]
    public void SizeHints_MaxSmallerThanMin_ReportsInvalidSize()
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);

        harness.Client.SendRequest(12, "xdg_toplevel", "set_min_size", WireArgument.Int32(100), WireArgument.Int32(100));
        harness.Client.SendRequest(12, "xdg_toplevel", "set_max_size", WireArgument.Int32(50), WireArgument.Int32(50));
        harness.Client.SendRequest(8, "wl_surface", "commit");

        var error = harness.Client.ReadUntil(1, "error");
        Assert.Equal(12u, error.Arguments[0].AsObject());
        Assert.Equal(XdgErrors.ToplevelInvalidSize, error.Arguments[1].AsUInt32());
    }

    [Fact]
    public void SetParentToSelf_ReportsInvalidParent()
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);

        harness.Client.SendRequest(12, "xdg_toplevel", "set_parent", WireArgument.Object(12));

        var error = harness.Client.ReadUntil(1, "error");
        Assert.Equal(12u, error.Arguments[0].AsObject());
        Assert.Equal(XdgErrors.InvalidParent, error.Arguments[1].AsUInt32());
    }

    [Fact]
    public void IncompletePositioner_ReportsInvalidPositionerOnWmBase()
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);
        harness.Client.SendRequest(10, "xdg_wm_base", "create_positioner", WireArgument.NewId(14));
        harness.Client.RegisterObject(14, "xdg_positioner");
        harness.Client.SendRequest(14, "xdg_positioner", "set_size", WireArgument.Int32(50), WireArgument.Int32(40));
        harness.Client.SendRequest(4, "wl_compositor", "create_surface", WireArgument.NewId(15));
        harness.Client.RegisterObject(15, "wl_surface");
        harness.Client.SendRequest(10, "xdg_wm_base", "get_xdg_surface", WireArgument.NewId(16), WireArgument.Object(15));
        harness.Client.RegisterObject(16, "xdg_surface");

        // No anchor rectangle: the positioner is incomplete.
        harness.Client.SendRequest(16, "xdg_surface", "get_popup", WireArgument.NewId(13), WireArgument.Object(11), WireArgument.Object(14));

        var error = harness.Client.ReadUntil(1, "error");
        Assert.Equal(10u, error.Arguments[0].AsObject());
        Assert.Equal(XdgErrors.InvalidPositioner, error.Arguments[1].AsUInt32());
    }

    [Fact]
    public void Positioner_IsFrozenAtUseTime()
    {
        using var harness = new Harness();
        harness.CreatePopup(8, 11, 12, 13, 14, 15, 16);
        harness.MapWindow(8, 11, 12, (1920, 1080));

        // Mutating the positioner after get_popup must change nothing.
        harness.Client.SendRequest(14, "xdg_positioner", "set_anchor_rect", WireArgument.Int32(100), WireArgument.Int32(100), WireArgument.Int32(1), WireArgument.Int32(1));
        harness.Client.SendRequest(15, "wl_surface", "commit");

        var roleConfigure = harness.Client.ReadUntil(13, "configure");
        Assert.Equal(10 + 3, roleConfigure.Arguments[0].AsInt32());
        Assert.Equal(20 + 5, roleConfigure.Arguments[1].AsInt32());
    }

    /// <summary>A live compositor with shm and xdg_wm_base bound.</summary>
    private sealed class Harness : IDisposable
    {
        private readonly DisplayServer _server;
        private readonly bool _ownsServer;
        private readonly string _poolFile;

        public Harness(Harness? listener = null, bool windowChrome = false)
        {
            if (listener is null)
            {
                Scene = new Scene { Shell = windowChrome ? new Shell() : null };
                var socketPath = Path.Combine(Path.GetTempPath(), $"atomic-test-{Guid.NewGuid():N}");
                var factory = new CompositorHandlerFactory(Scene);
                _server = new DisplayServer(socketPath, factory.Globals, factory);
                _server.Start();
                _ownsServer = true;
            }
            else
            {
                Scene = listener.Scene;
                _server = listener._server;
            }
            Client = new TestClient(_server.SocketPath);
            CompositorSessionTests.Handshake(Client);
            (Content, _poolFile) = CompositorSessionTests.SetupShm(Client);

            Client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(7), WireArgument.String("xdg_wm_base"), WireArgument.UInt32(6), WireArgument.NewId(10));
            Client.RegisterObject(10, "xdg_wm_base");
        }

        public Scene Scene { get; }

        public TestClient Client { get; }

        public byte[] Content { get; }

        public void BindActivation()
        {
            Client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(15),
                WireArgument.String("xdg_activation_v1"), WireArgument.UInt32(1), WireArgument.NewId(23));
            Client.RegisterObject(23, "xdg_activation_v1");
        }

        public void CreateToplevel(uint surfaceId, uint xdgSurfaceId, uint toplevelId)
        {
            Client.SendRequest(4, "wl_compositor", "create_surface", WireArgument.NewId(surfaceId));
            Client.RegisterObject(surfaceId, "wl_surface");
            Client.SendRequest(10, "xdg_wm_base", "get_xdg_surface", WireArgument.NewId(xdgSurfaceId), WireArgument.Object(surfaceId));
            Client.RegisterObject(xdgSurfaceId, "xdg_surface");
            Client.SendRequest(xdgSurfaceId, "xdg_surface", "get_toplevel", WireArgument.NewId(toplevelId));
            Client.RegisterObject(toplevelId, "xdg_toplevel");
        }

        /// <summary>A complete positioner (14) and a popup surface (15/16/13).</summary>
        public void CreatePopup(uint surfaceId, uint xdgSurfaceId, uint toplevelId, uint popupId, uint positionerId, uint popupSurfaceId, uint popupXdgSurfaceId)
        {
            CreateToplevel(surfaceId, xdgSurfaceId, toplevelId);
            Client.SendRequest(10, "xdg_wm_base", "create_positioner", WireArgument.NewId(positionerId));
            Client.RegisterObject(positionerId, "xdg_positioner");
            Client.SendRequest(positionerId, "xdg_positioner", "set_size", WireArgument.Int32(50), WireArgument.Int32(40));
            Client.SendRequest(positionerId, "xdg_positioner", "set_anchor_rect", WireArgument.Int32(10), WireArgument.Int32(20), WireArgument.Int32(1), WireArgument.Int32(1));

            // Anchor top_left with gravity bottom_right is the positioner
            // idiom for "the popup's top-left corner at the anchor point".
            // With both left at none the spec centres the popup instead.
            Client.SendRequest(positionerId, "xdg_positioner", "set_anchor", WireArgument.UInt32(5));
            Client.SendRequest(positionerId, "xdg_positioner", "set_gravity", WireArgument.UInt32(8));
            Client.SendRequest(positionerId, "xdg_positioner", "set_offset", WireArgument.Int32(3), WireArgument.Int32(5));
            Client.SendRequest(4, "wl_compositor", "create_surface", WireArgument.NewId(popupSurfaceId));
            Client.RegisterObject(popupSurfaceId, "wl_surface");
            Client.SendRequest(10, "xdg_wm_base", "get_xdg_surface", WireArgument.NewId(popupXdgSurfaceId), WireArgument.Object(popupSurfaceId));
            Client.RegisterObject(popupXdgSurfaceId, "xdg_surface");
            Client.SendRequest(popupXdgSurfaceId, "xdg_surface", "get_popup", WireArgument.NewId(popupId), WireArgument.Object(xdgSurfaceId), WireArgument.Object(positionerId));
            Client.RegisterObject(popupId, "xdg_popup");
        }

        /// <summary>
        /// Runs the full dance and returns the mapped window. Pass a window
        /// geometry to act like a client that declares one (a maximised
        /// window declares the size it was configured with); otherwise the
        /// content is stretched to the work area and the client's own
        /// coordinates are the content's.
        /// </summary>
        public SurfaceHandler MapWindow(uint surfaceId, uint xdgSurfaceId, uint toplevelId, (int Width, int Height)? geometry = null)
        {
            Client.SendRequest(surfaceId, "wl_surface", "commit");
            Client.ReadUntil(toplevelId, "configure");
            var configure = Client.ReadUntil(xdgSurfaceId, "configure");
            if (geometry is { } declared)
            {
                Client.SendRequest(xdgSurfaceId, "xdg_surface", "set_window_geometry", WireArgument.Int32(0), WireArgument.Int32(0), WireArgument.Int32(declared.Width), WireArgument.Int32(declared.Height));
            }

            Client.SendRequest(xdgSurfaceId, "xdg_surface", "ack_configure", WireArgument.UInt32(configure.Arguments[0].AsUInt32()));
            CommitBuffer(surfaceId);

            return CompositorSessionTests.WaitFor(
                () => Scene.Surfaces.FirstOrDefault(s => s.Id == surfaceId),
                value => value is { IsMapped: true })!;
        }

        /// <summary>Attaches the shared 32×32 buffer and commits.</summary>
        public void CommitBuffer(uint surfaceId)
        {
            Client.SendRequest(surfaceId, "wl_surface", "attach", WireArgument.Object(7), WireArgument.Int32(0), WireArgument.Int32(0));
            Client.SendRequest(surfaceId, "wl_surface", "commit");
        }

        /// <summary>Reads events until one on the object, keeping order.</summary>
        public DecodedMessage NextEventOn(uint objectId)
        {
            while (true)
            {
                var message = Client.ReadEvent();
                if (message.ObjectId == objectId)
                {
                    return message;
                }
            }
        }

        /// <summary>A sync round trip, so the server has processed prior requests.</summary>
        public void RoundTrip()
        {
            Client.SendRequest(1, "wl_display", "sync", WireArgument.NewId(100));
            Client.RegisterObject(100, "wl_callback");
            Client.ReadUntil(100, "done");
        }

        public void Dispose()
        {
            Client.Dispose();
            if (_ownsServer)
            {
                _server.Dispose();
            }
            File.Delete(_poolFile);
        }
    }
}
