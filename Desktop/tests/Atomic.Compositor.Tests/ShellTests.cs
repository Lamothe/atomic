using System.Runtime.InteropServices;
using Atomic.Desktop.Input;
using Atomic.Desktop.Protocol;
using Atomic.Desktop.Server;

namespace Atomic.Desktop.Compositor.Tests;

/// <summary>
/// The Windows 11 style shell over a real socket: windows land above the
/// taskbar, the taskbar's pinned and task buttons are clickable,
/// binding keys never leak to clients, and windows wear no chrome of their
/// own. Super opens the desktop dashboard.
/// </summary>
public class ShellTests
{
    private static uint PixelAt(byte[] buffer, int stride, int x, int y) =>
        MemoryMarshal.Read<uint>(buffer.AsSpan((y * stride) + (x * 4)));

    private static PinnedLauncher Pin(string name, string[] matchKeys, string[]? argv = null) =>
        new(name, $"{name.ToLowerInvariant()}.desktop", matchKeys, argv ?? matchKeys, null, null);

    [Fact]
    public void MapWindow_FillsTheOutput()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Hello");

        var surface = harness.MappedSurface(8);
        Assert.Equal((0, 0), surface.Position);
        Assert.True(surface.Position.Y + surface.Height <= harness.Scene.OutputSize.Height,
            $"window bottom at y={surface.Position.Y + surface.Height}");

        // Park the cursor away: its sprite would otherwise overwrite the
        // sampled pixel now that windows start at the origin.
        harness.Router.PlaceCursor(500, 500);
        var render = harness.RenderFrame();
        Assert.Equal(harness.ContentPixel, PixelAt(render, 1920 * 4, surface.Position.X + 2, surface.Position.Y + 2));
    }

    [Fact]
    public void FocusedWindow_WearsNoChrome()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Hello");
        var surface = harness.MappedSurface(8);
        harness.ClickAt(surface.Position.X + 2, surface.Position.Y + 2);

        // Focused or not, the window's content is all there is: no border
        // or frame is drawn over or around it. The sample point sits on the
        // window's left edge, where the old accent border used to live.
        var render = harness.RenderFrame();
        Assert.Equal(harness.ContentPixel, PixelAt(render, 1920 * 4, 0, surface.Position.Y + 2));
    }

    [Fact]
    public void BarTask_ShowsTheWindowTitle()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Hello");
        harness.MapWindow(30, 31, 32);

        var tasks = harness.Scene.TaskWindows();
        Assert.Equal(["Hello", "Window"], tasks.Select(t => t.Label));
    }

    [Fact]
    public void Taskbar_ClickThatStartsDuringTheSlideActivatesTheVisibleButton()
    {
        using var harness = new Harness(animateShell: true);
        var windows = new FakeWindowRegistry();
        harness.Shell.Windows = windows;
        harness.Shell.Pinned = [Pin("Example", ["example"])];
        long now = 0;
        harness.Scene.Now = () => now;
        harness.RevealDock();
        harness.RenderFrame();

        now = 80;
        harness.RenderFrame();
        var button = Assert.Single(harness.Shell.LastBarLayout!.Pinned).Rect;
        var y = Math.Min(button.Y + button.H / 2, harness.Scene.OutputSize.Height - 1);
        harness.Router.PlaceCursor(button.X + button.W / 2, y);
        harness.Press(InputConstants.ButtonLeft);

        now = 160;
        harness.RenderFrame();
        harness.Release(InputConstants.ButtonLeft);

        Assert.Equal(["example"], Assert.Single(windows.Launched));
    }

    [Fact]
    public void TaskButton_FocusesAndRaisesTheWindow()
    {
        using var harness = new Harness();

        harness.MapWindow(8, 11, 12, title: "Hello");
        var surface = harness.MappedSurface(8);

        var layout = harness.Shell.ComputeBarLayout(1920, 1080, harness.Scene.TaskWindows());
        var rect = layout.Tasks.Single().Rect;
        harness.ClickAt(rect.X + (rect.W / 2), rect.Y + (rect.H / 2));

        Assert.Equal(surface, harness.Seat.KeyboardFocus);
    }

    [Fact]
    public void AltTab_SwitchesBetweenWindowsWithTheSameAppIdAndTitle()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "New Tab", appId: "google-chrome");
        harness.MapWindow(30, 31, 32, title: "New Tab", appId: "google-chrome");
        var first = harness.MappedSurface(8);
        var second = harness.MappedSurface(30);

        harness.ClickAt(20, 20);
        Assert.Same(second, harness.Seat.KeyboardFocus);

        void Switch()
        {
            harness.Press(InputConstants.KeyLeftAlt);
            harness.Press(InputConstants.KeyTab);
            harness.Release(InputConstants.KeyTab);
            harness.Release(InputConstants.KeyLeftAlt);
        }

        Switch();
        Assert.Same(first, harness.Seat.KeyboardFocus);
        Switch();
        Assert.Same(second, harness.Seat.KeyboardFocus);
    }

    [Fact]
    public void AltF4_ClosesTheWindowWithoutLeakingTheKey()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Hello");
        var surface = harness.MappedSurface(8);
        harness.ClickAt(surface.Position.X + 2, surface.Position.Y + 2);
        harness.OpenKeyboard();
        harness.CollectUntilRoundTrip();

        harness.Press(InputConstants.KeyLeftAlt);
        harness.Press(InputConstants.KeyF4);
        harness.Release(InputConstants.KeyF4);
        harness.Release(InputConstants.KeyLeftAlt);

        var events = harness.DrainUntilRoundTrip();
        Assert.DoesNotContain(events, e => harness.Client.EventName(e) == "key" && e.Arguments[2].AsUInt32() is 62 or 70);

        // Closing is the client's move: the compositor asks, the client obeys.
        Assert.Contains(events, e => e.ObjectId == 12 && harness.Client.EventName(e) == "close");
    }

    [Fact]
    public void ChromePressAndRelease_NeverReachAWindow()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Hello");
        harness.OpenPointer();
        harness.CollectUntilRoundTrip();

        // A full click on a task button: consumed both ways.
        var layout = harness.Shell.ComputeBarLayout(1920, 1080, harness.Scene.TaskWindows());
        var rect = layout.Tasks.Single().Rect;
        harness.ClickAt(rect.X + (rect.W / 2), rect.Y + (rect.H / 2));
        Assert.DoesNotContain(harness.CollectUntilRoundTrip(), e => e.EventName == "button");
    }

    [Fact]
    public void DismissingPopups_UnmapsThemAndSendsPopupDone()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Hello");
        harness.MapPopup(parentXdgSurfaceId: 11, popupSurfaceId: 15, popupXdgSurfaceId: 16, popupId: 13);
        var surface = harness.MappedSurface(8);

        harness.Scene.DismissDescendantPopups(surface);

        Assert.False(harness.MappedSurface(15).IsMapped);
        Assert.Equal("popup_done", harness.Client.EventName(harness.Client.ReadUntil(13, "popup_done")));
    }

    [Fact]
    public void GrabbedPopupPress_KeepsKeyboardFocusOnTheParentWindow()
    {
        // A mouse press on a menu item must not move keyboard focus off the
        // toplevel: that deactivates the window and the client closes its menu
        // before the release arrives. Keyboard Enter works because focus stays.
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Menu host");
        var parent = harness.MappedSurface(8);
        harness.OpenPointer();
        harness.CollectUntilRoundTrip();

        // The grab needs a real press serial the client received (the menu
        // button press that opens it).
        harness.ClickAt(950, 530);
        var pressSerial = harness.Client.ReadUntil(22, "button").Arguments[0].AsUInt32();
        harness.MapPopup(parentXdgSurfaceId: 11, popupSurfaceId: 15, popupXdgSurfaceId: 16, popupId: 13, grab: true, grabSerial: pressSerial);
        var popup = harness.MappedSurface(15);
        Assert.Same(parent, harness.Seat.KeyboardFocus);

        var centre = (popup.Visible.X + popup.Visible.W / 2, popup.Visible.Y + popup.Visible.H / 2);
        harness.Router.PlaceCursor(centre.Item1, centre.Item2);
        harness.Press(InputConstants.ButtonLeft);

        // The popup takes the press and keyboard focus, but its parent window
        // is never deactivated: the menu must survive until the release.
        Assert.Same(popup, harness.Seat.KeyboardFocus);
        Assert.True(parent.XdgRole!.Toplevel!.Activated);
        harness.Release(InputConstants.ButtonLeft);

        // Leaving the menu for an unrelated window deactivates the parent
        // window too, not just the popup's (non-toplevel) role.
        harness.MapWindow(30, 31, 32, title: "Other");
        harness.Seat.SetKeyboardFocus(harness.MappedSurface(30), []);
        Assert.False(parent.XdgRole!.Toplevel!.Activated);
    }

    [Fact]
    public void UngrabbedPopupClick_KeepsKeyboardFocusOnTheWindow()
    {
        // A plain menu popup takes no grab, so it must not take keyboard
        // focus either: the keyboard leave that follows reaches the toplevel,
        // which Chrome reads as the window losing focus and closes the menu
        // before the click's release arrives.
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Host");
        harness.MapPopup(parentXdgSurfaceId: 11, popupSurfaceId: 15, popupXdgSurfaceId: 16, popupId: 13);
        var window = harness.MappedSurface(8);
        var popup = harness.MappedSurface(15);
        harness.OpenKeyboard();
        harness.OpenPointer();
        harness.CollectUntilRoundTrip();

        harness.Router.PlaceCursor(window.Visible.X + 5, window.Visible.Y + 5);
        harness.Press(InputConstants.ButtonLeft);
        harness.Release(InputConstants.ButtonLeft);
        harness.CollectUntilRoundTrip();
        Assert.Equal(8u, harness.Seat.KeyboardFocus?.Id);

        harness.Router.PlaceCursor(popup.Visible.X + (popup.Visible.W / 2), popup.Visible.Y + (popup.Visible.H / 2));
        harness.Scene.Raise(popup);
        harness.Press(InputConstants.ButtonLeft);
        Assert.Equal(15u, harness.Seat.PointerFocus?.Id);

        Assert.Equal(8u, harness.Seat.KeyboardFocus?.Id);
        Assert.DoesNotContain(
            harness.DrainUntilRoundTrip(),
            e => e.ObjectId == 21 && harness.Client.EventName(e) is "enter" or "leave");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UngrabbedPopupChildPress_PreservesWindowFocus(bool parentless)
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Host");
        harness.OpenKeyboard();
        harness.OpenPointer();
        harness.ClickAt(950, 530);
        harness.CollectUntilRoundTrip();
        harness.MapPopup(parentless ? 0u : 11u, 15, 16, 13);
        var client = harness.Client;
        client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(2), WireArgument.String("wl_subcompositor"), WireArgument.UInt32(1), WireArgument.NewId(40));
        client.RegisterObject(40, "wl_subcompositor");
        client.SendRequest(4, "wl_compositor", "create_surface", WireArgument.NewId(41));
        client.RegisterObject(41, "wl_surface");
        client.SendRequest(40, "wl_subcompositor", "get_subsurface", WireArgument.NewId(42), WireArgument.Object(41), WireArgument.Object(15));
        client.RegisterObject(42, "wl_subsurface");
        client.SendRequest(41, "wl_surface", "attach", WireArgument.Object(7), WireArgument.Int32(0), WireArgument.Int32(0));
        client.SendRequest(41, "wl_surface", "commit");
        client.SendRequest(15, "wl_surface", "commit");
        harness.CollectUntilRoundTrip();
        var child = harness.MappedSurface(41);
        harness.Router.PlaceCursor(child.Position.X, child.Position.Y);
        harness.Press(InputConstants.ButtonLeft);
        Assert.Same(child, harness.Seat.PointerFocus);
        Assert.Equal(8u, harness.Seat.KeyboardFocus?.Id);
        Assert.DoesNotContain(harness.DrainUntilRoundTrip(), e => e.ObjectId == 21 && harness.Client.EventName(e) is "enter" or "leave");
    }

    [Fact]
    public void ParentlessPopupPress_LeavesKeyboardFocusAlone()
    {
        // xdg-shell allows get_popup with a null parent, and such a popup can
        // never be grabbed (a grab needs a root toplevel). Pressing it must
        // leave keyboard focus where it was rather than moving focus onto the
        // popup, which is the same failure as the ungrabbed-menu click.
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Host");
        harness.OpenKeyboard();
        harness.OpenPointer();
        harness.CollectUntilRoundTrip();

        harness.ClickAt(950, 530);
        harness.CollectUntilRoundTrip();
        Assert.Equal(8u, harness.Seat.KeyboardFocus?.Id);

        harness.MapPopup(parentXdgSurfaceId: 0, popupSurfaceId: 15, popupXdgSurfaceId: 16, popupId: 13);
        var popup = harness.MappedSurface(15);
        harness.Router.PlaceCursor(popup.Visible.X + (popup.Visible.W / 2), popup.Visible.Y + (popup.Visible.H / 2));
        harness.Scene.Raise(popup);
        harness.Press(InputConstants.ButtonLeft);

        Assert.Equal(15u, harness.Seat.PointerFocus?.Id);
        Assert.Equal(8u, harness.Seat.KeyboardFocus?.Id);
        Assert.DoesNotContain(
            harness.DrainUntilRoundTrip(),
            e => e.ObjectId == 21 && harness.Client.EventName(e) is "enter" or "leave");
    }

    [Fact]
    public void ChromePress_SwallowsOnlyItsOwnButtonRelease()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Hello");
        var surface = harness.MappedSurface(8);
        harness.OpenPointer();
        harness.CollectUntilRoundTrip();

        // Left press on the window (delivered), right press on the taskbar
        // (consumed), then the left release: it still belongs to the window.
        harness.Router.PlaceCursor(surface.Position.X + 2, surface.Position.Y + 2);
        harness.Press(InputConstants.ButtonLeft);
        harness.RevealDock();
        harness.Router.PlaceCursor(harness.Scene.OutputSize.Width / 2,
            harness.Scene.OutputSize.Height - (Shell.BarHeight / 2));
        harness.Press(InputConstants.ButtonRight);
        harness.Release(InputConstants.ButtonLeft);

        var buttons = harness.DrainUntilRoundTrip()
            .Where(e => harness.Client.EventName(e) == "button")
            .ToList();
        Assert.Equal(2, buttons.Count);
        Assert.All(buttons, e => Assert.Equal((uint)InputConstants.ButtonLeft, e.Arguments[2].AsUInt32()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NotificationClick_RestoresTheSendingWindowUnlessDismissed(bool dismiss)
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, appId: "org.example.Mail");
        harness.MapWindow(30, 31, 32, appId: "org.example.Editor");
        var mail = harness.MappedSurface(8);
        var editor = harness.MappedSurface(30);
        harness.Scene.Minimize(mail);
        harness.Router.FocusNewWindow(editor);
        var actions = new List<uint>();
        var key = harness.Shell.Notifications.Show(default, "Mail", "New message", "", 0,
            source: new("org.example.Mail.desktop", Environment.ProcessId), defaultAction: actions.Add);

        var width = harness.Scene.OutputSize.Width;
        var x = width / 2 + (dismiss ? 200 : 0);
        harness.ClickAt(x, 40);

        Assert.False(harness.Shell.Notifications.Hit(width, x, 40));
        Assert.Equal(dismiss, mail.Hidden);
        Assert.Same(dismiss ? editor : mail, harness.Seat.KeyboardFocus);
        Assert.Equal(dismiss ? [] : [key.Number], actions);
    }

    [Fact]
    public void DockMenu_OrdersActionsWithNonInteractiveSeparators()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12);
        var window = harness.MappedSurface(8);
        var menu = DockMenu.Create(new Rect(200, 500, 40, 40), 800, [window],
            startupId: "test.desktop", removePinId: "test.desktop", canQuit: true, tileWindow: window);
        var x = menu.Bounds.X + menu.Bounds.W / 2;
        var y = menu.Bounds.Y;

        Assert.Equal(WindowDock.Left, menu.HitTileChoice(x, y + 18));
        Assert.Equal(WindowDock.Right, menu.HitTileChoice(x, y + 54));
        Assert.Equal(default, menu.HoverBounds((x, y + 76)));
        Assert.False(menu.HitRemovePin(x, y + 76));
        Assert.True(menu.HitRemovePin(x, y + 99));
        Assert.True(menu.HitStartup(x, y + 135));
        Assert.True(menu.HitStartFullscreen(x, y + 171));
        Assert.Equal(default, menu.HoverBounds((x, y + 193)));
        Assert.False(menu.HitClose(x, y + 193));
        Assert.True(menu.HitClose(x, y + 216));
        Assert.True(menu.HitQuit(x, y + 252));
        Assert.Equal(270, menu.Bounds.H);

        const int stride = 800 * 4;
        var frame = new byte[stride * 500];
        menu.Draw(frame, stride, scale: 1, pointer: (x, y + 76));
        foreach (var separatorY in new[] { y + 76, y + 193 })
        {
            Assert.Equal(0xFF4B4D56u, PixelAt(frame, stride, x, separatorY));
            Assert.Equal(0xFF23242Au, PixelAt(frame, stride, x, separatorY - 1));
        }
    }

    [Fact]
    public void FullscreenControlsSlideIntoPlaceAndRepaintTheirHoverLabels()
    {
        using var harness = new Harness(animateShell: true);
        long now = 0;
        harness.Scene.Now = () => now;
        harness.MapWindow(8, 11, 12);
        var window = harness.MappedSurface(8).XdgRole!.Toplevel!;
        harness.Router.PlaceCursor(24, 100);
        var (width, height) = harness.Scene.OutputSize;
        var controls = FullscreenControls.Layout(width, FullscreenControls.Margin);
        var (exitX, y) = Centre(controls.ExitButton);
        var (quitX, _) = Centre(controls.QuitButton);
        var stride = width * 4;
        Span<DamageRect> damage = stackalloc DamageRect[16];

        harness.MovePointer(0, -100);
        Assert.Null(harness.Scene.FullscreenControlAt(exitX, y));
        window.SetFullscreen(true);
        // Motion against the clamped edge can reveal both controls too.
        harness.MovePointer(0, -1);
        harness.Scene.TakeDamage(width, height, damage);
        Assert.NotNull(harness.Scene.UntilShellTransitionTick);
        Assert.Null(harness.Scene.FullscreenControlAt(exitX, y));

        now = FullscreenControls.SlideMilliseconds / 2;
        harness.Scene.TakeDamage(width, height, damage);
        Assert.Equal(new FullscreenPress(window, FullscreenAction.ExitFullscreen), harness.Scene.FullscreenControlAt(exitX, 4));
        Assert.Equal(new FullscreenPress(window, FullscreenAction.Quit), harness.Scene.FullscreenControlAt(quitX, 4));
        Assert.Null(harness.Scene.FullscreenControlAt(exitX, y));

        now = FullscreenControls.SlideMilliseconds;
        harness.Scene.TakeDamage(width, height, damage);
        var frame = harness.RenderFrame();
        Assert.Equal(new FullscreenPress(window, FullscreenAction.ExitFullscreen), harness.Scene.FullscreenControlAt(exitX, y));
        Assert.Equal(new FullscreenPress(window, FullscreenAction.Quit), harness.Scene.FullscreenControlAt(quitX, y));
        Assert.Null(harness.Scene.FullscreenControlAt(width / 2, y));
        Assert.Null(harness.Scene.FullscreenControlAt(controls.ExitButton.X, controls.ExitButton.Y));
        Assert.Equal(harness.ContentPixel, PixelAt(frame, stride, controls.ExitButton.X, controls.ExitButton.Y));
        Assert.Equal(Chrome.PanelBackground, PixelAt(frame, stride, exitX + 13, y));

        var exitLabel = controls.HoverLabel(FullscreenAction.ExitFullscreen, width)!.Value;
        var quitLabel = controls.HoverLabel(FullscreenAction.Quit, width)!.Value;
        Assert.Equal("Exit Fullscreen", exitLabel.Text);
        Assert.Equal("Quit", quitLabel.Text);
        var labelY = exitLabel.Bounds.Y + exitLabel.Bounds.H / 2;
        var exitLabelX = exitLabel.Bounds.X + 10;
        var quitLabelX = quitLabel.Bounds.X + 10;
        Assert.Equal(harness.ContentPixel, PixelAt(frame, stride, exitLabelX, labelY));
        Assert.Equal(harness.ContentPixel, PixelAt(frame, stride, quitLabelX, labelY));

        harness.MovePointer(exitX - 24, y);
        RepaintDamage();
        Assert.Equal(WindowTitleBar.HoverButtonBackground, PixelAt(frame, stride, exitX + 13, y));
        Assert.NotEqual(harness.ContentPixel, PixelAt(frame, stride, exitLabelX, labelY));
        Assert.Null(harness.Scene.FullscreenControlAt(exitLabelX, labelY));
        AssertMatchesFullFrame();

        harness.MovePointer(quitX - exitX, 0);
        RepaintDamage();
        Assert.Equal(WindowTitleBar.HoverCloseBackground, PixelAt(frame, stride, quitX + 13, y));
        Assert.Equal(harness.ContentPixel, PixelAt(frame, stride, exitLabelX, labelY));
        Assert.NotEqual(harness.ContentPixel, PixelAt(frame, stride, quitLabelX, labelY));
        AssertMatchesFullFrame();

        harness.MovePointer(0, 100);
        RepaintDamage();
        now += FullscreenControls.SlideMilliseconds;
        RepaintDamage();
        Assert.Null(harness.Scene.UntilShellTransitionTick);
        Assert.Null(harness.Scene.FullscreenControlAt(quitX, y));
        Assert.Equal(harness.ContentPixel, PixelAt(frame, stride, quitX, y));
        Assert.Equal(harness.ContentPixel, PixelAt(frame, stride, quitLabelX, labelY));
        Assert.True(window.IsFullscreen);

        void AssertMatchesFullFrame()
        {
            var full = harness.RenderFrame();
            var length = (labelY + 20) * stride;
            Assert.True(frame.AsSpan(0, length).SequenceEqual(full.AsSpan(0, length)));
        }

        void RepaintDamage()
        {
            Span<DamageRect> regions = stackalloc DamageRect[16];
            var count = harness.Scene.TakeDamage(width, height, regions);
            foreach (var region in regions[..count])
                harness.Scene.RenderRegion(frame, width, height, stride, frame: 0, region);
        }
    }

    [Fact]
    public void FullscreenControlsRestoreTheWindowOnClickWithoutSendingPointerButtons()
    {
        using var harness = new Harness();
        harness.OpenPointer();
        harness.MapWindow(8, 11, 12);
        var window = harness.MappedSurface(8).XdgRole!.Toplevel!;
        window.SetFullscreen(true);
        var (x, y) = RevealFullscreenControls(harness, FullscreenAction.ExitFullscreen);
        Assert.Null(harness.Seat.PointerFocus);
        harness.DrainUntilRoundTrip();
        harness.Press(InputConstants.ButtonRight);
        harness.Release(InputConstants.ButtonRight);
        Assert.True(window.IsFullscreen);

        harness.Press(InputConstants.ButtonLeft);
        harness.MovePointer(0, 100);
        harness.Release(InputConstants.ButtonLeft);
        Assert.True(window.IsFullscreen);

        RevealFullscreenControls(harness, FullscreenAction.ExitFullscreen);
        harness.Press(InputConstants.ButtonLeft);
        Assert.True(window.IsFullscreen);
        harness.Release(InputConstants.ButtonLeft);
        Assert.False(window.IsFullscreen);
        Assert.Null(harness.Scene.FullscreenControlAt(x, y));
        var events = harness.DrainUntilRoundTrip();
        Assert.DoesNotContain(events, message => message.ObjectId == 22 && harness.Client.EventName(message) == "button");
        Assert.Contains(events, message => message.ObjectId == 12 && harness.Client.EventName(message) == "configure");
    }

    [Fact]
    public void FullscreenControlsQuitOnlyTheAppAndRequireReleaseOnTheSameButton()
    {
        using var harness = new Harness();
        harness.OpenPointer();
        harness.MapWindow(8, 11, 12, appId: "org.example.Other");
        harness.MapWindow(30, 31, 32, appId: "org.example.Editor");
        harness.MapWindow(40, 41, 42, appId: "org.example.Editor");
        var window = harness.MappedSurface(40).XdgRole!.Toplevel!;
        window.SetFullscreen(true);
        var (quitX, quitY) = RevealFullscreenControls(harness, FullscreenAction.Quit);
        var controls = FullscreenControls.Layout(harness.Scene.OutputSize.Width, FullscreenControls.Margin);
        var (exitX, _) = Centre(controls.ExitButton);
        harness.DrainUntilRoundTrip();

        harness.Press(InputConstants.ButtonLeft);
        Assert.Empty(ClosedWindows());
        harness.MovePointer(exitX - quitX, 0);
        harness.Release(InputConstants.ButtonLeft);
        Assert.True(window.IsFullscreen);
        Assert.Empty(ClosedWindows());

        harness.Press(InputConstants.ButtonLeft);
        harness.MovePointer(quitX - exitX, 0);
        harness.Release(InputConstants.ButtonLeft);
        Assert.True(window.IsFullscreen);
        Assert.Empty(ClosedWindows());

        harness.Press(InputConstants.ButtonLeft);
        harness.Release(InputConstants.ButtonLeft);
        Assert.Equal([32u, 42u], ClosedWindows());
        Assert.Null(harness.Scene.FullscreenControlAt(quitX, quitY));
        Assert.True(window.IsFullscreen); // The app owns the close response; we did not force it.

        uint[] ClosedWindows()
        {
            var events = harness.DrainUntilRoundTrip();
            Assert.DoesNotContain(events, message => message.ObjectId == 22 && harness.Client.EventName(message) == "button");
            return events.Where(message => harness.Client.EventName(message) == "close").Select(message => message.ObjectId).ToArray();
        }
    }

    [Fact]
    public void FullscreenControlsQuitUsesTheAppsAdvertisedAction()
    {
        var directory = Directory.CreateTempSubdirectory("atomic-fullscreen-quit-");
        try
        {
            var desktopFile = Path.Combine(directory.FullName, "editor.desktop");
            File.WriteAllText(desktopFile, """
                [Desktop Entry]
                Actions=Quit;
                [Desktop Action Quit]
                Exec=example-editor --quit
                """);
            using var harness = new Harness(findPinDesktopId: id => id == "org.example.Editor" ? desktopFile : null);
            var registry = new FakeWindowRegistry();
            harness.Shell.Windows = registry;
            harness.MapWindow(8, 11, 12, appId: "org.example.Editor");
            harness.MappedSurface(8).XdgRole!.Toplevel!.SetFullscreen(true);
            RevealFullscreenControls(harness, FullscreenAction.Quit);
            harness.Press(InputConstants.ButtonLeft);
            harness.Release(InputConstants.ButtonLeft);
            Assert.Equal(["example-editor", "--quit"], Assert.Single(registry.Launched));
            Assert.DoesNotContain(harness.DrainUntilRoundTrip(), message => harness.Client.EventName(message) == "close");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void FullscreenControlsDoNotAppearDuringAClientDragOrQuitAReplacementWindow()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12);
        var first = harness.MappedSurface(8).XdgRole!.Toplevel!;
        first.SetFullscreen(true);
        var controls = FullscreenControls.Layout(harness.Scene.OutputSize.Width, FullscreenControls.Margin);
        var (x, y) = Centre(controls.QuitButton);
        harness.Router.PlaceCursor(x, 100);
        harness.Press(InputConstants.ButtonLeft);
        harness.MovePointer(0, -100);
        harness.RenderFrame();
        Assert.Null(harness.Scene.FullscreenControlAt(x, y));
        harness.Release(InputConstants.ButtonLeft);

        RevealFullscreenControls(harness, FullscreenAction.Quit);
        Assert.Equal(new FullscreenPress(first, FullscreenAction.Quit), harness.Scene.FullscreenControlAt(x, y));
        harness.Press(InputConstants.ButtonLeft);
        harness.MapWindow(30, 31, 32);
        var second = harness.MappedSurface(30).XdgRole!.Toplevel!;
        second.SetFullscreen(true);
        Assert.Null(harness.Scene.FullscreenControlAt(x, y));
        harness.Release(InputConstants.ButtonLeft);
        Assert.True(first.IsFullscreen);
        Assert.True(second.IsFullscreen);
        Assert.DoesNotContain(harness.DrainUntilRoundTrip(), message => harness.Client.EventName(message) == "close");
    }

    private static (int X, int Y) RevealFullscreenControls(Harness harness, FullscreenAction action)
    {
        var controls = FullscreenControls.Layout(harness.Scene.OutputSize.Width, FullscreenControls.Margin);
        var (x, y) = Centre(action == FullscreenAction.ExitFullscreen ? controls.ExitButton : controls.QuitButton);
        harness.Router.PlaceCursor(x, 100);
        harness.MovePointer(0, -100);
        harness.RenderFrame();
        harness.MovePointer(0, y);
        return (x, y);
    }

    private static (int X, int Y) Centre(Rect rect) => (rect.X + rect.W / 2, rect.Y + rect.H / 2);

    [Fact]
    public void DockFullscreenSettingAppliesNextTimeAndExitDoesNotChangeIt()
    {
        var dir = Directory.CreateTempSubdirectory("atomic-launch-preferences-");
        try
        {
            using var harness = new Harness();
            var app = Pin("Piano", ["atomic.piano"]);
            var preferences = new AppLaunchPreferences(Path.Combine(dir.FullName, "startup"), Path.Combine(dir.FullName, "fullscreen"));
            harness.Shell.LaunchPreferences = preferences;
            harness.Shell.Pinned = [app];
            harness.MapWindow(8, 11, 12, appId: "atomic.piano");
            var existing = harness.MappedSurface(8).XdgRole!.Toplevel!;
            Choose(menu => menu.HitStartFullscreen);
            Assert.True(preferences.StartsFullscreen(app.DesktopId));
            Assert.False(preferences.StartsAtLogin(app.DesktopId));
            Assert.False(existing.IsFullscreen);

            harness.MapWindow(30, 31, 32, appId: "atomic.piano");
            var opened = harness.MappedSurface(30).XdgRole!.Toplevel!;
            Assert.True(opened.IsFullscreen);
            Choose(menu => menu.HitExitFullscreen);
            Assert.False(opened.IsFullscreen);
            Assert.True(preferences.StartsFullscreen(app.DesktopId));

            Choose(menu => menu.HitStartup);
            Assert.True(preferences.StartsAtLogin(app.DesktopId));
            Choose(menu => menu.HitStartFullscreen);
            Assert.False(preferences.StartsFullscreen(app.DesktopId));
            Assert.True(preferences.StartsAtLogin(app.DesktopId));

            void Choose(Func<DockMenu, Func<int, int, bool>> select)
            {
                harness.RevealDock();
                harness.RenderFrame();
                var icon = Assert.Single(harness.Shell.LastBarLayout!.Pinned).Rect;
                harness.Router.PlaceCursor(icon.X + 2, icon.Y + 2);
                harness.Press(InputConstants.ButtonRight);
                harness.Release(InputConstants.ButtonRight);
                var menu = Assert.IsType<DockMenu>(harness.Shell.DockMenu);
                var hit = select(menu);
                var x = menu.Bounds.X + menu.Bounds.W / 2;
                var y = Enumerable.Range(menu.Bounds.Y, menu.Bounds.H).First(y => hit(x, y));
                harness.ClickAt(x, y);
            }
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void DockMenu_RemovesLauncherOnBothDisplaysAndKeepsItsWindow()
    {
        var app = Pin("Test App", ["org.example.Test"]);
        var kept = Pin("Files", ["files"]);
        var saved = new List<string>();
        using var primary = new Harness(savePinRemoval: saved.Add);
        using var secondary = new Harness(primary.Seat);
        primary.Scene.OtherDesktop = secondary.Scene;
        secondary.Scene.OtherDesktop = primary.Scene;
        primary.Shell.Pinned = [app, kept];
        secondary.Shell.Pinned = [app, kept];
        primary.MapWindow(8, 11, 12, appId: "org.example.Test");
        var window = primary.MappedSurface(8);

        primary.RevealDock();
        primary.RenderFrame();
        var icon = primary.Shell.LastBarLayout!.Pinned[0].Rect;
        primary.Router.PlaceCursor(icon.X + 2, icon.Y + 2);
        primary.Press(InputConstants.ButtonRight);
        primary.Release(InputConstants.ButtonRight);
        var menu = Assert.IsType<DockMenu>(primary.Shell.DockMenu);
        Assert.Same(window, Assert.Single(menu.CloseWindows));
        var x = menu.Bounds.X + menu.Bounds.W / 2;
        var pinY = Enumerable.Range(menu.Bounds.Y, menu.Bounds.H).First(y => menu.HitRemovePin(x, y));
        primary.ClickAt(x, pinY);
        primary.RevealDock();
        primary.RenderFrame();

        Assert.Equal(app.DesktopId, Assert.Single(saved));
        Assert.Null(primary.Shell.DockMenu);
        Assert.Same(kept, Assert.Single(primary.Shell.LastBarLayout!.Pinned).Launcher);
        Assert.Same(kept, Assert.Single(secondary.Shell.Pinned));
        Assert.Same(window, Assert.Single(primary.Shell.LastBarLayout.Tasks).Task.Surface);
    }

    [Fact]
    public void DockMenu_PinsARunningAppAndReplacesItsRunningButton()
    {
        var app = Pin("Test App", ["org.example.Test"]);
        var saved = new List<string>();
        using var primary = new Harness(resolvePin: _ => app, findPinDesktopId: _ => app.DesktopId, savePinAddition: saved.Add);
        using var secondary = new Harness(primary.Seat, resolvePin: _ => app with { Name = "Other display" });
        primary.Scene.OtherDesktop = secondary.Scene;
        secondary.Scene.OtherDesktop = primary.Scene;
        primary.MapWindow(8, 11, 12, appId: "org.example.Test");
        primary.RevealDock();
        primary.RenderFrame();
        var icon = Assert.Single(primary.Shell.LastBarLayout!.Tasks).Rect;
        primary.Router.PlaceCursor(icon.X + 2, icon.Y + 2);
        primary.Press(InputConstants.ButtonRight);
        primary.Release(InputConstants.ButtonRight);
        var menu = Assert.IsType<DockMenu>(primary.Shell.DockMenu);
        Assert.Equal(app.DesktopId, menu.AddPinId);
        Assert.Null(menu.RemovePinId);
        var x = menu.Bounds.X + menu.Bounds.W / 2;
        var pinY = Enumerable.Range(menu.Bounds.Y, menu.Bounds.H).First(y => menu.HitAddPin(x, y));
        primary.ClickAt(x, pinY);
        primary.RevealDock();
        primary.RenderFrame();

        Assert.Equal(app.DesktopId, Assert.Single(saved));
        Assert.Empty(primary.Shell.LastBarLayout!.Tasks);
        Assert.True(Assert.Single(primary.Shell.LastBarLayout.Pinned).Running);
        Assert.Equal("Other display", Assert.Single(secondary.Shell.Pinned).Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DockDrag_SavesPinOrderAcrossDisplaysWithoutLaunching(bool moveKeyboard)
    {
        var firstPin = moveKeyboard
            ? PinnedApps.Resolve(Bar.IconSize, [], [], [[OnScreenKeyboard.DesktopId]]).Single()
            : Pin("One", ["one"]);
        var managerPin = new PinnedLauncher("ATOMIC Manager", "atomic-manager.desktop",
            PinnedMatch.MatchKeysFor("atomic-manager.desktop", "atomic.manager"), [], null, null);
        var pins = new[] { firstPin, Pin("Two", ["two"]), managerPin };
        var saved = new List<(string, string, bool)>();
        using var primary = new Harness(savePinMove: (id, anchor, after) => saved.Add((id, anchor, after)));
        using var secondary = new Harness(primary.Seat);
        primary.Scene.OtherDesktop = secondary.Scene;
        secondary.Scene.OtherDesktop = primary.Scene;
        var windows = new FakeWindowRegistry();
        primary.Shell.Windows = windows;
        primary.Shell.Pinned = pins;
        secondary.Shell.Pinned = pins;
        primary.MapWindow(8, 11, 12, appId: "atomic.manager");
        primary.RevealDock();
        primary.RenderFrame();
        var layout = primary.Shell.LastBarLayout!;
        Assert.Empty(layout.Tasks);
        Assert.True(layout.Pinned[^1].Running);
        var first = layout.Pinned[0].Rect;
        var last = layout.Pinned[^1].Rect;
        primary.Router.PlaceCursor(first.X + first.W / 2, first.Y + first.H / 2);
        primary.Press(InputConstants.ButtonLeft);
        primary.MovePointer(last.X + last.W / 2 - (first.X + first.W / 2), 0);
        var press = Assert.IsType<DockPress>(primary.Shell.TaskbarPress);
        Assert.True(press.Dragging);
        var drop = Assert.IsType<DockDrop>(press.DropAt(layout, primary.Router.Cursor));
        var frame = primary.RenderFrame();
        Assert.Equal(Chrome.AccentBlue, PixelAt(frame, 1920 * 4, drop.Marker.X, drop.Marker.Y + 3));
        Assert.Equal(pins, primary.Shell.Pinned);
        primary.Release(InputConstants.ButtonLeft);

        Assert.Equal((pins[0].DesktopId, pins[2].DesktopId, true), Assert.Single(saved));
        Assert.Equal(new[] { pins[1], pins[2], pins[0] }, primary.Shell.Pinned);
        Assert.Equal(primary.Shell.Pinned, secondary.Shell.Pinned);
        Assert.Empty(windows.Launched);
        Assert.False(primary.Shell.Keyboard.IsOpen);
        Assert.Null(primary.Shell.TaskbarPress);
    }

    [Fact]
    public void DockDrag_MovesAnUnpinnedWindowWithoutChangingFocus()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "One");
        harness.MapWindow(30, 31, 32, title: "Two");
        harness.RevealDock();
        harness.RenderFrame();
        var first = harness.Shell.LastBarLayout!.Tasks[0].Rect;
        var second = harness.Shell.LastBarLayout.Tasks[1].Rect;
        harness.Router.PlaceCursor(second.X + second.W / 2, second.Y + second.H / 2);
        harness.Press(InputConstants.ButtonLeft);
        harness.MovePointer(first.X - second.X, 0);
        harness.Release(InputConstants.ButtonLeft);
        harness.RenderFrame();

        Assert.Null(harness.Seat.KeyboardFocus);
        Assert.Equal(new uint[] { 30, 8 }, harness.Shell.LastBarLayout!.Tasks.Select(button => button.Task.Surface.Id));
    }

    [Fact]
    public void DockMenu_MovesAnExistingWindowBetweenDisplaysAndKeepsItsConnection()
    {
        using var source = new Harness();
        using var destination = new Harness(source.Seat);
        source.Scene.OtherDesktop = destination.Scene;
        destination.Scene.OtherDesktop = source.Scene;
        destination.Scene.OutputSize = (960, 540);
        var pin = new PinnedLauncher("Test App", "org.example.Test.desktop", ["org.example.Test"], [], null, null);
        destination.Shell.Pinned = [pin];
        source.Shell.Pinned = [pin];
        source.MapWindow(8, 11, 12, appId: "org.example.Test");
        source.MapWindow(30, 31, 32, appId: "org.example.Other");
        var moving = source.MappedSurface(8);
        var staying = source.MappedSurface(30);
        source.OpenKeyboard();
        source.OpenPointer();
        source.Router.SetDesktopActive(false);

        destination.RevealDock();
        destination.RenderFrame();
        var icon = Assert.Single(destination.Shell.LastBarLayout!.Pinned).Rect;
        destination.Router.PlaceCursor(icon.X + 2, icon.Y + 2);
        destination.Press(InputConstants.ButtonRight);
        destination.Release(InputConstants.ButtonRight);
        var menu = Assert.IsType<DockMenu>(destination.Shell.DockMenu);
        Assert.Same(moving, menu.MoveWindow);
        Assert.Empty(menu.CloseWindows);
        destination.ClickAt(menu.Bounds.X + 3, menu.Bounds.Y + 3);

        Assert.Same(staying, Assert.Single(source.Scene.TaskWindows()).Surface);
        Assert.Same(moving, Assert.Single(destination.Scene.TaskWindows()).Surface);
        Assert.Same(moving, destination.Seat.KeyboardFocus);
        Assert.Equal((0, 0, 960, 540), moving.Visible);
        var configure = source.Client.ReadUntil(12, "configure");
        Assert.Equal(960, configure.Arguments[0].AsInt32());
        Assert.Equal(540, configure.Arguments[1].AsInt32());
        var enter = source.Client.ReadUntil(21, "enter");
        Assert.Equal(8u, enter.Arguments[1].AsObject());
        destination.Press(InputConstants.KeyA);
        Assert.Equal((uint)InputConstants.KeyA, source.Client.ReadUntil(21, "key").Arguments[2].AsUInt32());
        destination.Release(InputConstants.KeyA);
        destination.ClickAt(100, 100);
        Assert.Equal(8u, source.Client.ReadUntil(22, "enter").Arguments[1].AsObject());

        source.Client.SendRequest(8, "wl_surface", "frame", WireArgument.NewId(40));
        source.Client.RegisterObject(40, "wl_callback");
        source.Client.SendRequest(8, "wl_surface", "commit");
        source.CollectUntilRoundTrip();
        destination.RenderFrame();
        destination.Scene.CompleteFrame();
        source.Client.ReadUntil(40, "done");

        source.MapPopup(11, 15, 16, 13, display: destination.Scene);
        var popup = Assert.Single(destination.Scene.Surfaces, surface => surface.Id == 15);
        Assert.Same(moving, popup.XdgRole!.RootToplevelSurface);
        Assert.DoesNotContain(popup, source.Scene.Surfaces);

        destination.Router.SetDesktopActive(false);
        source.Router.SetDesktopActive(true);
        Assert.Same(staying, source.Seat.KeyboardFocus);
        Assert.True(source.Scene.TryMoveWindowHere(moving));
        Assert.Contains(source.Scene.TaskWindows(), task => task.Surface == moving);
        Assert.Empty(destination.Scene.TaskWindows());
        Assert.False(popup.IsMapped);
    }

    [Fact]
    public void PlaceWindow_OpensAtTheWorkAreaOrigin()
    {
        var scene = new Scene { Shell = new Shell() };
        scene.OutputSize = (800, 600);

        // Ordinary toplevels open maximised to the work area, regardless of
        // the client buffer's size.
        var surface = new SurfaceHandler(scene);
        var (x, y) = scene.PlaceWindow(surface, 700, 300);
        Assert.Equal((0, 0), (x, y));
        Assert.Equal((0, 0), (scene.WorkArea.X, scene.WorkArea.Y));
        Assert.Equal((800, 600), (scene.WorkArea.W, scene.WorkArea.H));
    }

    [Fact]
    public void StaleTaskButton_DoesNotFocusAGhostWindow()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Hello");
        harness.RevealDock();
        harness.RenderFrame();
        var surface = harness.MappedSurface(8);

        // The window unmaps after the frame that built the taskbar layout.
        harness.Client.SendRequest(8, "wl_surface", "attach", WireArgument.Object(0), WireArgument.Int32(0), WireArgument.Int32(0));
        harness.Client.SendRequest(8, "wl_surface", "commit");
        CompositorSessionTests.WaitFor(() => surface, value => !value.IsMapped);

        var rect = harness.Shell.LastBarLayout!.Tasks.Single().Rect;
        harness.ClickAt(rect.X + (rect.W / 2), rect.Y + (rect.H / 2));
        Assert.Null(harness.Seat.KeyboardFocus);
    }

    // --- Super dashboard ------------------------------------------------

    [Fact]
    public void SuperAlone_TogglesTheDashboardAndDock()
    {
        using var harness = new Harness();

        harness.Press(InputConstants.KeyLeftMeta);
        Assert.False(harness.Shell.Dashboard.IsOpen);
        harness.Release(InputConstants.KeyLeftMeta);
        Assert.True(harness.Shell.Dashboard.IsOpen);
        Assert.True(harness.Shell.DockVisible);
        Assert.True(harness.Shell.Settings.IsOpen);
        harness.RenderFrame();
        Assert.NotNull(harness.Shell.LastBarLayout);
        harness.Press(InputConstants.KeyRightMeta);
        harness.Release(InputConstants.KeyRightMeta);

        Assert.False(harness.Shell.Dashboard.IsOpen);
        Assert.False(harness.Shell.Settings.IsOpen);
        Assert.False(harness.Quit);
    }

    [Fact]
    public void SuperWithAKey_IsOrdinaryInputNotABinding()
    {
        using var harness = new Harness();

        harness.Press(InputConstants.KeyLeftMeta);
        harness.Press(InputConstants.KeyA);
        harness.Release(InputConstants.KeyA);
        harness.Release(InputConstants.KeyLeftMeta);

        Assert.False(harness.Shell.Dashboard.IsOpen);
        Assert.False(harness.Shell.Settings.IsOpen);
        Assert.False(harness.Quit);
    }

    [Fact]
    public void Dashboard_ScrollsPinsAndLaunchesInstalledApps()
    {
        var apps = Enumerable.Range(0, 100).Select(index => new DashboardApp($"app-{index:00}.desktop", $"App {index:00}", "")).ToArray();
        var added = new List<string>();
        using var harness = new Harness(installedApps: () => apps, savePinAddition: added.Add,
            resolvePin: id => new PinnedLauncher(id, id, [id[..^8]], [id], null, null));
        var windows = new FakeWindowRegistry();
        harness.Shell.Windows = windows;
        harness.Press(InputConstants.KeyLeftMeta);
        harness.Release(InputConstants.KeyLeftMeta);
        var layout = DashboardLayout.Create(1920, 1080);
        var tile = layout.Tile(0);
        var x = tile.X + 40;
        var y = tile.Y + 22;
        CompositorSessionTests.WaitFor(() => harness.Shell.Dashboard.AppAt(layout, x, y), app => app == apps[0]);
        var second = layout.Tile(1);
        Assert.Equal(apps[1], harness.Shell.Dashboard.AppAt(layout, second.X + 4, second.Y + 4));

        harness.Router.PlaceCursor(x, y);
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeWheel, -1));
        var app = Assert.IsType<DashboardApp>(harness.Shell.Dashboard.AppAt(layout, x, y));
        Assert.NotEqual(apps[0], app);
        harness.Press(InputConstants.ButtonRight);
        harness.Release(InputConstants.ButtonRight);
        Assert.True(harness.Shell.Dashboard.MenuOpen);
        harness.ClickAt(x + 7, y + 7);
        Assert.Equal([app.Id], added);
        Assert.Equal(app.Id, Assert.Single(harness.Shell.Pinned).DesktopId);
        Assert.Empty(windows.Launched);

        harness.ClickAt(x, y);
        Assert.Equal([app.Id], Assert.Single(windows.Launched));
        Assert.False(harness.Shell.Dashboard.IsOpen);
    }

    [Theory]
    [InlineData(1920, 1080, false)]
    [InlineData(1920, 1080, true)]
    [InlineData(640, 340, false)]
    public void Dashboard_ClickOnBackdropClosesEvenWithAppMenuOpen(int width, int height, bool openMenu)
    {
        var app = new DashboardApp("app.desktop", "App", "");
        using var harness = new Harness(installedApps: () => [app]);
        harness.Scene.OutputSize = (width, height);
        harness.Press(InputConstants.KeyLeftMeta);
        harness.Release(InputConstants.KeyLeftMeta);
        var dashboard = harness.Shell.Dashboard;
        var layout = DashboardLayout.Create(width, height);

        harness.ClickAt(layout.Applications.X + 2, layout.Applications.Y + 2);
        Assert.True(dashboard.IsOpen);

        if (openMenu)
        {
            var tile = layout.Tile(0);
            CompositorSessionTests.WaitFor(() => dashboard.AppAt(layout, tile.X + 2, tile.Y + 2), item => item == app);
            harness.Router.PlaceCursor(tile.X + 2, tile.Y + 2);
            harness.Press(InputConstants.ButtonRight);
            harness.Release(InputConstants.ButtonRight);
            Assert.True(dashboard.MenuOpen);
        }

        var x = layout.Glass.X + 2;
        var y = layout.Applications.Y + 2;
        Assert.True(layout.Glass.Contains(x, y));
        harness.ClickAt(x, y);

        Assert.False(dashboard.IsOpen);
        Assert.False(dashboard.MenuOpen);
    }

    [Fact]
    public void Dashboard_TypingFromAnyTabFindsAndLaunchesLocalApps()
    {
        var editor = new DashboardApp("editor.desktop", "Editor", "");
        var reader = new DashboardApp("reader.desktop", "Reader", "");
        var recorder = new DashboardApp("recorder.desktop", "Recorder", "");
        string? launched = null;
        using var harness = new Harness(installedApps: () => [editor, reader, recorder], resolvePin: id =>
        {
            launched = id;
            return new PinnedLauncher(id, id, ["/bin/true"], [id], null, null);
        });
        var layout = DashboardLayout.Create(960, 540);
        harness.Scene.OutputSize = (960, 540);
        var dashboard = harness.Shell.Dashboard;
        Tap(InputConstants.KeyLeftMeta);
        var tile = layout.Tile(0);
        var searchTile = (layout with { AppSearchActive = true }).Tile(0);
        Assert.Equal(layout.SearchBox.Y, tile.Y);
        Assert.True(searchTile.Y > layout.SearchBox.Y + layout.SearchBox.H);
        CompositorSessionTests.WaitFor(() => dashboard.AppAt(layout, tile.X + 1, tile.Y + 1), app => app == editor);
        var tab = layout.Tab(DashboardPage.Audio);
        harness.ClickAt(tab.X + 1, tab.Y + 1);
        Assert.Equal(DashboardPage.Audio, dashboard.Page);

        harness.Press(InputConstants.KeyLeftCtrl);
        Tap(InputConstants.KeyA);
        harness.Release(InputConstants.KeyLeftCtrl);
        Assert.False(dashboard.Searching);
        Assert.Equal(DashboardPage.Audio, dashboard.Page);

        Tap(19); // R
        Assert.Equal(DashboardPage.Applications, dashboard.Page);
        Assert.True(dashboard.Searching);
        Assert.Null(dashboard.AppAt(layout, tile.X + 1, tile.Y + 1));
        Assert.Equal(reader, dashboard.AppAt(layout, searchTile.X + 1, searchTile.Y + 1));
        Tap(46); // C: no matches for "rc".
        Assert.Null(dashboard.SelectedApp(layout));
        Tap(InputConstants.KeyEnter);
        Assert.Null(launched);
        Tap(InputConstants.KeyBackspace);
        Assert.Equal(reader, dashboard.SelectedApp(layout));
        Tap(InputConstants.KeyEsc);
        Assert.True(dashboard.IsOpen);
        Assert.False(dashboard.Searching);
        Assert.Equal(editor, dashboard.AppAt(layout, tile.X + 1, tile.Y + 1));

        Tap(19);
        Tap(InputConstants.KeyBackspace);
        Assert.False(dashboard.Searching);
        Assert.Equal(editor, dashboard.AppAt(layout, tile.X + 1, tile.Y + 1));

        Tap(19);
        var clear = layout.ClearSearchButton;
        harness.ClickAt(clear.X + clear.W / 2, clear.Y + clear.H / 2);
        Assert.False(dashboard.Searching);
        Assert.True(dashboard.IsOpen);

        Tap(19);
        Tap(InputConstants.KeyRight);
        Assert.Equal(recorder, dashboard.SelectedApp(layout));
        Tap(InputConstants.KeyEnter);
        Assert.Equal(recorder.Id, launched);
        Assert.False(dashboard.IsOpen);
        Tap(InputConstants.KeyLeftMeta);
        Assert.False(dashboard.Searching);
        var box = layout.SearchBox;
        harness.ClickAt(box.X + box.W / 2, box.Y + box.H / 2);
        Assert.True(dashboard.IsOpen);
        Tap(InputConstants.KeyEsc);
        Assert.False(dashboard.IsOpen);

        void Tap(ushort key)
        {
            harness.Press(key);
            harness.Release(key);
        }
    }

    [Fact]
    public void Dashboard_ReloadAppGridReplacesInputAndKeepsTheDashboardOpen()
    {
        var app = new DashboardApp("app.desktop", "App", "");
        var added = new List<string>();
        using var harness = new Harness(installedApps: () => [app], savePinAddition: added.Add,
            resolvePin: id => new PinnedLauncher(id, id, [id[..^8]], [id], null, null));
        var shell = harness.Shell;
        var dashboard = shell.Dashboard;
        shell.ConfigureDashboardWidgets(Path.Combine(AppContext.BaseDirectory, DashboardWidgetModules.AssemblyFile));
        harness.Press(InputConstants.KeyLeftMeta);
        harness.Release(InputConstants.KeyLeftMeta);
        var layout = DashboardLayout.Create(1920, 1080);
        var tile = layout.Tile(0);
        var x = tile.X + 10;
        var y = tile.Y + 10;
        CompositorSessionTests.WaitFor(() => dashboard.AppAt(layout, x, y), item => item == app);

        void OpenAppMenu()
        {
            harness.Router.PlaceCursor(x, y);
            harness.Press(InputConstants.ButtonRight);
            harness.Release(InputConstants.ButtonRight);
            Assert.True(dashboard.MenuOpen);
        }

        OpenAppMenu();
        var input = dashboard.Widgets.Active.Input;
        shell.ReloadDashboardWidgets(DashboardPage.Applications);
        Assert.NotSame(input, dashboard.Widgets.Active.Input);
        Assert.True(dashboard.IsOpen);
        Assert.False(dashboard.MenuOpen);

        OpenAppMenu();
        var row = dashboard.Menu!.Row(0);
        harness.ClickAt(row.X + 4, row.Y + 4);
        Assert.Equal([app.Id], added);
        harness.Press(InputConstants.KeyEsc);
        harness.Release(InputConstants.KeyEsc);
        Assert.False(dashboard.IsOpen);
        dashboard.Widgets.Unload();
    }

    [Theory]
    [InlineData(0, "LogOut")]
    [InlineData(1, "Restart")]
    [InlineData(2, "ShutDown")]
    public void Dashboard_PowerActionsKeepTheDashboardOpen(int index, string action)
    {
        using var harness = new Harness();
        harness.Press(InputConstants.KeyLeftMeta);
        harness.Release(InputConstants.KeyLeftMeta);
        var layout = DashboardLayout.Create(1920, 1080);
        var button = DashboardPower.Button(layout, 1080, index);
        Assert.Equal(layout.Applications.Y + layout.Applications.H, button.Y + button.H);
        Assert.True(button.Y >= layout.Audio.Y + layout.Audio.H);
        harness.ClickAt(button.X + button.W / 2, button.Y + button.H / 2);

        Assert.Equal([action], harness.Actions.Calls);
        Assert.True(harness.Shell.Dashboard.IsOpen);
    }

    [Fact]
    public void Dashboard_PowerActionShowsTheInCompositorConfirmation()
    {
        var calls = new List<string>();
        var actions = new SystemActions(() => calls.Add("logout"), powerCommand: calls.Add);
        using var harness = new Harness(systemActions: actions);
        harness.Press(InputConstants.KeyLeftMeta);
        harness.Release(InputConstants.KeyLeftMeta);
        var layout = DashboardLayout.Create(1920, 1080);
        var restart = DashboardPower.Button(layout, 1080, 1);

        harness.ClickAt(restart.X + restart.W / 2, restart.Y + restart.H / 2);

        var dialog = harness.Shell.ConfirmDialog;
        Assert.True(dialog.IsOpen);
        Assert.Empty(calls);
        Assert.True(harness.Shell.Dashboard.IsOpen);

        // It is painted, not just pending: the confirm button carries its
        // destructive fill at the button's left edge.
        var panel = dialog.PanelRect(1920, 1080);
        var confirm = ShellConfirmDialog.ConfirmButton(panel);
        var frame = harness.RenderFrame();
        Assert.Equal(0xFFB3261Eu, BitConverter.ToUInt32(frame, (((confirm.Y + 2) * 1920) + confirm.X + 20) * 4));

        // A click outside does not dismiss it, and Esc declines it.
        harness.ClickAt(2, 2);
        Assert.True(dialog.IsOpen);
        harness.Press(InputConstants.KeyEsc);
        harness.Release(InputConstants.KeyEsc);
        Assert.False(dialog.IsOpen);
        Assert.Empty(calls);
        Assert.True(harness.Shell.Dashboard.IsOpen);

        // Asking again and pressing the confirm button runs the action.
        // The cancelled ask's guard may still be resetting on a threadpool
        // continuation, so click until the dialog actually opens.
        CompositorSessionTests.WaitFor(() =>
        {
            if (!dialog.IsOpen)
            {
                harness.ClickAt(restart.X + restart.W / 2, restart.Y + restart.H / 2);
            }
            return dialog.IsOpen;
        }, open => open);
        harness.ClickAt(confirm.X + confirm.W / 2, confirm.Y + confirm.H / 2);
        CompositorSessionTests.WaitFor(() => calls.Count, count => count == 1);
        Assert.Equal(["reboot"], calls);
        Assert.False(dialog.IsOpen);
        Assert.True(harness.Shell.Dashboard.IsOpen);
    }

    [Fact]
    public void Dashboard_DialogIsDrawnAndReceivesInputAboveTheOpenDashboard()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, appId: "ordinary-app");
        var window = harness.MappedSurface(8);
        harness.Router.FocusNewWindow(window);
        harness.Press(InputConstants.KeyLeftMeta);
        harness.Release(InputConstants.KeyLeftMeta);
        var dashboard = harness.Shell.Dashboard;
        dashboard.SelectPage(DashboardPage.Calendar);
        Assert.True(dashboard.TryBeginDialog());
        Assert.False(dashboard.TryBeginDialog());
        dashboard.SetDialogProcess(Environment.ProcessId);

        harness.MapWindow(9, 13, 14, appId: ShellDialog.AppId);
        var dialog = harness.MappedSurface(9);
        harness.Router.FocusNewWindow(dialog);
        harness.Router.FocusNewWindow(window);
        var (x, y, _, _) = dialog.Visible;
        Assert.Same(dialog, harness.Scene.HitTest(x + 1, y + 1));
        Assert.Null(harness.Scene.HitTest(2, 2));
        Assert.Same(window, Assert.Single(harness.Scene.TaskWindows()).Surface);
        var frame = harness.RenderFrame();
        Assert.Equal(harness.ContentPixel, BitConverter.ToUInt32(frame, (y * 1920 + x) * 4));

        harness.ClickAt(2, 2);
        Assert.Null(harness.Seat.PointerFocus);
        Assert.Same(dialog, harness.Seat.KeyboardFocus);
        Assert.True(dashboard.IsOpen);
        harness.ClickAt(x + 1, y + 1);
        Assert.Same(dialog, harness.Seat.PointerFocus);

        harness.OpenKeyboard();
        harness.Press(InputConstants.KeyEsc);
        harness.Release(InputConstants.KeyEsc);
        var key = harness.Client.ReadUntil(21, "key");
        Assert.Equal((uint)InputConstants.KeyEsc, key.Arguments[2].AsUInt32());
        Assert.True(dashboard.IsOpen);
        Assert.Equal(DashboardPage.Calendar, dashboard.Page);

        harness.Client.SendRequest(9, "wl_surface", "attach", WireArgument.Object(0), WireArgument.Int32(0), WireArgument.Int32(0));
        harness.Client.SendRequest(9, "wl_surface", "commit");
        CompositorSessionTests.WaitFor(() => dialog.IsMapped, mapped => !mapped);
        dashboard.SetDialogProcess(0);
        Assert.True(dashboard.IsOpen);
        Assert.Equal(DashboardPage.Calendar, dashboard.Page);
        harness.Press(InputConstants.KeyEsc);
        harness.Release(InputConstants.KeyEsc);
        Assert.False(dashboard.IsOpen);
        Assert.Same(window, harness.Seat.KeyboardFocus);
    }

    [Fact]
    public void Dashboard_OnShortDisplaysScrollsSettingsWithoutCoveringTheDock()
    {
        using var harness = new Harness();
        const int height = 260;
        harness.Scene.OutputSize = (640, height);
        harness.Press(InputConstants.KeyLeftMeta);
        harness.Release(InputConstants.KeyLeftMeta);
        var layout = DashboardLayout.Create(640, height);
        var tab = layout.Tab(DashboardPage.Audio);
        harness.ClickAt(tab.X + 8, tab.Y + 8);
        var viewport = layout.Audio;
        var before = harness.Shell.Dashboard.AudioPanel(layout, harness.Shell.Settings);
        Assert.True(layout.Compact && before.H > viewport.H);
        harness.Router.PlaceCursor(before.X + 20, viewport.Y + 20);
        harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeWheel, -8));
        var after = harness.Shell.Dashboard.AudioPanel(layout, harness.Shell.Settings);
        Assert.True(after.Y < before.Y);
        var restart = DashboardPower.Button(layout, height, 1);
        Assert.True(restart.Y >= viewport.Y + viewport.H);
        harness.RenderFrame();
        Assert.True(harness.Shell.LastBarLayout!.Bounds.Y >= viewport.Y + viewport.H);
        harness.ClickAt(restart.X + restart.W / 2, restart.Y + restart.H / 2);
        Assert.Equal(["Restart"], harness.Actions.Calls);
    }

    // --- Clock-anchored settings panel ----------------------------------

    [Fact]
    public void ReloadTaskbarFromClock_ReplacesCodeAndKeepsWindowAndFocus()
    {
        var videos = Pin("ATOMIC Videos", ["atomic-videos"]);
        using var harness = new Harness(
            taskbarPath: Path.Combine(AppContext.BaseDirectory, TaskbarGeneration.AssemblyFile),
            resolvePinned: () => [videos]);
        harness.MapWindow(8, 11, 12);
        harness.ClickAt(500, 500);
        var window = harness.MappedSurface(8);
        var first = harness.Shell.Taskbar;
        Assert.NotNull(first.Context);

        harness.RevealDock();
        harness.RenderFrame();
        var clock = harness.Shell.LastBarLayout!.Clock;
        harness.Router.PlaceCursor(clock.X + clock.W / 2, clock.Y + clock.H / 2);
        harness.Press(InputConstants.ButtonRight);
        harness.Release(InputConstants.ButtonRight);
        var menu = Assert.IsType<DockMenu>(harness.Shell.DockMenu);
        Assert.True(menu.ReloadTaskbar);
        harness.ClickAt(menu.Bounds.X + menu.Bounds.W / 2, menu.Bounds.Y + menu.Bounds.H / 2);
        harness.RenderFrame();

        var current = harness.Shell.Taskbar;
        Assert.NotNull(current.Context);
        Assert.Equal(first.BuildId, current.BuildId);
        Assert.NotSame(first.Context, current.Context);
        Assert.NotSame(first.Module.GetType().Assembly, current.Module.GetType().Assembly);
        Assert.Same(first.Module.GetType().Assembly, first.VolumePopupRenderer.GetType().Assembly);
        Assert.Same(current.Module.GetType().Assembly, current.VolumePopupRenderer.GetType().Assembly);
        Assert.Same(videos, Assert.Single(harness.Shell.ComputeBarLayout(1920, 1080, []).Pinned).Launcher);
        Assert.Same(window, harness.Scene.TaskWindows().Single().Surface);
        Assert.Same(window, harness.Seat.KeyboardFocus);
        Assert.Contains("Same build reloaded", harness.Shell.DescribeModules());

        harness.ClickAt(clock.X + clock.W / 2, clock.Y + clock.H / 2);
        Assert.True(current.Settings.IsOpen);
        harness.RenderFrame();
        current.Settings.Close();
    }

    [Fact]
    public void ControlReloadTaskbar_ReportsBuildStatusAndKeepsTheDashboardOpen()
    {
        var directory = Directory.CreateTempSubdirectory("atomic-modules-");
        var modulePath = Path.Combine(directory.FullName, TaskbarGeneration.AssemblyFile);
        try
        {
            using var harness = new Harness(taskbarPath: modulePath);
            harness.MapWindow(8, 11, 12);
            harness.ClickAt(500, 500);
            var window = harness.MappedSurface(8);
            harness.RevealDock();
            harness.RenderFrame();
            var clock = harness.Shell.LastBarLayout!.Clock;
            harness.ClickAt(clock.X + clock.W / 2, clock.Y + clock.H / 2);
            Assert.True(harness.Shell.Settings.IsOpen);
            Assert.Contains("  active: built-in", harness.Router.DescribeModules());

            File.Copy(Path.Combine(AppContext.BaseDirectory, TaskbarGeneration.AssemblyFile), modulePath);
            var result = harness.Router.ReloadModule("taskbar");
            var active = harness.Shell.Taskbar;
            Assert.NotNull(active.Context);
            Assert.NotNull(active.BuildId);
            Assert.True(harness.Shell.Settings.IsOpen);
            Assert.Equal($"New build loaded · {active.BuildLabel}", result);
            Assert.Contains($"  active: {active.BuildId}\n  installed: {active.BuildId}", harness.Router.DescribeModules());
            Assert.Same(window, harness.Seat.KeyboardFocus);
            harness.RenderFrame();

            File.WriteAllText(modulePath, "invalid module");
            Assert.Throws<InvalidOperationException>(() => harness.Router.ReloadModule("taskbar"));
            Assert.Same(active, harness.Shell.Taskbar);
            Assert.True(harness.Shell.Settings.IsOpen);
            Assert.Contains($"  active: {active.BuildId}\n", harness.Router.DescribeModules());
            Assert.Contains("  last reload: Reload failed · active build kept", harness.Router.DescribeModules());
            harness.RenderFrame();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void ReloadTaskbarWithInvalidAssembly_KeepsWorkingGeneration()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, TaskbarGeneration.AssemblyFile), path, overwrite: true);
            var shell = new Shell(taskbarPath: path);
            var first = shell.Taskbar;
            Assert.NotNull(first.Context);

            File.WriteAllText(path, "invalid module");
            Assert.Throws<InvalidOperationException>(shell.ReloadTaskbar);

            Assert.Same(first, shell.Taskbar);
            Assert.True(shell.ComputeBarLayout(1920, 1080, []).Clock.W > 0);
            first.Context.Unload();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TaskbarSpeakerTogglesItsOutputPopupAndWheelAdjustsVolume()
    {
        var audio = new WheelVolumeControl();
        using var harness = new Harness(volumeControl: audio);
        var shell = harness.Shell;
        var layout = shell.ComputeBarLayout(1920, 1080, []);
        var box = layout.Volume;
        Assert.True(box.W > 0);
        Assert.True(box.X + box.W <= layout.Weather!.Value.Bounds.X);
        var x = box.X + box.W / 2;
        var y = box.Y + box.H / 2;
        harness.ClickAt(x, y);
        Assert.True(shell.OutputAudio.IsOpen);
        Assert.False(shell.Dashboard.IsOpen);
        Assert.False(shell.Settings.IsOpen);
        var panel = shell.FloatingSettingsBounds(shell.OutputAudio, layout, 1920, 1080);
        Assert.Equal(x, panel.X + panel.W / 2);
        var track = shell.OutputAudio.VolumeTrackRect(panel);
        Assert.Equal(panel.Y + panel.H / 2, track.Y + track.H / 2);
        harness.ClickAt(track.X + (track.W - 1) * 3 / 4, track.Y + track.H / 2);
        Assert.InRange(audio.Percent, 74, 76);
        Assert.False(shell.OutputAudio.IsDraggingSlider);
        harness.ClickAt(x, y);
        Assert.False(shell.OutputAudio.IsOpen);

        var before = audio.Percent;
        Scroll(2);
        CompositorSessionTests.WaitFor(() => shell.OutputAudio.VolumePercent, percent => percent == before + 10);
        Scroll(-1);
        CompositorSessionTests.WaitFor(() => shell.OutputAudio.VolumePercent, percent => percent == before + 5);
        Assert.False(shell.OutputAudio.IsOpen);
        var live = shell.ComputeBarLayout(1920, 1080, []);
        Assert.Equal((live.Volume, $"Volume {before + 5}%"), live.HoveredIcon((x, y)));

        void Scroll(int notches) => harness.Router.ProcessEvent(
            new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeWheel, notches));
    }

    [Fact]
    public void TaskbarDeviceDropdownPaintsAndReceivesClicksAboveItsPanel()
    {
        using var harness = new Harness(volumeControl: new WheelVolumeControl());
        var shell = harness.Shell;
        harness.RevealDock();
        harness.RenderFrame();
        var layout = shell.LastBarLayout!;
        Click(layout.Volume);
        var panel = shell.FloatingSettingsBounds(shell.OutputAudio, layout, 1920, 1080);
        var before = harness.RenderFrame();
        Click(shell.OutputAudio.DeviceButtonRect(panel, AudioEndpoint.Output));
        var menu = CompositorSessionTests.WaitFor(() => shell.AudioDeviceMenu(1920, 1080), value => value?.Bounds.H == 66);
        var row = AudioDevicePicker.ChoiceRect(menu!.Value.Bounds, 0);
        Assert.True(row.Y < panel.Y);
        var after = harness.RenderFrame();
        Assert.NotEqual(PixelAt(before, 1920 * 4, row.X + 7, row.Y + 7),
            PixelAt(after, 1920 * 4, row.X + 7, row.Y + 7));
        Click(row);
        Assert.Null(shell.AudioDeviceMenu(1920, 1080));
        Assert.True(shell.OutputAudio.IsOpen);
        Assert.Equal(panel, shell.FloatingSettingsBounds(shell.OutputAudio, layout, 1920, 1080));
        shell.OutputAudio.Close();

        void Click(Rect rect) => harness.ClickAt(rect.X + rect.W / 2, rect.Y + rect.H / 2);
    }

    private sealed class WheelVolumeControl : IVolumeControl
    {
        private volatile int _percent = 50;
        internal int Percent => _percent;
        public AudioLevel? ReadLevel(AudioEndpoint endpoint) => new(_percent, false);
        public AudioDevice[] ReadDevices(AudioEndpoint endpoint) =>
            [new AudioDevice(1, "speakers", "Speakers", true)];
        public bool SetPercent(AudioEndpoint endpoint, int percent)
        {
            Assert.Equal(AudioEndpoint.Output, endpoint);
            _percent = percent;
            return true;
        }
        public bool ApplyShortcut(AudioEndpoint endpoint, VolumeShortcut shortcut) =>
            SetPercent(endpoint, _percent + (shortcut == VolumeShortcut.Raise ? 5 : -5));
    }

    [Fact]
    public void WeatherButton_OpensAmarooForecastWithoutTogglingDashboard()
    {
        using var harness = new Harness();
        var windows = new FakeWindowRegistry();
        harness.Shell.Windows = windows;
        var layout = harness.Shell.ComputeBarLayout(1920, 1080, []);
        var box = layout.Weather!.Value.Bounds;

        harness.ClickAt(box.X + box.W / 2, box.Y + box.H / 2);

        Assert.Equal(["xdg-open", TaskbarWeather.BomUrl], Assert.Single(windows.Launched));
        Assert.False(harness.Shell.Dashboard.IsOpen);
    }

    [Fact]
    public void ClockButton_TogglesDashboardWithSettings()
    {
        using var harness = new Harness();
        var layout = harness.Shell.ComputeBarLayout(1920, 1080, []);

        harness.ClickAt(layout.Clock.X + (layout.Clock.W / 2), layout.Clock.Y + (layout.Clock.H / 2));
        Assert.True(harness.Shell.Dashboard.IsOpen);
        Assert.Equal(DashboardPage.Audio, harness.Shell.Dashboard.Page);
        Assert.True(harness.Shell.Settings.IsOpen);

        harness.ClickAt(layout.Clock.X + (layout.Clock.W / 2), layout.Clock.Y + (layout.Clock.H / 2));
        Assert.False(harness.Shell.Dashboard.IsOpen);
        Assert.False(harness.Shell.Settings.IsOpen);

    }

    [Fact]
    public void DashboardFooter_ClickKeepsSettingsOpen()
    {
        using var harness = new Harness();
        var layout = harness.Shell.ComputeBarLayout(1920, 1080, []);
        harness.ClickAt(layout.Clock.X + (layout.Clock.W / 2), layout.Clock.Y + (layout.Clock.H / 2));

        var row = DashboardPower.Button(DashboardLayout.Create(1920, 1080), 1080, 1);
        harness.ClickAt(row.X + (row.W / 2), row.Y + (row.H / 2));

        Assert.True(harness.Shell.Settings.IsOpen);
        Assert.Equal(DashboardPage.Audio, harness.Shell.Dashboard.Page);
        Assert.Equal(["Restart"], harness.Actions.Calls);
    }

    [Fact]
    public void SettingsPanel_EscCloses()
    {
        using var harness = new Harness();
        var clock = harness.Shell.ComputeBarLayout(1920, 1080, []).Clock;
        harness.ClickAt(clock.X + (clock.W / 2), clock.Y + (clock.H / 2));

        harness.Press(InputConstants.KeyEsc);
        harness.Release(InputConstants.KeyEsc);
        Assert.False(harness.Shell.Settings.IsOpen);
    }

    [Fact]
    public void VTReset_ReleasesASettingsSliderDrag()
    {
        using var harness = new Harness();
        var layout = harness.Shell.ComputeBarLayout(1920, 1080, []);
        harness.ClickAt(layout.Clock.X + (layout.Clock.W / 2), layout.Clock.Y + (layout.Clock.H / 2));
        var panel = harness.Shell.Dashboard.AudioPanel(harness.Shell.Dashboard.Layout(1920, 1080), harness.Shell.Settings);
        var track = Assert.IsType<SettingsPanel>(harness.Shell.Settings).MicrophoneTrackRect(panel);

        harness.Router.PlaceCursor(track.X + (track.W / 2), track.Y);
        harness.Press(InputConstants.ButtonLeft);
        Assert.True(harness.Shell.Settings.IsDraggingSlider);

        harness.Router.ResetInputState();

        Assert.False(harness.Shell.Settings.IsDraggingSlider);
    }

    // --- Pinned launchers: focus-or-launch and window claims ------------

    [Fact]
    public void PinnedButton_FocusesTheMatchingWindow()
    {
        using var harness = new Harness();
        harness.Shell.Pinned = [Pin("Test", ["test-app"])];
        harness.MapWindow(8, 11, 12, appId: "test-app");
        var surface = harness.MappedSurface(8);

        var layout = harness.Shell.ComputeBarLayout(1920, 1080, harness.Scene.TaskWindows());
        var rect = layout.Pinned[0].Rect;
        harness.ClickAt(rect.X + (rect.W / 2), rect.Y + (rect.H / 2));

        Assert.Equal(surface, harness.Seat.KeyboardFocus);
    }

    [Fact]
    public void PinnedButton_LaunchesWhenNoWindowMatches()
    {
        using var harness = new Harness();
        var fake = new FakeWindowRegistry();
        harness.Shell.Windows = fake;
        harness.Shell.Pinned = [Pin("Test", ["test-app"], ["test-app", "--flag"])];

        var layout = harness.Shell.ComputeBarLayout(1920, 1080, harness.Scene.TaskWindows());
        var rect = layout.Pinned[0].Rect;
        harness.ClickAt(rect.X + (rect.W / 2), rect.Y + (rect.H / 2));

        Assert.Single(fake.Launched);
        Assert.Equal(["test-app", "--flag"], fake.Launched[0]);
    }

    [Fact]
    public void MostRecentMatching_PicksTheNewestMatchingWindow()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, appId: "test-app");
        harness.MapWindow(30, 31, 32, appId: "TEST-APP");

        var registry = new SceneWindowRegistry(harness.Scene, harness.Seat, "wayland-test");
        Assert.Equal(harness.MappedSurface(30), registry.MostRecentMatching(["test-app"]));
    }

    [Fact]
    public void TaskButtons_SkipWindowsClaimedByPinnedLaunchers()
    {
        using var harness = new Harness();
        harness.Shell.Pinned = [Pin("Test", ["test-app"])];
        harness.MapWindow(8, 11, 12, title: "One", appId: "test-app");
        harness.MapWindow(30, 31, 32, title: "Two");

        harness.RevealDock();
        harness.RenderFrame();
        var layout = harness.Shell.LastBarLayout!;

        Assert.True(layout.Pinned[0].Running);
        Assert.Equal("Two", Assert.Single(layout.Tasks).Task.Label);
    }

    [Theory]
    [InlineData(900, 1)]
    [InlineData(900, 2)]
    [InlineData(600, 1)]
    public void TooManyPins_KeepClockAndRunningWindowAccessible(int physicalWidth, int scale)
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Last", appId: "app-31");
        var pins = Enumerable.Range(0, 32).Select(i => Pin($"App {i}", [$"app-{i}"])).ToArray();
        var width = physicalWidth / scale;
        var layout = Bar.ComputeLayout(width, 700 / scale, Bar.ClockString(), harness.Scene.TaskWindows(), pins);
        Assert.True(layout.Pinned.Length < pins.Length);
        Assert.All(layout.Pinned, button => Assert.True(button.Rect.X >= layout.Bounds.X && button.Rect.X + button.Rect.W <= layout.Clock.X));
        Assert.Equal("Last", Assert.Single(layout.Tasks).Task.Label);
    }

    [Fact]
    public void FittingPins_DoNotDisappearWhenTheirWindowOpens()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, appId: "app-0");
        var pins = Enumerable.Range(0, 6).Select(i => Pin($"App {i}", [$"app-{i}"])).ToArray();
        var layout = Bar.ComputeLayout(650, 700, Bar.ClockString(), harness.Scene.TaskWindows(), pins);
        Assert.Equal(6, layout.Pinned.Length);
        Assert.Empty(layout.Tasks);
    }

    [Fact]
    public void OverflowingPins_DoNotOscillateWhenEvictingARunningPin()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Last", appId: "app-6");
        var pins = Enumerable.Range(0, 8).Select(i => Pin($"App {i}", [$"app-{i}"])).ToArray();
        var clockWidth = ShellText.Measure(Bar.ClockString(), ShellText.BarEm).Width + Bar.Pad + Bar.EdgePad;
        var width = 24 + (2 * Bar.EdgePad) + (6 * (Bar.IconBoxSize + Bar.PinGap)) + clockWidth;
        var layout = Bar.ComputeLayout(width, 700, Bar.ClockString(), harness.Scene.TaskWindows(), pins);
        Assert.True(layout.Pinned.Length < 6);
        Assert.Equal("Last", Assert.Single(layout.Tasks).Task.Label);
    }

    [Fact]
    public void NarrowBar_PrefersAVisibleWindowWhenOnlyTheTaskFits()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Window", appId: "other");
        var pins = Enumerable.Range(0, 10).Select(i => Pin($"App {i}", [$"app-{i}"])).ToArray();
        var clockWidth = ShellText.Measure(Bar.ClockString(), ShellText.BarEm).Width + Bar.Pad + Bar.EdgePad;
        var width = 24 + (2 * Bar.EdgePad) + clockWidth + Bar.IconBoxSize + Bar.PinGap;
        var layout = Bar.ComputeLayout(width, 700, Bar.ClockString(), harness.Scene.TaskWindows(), pins);
        Assert.Empty(layout.Pinned);
        Assert.Equal("Window", Assert.Single(layout.Tasks).Task.Label);
    }

    private sealed class FakeSystemActions : ISystemActions
    {
        public List<string> Calls { get; } = [];

        public void LogOut() => Calls.Add("LogOut");

        public void Restart() => Calls.Add("Restart");

        public void ShutDown() => Calls.Add("ShutDown");
    }

    private sealed class FakeWindowRegistry : IWindowRegistry
    {
        public List<string[]> Launched { get; } = [];

        public SurfaceHandler? MostRecentMatching(IReadOnlyList<string> matchKeys) => null;

        public void RaiseAndFocus(SurfaceHandler surface, IReadOnlyList<int> heldKeys)
        {
        }

        public int? Launch(IReadOnlyList<string> argv, Action? exited = null, Action<string, string>? failed = null) { Launched.Add([.. argv]); return null; }
    }

    private sealed class Harness : IDisposable
    {
        private readonly DisplayServer _server;
        private readonly string _poolFile;

        public Harness(SeatState? seat = null, string? taskbarPath = null, Func<PinnedLauncher[]>? resolvePinned = null,
            Action<string>? savePinRemoval = null, Func<string, PinnedLauncher?>? resolvePin = null,
            Func<string, string?>? findPinDesktopId = null, Action<string>? savePinAddition = null,
            Action<string, string, bool>? savePinMove = null, Func<DashboardApp[]>? installedApps = null, bool animateShell = false,
            ISystemActions? systemActions = null, IVolumeControl? volumeControl = null)
        {
            var socketPath = Path.Combine(Path.GetTempPath(), $"atomic-test-{Guid.NewGuid():N}");
            Scene = new Scene { AnimateShell = animateShell };
            Seat = seat ?? new SeatState { HasKeyboardDevice = true, HasPointerDevice = true };
            Actions = systemActions as FakeSystemActions ?? new FakeSystemActions();
            Shell = new Shell(systemActions ?? Actions, volumeControl: volumeControl, taskbarPath: taskbarPath)
            {
                SocketName = "wayland-test",
                ResolvePinned = resolvePinned,
                SavePinRemoval = savePinRemoval,
                ResolvePin = resolvePin,
                FindPinDesktopId = findPinDesktopId ?? (_ => null),
                SavePinAddition = savePinAddition,
                SavePinMove = savePinMove,
                Dashboard = new Dashboard(installedApps, appSectionsPath: socketPath + "-app-sections.json"),
            };
            Shell.Windows = new SceneWindowRegistry(Scene, Seat, "wayland-test");
            Scene.Shell = Shell;
            Router = new InputRouter(Scene, Seat, () => Quit = true, Shell);
            _server = new DisplayServer(socketPath, handlerFactory: new CompositorHandlerFactory(Scene, Seat));
            _server.Start();
            Client = new TestClient(_server.SocketPath);
            CompositorSessionTests.Handshake(Client);
            (Content, _poolFile) = CompositorSessionTests.SetupShm(Client);
            Client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(4), WireArgument.String("wl_seat"), WireArgument.UInt32(7), WireArgument.NewId(20));
            Client.RegisterObject(20, "wl_seat");
            BindXdg();
        }

        public Scene Scene { get; }

        public SeatState Seat { get; }

        public Shell Shell { get; }

        public FakeSystemActions Actions { get; }

        public InputRouter Router { get; }

        public TestClient Client { get; }

        public byte[] Content { get; }

        public bool Quit { get; private set; }

        /// <summary>What a blitted content pixel looks like in the render span.</summary>
        public uint ContentPixel => MemoryMarshal.Read<uint>(Content);

        public void BindXdg()
        {
            Client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(7), WireArgument.String("xdg_wm_base"), WireArgument.UInt32(6), WireArgument.NewId(10));
            Client.RegisterObject(10, "xdg_wm_base");
        }

        /// <summary>Maps a window through the full dance, optionally titled and app-id'd.</summary>
        public void MapWindow(uint surfaceId, uint xdgSurfaceId, uint toplevelId, string? title = null, string? appId = null)
        {
            Client.SendRequest(4, "wl_compositor", "create_surface", WireArgument.NewId(surfaceId));
            Client.RegisterObject(surfaceId, "wl_surface");
            Client.SendRequest(10, "xdg_wm_base", "get_xdg_surface", WireArgument.NewId(xdgSurfaceId), WireArgument.Object(surfaceId));
            Client.RegisterObject(xdgSurfaceId, "xdg_surface");
            Client.SendRequest(xdgSurfaceId, "xdg_surface", "get_toplevel", WireArgument.NewId(toplevelId));
            Client.RegisterObject(toplevelId, "xdg_toplevel");
            if (title is not null)
            {
                Client.SendRequest(toplevelId, "xdg_toplevel", "set_title", WireArgument.String(title));
            }

            if (appId is not null)
            {
                Client.SendRequest(toplevelId, "xdg_toplevel", "set_app_id", WireArgument.String(appId));
            }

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

        public SurfaceHandler MappedSurface(uint surfaceId) =>
            Scene.Surfaces.First(s => s.Id == surfaceId);

        /// <summary>Renders one frame into a span sized for the scene's output.</summary>
        public byte[] RenderFrame()
        {
            var buffer = new byte[Scene.OutputSize.Width * Scene.OutputSize.Height * 4];
            Scene.Render(buffer, Scene.OutputSize.Width, Scene.OutputSize.Height, Scene.OutputSize.Width * 4, frame: 0);
            return buffer;
        }

        public void Press(ushort code) =>
            Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, code, InputConstants.KeyPressed));

        public void Release(ushort code) =>
            Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, code, InputConstants.KeyReleased));

        public void MovePointer(int dx, int dy)
        {
            Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeX, dx));
            Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventRelative, InputConstants.RelativeY, dy));
        }

        /// <summary>Moves the cursor to the point and clicks there (full click).</summary>
        public void RevealDock() =>
            Router.PlaceCursor(Scene.OutputSize.Width / 2, Scene.OutputSize.Height - 1);

        public void ClickAt(int x, int y)
        {
            if (y >= Scene.OutputSize.Height - Atomic.Desktop.Compositor.Shell.BarHeight)
            {
                RevealDock();
            }

            Router.PlaceCursor(x, y);
            Press(InputConstants.ButtonLeft);
            Release(InputConstants.ButtonLeft);
        }

        /// <summary>Registers the wl_keyboard and waits for its keymap.</summary>
        public void OpenKeyboard()
        {
            Client.SendRequest(20, "wl_seat", "get_keyboard", WireArgument.NewId(21));
            Client.RegisterObject(21, "wl_keyboard");
            Client.ReadUntil(21, "keymap");
        }

        /// <summary>Registers the wl_pointer.</summary>
        public void OpenPointer()
        {
            Client.SendRequest(20, "wl_seat", "get_pointer", WireArgument.NewId(22));
            Client.RegisterObject(22, "wl_pointer");
        }

        /// <summary>Maps a popup on the parent's xdg_surface through the dance.</summary>
        public void MapPopup(uint parentXdgSurfaceId, uint popupSurfaceId, uint popupXdgSurfaceId, uint popupId,
            bool grab = false, uint grabSerial = 0, Scene? display = null)
        {
            Client.SendRequest(10, "xdg_wm_base", "create_positioner", WireArgument.NewId(14));
            Client.RegisterObject(14, "xdg_positioner");
            Client.SendRequest(14, "xdg_positioner", "set_size", WireArgument.Int32(50), WireArgument.Int32(40));
            Client.SendRequest(14, "xdg_positioner", "set_anchor_rect", WireArgument.Int32(10), WireArgument.Int32(20), WireArgument.Int32(1), WireArgument.Int32(1));
            Client.SendRequest(4, "wl_compositor", "create_surface", WireArgument.NewId(popupSurfaceId));
            Client.RegisterObject(popupSurfaceId, "wl_surface");
            Client.SendRequest(10, "xdg_wm_base", "get_xdg_surface", WireArgument.NewId(popupXdgSurfaceId), WireArgument.Object(popupSurfaceId));
            Client.RegisterObject(popupXdgSurfaceId, "xdg_surface");
            Client.SendRequest(popupXdgSurfaceId, "xdg_surface", "get_popup", WireArgument.NewId(popupId), WireArgument.Object(parentXdgSurfaceId), WireArgument.Object(14));
            Client.RegisterObject(popupId, "xdg_popup");
            if (grab)
            {
                Client.SendRequest(popupId, "xdg_popup", "grab", WireArgument.Object(20), WireArgument.UInt32(grabSerial));
            }

            Client.SendRequest(popupSurfaceId, "wl_surface", "commit");
            Client.ReadUntil(popupId, "configure");
            var configure = Client.ReadUntil(popupXdgSurfaceId, "configure");
            Client.SendRequest(popupXdgSurfaceId, "xdg_surface", "ack_configure", WireArgument.UInt32(configure.Arguments[0].AsUInt32()));
            Client.SendRequest(popupSurfaceId, "wl_surface", "attach", WireArgument.Object(7), WireArgument.Int32(0), WireArgument.Int32(0));
            Client.SendRequest(popupSurfaceId, "wl_surface", "commit");
            CompositorSessionTests.WaitFor(
                () => (display ?? Scene).Surfaces.FirstOrDefault(s => s.Id == popupSurfaceId),
                value => value is { IsMapped: true });
        }

        /// <summary>Drains events until the sync done, keeping the messages.</summary>
        public List<DecodedMessage> DrainUntilRoundTrip()
        {
            Client.SendRequest(1, "wl_display", "sync", WireArgument.NewId(92));
            Client.RegisterObject(92, "wl_callback");
            var seen = new List<DecodedMessage>();
            while (true)
            {
                var message = Client.ReadEvent();
                if (message.ObjectId == 92 && Client.EventName(message) == "done")
                {
                    return seen;
                }

                seen.Add(message);
            }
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
                    return seen;
                }

                seen.Add((message.ObjectId, Client.EventName(message)));
            }
        }

        public void Dispose()
        {
            Shell.Settings.Close();
            Shell.Taskbar.Context?.Unload();
            _server.Dispose();
            if (File.Exists(_poolFile))
            {
                File.Delete(_poolFile);
            }
        }
    }
}
