using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Atomic.Desktop.Input;
using Atomic.Desktop.Protocol;
using Atomic.Desktop.Server;

namespace Atomic.Desktop.Compositor.Tests;

/// <summary>
/// The M6 input pipeline over a real socket: seat binding and the keymap,
/// click-to-focus with raise and activation, key routing, the two hardcoded
/// keybindings, pointer enter/leave/axis, cursor clamping and rendering,
/// and focus teardown on unmap.
/// </summary>
public class InputTests
{
    [Fact]
    public void PointerLock_UsesUnclippedRelativeMotionAndReleasesWhenFocusLeaves()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.MapWindow(30, 31, 32);
        harness.ClickAt(100, 120);
        var client = harness.Client;
        var focus = harness.Seat.KeyboardFocus;
        Assert.Equal(30u, focus?.Id);
        client.SendRequest(20, "wl_seat", "get_pointer", WireArgument.NewId(22));
        client.RegisterObject(22, "wl_pointer");
        client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(11),
            WireArgument.String(RelativePointerHandler.Interface), WireArgument.UInt32(1), WireArgument.NewId(23));
        client.SendRequest(23, RelativePointerHandler.Interface, "get_relative_pointer", WireArgument.NewId(24), WireArgument.Object(22));
        client.RegisterObject(24, "zwp_relative_pointer_v1");
        client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(12),
            WireArgument.String(PointerConstraintsHandler.Interface), WireArgument.UInt32(1), WireArgument.NewId(25));
        client.SendRequest(25, PointerConstraintsHandler.Interface, "lock_pointer", WireArgument.NewId(26),
            WireArgument.Object(30), WireArgument.Object(22), WireArgument.Object(0), WireArgument.UInt32(1));
        client.RegisterObject(26, "zwp_locked_pointer_v1");
        client.ReadUntil(26, "locked");

        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeX, 3000));
        var motion = client.ReadUntil(24, "relative_motion");
        Assert.Equal(3000, motion.Arguments[4].AsFixed().ToDouble());
        Assert.Equal((100, 120), harness.Router.Cursor);
        Assert.True(harness.Seat.CurrentCursor().Hidden);
        var events = harness.CollectUntilRoundTrip();
        Assert.Contains((22u, "frame"), events);
        Assert.DoesNotContain((22u, "motion"), events);

        harness.Seat.SetKeyboardFocus(harness.Scene.Surfaces.Single(surface => surface.Id == 8), []);
        client.ReadUntil(26, "unlocked");
        Assert.False(harness.Seat.CurrentCursor().Hidden);
        harness.Seat.SetKeyboardFocus(focus, []);
        Assert.DoesNotContain((26u, "locked"), harness.CollectUntilRoundTrip());

        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeX, 40));
        client.ReadUntil(22, "motion");
        Assert.Equal((140, 120), harness.Router.Cursor);
    }

    [Fact]
    public void ConfinedPointer_ClipsToRegionUntilANewRegionIsCommitted()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.ClickAt(100, 120);
        var client = harness.Client;
        client.SendRequest(20, "wl_seat", "get_pointer", WireArgument.NewId(22));
        client.SendRequest(4, "wl_compositor", "create_region", WireArgument.NewId(23));
        client.SendRequest(23, "wl_region", "add", WireArgument.Int32(0), WireArgument.Int32(0),
            WireArgument.Int32(10), WireArgument.Int32(32));
        client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(12),
            WireArgument.String(PointerConstraintsHandler.Interface), WireArgument.UInt32(1), WireArgument.NewId(25));
        client.SendRequest(25, PointerConstraintsHandler.Interface, "confine_pointer", WireArgument.NewId(26),
            WireArgument.Object(8), WireArgument.Object(22), WireArgument.Object(23), WireArgument.UInt32(2));
        client.RegisterObject(22, "wl_pointer");
        client.RegisterObject(26, "zwp_confined_pointer_v1");
        client.ReadUntil(26, "confined");

        void Move() => harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeX, 800));
        var limit = harness.Scene.OutputSize.Width * 10 / 32 - 1;
        Move();
        Assert.Equal((limit, 120), harness.Router.Cursor);
        client.SendRequest(26, "zwp_confined_pointer_v1", "set_region", WireArgument.Object(0));
        harness.RoundTrip();
        Move();
        Assert.Equal((limit, 120), harness.Router.Cursor);

        client.SendRequest(8, "wl_surface", "commit");
        harness.RoundTrip();
        Move();
        Assert.Equal((limit + 800, 120), harness.Router.Cursor);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void DragAndDrop_TransfersOnReleaseUnlessCancelled(bool cancel, bool lostButton)
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.BindDragSource();
        harness.ClickAt(100, 120);
        var press = harness.Client.ReadUntil(22, "button").Arguments[0].AsUInt32();
        harness.Client.SendRequest(26, "wl_data_source", "set_actions", WireArgument.UInt32(3));
        harness.Client.SendRequest(25, "wl_data_device", "start_drag", WireArgument.Object(26),
            WireArgument.Object(8), WireArgument.Object(0), WireArgument.UInt32(press));
        var offer = harness.Client.ReadUntil(25, "data_offer").Arguments[0].AsNewId();
        harness.Client.RegisterObject(offer, "wl_data_offer");
        Assert.Equal("text/uri-list", harness.Client.ReadUntil(offer, "offer").Arguments[0].AsString());
        var enter = harness.Client.ReadUntil(25, "enter");
        Assert.Equal(8u, enter.Arguments[1].AsObject());
        harness.Client.SendRequest(offer, "wl_data_offer", "accept", enter.Arguments[0], WireArgument.String("text/uri-list"));
        harness.Client.SendRequest(offer, "wl_data_offer", "set_actions", WireArgument.UInt32(3), WireArgument.UInt32(2));
        harness.RoundTrip();

        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeX, 40));
        var motion = harness.Client.ReadUntil(25, "motion");
        var surface = Assert.Single(harness.Scene.Surfaces, candidate => candidate.Id == 8);
        Assert.Equal(surface.LocalX(140) << 8, motion.Arguments[1].AsFixed().RawValue);
        if (cancel || lostButton)
        {
            if (lostButton)
            {
                harness.Router.ReleaseLostInput([InputConstants.ButtonLeft], resetTouchpad: false);
            }
            else
            {
                harness.Router.ProcessEvent(KeyAt(900, InputConstants.KeyEsc, pressed: true));
            }
            harness.Client.ReadUntil(26, "cancelled");
            harness.Router.ProcessEvent(KeyAt(1000, InputConstants.ButtonLeft, pressed: false));
            Assert.DoesNotContain((25u, "drop"), harness.CollectUntilRoundTrip());
            return;
        }

        harness.Router.ProcessEvent(KeyAt(1000, InputConstants.ButtonLeft, pressed: false));
        harness.Client.ReadUntil(25, "drop");
        harness.Client.ReadUntil(26, "dnd_drop_performed");

        var destination = Path.GetTempFileName();
        try
        {
            using var file = File.OpenHandle(destination, FileMode.Open, FileAccess.ReadWrite);
            harness.Client.SendRequest(offer, "wl_data_offer", "receive", WireArgument.String("text/uri-list"),
                WireArgument.FileDescriptor((int)file.DangerousGetHandle()));
            var send = harness.Client.ReadUntil(26, "send");
            Assert.Equal("text/uri-list", send.Arguments[0].AsString());
            using var transferred = new SafeFileHandle(send.Arguments[1].AsFileDescriptor(), ownsHandle: true);
            RandomAccess.Write(transferred, "file:///tmp/example\r\n"u8, 0);
            Assert.Equal("file:///tmp/example\r\n", File.ReadAllText(destination));
        }
        finally
        {
            File.Delete(destination);
        }

        harness.Client.SendRequest(offer, "wl_data_offer", "finish");
        harness.Client.ReadUntil(26, "dnd_finished");
    }

    [Fact]
    public void Clipboard_SurvivesTheSourceBeingDestroyed()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.BindDragSource();
        harness.ClickAt(100, 120);
        var press = harness.Client.ReadUntil(22, "button").Arguments[0].AsUInt32();
        var client = harness.Client;

        // Copy: the focused client puts its data source on the selection.
        client.SendRequest(25, "wl_data_device", "set_selection", WireArgument.Object(26), WireArgument.UInt32(press));
        var offer = client.ReadUntil(25, "data_offer").Arguments[0].AsNewId();
        client.RegisterObject(offer, "wl_data_offer");
        Assert.Equal("text/uri-list", client.ReadUntil(offer, "offer").Arguments[0].AsString());
        client.ReadUntil(25, "selection");

        // The compositor has taken its own copy of the data while the source lives.
        var send = client.ReadUntil(26, "send");
        Assert.Equal("text/uri-list", send.Arguments[0].AsString());
        using (var transferred = new SafeFileHandle(send.Arguments[1].AsFileDescriptor(), ownsHandle: true))
        using (var stream = new FileStream(transferred, FileAccess.Write))
        {
            stream.Write("file:///tmp/example\r\n"u8);
        }

        CompositorSessionTests.WaitFor(
            () => harness.Seat.Clipboard.CurrentContent,
            content => content is { MaterialisedCount: 1 });

        // The source client goes away, as an application closing after a copy would.
        client.SendRequest(26, "wl_data_source", "destroy");

        // The selection is re-advertised from the compositor's own copy...
        var survivingOffer = client.ReadUntil(25, "data_offer").Arguments[0].AsNewId();
        client.RegisterObject(survivingOffer, "wl_data_offer");
        Assert.Equal("text/uri-list", client.ReadUntil(survivingOffer, "offer").Arguments[0].AsString());
        client.ReadUntil(25, "selection");

        // ...and pasting it needs nothing from the (now destroyed) source.
        var destination = Path.GetTempFileName();
        try
        {
            using var file = File.OpenHandle(destination, FileMode.Open, FileAccess.ReadWrite);
            client.SendRequest(survivingOffer, "wl_data_offer", "receive", WireArgument.String("text/uri-list"),
                WireArgument.FileDescriptor((int)file.DangerousGetHandle()));
            CompositorSessionTests.WaitFor(
                () => File.ReadAllText(destination),
                text => text == "file:///tmp/example\r\n");
        }
        finally
        {
            File.Delete(destination);
        }
    }

    [Fact]
    public void PrimarySelection_PastesAfterTheSourceBeingDestroyed()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.BindDragSource();
        harness.ClickAt(100, 120);
        var press = harness.Client.ReadUntil(22, "button").Arguments[0].AsUInt32();
        var client = harness.Client;

        client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(17),
            WireArgument.String("zwp_primary_selection_device_manager_v1"), WireArgument.UInt32(1), WireArgument.NewId(27));
        client.RegisterObject(27, "zwp_primary_selection_device_manager_v1");
        client.SendRequest(27, "zwp_primary_selection_device_manager_v1", "get_device", WireArgument.NewId(28), WireArgument.Object(20));
        client.RegisterObject(28, "zwp_primary_selection_device_v1");
        client.SendRequest(27, "zwp_primary_selection_device_manager_v1", "create_source", WireArgument.NewId(29));
        client.RegisterObject(29, "zwp_primary_selection_source_v1");
        client.SendRequest(29, "zwp_primary_selection_source_v1", "offer", WireArgument.String("text/plain;charset=utf-8"));

        // Selecting text puts the primary selection on the focused client only,
        // and leaves the ordinary clipboard alone.
        client.SendRequest(28, "zwp_primary_selection_device_v1", "set_selection", WireArgument.Object(29), WireArgument.UInt32(press));
        var offer = client.ReadUntil(28, "data_offer").Arguments[0].AsNewId();
        client.RegisterObject(offer, "zwp_primary_selection_offer_v1");
        Assert.Equal("text/plain;charset=utf-8", client.ReadUntil(offer, "offer").Arguments[0].AsString());
        client.ReadUntil(28, "selection");
        Assert.Null(harness.Seat.Clipboard.CurrentContent);

        var send = client.ReadUntil(29, "send");
        Assert.Equal("text/plain;charset=utf-8", send.Arguments[0].AsString());
        using (var transferred = new SafeFileHandle(send.Arguments[1].AsFileDescriptor(), ownsHandle: true))
        using (var stream = new FileStream(transferred, FileAccess.Write))
        {
            stream.Write("primary hello"u8);
        }

        CompositorSessionTests.WaitFor(
            () => harness.Seat.PrimarySelection.CurrentContent,
            content => content is { MaterialisedCount: 1 });

        // The source goes away; the primary selection survives it, as the
        // clipboard does, and pasting needs nothing from the source.
        client.SendRequest(29, "zwp_primary_selection_source_v1", "destroy");
        var survivingOffer = client.ReadUntil(28, "data_offer").Arguments[0].AsNewId();
        client.RegisterObject(survivingOffer, "zwp_primary_selection_offer_v1");
        Assert.Equal("text/plain;charset=utf-8", client.ReadUntil(survivingOffer, "offer").Arguments[0].AsString());
        client.ReadUntil(28, "selection");

        var destination = Path.GetTempFileName();
        try
        {
            using var file = File.OpenHandle(destination, FileMode.Open, FileAccess.ReadWrite);
            client.SendRequest(survivingOffer, "zwp_primary_selection_offer_v1", "receive",
                WireArgument.String("text/plain;charset=utf-8"),
                WireArgument.FileDescriptor((int)file.DangerousGetHandle()));
            CompositorSessionTests.WaitFor(
                () => File.ReadAllText(destination),
                text => text == "primary hello");
        }
        finally
        {
            File.Delete(destination);
        }

        // Clearing the primary selection advertises an empty one.
        client.SendRequest(28, "zwp_primary_selection_device_v1", "set_selection", WireArgument.Object(0), WireArgument.UInt32(press));
        Assert.Equal(0u, client.ReadUntil(28, "selection").Arguments[0].AsObject());
    }

    [Fact]
    public void TouchscreenMotion_DragsAcrossTheClientWithTheLeftButtonHeld()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.BindDragSource();
        var surface = Assert.Single(harness.Scene.Surfaces, candidate => candidate.Id == 8);
        var (width, height) = harness.Scene.OutputSize;

        harness.Router.MoveTouchscreenPointer(100d / (width - 1), 120d / (height - 1), 100);
        harness.Router.ProcessEvent(KeyAt(100, InputConstants.ButtonLeft, pressed: true));
        var press = harness.Client.ReadUntil(22, "button");
        Assert.Equal(1u, press.Arguments[3].AsUInt32());
        Assert.Same(surface, harness.Seat.KeyboardFocus);

        harness.Router.MoveTouchscreenPointer(140d / (width - 1), 135d / (height - 1), 150);
        var move = harness.Client.ReadUntil(22, "motion");
        Assert.Equal(surface.LocalX(140) << 8, move.Arguments[1].AsFixed().RawValue);
        Assert.Equal(surface.LocalY(135) << 8, move.Arguments[2].AsFixed().RawValue);

        harness.Router.ProcessEvent(KeyAt(200, InputConstants.ButtonLeft, pressed: false));
        var release = harness.Client.ReadUntil(22, "button");
        Assert.Equal(0u, release.Arguments[3].AsUInt32());
    }

    [Fact]
    public void DragAndDrop_ContinuesWhenTheSourceMenuCloses()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.BindDragSource();
        var client = harness.Client;
        var popup = harness.MapPopup(11);

        harness.ClickAt(popup.Visible.X + 8, popup.Visible.Y + 8);
        var press = client.ReadUntil(22, "button").Arguments[0];
        client.SendRequest(26, "wl_data_source", "set_actions", WireArgument.UInt32(3));
        client.SendRequest(25, "wl_data_device", "start_drag", WireArgument.Object(26),
            WireArgument.Object(15), WireArgument.Object(0), press);
        var firstOffer = client.ReadUntil(25, "data_offer").Arguments[0].AsNewId();
        client.RegisterObject(firstOffer, "wl_data_offer");
        Assert.Equal(15u, client.ReadUntil(25, "enter").Arguments[1].AsObject());

        client.SendRequest(17, "xdg_popup", "destroy");
        var afterClose = harness.CollectUntilRoundTrip();
        Assert.DoesNotContain((26u, "cancelled"), afterClose);
        Assert.DoesNotContain((25u, "drop"), afterClose);
        Assert.True(harness.Seat.Drag.IsActive);

        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeX, 100));
        var nextOffer = client.ReadUntil(25, "data_offer").Arguments[0].AsNewId();
        client.RegisterObject(nextOffer, "wl_data_offer");
        var enter = client.ReadUntil(25, "enter");
        Assert.Equal(8u, enter.Arguments[1].AsObject());
        client.SendRequest(nextOffer, "wl_data_offer", "accept", enter.Arguments[0], WireArgument.String("text/uri-list"));
        client.SendRequest(nextOffer, "wl_data_offer", "set_actions", WireArgument.UInt32(3), WireArgument.UInt32(2));
        harness.RoundTrip();
        Assert.True(harness.Seat.Drag.IsActive);

        harness.Router.ProcessEvent(KeyAt(1000, InputConstants.ButtonLeft, pressed: false));
        client.ReadUntil(25, "drop");
    }

    [Fact]
    public void XWaylandPopupPressKeepsPointerFocusWhenThePopupCloses()
    {
        using var harness = new Harness(xwayland: true);
        var client = harness.Client;
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.BindDragSource();
        var popup = harness.MapPopup(11);
        harness.Router.PlaceCursor(popup.Visible.X + 7, popup.Visible.Y + 8);
        var nudge = new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeX, 1);
        harness.Router.ProcessEvent(nudge);
        Assert.Equal(15u, client.ReadUntil(22, "enter").Arguments[1].AsObject());

        harness.Router.ProcessEvent(KeyAt(100, InputConstants.ButtonLeft, pressed: true));
        Assert.Equal(8u, client.ReadUntil(22, "enter").Arguments[1].AsObject());
        var press = client.ReadUntil(22, "button");
        Assert.Equal(1u, press.Arguments[3].AsUInt32());

        client.SendRequest(17, "xdg_popup", "destroy");
        harness.RoundTrip();
        harness.Router.ProcessEvent(nudge);
        var motion = harness.CollectUntilRoundTrip();
        Assert.Contains((22u, "motion"), motion);
        Assert.DoesNotContain(motion, e => e.ObjectId == 22 && e.EventName is "enter" or "leave" or "button");

        harness.Router.ProcessEvent(KeyAt(1400, InputConstants.ButtonLeft, pressed: false));
        var release = client.ReadUntil(22, "button");
        Assert.Equal(0u, release.Arguments[3].AsUInt32());
    }

    [Fact]
    public void DragAndDrop_IgnoresAPressSerialAfterRelease()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.BindDragSource();
        harness.ClickAt(100, 120);
        var press = harness.Client.ReadUntil(22, "button").Arguments[0].AsUInt32();
        harness.Router.ProcessEvent(KeyAt(1000, InputConstants.ButtonLeft, pressed: false));
        harness.Client.SendRequest(25, "wl_data_device", "start_drag", WireArgument.Object(26),
            WireArgument.Object(8), WireArgument.Object(0), WireArgument.UInt32(press));

        Assert.DoesNotContain((25u, "data_offer"), harness.CollectUntilRoundTrip());
    }

    [Fact]
    public void SeatBind_SendsNameThenCapabilities()
    {
        using var harness = new Harness();

        // wayland.xml: name first, then capabilities. Read in arrival order —
        // ReadUntil would discard the skipped one.
        var name = harness.NextEventOn(20);
        Assert.Equal("name", harness.Client.EventName(name));
        Assert.Equal("seat0", name.Arguments[0].AsString());
        var capabilities = harness.NextEventOn(20);
        Assert.Equal("capabilities", harness.Client.EventName(capabilities));
        Assert.Equal(3u, capabilities.Arguments[0].AsUInt32()); // pointer | keyboard
    }

    [Fact]
    public void GetKeyboard_SendsTheKeymapFileAndRepeatInfo()
    {
        using var harness = new Harness();
        harness.Client.SendRequest(20, "wl_seat", "get_keyboard", WireArgument.NewId(21));
        harness.Client.RegisterObject(21, "wl_keyboard");

        var keymap = harness.Client.ReadUntil(21, "keymap");
        Assert.Equal(1u, keymap.Arguments[0].AsUInt32()); // XKB_V1
        var size = keymap.Arguments[2].AsUInt32();
        Assert.True(size > 1000, $"keymap size {size} is too small");

        var fd = keymap.Arguments[1].AsFileDescriptor();
        var text = File.ReadAllBytes($"/proc/self/fd/{fd}");
        Assert.StartsWith("xkb_keymap", System.Text.Encoding.UTF8.GetString(text));

        var repeat = harness.Client.ReadUntil(21, "repeat_info");
        Assert.Equal(25, repeat.Arguments[0].AsInt32());
        Assert.Equal(600, repeat.Arguments[1].AsInt32());
    }

    [Fact]
    public void Click_FocusesRaisesAndActivatesTheWindow()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(20, "wl_seat", "get_keyboard", WireArgument.NewId(21));
        harness.Client.RegisterObject(21, "wl_keyboard");
        harness.RoundTrip();
        harness.Client.SendRequest(20, "wl_seat", "get_pointer", WireArgument.NewId(22));
        harness.Client.RegisterObject(22, "wl_pointer");
        harness.RoundTrip();

        // Click window A (the only window): it activates.
        harness.ClickAt(950, 530);
        var enter = harness.Client.ReadUntil(21, "enter");
        Assert.Equal(8u, enter.Arguments[1].AsObject());
        var activated = harness.Client.ReadUntil(12, "configure");
        Assert.Equal([.. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(4u)], activated.Arguments[2].AsArray().ToArray());

        // Mapping B puts it on top (always-fullscreen windows stack); a
        // click anywhere lands on B: A deactivates, B activates.
        harness.MapWindow(30, 31, 32);
        harness.ClickAt(1000, 580);
        var deactivated = harness.NextEventOn(12);
        Assert.Equal("configure", harness.Client.EventName(deactivated));
        Assert.Equal(BitConverter.GetBytes(1u), deactivated.Arguments[2].AsArray().ToArray());
        var bActivated = harness.NextEventOn(32);
        Assert.Equal("configure", harness.Client.EventName(bActivated));
        Assert.Equal([.. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(4u)], bActivated.Arguments[2].AsArray().ToArray());

        CompositorSessionTests.WaitFor(
            () => harness.Scene.Surfaces.ToArray(),
            surfaces => surfaces.Length == 2 && surfaces[^1].Id == 30);
    }

    [Fact]
    public void ChromePresses_SwallowEveryOwnRelease()
    {
        var shell = new Shell();
        using var harness = new Harness(shell: shell);
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(20, "wl_seat", "get_pointer", WireArgument.NewId(22));
        harness.Client.RegisterObject(22, "wl_pointer");
        harness.RoundTrip();

        // The cursor sits on the open settings panel's edge: a press there
        // is consumed by the chrome rather than reaching the client window.
        var (width, height) = harness.Scene.OutputSize;
        var layout = shell.ComputeBarLayout(width, height, harness.Scene.TaskWindows());
        shell.Settings.Toggle();
        var panel = shell.Settings.PanelRect(layout.Clock, width, height);
        harness.Router.PlaceCursor(panel.X + 2, panel.Y + 2);
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.ButtonLeft, InputConstants.KeyPressed));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.ButtonRight, InputConstants.KeyPressed));

        // Both presses were the chrome's, so both releases are the chrome's
        // too: each consumed button swallows its own release, and no button
        // event may reach the window under the cursor.
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.ButtonLeft, InputConstants.KeyReleased));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.ButtonRight, InputConstants.KeyReleased));
        foreach (var (objectId, eventName) in harness.CollectUntilRoundTrip())
        {
            Assert.NotEqual((22u, "button"), (objectId, eventName));
        }
    }

    [Fact]
    public void Keys_RouteToTheKeyboardFocus()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(20, "wl_seat", "get_keyboard", WireArgument.NewId(21));
        harness.Client.RegisterObject(21, "wl_keyboard");
        harness.RoundTrip();
        harness.ClickAt(950, 530);
        harness.Client.ReadUntil(21, "enter");

        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyA, InputConstants.KeyPressed));
        var key = harness.Client.ReadUntil(21, "key");
        Assert.Equal(30u, key.Arguments[2].AsUInt32());
        Assert.Equal(1u, key.Arguments[3].AsUInt32());

        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyA, InputConstants.KeyReleased));
        var released = harness.Client.ReadUntil(21, "key");
        Assert.Equal(0u, released.Arguments[3].AsUInt32());
    }

    [Fact]
    public void LostAlt_ResyncsTheClientWithoutSendingAnAltTap()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(20, "wl_seat", "get_keyboard", WireArgument.NewId(21));
        harness.Client.RegisterObject(21, "wl_keyboard");
        harness.RoundTrip();
        harness.ClickAt(950, 530);
        harness.Client.ReadUntil(21, "enter");
        harness.Client.ReadUntil(21, "modifiers");
        harness.Router.ProcessEvent(KeyAt(100, InputConstants.KeyLeftAlt, pressed: true));
        harness.Client.ReadUntil(21, "key");
        harness.Client.ReadUntil(21, "modifiers");

        harness.Router.ReleaseLostInput([InputConstants.KeyLeftAlt], resetTouchpad: false);
        var events = harness.CollectUntilRoundTrip();
        Assert.DoesNotContain((21u, "key"), events);
        Assert.Contains((21u, "leave"), events);
        Assert.Contains((21u, "enter"), events);
        Assert.Contains((21u, "modifiers"), events);
        Assert.Empty(harness.Seat.HeldKeys);
    }

    [Fact]
    public void Shift_SendsTheModifiersEvent()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(20, "wl_seat", "get_keyboard", WireArgument.NewId(21));
        harness.Client.RegisterObject(21, "wl_keyboard");
        harness.RoundTrip();
        harness.ClickAt(950, 530);
        harness.Client.ReadUntil(21, "enter");
        harness.Client.ReadUntil(21, "modifiers"); // the click's (0, 0) state

        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyLeftShift, InputConstants.KeyPressed));
        var modifiers = harness.Client.ReadUntil(21, "modifiers");
        Assert.Equal(1u, modifiers.Arguments[1].AsUInt32()); // shift = depressed bit 0
        Assert.Equal(0u, modifiers.Arguments[3].AsUInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AltF4_SendsCloseToTheFocusedWindow(bool focusPopup)
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(20, "wl_seat", "get_keyboard", WireArgument.NewId(21));
        harness.Client.RegisterObject(21, "wl_keyboard");
        harness.RoundTrip();
        if (focusPopup)
        {
            var popup = harness.MapPopup(11);
            harness.Seat.SetKeyboardFocus(popup, []);
        }
        else
        {
            harness.ClickAt(950, 530);
        }
        Assert.Equal(focusPopup ? 15u : 8u, harness.Client.ReadUntil(21, "enter").Arguments[1].AsObject());

        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyLeftAlt, InputConstants.KeyPressed));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyF4, InputConstants.KeyPressed));

        harness.Client.ReadUntil(12, "close");
    }

    [Fact]
    public void SuperEsc_RequestsQuit()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);

        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyLeftMeta, InputConstants.KeyPressed));
        Assert.False(harness.Quit);
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyEsc, InputConstants.KeyPressed));

        Assert.True(harness.Quit);
    }

    [Theory]
    [InlineData(InputConstants.KeyF1, 1)]
    [InlineData(InputConstants.KeyF2, 2)]
    [InlineData(InputConstants.KeyF10, 10)]
    [InlineData(InputConstants.KeyF11, 11)]
    [InlineData(InputConstants.KeyF12, 12)]
    public void CtrlAltFn_SwitchesToThatVt(ushort key, int vt)
    {
        using var harness = new Harness();

        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyLeftCtrl, InputConstants.KeyPressed));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyLeftAlt, InputConstants.KeyPressed));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, key, InputConstants.KeyPressed));

        Assert.Equal([vt], harness.VtSwitches);
    }

    [Fact]
    public void CtrlAltFn_IsConsumed_NotSentToClients()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(20, "wl_seat", "get_keyboard", WireArgument.NewId(21));
        harness.Client.RegisterObject(21, "wl_keyboard");
        harness.RoundTrip();
        harness.ClickAt(950, 530);
        harness.Client.ReadUntil(21, "enter");

        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyLeftCtrl, InputConstants.KeyPressed));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyLeftAlt, InputConstants.KeyPressed));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyF2, InputConstants.KeyPressed));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyF2, InputConstants.KeyReleased));

        Assert.Equal([2], harness.VtSwitches);

        // Nothing of the chord reached the client: collect every key it
        // sees until the ordinary key pressed after it — no F2 anywhere.
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyA, InputConstants.KeyPressed));
        var seen = new List<uint>();
        while (true)
        {
            var message = harness.Client.ReadUntil(21, "key");
            var code = message.Arguments[2].AsUInt32();
            if (code == InputConstants.KeyA)
            {
                break;
            }

            seen.Add(code);
        }

        Assert.DoesNotContain((uint)InputConstants.KeyF2, seen);
        Assert.Contains((uint)InputConstants.KeyLeftCtrl, seen);
    }

    [Fact]
    public void AltF4_Alone_DoesNotSwitchVt()
    {
        using var harness = new Harness();

        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyLeftAlt, InputConstants.KeyPressed));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyF4, InputConstants.KeyPressed));

        Assert.Empty(harness.VtSwitches);
    }

    [Fact]
    public void Suspended_RouterDropsEvents()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.ClickAt(950, 530);

        harness.Router.Suspended = true;
        harness.Router.PlaceCursor(10, 10);
        Assert.Equal((950, 530), harness.Router.Cursor);
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeX, 50));
        Assert.Equal((950, 530), harness.Router.Cursor);

        harness.Router.Suspended = false;
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeX, 50));
        Assert.NotEqual((950, 530), harness.Router.Cursor);
    }

    [Fact]
    public void VtSwitch_ClearsHeldKeys_SoTheChordCannotStick()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(20, "wl_seat", "get_keyboard", WireArgument.NewId(21));
        harness.Client.RegisterObject(21, "wl_keyboard");
        harness.RoundTrip();
        harness.ClickAt(950, 530);
        harness.Client.ReadUntil(21, "enter");

        // The chord that triggers a VT switch is down when the devices are
        // handed over; its releases are lost in the other session.
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyLeftCtrl, InputConstants.KeyPressed));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyLeftAlt, InputConstants.KeyPressed));
        harness.Router.ResetInputState();

        // Back from the switch: F4 alone must NOT read as Alt+F4, and the
        // client must see clean releases for everything that was held.
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyF4, InputConstants.KeyPressed));
        Assert.Empty(harness.VtSwitches);

        var released = new List<uint>();
        harness.Client.SendRequest(20, "wl_seat", "get_keyboard", WireArgument.NewId(22));
        harness.Client.RegisterObject(22, "wl_keyboard");
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyF4, InputConstants.KeyReleased));
        while (true)
        {
            var message = harness.Client.ReadUntil(21, "key");
            if (message.Arguments[3].AsUInt32() == 0)
            {
                released.Add(message.Arguments[2].AsUInt32());
            }
            else if (message.Arguments[2].AsUInt32() == InputConstants.KeyF4)
            {
                break;
            }
        }

        Assert.Contains((uint)InputConstants.KeyLeftCtrl, released);
        Assert.Contains((uint)InputConstants.KeyLeftAlt, released);
    }

    [Fact]
    public void Motion_SendsEnterMotionFrameAndLeave()
    {
        using var harness = new Harness();

        // A role-less surface keeps its natural size (window policy only
        // governs xdg toplevels), so the pointer can enter and leave it.
        harness.Client.SendRequest(4, "wl_compositor", "create_surface", WireArgument.NewId(8));
        harness.Client.RegisterObject(8, "wl_surface");
        harness.Client.SendRequest(8, "wl_surface", "attach", WireArgument.Object(7), WireArgument.Int32(0), WireArgument.Int32(0));
        harness.Client.SendRequest(8, "wl_surface", "commit");
        CompositorSessionTests.WaitFor(() => harness.Scene.Surfaces.FirstOrDefault(), value => value is { IsMapped: true });

        harness.Client.SendRequest(20, "wl_seat", "get_pointer", WireArgument.NewId(22));
        harness.Client.RegisterObject(22, "wl_pointer");
        harness.RoundTrip();

        // Move onto the surface from outside: enter then motion then frame.
        harness.Router.PlaceCursor(40, 70);
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeX, 30));
        var enter = harness.Client.ReadUntil(22, "enter");
        Assert.Equal(8u, enter.Arguments[1].AsObject());
        harness.Client.ReadUntil(22, "motion");
        harness.Client.ReadUntil(22, "frame");

        // Move off the surface: leave.
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeX, 4000));
        harness.Client.ReadUntil(22, "leave");
    }

    [Fact]
    public void Wheel_SendsAxisWithSurfaceCoordinates()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(20, "wl_seat", "get_pointer", WireArgument.NewId(22));
        harness.Client.RegisterObject(22, "wl_pointer");
        harness.RoundTrip();
        harness.Router.PlaceCursor(950, 530);
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeX, 0));
        harness.Client.ReadUntil(22, "enter");

        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeWheel, 1));
        var axis = harness.Client.ReadUntil(22, "axis");
        Assert.Equal(0u, axis.Arguments[1].AsUInt32()); // vertical
        // One detent is one notch: 10 axis units, the unit the trackpad scroll
        // policy shares.
        Assert.Equal(-10 << 8, axis.Arguments[2].AsFixed().RawValue);
        harness.Client.ReadUntil(22, "frame");
    }

    [Fact]
    public void Cursor_ClampsAtOutputEdges()
    {
        using var harness = new Harness();
        harness.Router.PlaceCursor(5, 5);

        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeX, -100));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeY, -100));
        Assert.Equal((0, 0), harness.Router.Cursor);

        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeX, 99999));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeY, 99999));
        Assert.Equal((1919, 1079), harness.Router.Cursor);
    }

    [Fact]
    public void Render_DrawsTheCursorOnTop()
    {
        using var harness = new Harness();
        var frame = new byte[1920 * 1080 * 4];

        // With the arrow at (100, 100), its top-left pixel is black.
        harness.Router.PlaceCursor(100, 100);
        harness.Scene.Render(frame, 1920, 1080, 1920 * 4, 0);
        Assert.Equal(0xFF000000u, PixelAt(frame, 1920, 100, 100));
        Assert.Equal(0xFFFFFFFFu, PixelAt(frame, 1920, 101, 102)); // the white fill

        // With the arrow elsewhere, (100, 100) is the background again.
        harness.Router.PlaceCursor(500, 500);
        harness.Scene.Render(frame, 1920, 1080, 1920 * 4, 0);
        Assert.Equal(Background.ColourAt(100, 1080), PixelAt(frame, 1920, 100, 100));
        Assert.Equal(0xFF000000u, PixelAt(frame, 1920, 500, 500));
    }

    [Fact]
    public void Unmap_SendsKeyboardLeaveAndDropsFocus()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(20, "wl_seat", "get_keyboard", WireArgument.NewId(21));
        harness.Client.RegisterObject(21, "wl_keyboard");
        harness.RoundTrip();
        harness.ClickAt(950, 530);
        harness.Client.ReadUntil(21, "enter");

        // Unmap: attach a null buffer and commit.
        harness.Client.SendRequest(8, "wl_surface", "attach", WireArgument.Object(0), WireArgument.Int32(0), WireArgument.Int32(0));
        harness.Client.SendRequest(8, "wl_surface", "commit");

        var leave = harness.Client.ReadUntil(21, "leave");
        Assert.Equal(8u, leave.Arguments[1].AsObject());
        Assert.Null(harness.Seat.KeyboardFocus);
    }

    [Fact]
    public void ShiftHeldAtClick_SendsStateAfterEnter()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(20, "wl_seat", "get_keyboard", WireArgument.NewId(21));
        harness.Client.RegisterObject(21, "wl_keyboard");
        harness.RoundTrip();

        // Shift goes down with no focus: state only. Then click.
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyLeftShift, InputConstants.KeyPressed));
        harness.ClickAt(950, 530);

        harness.Client.ReadUntil(21, "enter");
        var modifiers = harness.NextEventOn(21);
        Assert.Equal("modifiers", harness.Client.EventName(modifiers));
        Assert.Equal(1u, modifiers.Arguments[1].AsUInt32()); // shift held at enter
    }

    [Fact]
    public void Enter_CarriesKeysAlreadyHeld()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(20, "wl_seat", "get_keyboard", WireArgument.NewId(21));
        harness.Client.RegisterObject(21, "wl_keyboard");
        harness.RoundTrip();

        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyA, InputConstants.KeyPressed));
        harness.ClickAt(950, 530);

        var enter = harness.Client.ReadUntil(21, "enter");
        Assert.Equal(BitConverter.GetBytes(30u), enter.Arguments[2].AsArray().ToArray());
    }

    [Fact]
    public void Release_UnregistersTheKeyboard()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(20, "wl_seat", "get_keyboard", WireArgument.NewId(21));
        harness.Client.RegisterObject(21, "wl_keyboard");
        harness.RoundTrip();
        harness.ClickAt(950, 530);
        harness.Client.ReadUntil(21, "enter");

        harness.Client.SendRequest(21, "wl_keyboard", "release");
        harness.RoundTrip();

        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyA, InputConstants.KeyPressed));
        foreach (var (objectId, eventName) in harness.CollectUntilRoundTrip())
        {
            Assert.NotEqual((21u, "key"), (objectId, eventName));
        }
    }

    [Fact]
    public void Destroy_ClearsFocusAndNeverNamesDeadObjects()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(20, "wl_seat", "get_keyboard", WireArgument.NewId(21));
        harness.Client.RegisterObject(21, "wl_keyboard");
        harness.RoundTrip();
        harness.ClickAt(950, 530);
        harness.Client.ReadUntil(21, "enter");

        // Role objects first (wayland.xml order), then the surface.
        harness.Client.SendRequest(12, "xdg_toplevel", "destroy");
        harness.Client.SendRequest(11, "xdg_surface", "destroy");
        harness.Client.SendRequest(8, "wl_surface", "destroy");

        // The safety property: an event naming surface 8 after its delete_id
        // would kill a real libwayland client. A leave is fine (and expected)
        // while the id is still valid — just never after the delete_id.
        var events = harness.CollectUntilRoundTrip();
        var deleteIndex = events.FindIndex(e => e == (1u, "delete_id"));
        foreach (var e in events.Where(e => e.EventName is "enter" or "leave"))
        {
            Assert.True(
                deleteIndex < 0 || events.IndexOf(e) < deleteIndex,
                $"{e.EventName} arrived after the surface's delete_id");
        }

        Assert.Null(harness.Seat.KeyboardFocus);
    }

    [Fact]
    public void PointerFrame_IsSuppressedBeforeVersion5()
    {
        using var harness = new Harness(seatVersion: 4);
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(20, "wl_seat", "get_pointer", WireArgument.NewId(22));
        harness.Client.RegisterObject(22, "wl_pointer");
        harness.RoundTrip();

        harness.Router.PlaceCursor(930, 530);
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeX, 20));
        harness.Client.ReadUntil(22, "motion");

        foreach (var (objectId, eventName) in harness.CollectUntilRoundTrip())
        {
            Assert.NotEqual((22u, "frame"), (objectId, eventName));
        }
    }

    [Fact]
    public void Touchpad_FirstFramePlacesWithoutMoving()
    {
        using var harness = new Harness();
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtSlot, 0));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtTrackingId, 7));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionX, 500));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionY, 300));
        Assert.Equal((0, 0), harness.Router.Cursor);
    }

    [Fact]
    public void Touchpad_SecondFrameMovesByDelta()
    {
        using var harness = new Harness();
        harness.Router.PlaceCursor(100, 100); // room below the top edge
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtSlot, 0));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtTrackingId, 7));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionX, 500));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionY, 300));

        // The pad reports 93 device units per millimetre and the policy is
        // 6 logical pixels per millimetre: 310 units (3.3 mm) = 20 pixels.
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionX, 810));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionY, 610));
        Assert.Equal((120, 120), harness.Router.Cursor);
    }

    [Fact]
    public void Touchpad_FingerUpStopsMotionAndStrayCoordsAreIgnored()
    {
        using var harness = new Harness();
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtSlot, 0));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtTrackingId, 7));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionX, 500));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionY, 300));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtTrackingId, -1));

        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionX, 900));
        Assert.Equal((0, 0), harness.Router.Cursor);
    }

    [Fact]
    public void Touchpad_TwoFingersScrollInsteadOfMovingThePointer()
    {
        using var harness = new Harness();
        harness.Router.PlaceCursor(100, 100);

        // Finger A on slot 0 at (500, 300); finger B on slot 1 at (10, 10).
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtSlot, 0));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtTrackingId, 7));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionX, 500));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionY, 300));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtSlot, 1));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtTrackingId, 8));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionX, 10));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionY, 10));

        // Both fingers travel: with the pair down this is a scroll, and the
        // pointer stays exactly where it was (the engine's delta accounting
        // is pinned in TouchpadGesturesTests).
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtSlot, 0));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionX, 520));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtSlot, 1));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionY, 30));
        Assert.Equal((100, 100), harness.Router.Cursor);
    }

    [Fact]
    public void Touchpad_PhysicalRightClickIgnoresMovementThroughFingerLift()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(20, "wl_seat", "get_pointer", WireArgument.NewId(22));
        harness.Client.RegisterObject(22, "wl_pointer");
        harness.RoundTrip();
        harness.Router.PlaceCursor(950, 530);

        Touch(InputConstants.AbsMtSlot, 0, 100);
        Touch(InputConstants.AbsMtTrackingId, 7, 100);
        Touch(InputConstants.AbsMtPositionY, 300, 100);
        Touch(InputConstants.AbsMtSlot, 1, 110);
        Touch(InputConstants.AbsMtTrackingId, 8, 110);
        Touch(InputConstants.AbsMtPositionY, 300, 110);

        harness.Router.ProcessEvent(KeyAt(120, InputConstants.ButtonLeft, true), touchpad: true);
        var press = harness.Client.ReadUntil(22, "button");
        Assert.Equal((uint)InputConstants.ButtonRight, press.Arguments[2].AsUInt32());
        Assert.Equal(1u, press.Arguments[3].AsUInt32());
        Touch(InputConstants.AbsMtPositionY, 440, 130);
        Touch(InputConstants.AbsMtTrackingId, -1, 140);
        Assert.DoesNotContain(harness.CollectUntilRoundTrip(), e => e.Item1 == 22 && e.Item2 == "axis");
        harness.Router.ProcessEvent(KeyAt(150, InputConstants.ButtonLeft, false), touchpad: true);
        var release = harness.Client.ReadUntil(22, "button");
        Assert.Equal((uint)InputConstants.ButtonRight, release.Arguments[2].AsUInt32());
        Assert.Equal(0u, release.Arguments[3].AsUInt32());

        Touch(InputConstants.AbsMtSlot, 0, 160);
        Touch(InputConstants.AbsMtPositionY, 610, 160);
        Touch(InputConstants.AbsMtTrackingId, -1, 170);
        Assert.Equal((950, 530), harness.Router.Cursor);
        Assert.DoesNotContain(harness.CollectUntilRoundTrip(), e =>
            e.Item1 == 22 && e.Item2 is "motion" or "axis" or "button");

        Touch(InputConstants.AbsMtTrackingId, 9, 200);
        Touch(InputConstants.AbsMtPositionY, 300, 200);
        Touch(InputConstants.AbsMtPositionY, 610, 210);
        Assert.Equal((950, 550), harness.Router.Cursor);

        void Touch(ushort code, int value, uint timeMs) =>
            harness.Router.ProcessEvent(At(timeMs, InputConstants.EventAbsolute, code, value), touchpad: true);
    }

    [Fact]
    public void Touchpad_TapDrag_ReleasesOntoItsPressTargetOnReset()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(20, "wl_seat", "get_pointer", WireArgument.NewId(22));
        harness.Client.RegisterObject(22, "wl_pointer");
        harness.RoundTrip();
        harness.Router.PlaceCursor(950, 530);

        // A quick tap on the window (click 1), then a second touch that
        // drags: the drag's press goes to the window under the pointer.
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtSlot, 0));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtTrackingId, 7));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionX, 500));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionY, 300));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtTrackingId, -1));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtTrackingId, 7));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionX, 500));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionY, 300));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionX, 560));

        // The tap's click (press+release) and the drag's press are on the
        // wire; the drag's release comes from the reset below.
        var firstPress = harness.Client.ReadUntil(22, "button");
        Assert.Equal(1u, firstPress.Arguments[3].AsUInt32()); // pressed
        harness.Client.ReadUntil(22, "button");
        var dragPress = harness.Client.ReadUntil(22, "button");
        Assert.Equal(1u, dragPress.Arguments[3].AsUInt32());

        // A VT switch with the drag held must release onto the same surface,
        // not wherever the cursor happens to be.
        harness.Router.ResetInputState();
        var dragRelease = harness.Client.ReadUntil(22, "button");
        Assert.Equal(0u, dragRelease.Arguments[3].AsUInt32()); // released
    }

    [Fact]
    public void Touchpad_TwoFingerScroll_SendsAxisAtPointerRate()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(20, "wl_seat", "get_pointer", WireArgument.NewId(22));
        harness.Client.RegisterObject(22, "wl_pointer");
        harness.RoundTrip();
        harness.Router.PlaceCursor(950, 530);

        // One finger of a pair travels 310 units of Y: the mean over the two
        // contacts is 155 raw units (1.7 mm), the scroll policy is 3 axis
        // units per millimetre, so 5; and fingers down scroll down
        // (positive), unlike the wheel's sign.
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtSlot, 0));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtTrackingId, 7));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionX, 500));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionY, 300));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtSlot, 1));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtTrackingId, 8));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionX, 600));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionY, 300));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtSlot, 0));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventAbsolute, InputConstants.AbsMtPositionY, 610));

        harness.Client.ReadUntil(22, "enter");
        var axis = harness.Client.ReadUntil(22, "axis");
        Assert.Equal(0u, axis.Arguments[1].AsUInt32()); // vertical
        Assert.Equal(5 << 8, axis.Arguments[2].AsFixed().RawValue);
        Assert.Equal((950, 530), harness.Router.Cursor);
    }

    [Fact]
    public void TouchButtonCodes_AreNotKeyboardKeys()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(20, "wl_seat", "get_keyboard", WireArgument.NewId(21));
        harness.Client.RegisterObject(21, "wl_keyboard");
        harness.RoundTrip();
        harness.ClickAt(950, 530);
        harness.Client.ReadUntil(21, "enter");

        // BTN_TOOL_FINGER (325) and BTN_TOUCH (330) are touch state.
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, 325, InputConstants.KeyPressed));
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, 330, InputConstants.KeyPressed));
        foreach (var (objectId, eventName) in harness.CollectUntilRoundTrip())
        {
            Assert.NotEqual((21u, "key"), (objectId, eventName));
        }
    }

    private static uint PixelAt(byte[] frame, int width, int x, int y)
    {
        return MemoryMarshal.Cast<byte, uint>(frame.AsSpan())[(y * width) + x];
    }


    // --- Disable while typing -------------------------------------------

    /// <summary>An evdev event at a chosen millisecond (for the typing clock).</summary>
    private static InputEvent At(uint timeMs, ushort type, ushort code, int value) =>
        new(timeMs / 1000, (timeMs % 1000) * 1000, type, code, value);

    /// <summary>A key event on the keyboard at a chosen millisecond.</summary>
    private static InputEvent KeyAt(uint timeMs, ushort code, bool pressed) =>
        At(timeMs, InputConstants.EventKey, code, pressed ? InputConstants.KeyPressed : InputConstants.KeyReleased);

    /// <summary>Drags one finger from (500, 300) to (500 + dx, 300 + dy).</summary>
    private static void Swipe(InputRouter router, uint timeMs, int dx, int dy)
    {
        router.ProcessEvent(At(timeMs, InputConstants.EventAbsolute, InputConstants.AbsMtSlot, 0));
        router.ProcessEvent(At(timeMs, InputConstants.EventAbsolute, InputConstants.AbsMtTrackingId, 7));
        router.ProcessEvent(At(timeMs, InputConstants.EventAbsolute, InputConstants.AbsMtPositionX, 500));
        router.ProcessEvent(At(timeMs, InputConstants.EventAbsolute, InputConstants.AbsMtPositionY, 300));
        router.ProcessEvent(At(timeMs + 20, InputConstants.EventAbsolute, InputConstants.AbsMtPositionX, 500 + dx));
        router.ProcessEvent(At(timeMs + 20, InputConstants.EventAbsolute, InputConstants.AbsMtPositionY, 300 + dy));
        router.ProcessEvent(At(timeMs + 40, InputConstants.EventAbsolute, InputConstants.AbsMtTrackingId, InputConstants.TrackingIdUp));
    }

    [Fact]
    public void Typing_KeepsTheTrackpadOffUntilTheWindowPasses()
    {
        using var harness = new Harness();
        harness.Router.PlaceCursor(200, 200);

        // Typing at t=1000 makes the pad inert: a palm swipe right after
        // must not move the cursor or click.
        harness.Router.ProcessEvent(KeyAt(1000, InputConstants.KeyA, pressed: true));
        harness.Router.ProcessEvent(KeyAt(1050, InputConstants.KeyA, pressed: false));
        Swipe(harness.Router, 1100, dx: 310, dy: 310);
        Assert.Equal((200, 200), harness.Router.Cursor);

        // Past the 500 ms window a fresh touch moves again: 310 units is
        // 3.3 mm, and the policy is 6 pixels per millimetre.
        Swipe(harness.Router, 1800, dx: 310, dy: 310);
        Assert.Equal((220, 220), harness.Router.Cursor);
    }

    [Fact]
    public void Typing_GrazeDoesNotClick()
    {
        using var harness = new Harness();
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(20, "wl_seat", "get_pointer", WireArgument.NewId(22));
        harness.Client.RegisterObject(22, "wl_pointer");
        harness.RoundTrip();
        harness.Router.PlaceCursor(950, 530);

        // A quick graze while typing is a tap by timing alone; the typing
        // window must swallow it.
        harness.Router.ProcessEvent(KeyAt(1000, InputConstants.KeyA, pressed: true));
        Swipe(harness.Router, 1010, dx: 20, dy: 0);
        Assert.DoesNotContain((22u, "button"), harness.CollectUntilRoundTrip());

        // The same graze past the window is an ordinary tap and clicks.
        Swipe(harness.Router, 2000, dx: 20, dy: 0);
        Assert.Contains((22u, "button"), harness.CollectUntilRoundTrip());
    }

    internal sealed class Harness : IDisposable
    {
        private readonly DisplayServer _server;
        private readonly string _poolFile;

        public Harness(uint seatVersion = 7, Shell? shell = null, bool xwayland = false, bool physicalKeyboard = true)
        {
            Scene = new Scene();
            Seat = new SeatState
            {
                HasKeyboardDevice = physicalKeyboard,
                HasOnScreenKeyboard = shell is not null,
                HasPointerDevice = true,
            };
            Router = new InputRouter(Scene, Seat, () => Quit = true, shell, switchVt: vt => VtSwitches.Add(vt));
            var socketPath = Path.Combine(Path.GetTempPath(), $"atomic-test-{Guid.NewGuid():N}");
            var factory = new CompositorHandlerFactory(Scene, Seat, includeXwaylandProtocols: xwayland);
            _server = new DisplayServer(socketPath, factory.Globals, factory);
            _server.Start();
            Client = new TestClient(_server.SocketPath);
            CompositorSessionTests.Handshake(Client);
            (Content, _poolFile) = CompositorSessionTests.SetupShm(Client);
            Client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(4), WireArgument.String("wl_seat"), WireArgument.UInt32(seatVersion), WireArgument.NewId(20));
            Client.RegisterObject(20, "wl_seat");
        }

        public Scene Scene { get; }

        public SeatState Seat { get; }

        public InputRouter Router { get; }

        public TestClient Client { get; }

        public byte[] Content { get; }

        public bool Quit { get; private set; }

        public List<int> VtSwitches { get; } = [];

        public void BindXdg()
        {
            Client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(7), WireArgument.String("xdg_wm_base"), WireArgument.UInt32(6), WireArgument.NewId(10));
            Client.RegisterObject(10, "xdg_wm_base");
        }

        public void BindDragSource()
        {
            Client.SendRequest(20, "wl_seat", "get_pointer", WireArgument.NewId(22));
            Client.RegisterObject(22, "wl_pointer");
            Client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(6), WireArgument.String("wl_data_device_manager"),
                WireArgument.UInt32(3), WireArgument.NewId(24));
            Client.RegisterObject(24, "wl_data_device_manager");
            Client.SendRequest(24, "wl_data_device_manager", "get_data_device", WireArgument.NewId(25), WireArgument.Object(20));
            Client.RegisterObject(25, "wl_data_device");
            Client.SendRequest(24, "wl_data_device_manager", "create_data_source", WireArgument.NewId(26));
            Client.RegisterObject(26, "wl_data_source");
            Client.SendRequest(26, "wl_data_source", "offer", WireArgument.String("text/uri-list"));
            RoundTrip();
        }

        /// <summary>Maps a window through the full dance (policy slot by map order).</summary>
        public void MapWindow(uint surfaceId, uint xdgSurfaceId, uint toplevelId)
        {
            Client.SendRequest(4, "wl_compositor", "create_surface", WireArgument.NewId(surfaceId));
            Client.RegisterObject(surfaceId, "wl_surface");
            Client.SendRequest(10, "xdg_wm_base", "get_xdg_surface", WireArgument.NewId(xdgSurfaceId), WireArgument.Object(surfaceId));
            Client.RegisterObject(xdgSurfaceId, "xdg_surface");
            Client.SendRequest(xdgSurfaceId, "xdg_surface", "get_toplevel", WireArgument.NewId(toplevelId));
            Client.RegisterObject(toplevelId, "xdg_toplevel");
            Client.SendRequest(surfaceId, "wl_surface", "commit");
            Client.ReadUntil(toplevelId, "configure");
            var configure = Client.ReadUntil(xdgSurfaceId, "configure");
            Client.SendRequest(xdgSurfaceId, "xdg_surface", "ack_configure", WireArgument.UInt32(configure.Arguments[0].AsUInt32()));
            Client.SendRequest(surfaceId, "wl_surface", "attach", WireArgument.Object(7), WireArgument.Int32(0), WireArgument.Int32(0));
            Client.SendRequest(surfaceId, "wl_surface", "commit");
            CompositorSessionTests.WaitFor(
                () => Scene.Surfaces.FirstOrDefault(s => s.Id == surfaceId),
                value => value is { IsMapped: true });
        }

        public SurfaceHandler MapPopup(uint parentXdgSurfaceId)
        {
            Client.SendRequest(10, "xdg_wm_base", "create_positioner", WireArgument.NewId(14));
            Client.RegisterObject(14, "xdg_positioner");
            Client.SendRequest(14, "xdg_positioner", "set_size", WireArgument.Int32(64), WireArgument.Int32(64));
            Client.SendRequest(14, "xdg_positioner", "set_anchor_rect",
                WireArgument.Int32(4), WireArgument.Int32(4), WireArgument.Int32(4), WireArgument.Int32(4));
            Client.SendRequest(4, "wl_compositor", "create_surface", WireArgument.NewId(15));
            Client.RegisterObject(15, "wl_surface");
            Client.SendRequest(10, "xdg_wm_base", "get_xdg_surface", WireArgument.NewId(16), WireArgument.Object(15));
            Client.RegisterObject(16, "xdg_surface");
            Client.SendRequest(16, "xdg_surface", "get_popup", WireArgument.NewId(17), WireArgument.Object(parentXdgSurfaceId), WireArgument.Object(14));
            Client.RegisterObject(17, "xdg_popup");
            Client.SendRequest(15, "wl_surface", "commit");
            var configure = Client.ReadUntil(16, "configure");
            Client.SendRequest(16, "xdg_surface", "ack_configure", configure.Arguments[0]);
            Client.SendRequest(15, "wl_surface", "attach", WireArgument.Object(7), WireArgument.Int32(0), WireArgument.Int32(0));
            Client.SendRequest(15, "wl_surface", "commit");
            return CompositorSessionTests.WaitFor(() => Scene.Surfaces.FirstOrDefault(surface => surface.Id == 15),
                surface => surface is { IsMapped: true })!;
        }

        /// <summary>Moves the cursor to the point and clicks there.</summary>
        public void ClickAt(int x, int y)
        {
            Router.PlaceCursor(x, y);
            Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.ButtonLeft, InputConstants.KeyPressed));
        }

        /// <summary>A sync round trip, so the server has created pending objects.</summary>
        public void RoundTrip()
        {
            Client.SendRequest(1, "wl_display", "sync", WireArgument.NewId(90));
            Client.RegisterObject(90, "wl_callback");
            Client.ReadUntil(90, "done");
        }

        /// <summary>Drains events until the sync done, keeping what arrived.</summary>
        public List<(uint ObjectId, string EventName)> CollectUntilRoundTrip()
        {
            Client.SendRequest(1, "wl_display", "sync", WireArgument.NewId(91));
            Client.RegisterObject(91, "wl_callback");
            var seen = new List<(uint, string)>();
            while (true)
            {
                var message = Client.ReadEvent();
                if (message.ObjectId == 91 && Client.EventName(message) == "done")
                {
                    return seen.Select(entry => (entry.Item1, entry.Item2)).ToList();
                }

                seen.Add((message.ObjectId, Client.EventName(message)));
            }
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

        public void Dispose()
        {
            Client.Dispose();
            _server.Dispose();
            File.Delete(_poolFile);
        }
    }
}
