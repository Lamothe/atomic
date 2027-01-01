using System.Runtime.InteropServices;
using Atomic.Desktop.Input;
using Atomic.Desktop.Protocol;
using Atomic.Desktop.Server;

namespace Atomic.Desktop.Compositor.Tests;

/// <summary>
/// xdg_toplevel's window-state requests: minimised windows leave the screen
/// but keep their taskbar button, and fullscreen can be entered and exited.
/// </summary>
public class WindowStateTests
{
    private static uint PixelAt(byte[] buffer, int stride, int x, int y) =>
        MemoryMarshal.Read<uint>(buffer.AsSpan((y * stride) + (x * 4)));

    [Fact]
    public void SetMaximized_AnswersWithAConfigureSayingMaximized()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12);
        harness.DrainUntilRoundTrip();

        harness.Client.SendRequest(12, "xdg_toplevel", "set_maximized");

        var roleConfigure = harness.Client.ReadUntil(12, "configure");
        Assert.Equal(BitConverter.GetBytes(1u), roleConfigure.Arguments[2].AsArray().ToArray());
        Assert.Equal(harness.Scene.WorkArea.W, roleConfigure.Arguments[0].AsInt32());
        Assert.Equal(harness.Scene.WorkArea.H, roleConfigure.Arguments[1].AsInt32());

        // Every role configure is wrapped by an xdg_surface.configure serial.
        harness.Client.ReadUntil(11, "configure");
    }

    [Fact]
    public void UnsetMaximized_KeepsThePolicyState_ButStillAnswers()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12);
        var surface = harness.MappedSurface(8);
        var placed = (surface.Position, surface.Width, surface.Height);
        harness.DrainUntilRoundTrip();

        harness.Client.SendRequest(12, "xdg_toplevel", "unset_maximized");

        // Atomic has no floating state: the truthful answer is "still
        // maximised". The client gets a configure either way, so its pending
        // state settles instead of waiting forever.
        var roleConfigure = harness.Client.ReadUntil(12, "configure");
        Assert.Equal(BitConverter.GetBytes(1u), roleConfigure.Arguments[2].AsArray().ToArray());
        harness.Client.ReadUntil(11, "configure");

        Assert.Equal(placed, (surface.Position, surface.Width, surface.Height));
        Assert.False(surface.Hidden);
    }

    [Fact]
    public void SetFullscreen_EntersFullscreenAndRestoresMaximizedState()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12);
        harness.DrainUntilRoundTrip();

        harness.Client.SendRequest(12, "xdg_toplevel", "set_fullscreen", WireArgument.Object(0));
        var roleConfigure = harness.Client.ReadUntil(12, "configure");
        var states = roleConfigure.Arguments[2].AsArray().ToArray();

        Assert.Equal(BitConverter.GetBytes(2u), states);
        Assert.Equal(harness.Scene.WorkArea.W, roleConfigure.Arguments[0].AsInt32());
        harness.Client.ReadUntil(11, "configure");

        // Leaving fullscreen returns to Atomic's maximized policy.
        harness.Client.SendRequest(12, "xdg_toplevel", "unset_fullscreen");
        var again = harness.Client.ReadUntil(12, "configure");
        Assert.Equal(BitConverter.GetBytes(1u), again.Arguments[2].AsArray().ToArray());
        harness.Client.ReadUntil(11, "configure");
    }

    [Fact]
    public void FullscreenPreferenceIsInFirstConfigureAndDoesNotFullscreenDialogs()
    {
        var dir = Directory.CreateTempSubdirectory("atomic-fullscreen-");
        try
        {
            using var harness = new Harness();
            var prefs = new AppLaunchPreferences(Path.Combine(dir.FullName, "startup"), Path.Combine(dir.FullName, "fullscreen"));
            prefs.ToggleFullscreen("atomic-piano.desktop");
            harness.Shell.LaunchPreferences = prefs;
            harness.Shell.Pinned = [new("Piano", "atomic-piano.desktop", ["atomic.piano"], [], null, null)];
            harness.OpenDecorations();
            harness.CreateToplevel(8, 11, 12);
            harness.Client.SendRequest(12, "xdg_toplevel", "set_app_id", WireArgument.String("atomic.piano"));
            harness.Client.SendRequest(70, XdgDecorationManager.Interface, "get_toplevel_decoration", WireArgument.NewId(71), WireArgument.Object(12));
            harness.Client.RegisterObject(71, "zxdg_toplevel_decoration_v1");
            harness.Client.SendRequest(71, "zxdg_toplevel_decoration_v1", "set_mode", WireArgument.UInt32(2));
            harness.Client.SendRequest(8, "wl_surface", "commit");
            var initial = harness.Client.ReadUntil(12, "configure");
            Assert.Equal(BitConverter.GetBytes(2u), initial.Arguments[2].AsArray().ToArray());
            Assert.Equal(harness.Scene.WorkArea.W, initial.Arguments[0].AsInt32());
            Assert.Equal(harness.Scene.WorkArea.H, initial.Arguments[1].AsInt32());
            var configure = harness.Client.ReadUntil(11, "configure");
            harness.Client.SendRequest(11, "xdg_surface", "ack_configure", WireArgument.UInt32(configure.Arguments[0].AsUInt32()));
            harness.Client.SendRequest(8, "wl_surface", "attach", WireArgument.Object(7), WireArgument.Int32(0), WireArgument.Int32(0));
            harness.Client.SendRequest(8, "wl_surface", "commit");
            harness.RoundTrip();
            var parent = harness.MappedSurface(8).XdgRole!.Toplevel!;
            Assert.True(parent.IsFullscreen);
            Assert.False(parent.HasTitleBar);

            harness.CreateToplevel(30, 31, 32);
            harness.Client.SendRequest(32, "xdg_toplevel", "set_parent", WireArgument.Object(12));
            harness.Client.SendRequest(32, "xdg_toplevel", "set_app_id", WireArgument.String("atomic.piano"));
            var dialog = harness.MapExisting(30, 31, 32).XdgRole!.Toplevel!;
            Assert.False(dialog.IsFullscreen);

            harness.Client.SendRequest(12, "xdg_toplevel", "unset_fullscreen");
            harness.RoundTrip();
            Assert.False(parent.IsFullscreen);
            Assert.True(parent.HasTitleBar);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void TitleBarMenu_LetsYouChooseEitherSideAndRestoreFullWidth()
    {
        using var harness = new Harness();
        harness.Scene.OutputSize = (801, 600);
        harness.OpenPointer();
        harness.OpenDecorations();
        harness.MapWindow(8, 11, 12, decorationId: 71);
        var first = harness.MappedSurface(8);
        var height = 600 - WindowChrome.TitleBarHeight;

        var bar = WindowChrome.Bounds(first);
        Assert.Equal(46, bar.H);
        Assert.Equal(bar.Y + bar.H, first.Visible.Y);
        var close = WindowTitleBar.Button(bar, TitleBarAction.Close);
        var minimize = WindowTitleBar.Button(bar, TitleBarAction.Minimize);
        Assert.Equal(11, close.Y - bar.Y);
        Assert.Equal(11, bar.Y + bar.H - (close.Y + close.H));
        Assert.Equal(close.Y, minimize.Y);
        Assert.Equal(24, close.W);
        Assert.Equal(24, minimize.W);
        Assert.Equal(13, close.X - (minimize.X + minimize.W));
        Assert.Equal(11, bar.X + bar.W - (close.X + close.W));
        Assert.Null(WindowChrome.Hit(first, minimize.X + minimize.W + 6, minimize.Y + minimize.H / 2));

        // The old button's slot is now ordinary titlebar space, with no glyph or hit target.
        var oldSlotX = minimize.X - 13 - minimize.W / 2;
        var titleY = bar.Y + bar.H / 2;
        Assert.Equal(WindowTitleBar.Background, PixelAt(harness.RenderFrame(), 801 * 4, oldSlotX, titleY));
        Assert.Null(WindowChrome.Hit(first, oldSlotX, titleY));
        harness.ClickAt(oldSlotX, titleY);
        Assert.Null(harness.Shell.DockMenu);

        var picker = harness.OpenTitleBarMenu(first);
        Assert.Equal((0, WindowChrome.TitleBarHeight, 801, height), first.Visible);
        Assert.Equal(default, picker.TileChoice(WindowDock.None));
        Assert.Equal(titleY + 1, picker.Bounds.Y);
        Assert.False(harness.Shell.DockVisible);
        harness.ClickAt(10, 200);
        Assert.Null(harness.Shell.DockMenu);
        Assert.Equal(801, first.Visible.W);
        harness.OpenTitleBarMenu(first);
        harness.ChooseTileSide(WindowDock.Left);
        var events = harness.DrainUntilRoundTrip();
        var configure = events.Last(message => message.ObjectId == 12 && harness.Client.EventName(message) == "configure");
        Assert.Equal(400, configure.Arguments[0].AsInt32());
        Assert.Equal(height, configure.Arguments[1].AsInt32());
        Assert.Equal(new uint[] { 5, 6, 7, 8, 4 }, MemoryMarshal.Cast<byte, uint>(configure.Arguments[2].AsArray().Span).ToArray());
        Assert.DoesNotContain(events, message => message.ObjectId == 22 && harness.Client.EventName(message) == "button");
        Assert.Equal((0, WindowChrome.TitleBarHeight, 400, height), first.Visible);
        Assert.Null(harness.Scene.HitTest(400, 100));

        harness.MapWindow(30, 31, 32, decorationId: 72);
        var second = harness.MappedSurface(30);
        harness.OpenTitleBarMenu(second);
        harness.ChooseTileSide(WindowDock.Right);
        Assert.Equal((400, WindowChrome.TitleBarHeight, 401, height), second.Visible);
        Assert.Same(first, harness.Scene.HitTest(399, 100));
        Assert.Same(second, harness.Scene.HitTest(400, 100));

        harness.OpenTitleBarMenu(second);
        harness.ChooseTileSide(WindowDock.Right);
        Assert.Equal((400, WindowChrome.TitleBarHeight, 401, height), second.Visible);

        harness.OpenTitleBarMenu(first);
        harness.ChooseTileSide(WindowDock.None);
        Assert.Equal((0, WindowChrome.TitleBarHeight, 801, height), first.Visible);
        Assert.Same(first, harness.Scene.HitTest(400, 100));
        Assert.Equal(WindowDock.Right, second.XdgRole!.Toplevel!.Dock);

        harness.ClickAt(close.X + close.W / 2, close.Y + close.H / 2);
        harness.Client.ReadUntil(12, "close");
    }

    [Theory]
    [InlineData(640, 1, "Freehand")]
    [InlineData(640, 2, "Freehand")]
    [InlineData(320, 1, "This long window title has to fit without moving into the controls")]
    [InlineData(320, 2, "This long window title has to fit without moving into the controls")]
    public void TitleBar_KeepsTitleCentredAndOutsideTheControls(int width, int scale, string title)
    {
        var height = WindowChrome.TitleBarHeight;
        var stride = width * scale * 4;
        var blank = new byte[stride * height * scale];
        var titled = new byte[blank.Length];
        var window = new WindowChromeFrame(new Rect(0, height, width, 400), "", true);
        var chrome = WindowChrome.BuiltIn;
        var damage = DamageRect.For(width * scale, height * scale);
        chrome.Draw(blank, stride, window, scale, damage);
        chrome.Draw(titled, stride, window with { Title = title }, scale, damage);

        var minX = width * scale;
        var maxX = -1;
        var minY = height * scale;
        var maxY = -1;
        for (var y = 0; y < height * scale; y++)
        {
            for (var x = 0; x < width * scale; x++)
            {
                if (PixelAt(blank, stride, x, y) == PixelAt(titled, stride, x, y))
                    continue;

                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
            }
        }

        Assert.True(maxX >= minX, "The title should paint visible text");
        // Font side bearings can move the ink a little relative to the centred advance.
        Assert.InRange(minX + maxX + 1 - width * scale, -4 * scale, 4 * scale);
        Assert.InRange(minY + maxY + 1 - height * scale, -2 * scale, 2 * scale);
        var minimize = WindowTitleBar.Button(chrome.Bounds(window), TitleBarAction.Minimize);
        Assert.True(maxX < minimize.X * scale, "Title ink must not overlap the controls");
    }

    [Fact]
    public void TitleBar_CloseAndMinimizeUseRoundButtonsAndStillWork()
    {
        using var harness = new Harness();
        harness.OpenDecorations();
        harness.MapWindow(8, 11, 12, decorationId: 71);
        harness.MapWindow(30, 31, 32, decorationId: 72);
        var first = harness.MappedSurface(8);
        var second = harness.MappedSurface(30);
        var bar = WindowChrome.Bounds(second);
        var frame = harness.RenderFrame();
        var stride = harness.Scene.OutputSize.Width * 4;
        var close = Centre(TitleBarAction.Close);
        var minimize = Centre(TitleBarAction.Minimize);

        foreach (var (x, y) in new[] { close, minimize })
        {
            Assert.Equal(0xFF121212u, PixelAt(frame, stride, x - 10, y - 10));
            Assert.Equal(0xFF2E2E2Eu, PixelAt(frame, stride, x - 10, y));
        }
        Assert.Equal(Chrome.PanelText, PixelAt(frame, stride, close.X, close.Y));
        Assert.Equal(Chrome.PanelText, PixelAt(frame, stride, minimize.X, minimize.Y + 3));

        harness.ClickAt(minimize.X, minimize.Y);
        Assert.True(second.Hidden);
        Assert.False(first.Hidden);
        harness.ClickAt(close.X, close.Y);
        harness.Client.ReadUntil(12, "close");

        (int X, int Y) Centre(TitleBarAction action)
        {
            var button = WindowTitleBar.Button(bar, action);
            return (button.X + button.W / 2, button.Y + button.H / 2);
        }
    }

    [Fact]
    public void TitleBar_HoverRepaintsBothButtonsWhenThePointerMovesBetweenThem()
    {
        using var harness = new Harness();
        harness.OpenDecorations();
        harness.MapWindow(8, 11, 12, decorationId: 71);
        var surface = harness.MappedSurface(8);
        var scene = harness.Scene;
        var (width, height) = scene.OutputSize;
        var bar = WindowChrome.Bounds(surface);
        var minimize = WindowTitleBar.Button(bar, TitleBarAction.Minimize);
        var close = WindowTitleBar.Button(bar, TitleBarAction.Close);
        var damage = new DamageRect[DamageTracker.Capacity];
        scene.TakeDamage(width, height, damage);

        MoveTo(minimize);
        var frame = harness.RenderFrame();
        Assert.Equal(WindowTitleBar.HoverButtonBackground, Disc(frame, minimize));
        Assert.Equal(WindowTitleBar.ButtonBackground, Disc(frame, close));
        var count = scene.TakeDamage(width, height, damage);
        Assert.Contains(damage.Take(count), rect => rect.Contains(minimize.ToDamage(1)));

        MoveTo(close);
        frame = harness.RenderFrame();
        Assert.Equal(WindowTitleBar.ButtonBackground, Disc(frame, minimize));
        Assert.Equal(WindowTitleBar.HoverCloseBackground, Disc(frame, close));
        count = scene.TakeDamage(width, height, damage);
        Assert.Contains(damage.Take(count), rect => rect.Contains(minimize.ToDamage(1)));
        Assert.Contains(damage.Take(count), rect => rect.Contains(close.ToDamage(1)));

        harness.Router.PlaceCursor(minimize.X + minimize.W + 6, minimize.Y + minimize.H / 2);
        Assert.Equal(WindowTitleBar.ButtonBackground, Disc(harness.RenderFrame(), close));
        count = scene.TakeDamage(width, height, damage);
        Assert.Contains(damage.Take(count), rect => rect.Contains(close.ToDamage(1)));

        // Pick a sample of the disc left of the pointer and away from the glyph.
        uint Disc(byte[] pixels, Rect button) => PixelAt(pixels, width * 4, button.X + 5, button.Y + button.H / 2);
        void MoveTo(Rect button) => harness.Router.PlaceCursor(button.X + button.W - 7, button.Y + button.H / 2);
    }

    [Fact]
    public void ReloadWindowChrome_KeepsTiledWindowAndFocusAndRetainsTheActiveBuildOnFailure()
    {
        var directory = Directory.CreateTempSubdirectory("atomic-window-chrome-");
        try
        {
            var path = Path.Combine(directory.FullName, WindowChromeModules.AssemblyFile);
            using var harness = new Harness(windowChromePath: path);
            harness.OpenDecorations();
            harness.MapWindow(8, 11, 12, decorationId: 71);
            var window = harness.MappedSurface(8);
            harness.OpenTitleBarMenu(window);
            harness.ChooseTileSide(WindowDock.Left);
            var tiledBounds = window.Visible;
            Assert.Equal(WindowDock.Left, window.XdgRole!.Toplevel!.Dock);

            File.Copy(Path.Combine(AppContext.BaseDirectory, WindowChromeModules.AssemblyFile), path);
            harness.Router.ReloadModule(WindowChromeModules.Id);
            var active = harness.Shell.WindowChromeModule;
            Assert.Equal("Atomic.WindowChrome", active.GetType().Assembly.GetName().Name);
            var bar = WindowChrome.Bounds(window);
            Assert.Equal(46, bar.H);
            Assert.Equal(tiledBounds.Y, bar.Y + bar.H);
            Assert.Contains("active: " + TaskbarGeneration.InstalledBuild(path), harness.Router.DescribeModules());
            Assert.Equal(tiledBounds, window.Visible);
            Assert.Same(window, harness.Seat.KeyboardFocus);

            harness.Router.PlaceCursor(200, 200);
            var frame = harness.RenderFrame();
            Assert.Equal(0xFF121212u, PixelAt(frame, 1920 * 4, bar.X + 10, bar.Y + bar.H / 2));

            File.WriteAllText(path, "invalid assembly");
            Assert.Throws<InvalidOperationException>(() => harness.Router.ReloadModule(WindowChromeModules.Id));
            Assert.Same(active, harness.Shell.WindowChromeModule);
            Assert.Contains("active build kept", harness.Router.DescribeModules());
            harness.OpenTitleBarMenu(window);
            harness.ChooseTileSide(WindowDock.None);
            Assert.Equal(1920, window.Visible.W);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void ClientDrawnWindow_PaintsAndReceivesClicksToTheRightEdge()
    {
        using var harness = new Harness();
        harness.Scene.OutputSize = (801, 600);
        harness.OpenPointer();
        harness.MapWindow(8, 11, 12);
        var window = harness.MappedSurface(8);
        Assert.Equal((0, 0, 801, 600), window.Visible);

        harness.Router.PlaceCursor(100, 100);
        var frame = harness.RenderFrame();
        Assert.Equal(harness.ContentPixel, PixelAt(frame, 801 * 4, 800, 14));
        Assert.Equal(harness.ContentPixel, PixelAt(frame, 801 * 4, 800, 200));
        Assert.Same(window, harness.Scene.HitTest(800, 14, out var titleBar));
        Assert.Null(titleBar);

        harness.ClickAt(800, 14);
        var buttons = harness.DrainUntilRoundTrip().Where(message =>
            message.ObjectId == 22 && harness.Client.EventName(message) == "button");
        Assert.Equal(new uint[] { 1, 0 }, buttons.Select(message => message.Arguments[3].AsUInt32()));
    }

    [Fact]
    public void ClientSideDecoration_CanRequestTheSameMenuWithInputFromItsOwnWindow()
    {
        using var harness = new Harness();
        harness.Scene.OutputSize = (800, 600);
        harness.OpenPointer();
        harness.MapWindow(8, 11, 12);
        var first = harness.MappedSurface(8);
        var firstSerial = harness.PressAt(200, 20, InputConstants.ButtonRight);
        Assert.Null(harness.Shell.DockMenu);

        harness.MapWindow(30, 31, 32);
        var second = harness.MappedSurface(30);
        Assert.True(harness.Scene.DockWindow(second, WindowDock.Right));
        var (x, y) = second.Position;
        const int localX = 8, localY = 4;
        var anchorX = x + localX * second.Width / second.ContentWidth;
        var anchorY = y + localY * second.Height / second.ContentHeight;
        var serial = harness.PressAt(anchorX, anchorY, InputConstants.ButtonRight);
        Assert.Null(harness.Shell.DockMenu);
        RequestMenu(0);
        Assert.Null(harness.Shell.DockMenu);
        RequestMenu(firstSerial);
        Assert.Null(harness.Shell.DockMenu);

        RequestMenu(serial);
        var menu = Assert.IsType<DockMenu>(harness.Shell.DockMenu);
        Assert.Same(second, menu.TileWindow);
        Assert.Equal(anchorX, menu.Bounds.X);
        Assert.Equal(anchorY + 1, menu.Bounds.Y);
        harness.ChooseTileSide(WindowDock.Left);
        Assert.Equal(WindowDock.Left, second.XdgRole!.Toplevel!.Dock);
        Assert.Equal(WindowDock.None, first.XdgRole!.Toplevel!.Dock);

        void RequestMenu(uint inputSerial)
        {
            harness.Client.SendRequest(32, "xdg_toplevel", "show_window_menu", WireArgument.Object(20),
                WireArgument.UInt32(inputSerial), WireArgument.Int32(localX), WireArgument.Int32(localY));
            harness.RoundTrip();
        }
    }

    [Fact]
    public void ClientSideDecoration_UsesTheDockMenuAndCanSwitchToOneSystemTitleBar()
    {
        using var harness = new Harness();
        harness.OpenDecorations();
        harness.MapWindow(8, 11, 12, decorationId: 71, decorationMode: 1);
        var window = harness.MappedSurface(8);
        Assert.False(window.XdgRole!.Toplevel!.HasTitleBar);
        Assert.Same(window, harness.Scene.HitTest(2, 2));

        harness.MapWindow(30, 31, 32);
        Assert.Same(harness.MappedSurface(30), harness.Scene.HitTest(200, 200));
        ClickTileInDockMenu(WindowDock.Left);
        Assert.Equal((0, 0, 960, 1080), window.Visible);
        Assert.Same(window, harness.Scene.HitTest(200, 200));

        harness.DrainUntilRoundTrip();
        harness.Client.SendRequest(71, "zxdg_toplevel_decoration_v1", "set_mode", WireArgument.UInt32(2));
        Assert.Equal(2u, harness.Client.ReadUntil(71, "configure").Arguments[0].AsUInt32());
        var size = harness.Client.ReadUntil(12, "configure");
        var configure = harness.Client.ReadUntil(11, "configure");
        Assert.Equal(1080 - WindowChrome.TitleBarHeight, size.Arguments[1].AsInt32());
        Assert.False(window.XdgRole.Toplevel.HasTitleBar);

        harness.Client.SendRequest(11, "xdg_surface", "ack_configure", WireArgument.UInt32(configure.Arguments[0].AsUInt32()));
        harness.Client.SendRequest(8, "wl_surface", "commit");
        harness.RoundTrip();
        Assert.True(window.XdgRole.Toplevel.HasTitleBar);
        Assert.Equal((0, WindowChrome.TitleBarHeight, 960, 1080 - WindowChrome.TitleBarHeight), window.Visible);

        ClickTileInDockMenu(WindowDock.Right);
        Assert.Equal((960, WindowChrome.TitleBarHeight, 960, 1080 - WindowChrome.TitleBarHeight), window.Visible);
        ClickTileInDockMenu(WindowDock.None);
        Assert.Equal((0, WindowChrome.TitleBarHeight, 1920, 1080 - WindowChrome.TitleBarHeight), window.Visible);

        void ClickTileInDockMenu(WindowDock side)
        {
            harness.Router.PlaceCursor(960, 1079);
            harness.RenderFrame();
            var task = harness.Shell.LastBarLayout!.Tasks.Single(task => task.Task.Surface == window).Rect;
            harness.ClickAt(task.X + task.W / 2, task.Y + task.H / 2, InputConstants.ButtonRight);
            var menu = Assert.IsType<DockMenu>(harness.Shell.DockMenu);
            Assert.Same(window, menu.TileWindow);
            harness.ChooseTileSide(side);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SuperArrows_TileTheFocusedAppRegardlessOfItsTitleBar(bool serverDecorated)
    {
        using var harness = new Harness();
        harness.OpenKeyboard();
        if (serverDecorated)
        {
            harness.OpenDecorations();
        }
        harness.MapWindow(8, 11, 12, decorationId: serverDecorated ? 71u : null);
        var window = harness.MappedSurface(8);
        harness.ClickAt(200, 200);
        harness.DrainUntilRoundTrip();
        var top = serverDecorated ? WindowChrome.TitleBarHeight : 0;

        Press(InputConstants.KeyLeft);
        Assert.Equal((0, top, 960, 1080 - top), window.Visible);
        Press(InputConstants.KeyRight);
        Assert.Equal((960, top, 960, 1080 - top), window.Visible);
        Press(InputConstants.KeyRight);
        Assert.Equal((0, top, 1920, 1080 - top), window.Visible);
        Assert.False(harness.Shell.Dashboard.IsOpen);
        Assert.DoesNotContain(harness.DrainUntilRoundTrip(), message => message.ObjectId == 21 &&
            harness.Client.EventName(message) == "key" &&
            message.Arguments[2].AsUInt32() is InputConstants.KeyLeft or InputConstants.KeyRight);

        void Press(ushort key)
        {
            harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyLeftMeta, InputConstants.KeyPressed));
            harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, key, InputConstants.KeyPressed));
            harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, key, InputConstants.KeyReleased));
            harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyLeftMeta, InputConstants.KeyReleased));
        }
    }

    [Fact]
    public void SuperF11TogglesFullscreenWithoutSendingF11ToTheApp()
    {
        using var harness = new Harness();
        harness.OpenKeyboard();
        harness.OpenDecorations();
        harness.MapWindow(8, 11, 12, decorationId: 71);
        var window = harness.MappedSurface(8);
        harness.ClickAt(200, 200);
        harness.DrainUntilRoundTrip();
        Toggle();
        Assert.True(window.XdgRole!.Toplevel!.IsFullscreen);
        Assert.Equal((0, 0, 1920, 1080), window.Visible);
        Toggle();
        Assert.False(window.XdgRole.Toplevel.IsFullscreen);
        Assert.Equal(WindowChrome.TitleBarHeight, window.Visible.Y);
        Assert.DoesNotContain(harness.DrainUntilRoundTrip(), message => message.ObjectId == 21 &&
            harness.Client.EventName(message) == "key" && message.Arguments[2].AsUInt32() == InputConstants.KeyF11);

        void Toggle()
        {
            harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyLeftMeta, InputConstants.KeyPressed));
            harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyF11, InputConstants.KeyPressed));
            harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyF11, InputConstants.KeyReleased));
            harness.Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, InputConstants.KeyLeftMeta, InputConstants.KeyReleased));
        }
    }

    [Fact]
    public void TitleBarMenu_EntersFullscreenAndExitingRestoresTheTile()
    {
        using var harness = new Harness();
        harness.OpenDecorations();
        harness.MapWindow(8, 11, 12, decorationId: 71);
        var surface = harness.MappedSurface(8);
        harness.OpenTitleBarMenu(surface);
        harness.ChooseTileSide(WindowDock.Left);
        var tile = surface.Visible;
        Assert.Equal(harness.Scene.WorkArea.W / 2, tile.W);

        var menu = harness.OpenTitleBarMenu(surface);
        var choice = menu.EnterFullscreenChoice;
        Assert.True(choice.W > 0);
        harness.ClickAt(choice.X + choice.W / 2, choice.Y + choice.H / 2);
        Assert.Null(harness.Shell.DockMenu);
        Assert.True(surface.XdgRole!.Toplevel!.IsFullscreen);
        Assert.Equal((0, 0, harness.Scene.WorkArea.W, harness.Scene.WorkArea.H), surface.Visible);
        Assert.False(surface.XdgRole.Toplevel.HasTitleBar);
        Assert.Same(surface, harness.Scene.HitTest(200, 20));

        harness.Client.SendRequest(12, "xdg_toplevel", "unset_fullscreen");
        harness.RoundTrip();
        Assert.Equal(tile, surface.Visible);
    }

    [Fact]
    public void SetMinimized_BeforeMapping_ChangesNothing()
    {
        using var harness = new Harness();
        harness.CreateToplevel(8, 11, 12);

        // Nothing is on screen yet; there is nothing to hide.
        harness.Client.SendRequest(12, "xdg_toplevel", "set_minimized");
        harness.MapExisting(8, 11, 12);

        var surface = harness.MappedSurface(8);
        Assert.True(surface.IsMapped);
        Assert.False(surface.Hidden);

        harness.Router.PlaceCursor(500, 500);
        Assert.Equal(harness.ContentPixel, PixelAt(harness.RenderFrame(), 1920 * 4, 2, 2));
    }

    [Fact]
    public void SetMinimized_HidesTheWindowButKeepsItsTaskButton()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Hello");
        var surface = harness.MappedSurface(8);
        harness.ClickAt(2, 2);
        Assert.Equal(surface, harness.Seat.KeyboardFocus);

        harness.Client.SendRequest(12, "xdg_toplevel", "set_minimized");
        harness.RoundTrip();

        // Still mapped (the buffer stays current), but off the screen, out
        // of hit-testing, and off the keyboard.
        Assert.True(surface.IsMapped);
        Assert.True(surface.Hidden);
        Assert.Null(harness.Scene.HitTest(2, 2));
        Assert.NotEqual(surface, harness.Seat.KeyboardFocus);

        var task = Assert.Single(harness.Scene.TaskWindows());
        Assert.Equal("Hello", task.Label);
        Assert.True(task.Minimized);

        var render = harness.RenderFrame();
        Assert.NotEqual(harness.ContentPixel, PixelAt(render, 1920 * 4, 2, 2));
    }

    [Fact]
    public void TaskButton_RestoresAMinimisedWindow()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Hello");
        var surface = harness.MappedSurface(8);
        harness.Client.SendRequest(12, "xdg_toplevel", "set_minimized");
        harness.RoundTrip();
        Assert.True(surface.Hidden);

        var layout = harness.Scene.Shell!.ComputeBarLayout(1920, 1080, harness.Scene.TaskWindows());
        var rect = layout.Tasks.Single().Rect;
        harness.Router.PlaceCursor(1920 / 2, 1080 - 1);
        harness.ClickAt(rect.X + (rect.W / 2), rect.Y + (rect.H / 2));

        Assert.False(surface.Hidden);
        Assert.Equal(surface, harness.Seat.KeyboardFocus);
        Assert.False(Assert.Single(harness.Scene.TaskWindows()).Minimized);

        var render = harness.RenderFrame();
        Assert.Equal(harness.ContentPixel, PixelAt(render, 1920 * 4, 2, 2));
    }

    [Fact]
    public void MinimisedWindow_StopsReceivingFrameCallbacks()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12);
        harness.Client.SendRequest(8, "wl_surface", "frame", WireArgument.NewId(50));
        harness.Client.RegisterObject(50, "wl_callback");
        harness.Client.SendRequest(8, "wl_surface", "commit");
        harness.RoundTrip();

        harness.Client.SendRequest(12, "xdg_toplevel", "set_minimized");
        harness.RoundTrip();
        harness.Scene.CompleteFrame();

        // A hidden window's clock stops: the callback stays queued instead of
        // waking a client that cannot be seen.
        Assert.DoesNotContain(harness.CollectUntilRoundTrip(), entry => entry.ObjectId == 50);

        harness.Scene.Restore(harness.MappedSurface(8));
        harness.Scene.CompleteFrame();
        harness.Client.ReadUntil(50, "done");
    }

    [Fact]
    public void MinimisingTheFocusedWindow_HandsTheKeyboardToTheTopmostOther()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "First");
        harness.MapWindow(30, 31, 32, title: "Second");
        var first = harness.MappedSurface(8);
        var second = harness.MappedSurface(30);
        harness.Seat.SetKeyboardFocus(second, []);
        Assert.Equal(second, harness.Seat.KeyboardFocus);

        harness.Client.SendRequest(32, "xdg_toplevel", "set_minimized");
        harness.RoundTrip();

        Assert.True(second.Hidden);
        Assert.Equal(first, harness.Seat.KeyboardFocus);
    }

    [Fact]
    public void MinimisingTheOnlyWindow_ClearsTheFocus()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12);
        var surface = harness.MappedSurface(8);
        harness.Seat.SetKeyboardFocus(surface, []);

        harness.Client.SendRequest(12, "xdg_toplevel", "set_minimized");
        harness.RoundTrip();

        Assert.Null(harness.Seat.KeyboardFocus);
    }

    [Fact]
    public void MinimisingAnUnfocusedWindow_LeavesFocusAlone()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Bottom");
        harness.MapWindow(30, 31, 32, title: "Focused");
        harness.MapWindow(40, 41, 42, title: "Top");
        var bottom = harness.MappedSurface(8);
        var focused = harness.MappedSurface(30);

        // A third window mapped on top without taking the keyboard.
        harness.Seat.SetKeyboardFocus(focused, []);

        harness.Client.SendRequest(12, "xdg_toplevel", "set_minimized");
        harness.RoundTrip();

        Assert.True(bottom.Hidden);
        Assert.Equal(focused, harness.Seat.KeyboardFocus);
    }

    [Fact]
    public void MinimisingTheFocusedWindow_CarriesTheHeldKeys()
    {
        using var harness = new Harness();
        harness.OpenKeyboard();
        harness.MapWindow(8, 11, 12, title: "First");
        harness.MapWindow(30, 31, 32, title: "Second");
        var first = harness.MappedSurface(8);
        var second = harness.MappedSurface(30);
        harness.Seat.SetKeyboardFocus(first, [InputConstants.KeyA]);
        var enter = harness.Client.ReadUntil(21, "enter");
        Assert.Equal(first.Id, enter.Arguments[1].AsObject());

        harness.Client.SendRequest(12, "xdg_toplevel", "set_minimized");

        // The new focus hears about the key that is still down; otherwise the
        // release would land on a client that never saw the press.
        var next = harness.Client.ReadUntil(21, "enter");
        Assert.Equal(second.Id, next.Arguments[1].AsObject());
        Assert.Equal(BitConverter.GetBytes((uint)InputConstants.KeyA), next.Arguments[2].AsArray().ToArray());
    }

    [Fact]
    public void MinimisedWindow_CannotMapAPopup()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Hello");
        var window = harness.MappedSurface(8);
        harness.Client.SendRequest(12, "xdg_toplevel", "set_minimized");
        harness.RoundTrip();
        Assert.True(window.Hidden);
        Assert.Null(harness.Seat.KeyboardFocus);

        // A menu opened by a hidden window has nowhere to appear and no
        // business taking the keyboard. The commit still carries a buffer,
        // so the popup is hidden rather than drawn as a role-less surface.
        harness.MapPopup(11, 15, 16, 13);

        var popup = harness.Scene.Surfaces.First(surface => surface.Id == 15);
        Assert.True(popup.Hidden);
        Assert.Null(harness.Scene.HitTest(popup.Position.X + 1, popup.Position.Y + 1));
        Assert.Null(harness.Seat.KeyboardFocus);

        // A further commit changes nothing and, in particular, does not
        // repeat popup_done at the client.
        harness.Client.SendRequest(15, "wl_surface", "attach", WireArgument.Object(7), WireArgument.Int32(0), WireArgument.Int32(0));
        harness.Client.SendRequest(15, "wl_surface", "commit");
        Assert.DoesNotContain(
            harness.CollectUntilRoundTrip(),
            entry => entry.ObjectId == 13 || entry.EventName == "popup_done");
    }

    [Fact]
    public void PopupHiddenByAMinimisedWindow_ReturnsWithTheWindow()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Hello");
        var window = harness.MappedSurface(8);
        harness.Client.SendRequest(12, "xdg_toplevel", "set_minimized");
        harness.RoundTrip();
        harness.MapPopup(11, 15, 16, 13);

        var popup = harness.Scene.Surfaces.First(surface => surface.Id == 15);
        Assert.True(popup.Hidden);

        // The window comes back and the client commits the popup again (it
        // ignored popup_done): the surface must not stay invisible for the
        // rest of its life.
        harness.Scene.Restore(window);
        harness.Client.SendRequest(15, "wl_surface", "attach", WireArgument.Object(7), WireArgument.Int32(0), WireArgument.Int32(0));
        harness.Client.SendRequest(15, "wl_surface", "commit");
        harness.RoundTrip();

        Assert.False(popup.Hidden);
        Assert.Equal(harness.ContentPixel, PixelAt(harness.RenderFrame(), 1920 * 4, popup.Visible.X + 1, popup.Visible.Y + 1));
    }

    [Fact]
    public void EndingAGrab_DoesNotStealFocusFromAnotherWindow()
    {
        using var harness = new Harness();
        harness.OpenPointer();
        harness.MapWindow(8, 11, 12, title: "Menu host");
        harness.MapWindow(30, 31, 32, title: "Elsewhere");
        var other = harness.MappedSurface(30);

        var serial = harness.PressAt(2, 2);
        harness.MapPopup(11, 15, 16, 13, grab: true, grabSerial: serial, dismissed: false);

        // The user switches windows with Alt+Tab while the menu is open.
        harness.Seat.SetKeyboardFocus(other, []);
        harness.Scene.DismissPopupGrabs();

        Assert.Equal(other, harness.Seat.KeyboardFocus);
    }

    [Fact]
    public void MinimisingAWindowWithAnOpenMenu_CarriesTheHeldKeys()
    {
        using var harness = new Harness();
        harness.OpenKeyboard();
        harness.OpenPointer();
        harness.MapWindow(8, 11, 12, title: "First");
        harness.MapWindow(30, 31, 32, title: "Second");
        var first = harness.MappedSurface(8);
        var second = harness.MappedSurface(30);

        // A menu grabs the pointer and keyboard while a key is held: the
        // teardown of that grab is what used to wipe the key set.
        var serial = harness.PressAt(2, 2);
        harness.MapPopup(11, 15, 16, 13, grab: true, grabSerial: serial, dismissed: false);
        var popup = harness.MappedSurface(15);
        harness.Seat.SetKeyboardFocus(popup, [InputConstants.KeyA]);
        harness.Client.ReadUntil(21, "enter");

        harness.Client.SendRequest(12, "xdg_toplevel", "set_minimized");

        var enter = harness.Client.ReadUntil(21, "enter");
        Assert.Equal(second.Id, enter.Arguments[1].AsObject());
        Assert.Equal(BitConverter.GetBytes((uint)InputConstants.KeyA), enter.Arguments[2].AsArray().ToArray());
        Assert.Equal(second, harness.Seat.KeyboardFocus);

        // The handback is sent before the popup is unmapped, so the enter is
        // not the end of the request: sync before looking at the surfaces.
        harness.RoundTrip();
        Assert.True(first.Hidden);
        Assert.False(popup.IsMapped);
    }

    [Fact]
    public void PinnedLauncher_RestoresAMinimisedWindow()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, title: "Hello", appId: "hello");
        var surface = harness.MappedSurface(8);
        harness.Client.SendRequest(12, "xdg_toplevel", "set_minimized");
        harness.RoundTrip();
        Assert.True(surface.Hidden);

        var launcher = new PinnedLauncher("Hello", "hello.desktop", ["hello"], ["hello"], null, null);
        launcher.Click(harness.Registry);

        Assert.False(surface.Hidden);
        Assert.Equal(surface, harness.Seat.KeyboardFocus);
    }

    [Fact]
    public async Task ChatGptRecovery_DoesNotTerminateADifferentClientWithItsAppId()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, appId: "chatgpt");
        var surface = harness.MappedSurface(8);
        harness.UnmapWindow(8);
        Assert.False(surface.IsMapped);
        Assert.True(surface.UnmapVersion > 0);

        var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(harness.Registry.TryRecoverChatGpt(["chatgpt"], () => launched.SetResult(), null));
        await launched.Task.WaitAsync(TimeSpan.FromSeconds(5));

        harness.RoundTrip();
        Assert.False(surface.Gone);
    }

    [Fact]
    public void ChatGptRecovery_LeavesMinimisedWindowsForNormalFocus()
    {
        using var harness = new Harness();
        harness.MapWindow(8, 11, 12, appId: "chatgpt");
        var surface = harness.MappedSurface(8);
        harness.Client.SendRequest(12, "xdg_toplevel", "set_minimized");
        harness.RoundTrip();

        Assert.True(surface.Hidden);
        Assert.Equal(0, surface.UnmapVersion);
        Assert.False(harness.Registry.TryRecoverChatGpt(["chatgpt"], () => throw new InvalidOperationException(), null));
    }

    private sealed class Harness : IDisposable
    {
        private readonly DisplayServer _server;
        private readonly string _poolFile;

        public Harness(string? windowChromePath = null)
        {
            Scene = new Scene();
            Seat = new SeatState { HasKeyboardDevice = true, HasPointerDevice = true };
            Shell = new Shell(windowChromePath: windowChromePath);
            Registry = new SceneWindowRegistry(Scene, Seat, "wayland-test");
            Shell.Windows = Registry;
            Scene.Shell = Shell;
            Router = new InputRouter(Scene, Seat, () => { }, Shell);
            var socketPath = Path.Combine(Path.GetTempPath(), $"atomic-test-{Guid.NewGuid():N}");
            var factory = new CompositorHandlerFactory(Scene, Seat);
            _server = new DisplayServer(socketPath, factory.Globals, factory);
            _server.Start();
            Client = new TestClient(_server.SocketPath);
            CompositorSessionTests.Handshake(Client);
            (Content, _poolFile) = CompositorSessionTests.SetupShm(Client);
            Client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(4), WireArgument.String("wl_seat"), WireArgument.UInt32(7), WireArgument.NewId(20));
            Client.RegisterObject(20, "wl_seat");
            Client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(7), WireArgument.String("xdg_wm_base"), WireArgument.UInt32(6), WireArgument.NewId(10));
            Client.RegisterObject(10, "xdg_wm_base");
        }

        public Scene Scene { get; }

        public SeatState Seat { get; }

        public Shell Shell { get; }

        public SceneWindowRegistry Registry { get; }

        public InputRouter Router { get; }

        public TestClient Client { get; }

        public byte[] Content { get; }

        public uint ContentPixel => MemoryMarshal.Read<uint>(Content);

        public void RoundTrip()
        {
            Client.SendRequest(1, "wl_display", "sync", WireArgument.NewId(90));
            Client.RegisterObject(90, "wl_callback");
            Client.ReadUntil(90, "done");
        }

        /// <summary>Reads everything the server has queued, up to the sync done.</summary>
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

        /// <summary>Round trip, keeping only which object got which event.</summary>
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

        public void CreateToplevel(uint surfaceId, uint xdgSurfaceId, uint toplevelId)
        {
            Client.SendRequest(4, "wl_compositor", "create_surface", WireArgument.NewId(surfaceId));
            Client.RegisterObject(surfaceId, "wl_surface");
            Client.SendRequest(10, "xdg_wm_base", "get_xdg_surface", WireArgument.NewId(xdgSurfaceId), WireArgument.Object(surfaceId));
            Client.RegisterObject(xdgSurfaceId, "xdg_surface");
            Client.SendRequest(xdgSurfaceId, "xdg_surface", "get_toplevel", WireArgument.NewId(toplevelId));
            Client.RegisterObject(toplevelId, "xdg_toplevel");
        }

        /// <summary>Runs the configure/ack/attach/commit dance on a created toplevel.</summary>
        public SurfaceHandler MapExisting(uint surfaceId, uint xdgSurfaceId, uint toplevelId, uint? decorationId = null, uint decorationMode = 2)
        {
            Client.SendRequest(surfaceId, "wl_surface", "commit");
            if (decorationId is { } decoration)
            {
                Assert.Equal(decorationMode, Client.ReadUntil(decoration, "configure").Arguments[0].AsUInt32());
            }
            Client.ReadUntil(toplevelId, "configure");
            var configure = Client.ReadUntil(xdgSurfaceId, "configure");
            Client.SendRequest(xdgSurfaceId, "xdg_surface", "ack_configure", WireArgument.UInt32(configure.Arguments[0].AsUInt32()));
            Client.SendRequest(surfaceId, "wl_surface", "attach", WireArgument.Object(7), WireArgument.Int32(0), WireArgument.Int32(0));
            Client.SendRequest(surfaceId, "wl_surface", "commit");
            return CompositorSessionTests.WaitFor(
                () => Scene.Surfaces.FirstOrDefault(s => s.Id == surfaceId),
                value => value is { IsMapped: true })!;
        }

        public void OpenDecorations()
        {
            Client.SendRequest(2, "wl_registry", "bind", WireArgument.UInt32(14),
                WireArgument.String(XdgDecorationManager.Interface), WireArgument.UInt32(1), WireArgument.NewId(70));
            Client.RegisterObject(70, XdgDecorationManager.Interface);
        }

        public void MapWindow(uint surfaceId, uint xdgSurfaceId, uint toplevelId, string? title = null, string? appId = null,
            uint? decorationId = null, uint decorationMode = 2)
        {
            CreateToplevel(surfaceId, xdgSurfaceId, toplevelId);
            if (title is not null)
            {
                Client.SendRequest(toplevelId, "xdg_toplevel", "set_title", WireArgument.String(title));
            }

            if (appId is not null)
            {
                Client.SendRequest(toplevelId, "xdg_toplevel", "set_app_id", WireArgument.String(appId));
            }

            if (decorationId is { } decoration)
            {
                Client.SendRequest(70, XdgDecorationManager.Interface, "get_toplevel_decoration",
                    WireArgument.NewId(decoration), WireArgument.Object(toplevelId));
                Client.RegisterObject(decoration, "zxdg_toplevel_decoration_v1");
                Client.SendRequest(decoration, "zxdg_toplevel_decoration_v1", "set_mode", WireArgument.UInt32(decorationMode));
            }
            MapExisting(surfaceId, xdgSurfaceId, toplevelId, decorationId, decorationMode);
        }

        public void UnmapWindow(uint surfaceId)
        {
            Client.SendRequest(surfaceId, "wl_surface", "attach", WireArgument.Object(0), WireArgument.Int32(0), WireArgument.Int32(0));
            Client.SendRequest(surfaceId, "wl_surface", "commit");
            RoundTrip();
        }

        /// <summary>Maps a popup on the parent's xdg_surface through the dance.</summary>
        public void MapPopup(uint parentXdgSurfaceId, uint popupSurfaceId, uint popupXdgSurfaceId, uint popupId, bool grab = false, uint grabSerial = 0, bool dismissed = true)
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

            if (dismissed)
            {
                // A popup on a minimised window: popup_done, never mapped.
                Client.ReadUntil(popupId, "popup_done");
                return;
            }

            CompositorSessionTests.WaitFor(
                () => Scene.Surfaces.FirstOrDefault(surface => surface.Id == popupSurfaceId),
                value => value is { IsMapped: true });
        }

        /// <summary>Registers the wl_pointer.</summary>
        public void OpenPointer()
        {
            Client.SendRequest(20, "wl_seat", "get_pointer", WireArgument.NewId(22));
            Client.RegisterObject(22, "wl_pointer");
        }

        /// <summary>Presses at the point and returns the button serial the client received.</summary>
        public uint PressAt(int x, int y, ushort button = InputConstants.ButtonLeft)
        {
            Router.PlaceCursor(x, y);
            Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, button, InputConstants.KeyPressed));
            var serial = Client.ReadUntil(22, "button").Arguments[0].AsUInt32();
            Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, button, InputConstants.KeyReleased));
            return serial;
        }

        /// <summary>Registers the wl_keyboard and waits for its keymap.</summary>
        public void OpenKeyboard()
        {
            Client.SendRequest(20, "wl_seat", "get_keyboard", WireArgument.NewId(21));
            Client.RegisterObject(21, "wl_keyboard");
            Client.ReadUntil(21, "keymap");
        }

        public SurfaceHandler MappedSurface(uint surfaceId) =>
            Scene.Surfaces.First(s => s.Id == surfaceId);

        /// <summary>Moves the cursor to the point and clicks there (full click).</summary>
        public void ClickAt(int x, int y, ushort button = InputConstants.ButtonLeft)
        {
            Router.PlaceCursor(x, y);
            Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, button, InputConstants.KeyPressed));
            Router.ProcessEvent(new InputEvent(0, 0, InputConstants.EventKey, button, InputConstants.KeyReleased));
        }

        public DockMenu OpenTitleBarMenu(SurfaceHandler window)
        {
            var bar = WindowChrome.Bounds(window);
            ClickAt(bar.X + bar.W / 2, bar.Y + bar.H / 2, InputConstants.ButtonRight);
            var picker = Assert.IsType<DockMenu>(Shell.DockMenu);
            Assert.False(picker.KeepsDockVisible);
            Assert.Same(window, picker.TileWindow);
            return picker;
        }

        public void ChooseTileSide(WindowDock side)
        {
            var menu = Assert.IsType<DockMenu>(Shell.DockMenu);
            var choice = menu.TileChoice(side);
            Assert.True(choice.W > 0);
            ClickAt(choice.X + choice.W / 2, choice.Y + choice.H / 2);
            Assert.Null(Shell.DockMenu);
        }

        public byte[] RenderFrame()
        {
            var buffer = new byte[Scene.OutputSize.Width * Scene.OutputSize.Height * 4];
            Scene.Render(buffer, Scene.OutputSize.Width, Scene.OutputSize.Height, Scene.OutputSize.Width * 4, frame: 0);
            return buffer;
        }

        public void Dispose()
        {
            Client.Dispose();
            _server.Dispose();
            if (File.Exists(_poolFile))
            {
                File.Delete(_poolFile);
            }
        }
    }
}
