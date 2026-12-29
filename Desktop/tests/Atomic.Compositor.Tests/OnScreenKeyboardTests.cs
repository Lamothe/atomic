using Atomic.Desktop.Input;
using Atomic.Desktop.Protocol;

namespace Atomic.Desktop.Compositor.Tests;

public class OnScreenKeyboardTests
{
    [Fact]
    public void TouchOnlySeat_TypesIntoTheFocusedWindowWithoutClickThrough()
    {
        var shell = new Shell { Pinned = [ResolveKeyboardPin()] };
        using var harness = new InputTests.Harness(shell: shell, physicalKeyboard: false);
        harness.Scene.Shell = shell;
        var client = harness.Client;
        Assert.Equal(3u, client.ReadUntil(20, "capabilities").Arguments[0].AsUInt32());
        var focus = BindAndFocus(harness);
        client.SendRequest(20, "wl_seat", "get_pointer", WireArgument.NewId(22));
        client.RegisterObject(22, "wl_pointer");
        harness.RoundTrip();

        var (width, height) = harness.Scene.OutputSize;
        harness.Router.MoveTouchscreenPointer(0.5, 1, 100);
        Paint(harness.Scene);
        var bar = Assert.IsType<BarLayout>(shell.LastBarLayout);
        Tap(harness, Assert.Single(bar.Pinned).Rect);
        Assert.True(shell.Keyboard.IsOpen);
        Assert.True(shell.DockVisible);
        Assert.False(harness.Scene.AllowsGpuWindows);

        var layout = shell.Keyboard.Layout(width, height);
        Tap(harness, KeyBounds(layout, InputConstants.KeyLeftShift));
        Assert.Equal(OnScreenModifiers.Shift, shell.Keyboard.Latched);
        var a = KeyBounds(layout, InputConstants.KeyA);
        MoveTouch(harness, a);
        Key(harness, InputConstants.ButtonLeft, pressed: true);
        var beforeRelease = harness.CollectUntilRoundTrip();
        Assert.DoesNotContain((22u, "button"), beforeRelease);
        Assert.DoesNotContain((21u, "key"), beforeRelease);
        Assert.DoesNotContain((21u, "leave"), beforeRelease);
        Key(harness, InputConstants.ButtonLeft, pressed: false);

        AssertModifiers(harness, 1);
        AssertKey(harness, InputConstants.KeyA, pressed: true);
        AssertKey(harness, InputConstants.KeyA, pressed: false);
        AssertModifiers(harness, 0);
        Assert.Equal(OnScreenModifiers.None, shell.Keyboard.Latched);
        Assert.Same(focus, harness.Seat.KeyboardFocus);
        Assert.Null(harness.Seat.PointerFocus);
        Assert.Empty(harness.Seat.HeldKeys);
        Tap(harness, a);
        AssertKey(harness, InputConstants.KeyA, pressed: true);
        AssertKey(harness, InputConstants.KeyA, pressed: false);

        Tap(harness, layout.Dismiss);
        Assert.False(shell.Keyboard.IsOpen);
        Assert.Same(focus, harness.Seat.KeyboardFocus);
        var afterDismiss = harness.CollectUntilRoundTrip();
        Assert.DoesNotContain((21u, "leave"), afterDismiss);
        Assert.DoesNotContain((22u, "button"), afterDismiss);
    }

    [Fact]
    public void KeyboardPin_IsOptionalAndPersistsWhenAddedAndRemoved()
    {
        var config = Directory.CreateTempSubdirectory("atomic-keyboard-");
        try
        {
            const string machine = "test";
            var shell = new Shell
            {
                Dashboard = new Dashboard(() => DashboardApp.Installed([])),
                ResolvePin = id => PinnedApps.Resolve(Bar.IconSize, [], [], [[id]]).SingleOrDefault(),
                SavePinAddition = id => PinnedConfiguration.Add(config.FullName, config.FullName, machine, id),
                SavePinRemoval = id => PinnedConfiguration.Remove(config.FullName, config.FullName, machine, id),
                LaunchPreferences = new AppLaunchPreferences(Path.Combine(config.FullName, "startup"),
                    Path.Combine(config.FullName, "fullscreen")),
            };
            using var harness = new InputTests.Harness(shell: shell, physicalKeyboard: false);
            harness.Scene.Shell = shell;
            var (width, height) = harness.Scene.OutputSize;
            harness.Router.MoveTouchscreenPointer(0.5, 1, 100);
            Paint(harness.Scene);
            Assert.Empty(shell.LastBarLayout!.Pinned);
            Tap(harness, shell.LastBarLayout.Clock);
            Assert.True(shell.Dashboard.IsOpen);

            var layout = shell.Dashboard.Layout(width, height);
            var tile = layout.Tile(0);
            var (x, y) = Centre(tile);
            var app = CompositorSessionTests.WaitFor(() => shell.Dashboard.AppAt(layout, x, y), item => item is { IsKeyboard: true });
            Assert.Equal(OnScreenKeyboard.DesktopId, app?.Id);
            Tap(harness, tile, InputConstants.ButtonRight);
            var appMenu = Assert.IsType<DashboardAppMenu>(shell.Dashboard.Menu);
            Assert.Equal("Add to taskbar", appMenu.Items[0].Label);
            Tap(harness, appMenu.Row(0));
            Assert.True(Assert.Single(shell.Pinned).IsKeyboard);

            var path = PinnedConfiguration.SelectPath(config.FullName, config.FullName, machine);
            Assert.NotNull(path);
            var saved = PinnedConfiguration.Load(path);
            Assert.NotNull(saved);
            var restored = PinnedApps.Resolve(Bar.IconSize, [], [], saved);
            Assert.Single(restored, launcher => launcher.IsKeyboard);

            Paint(harness.Scene);
            var pin = Assert.Single(shell.LastBarLayout!.Pinned);
            Assert.False(pin.Running);
            Tap(harness, pin.Rect);
            Assert.False(shell.Dashboard.IsOpen);
            Assert.True(shell.Keyboard.IsOpen);
            Paint(harness.Scene);
            pin = Assert.Single(shell.LastBarLayout!.Pinned);
            Assert.True(pin.Running);
            Tap(harness, pin.Rect);
            Assert.False(shell.Keyboard.IsOpen);

            Tap(harness, pin.Rect, InputConstants.ButtonRight);
            var pinMenu = Assert.IsType<DockMenu>(shell.DockMenu);
            Assert.Equal(OnScreenKeyboard.DesktopId, pinMenu.RemovePinId);
            Assert.Null(pinMenu.StartupId);
            Tap(harness, pinMenu.Bounds);
            Assert.Empty(shell.Pinned);
            Assert.DoesNotContain(PinnedConfiguration.Load(path)!, ids => ids.Contains(OnScreenKeyboard.DesktopId));
            harness.Router.MoveTouchscreenPointer(0.5, 1, 100);
            Paint(harness.Scene);
            Assert.Empty(shell.LastBarLayout!.Pinned);
        }
        finally
        {
            config.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DashboardSearch_LaunchesTheBuiltInKeyboardAndPreservesFocus(bool launchWithEnter)
    {
        var shell = new Shell { Dashboard = new Dashboard(() => DashboardApp.Installed([])) };
        using var harness = new InputTests.Harness(shell: shell);
        harness.Scene.Shell = shell;
        var focus = BindAndFocus(harness);

        Key(harness, InputConstants.KeyLeftMeta, pressed: true);
        Key(harness, InputConstants.KeyLeftMeta, pressed: false);
        Assert.True(shell.Dashboard.IsOpen);
        // Search for "key" using the same input path as a physical keyboard.
        foreach (var code in new ushort[] { InputConstants.KeyK, 18, 21 })
        {
            Key(harness, code, pressed: true);
            Key(harness, code, pressed: false);
        }
        var (width, height) = harness.Scene.OutputSize;
        var layout = shell.Dashboard.Layout(width, height);
        var app = CompositorSessionTests.WaitFor(() => shell.Dashboard.SelectedApp(layout), item => item is { IsKeyboard: true });
        Assert.Equal(OnScreenKeyboard.Name, app?.Name);
        harness.CollectUntilRoundTrip();

        if (launchWithEnter)
        {
            Key(harness, InputConstants.KeyEnter, pressed: true);
            Key(harness, InputConstants.KeyEnter, pressed: false);
        }
        else
        {
            Tap(harness, layout.Tile(0));
        }

        Assert.False(shell.Dashboard.IsOpen);
        Assert.True(shell.Keyboard.IsOpen);
        Assert.Same(focus, harness.Seat.KeyboardFocus);
        Assert.DoesNotContain((21u, "key"), harness.CollectUntilRoundTrip());
        Tap(harness, KeyBounds(shell.Keyboard.Layout(width, height), InputConstants.KeyA));
        AssertKey(harness, InputConstants.KeyA, pressed: true);
        AssertKey(harness, InputConstants.KeyA, pressed: false);
    }

    [Fact]
    public void TapsPreservePhysicalModifiersAndIgnoreAKeyAlreadyHeld()
    {
        var shell = new Shell();
        using var harness = new InputTests.Harness(shell: shell);
        var focus = BindAndFocus(harness);
        ToggleWithShortcut(harness);
        Assert.True(shell.Keyboard.IsOpen);
        Assert.DoesNotContain(InputConstants.KeyK, harness.Seat.HeldKeys);
        Assert.Same(focus, harness.Seat.KeyboardFocus);
        harness.CollectUntilRoundTrip();

        var (width, height) = harness.Scene.OutputSize;
        var layout = shell.Keyboard.Layout(width, height);
        Key(harness, InputConstants.KeyRightShift, pressed: true);
        AssertKey(harness, InputConstants.KeyRightShift, pressed: true);
        AssertModifiers(harness, 1);
        Assert.Equal(OnScreenModifiers.Shift, shell.Keyboard.Physical);
        Tap(harness, KeyBounds(layout, InputConstants.KeyLeftCtrl));
        Tap(harness, KeyBounds(layout, InputConstants.KeyA));
        AssertModifiers(harness, 5);
        AssertKey(harness, InputConstants.KeyA, pressed: true);
        AssertKey(harness, InputConstants.KeyA, pressed: false);
        AssertModifiers(harness, 1);
        Assert.Equal(new[] { (int)InputConstants.KeyRightShift }, harness.Seat.HeldKeys);

        Key(harness, InputConstants.KeyA, pressed: true);
        AssertKey(harness, InputConstants.KeyA, pressed: true);
        Tap(harness, KeyBounds(layout, InputConstants.KeyA));
        Assert.DoesNotContain((21u, "key"), harness.CollectUntilRoundTrip());
        Assert.Contains(InputConstants.KeyA, harness.Seat.HeldKeys);
        Key(harness, InputConstants.KeyA, pressed: false);
        AssertKey(harness, InputConstants.KeyA, pressed: false);
        Key(harness, InputConstants.KeyRightShift, pressed: false);
        AssertKey(harness, InputConstants.KeyRightShift, pressed: false);
        AssertModifiers(harness, 0);
    }

    [Fact]
    public void APressDoesNotTypeAfterDraggingAwayOrChangingFocus()
    {
        var shell = new Shell();
        using var harness = new InputTests.Harness(shell: shell);
        var focus = BindAndFocus(harness);
        harness.MapWindow(30, 31, 32);
        ToggleWithShortcut(harness);
        harness.CollectUntilRoundTrip();
        var (width, height) = harness.Scene.OutputSize;
        var layout = shell.Keyboard.Layout(width, height);
        var a = KeyBounds(layout, InputConstants.KeyA);
        MoveTouch(harness, a);
        Key(harness, InputConstants.ButtonLeft, pressed: true);
        MoveTouch(harness, KeyBounds(layout, InputConstants.KeyK));
        Key(harness, InputConstants.ButtonLeft, pressed: false);
        Assert.DoesNotContain((21u, "key"), harness.CollectUntilRoundTrip());

        MoveTouch(harness, a);
        Key(harness, InputConstants.ButtonLeft, pressed: true);
        var second = harness.Scene.Surfaces.Single(surface => surface.Id == 30);
        Assert.Same(focus, harness.Seat.KeyboardFocus);
        harness.Seat.SetKeyboardFocus(second, []);
        Key(harness, InputConstants.ButtonLeft, pressed: false);
        Assert.DoesNotContain((21u, "key"), harness.CollectUntilRoundTrip());
        Assert.Same(second, harness.Seat.KeyboardFocus);

        harness.Router.ResetInputState();
        Assert.False(shell.Keyboard.IsOpen);
        Assert.True(harness.Scene.AllowsGpuWindows);
    }

    [Theory]
    [InlineData(320, 240)]
    [InlineData(640, 360)]
    [InlineData(1920, 1080)]
    public void LayoutFitsTheOutputAndSharesHitTargetsWithTheRenderer(int width, int height)
    {
        var keyboard = KeyboardLayout.Create(width, height);
        Assert.NotEmpty(keyboard.Keys);
        var panel = keyboard.Bounds.ToDamage(1);
        Assert.True(DamageRect.For(width, height).Contains(panel));
        Assert.True(panel.Y + panel.H < height - Shell.BarHeight);
        foreach (var (bounds, key) in keyboard.Keys)
        {
            Assert.True(panel.Contains(bounds.ToDamage(1)));
            Assert.Equal(key, keyboard.Hit(Centre(bounds))?.Key);
            Assert.NotEmpty(key.Label(OnScreenModifiers.None));
        }
        Assert.Equal("@", keyboard.Keys.Single(key => key.Key.Code == InputConstants.Key2).Key.Label(OnScreenModifiers.Shift));
        Assert.Null(keyboard.Hit((keyboard.Bounds.X, keyboard.Bounds.Y)));
    }

    [Theory]
    [InlineData(1, 100)]
    [InlineData(2, 200)]
    [InlineData(2, 125)]
    public void GlassBlursTheLiveBackdropAndSupportsPartialDamage(int scale, int presentationPercent)
    {
        const int logicalWidth = 736, logicalHeight = 424;
        var (width, height) = (logicalWidth * scale, logicalHeight * scale);
        var stride = width * 4;
        var shell = new Shell();
        var scene = new Scene
        {
            Scale = scale, PresentationScalePercent = presentationPercent, OutputSize = (logicalWidth, logicalHeight), Shell = shell,
        };
        shell.Keyboard.IsOpen = true;
        var keyboard = shell.Keyboard.Layout(logicalWidth, logicalHeight);
        var panel = keyboard.Bounds.ToDamage(scale);
        var edge = panel.Y + 76 * scale;
        var backdrop = new uint[width * height];
        backdrop.AsSpan(0, width * edge).Fill(0xFFFFFFFF);
        backdrop.AsSpan(width * edge).Fill(0xFF000000);
        Background.SetWallpaper(backdrop, width, height);

        var full = Paint(scene);
        var x = panel.X + 5 * scale;
        var above = full[(edge - 15 * scale) * stride + x * 4];
        var atEdge = full[edge * stride + x * 4];
        var below = full[(edge + 15 * scale) * stride + x * 4];
        Assert.True(above > atEdge && atEdge > below); // A sharp wallpaper edge becomes a gradient.
        var partial = full.ToArray();
        var a = KeyBounds(keyboard, InputConstants.KeyA).Scaled(scale);
        var patch = new DamageRect(a.X + a.W / 2, a.Y + 10 * scale, 8 * scale, a.H - 20 * scale);
        scene.RenderRegion(partial, width, height, stride, 0, patch, includePointer: false);
        Assert.Equal(full, partial); // Includes clipped alpha-blended key text.

        Span<DamageRect> damage = stackalloc DamageRect[DamageTracker.Capacity];
        scene.TakeDamage(width, height, damage);
        scene.MarkDirty(new DamageRect(panel.X - 3, edge, 1, 1));
        var count = scene.TakeDamage(width, height, damage);
        Assert.Contains(damage[..count].ToArray(), rect => rect.Intersects(panel));
    }

    private static SurfaceHandler BindAndFocus(InputTests.Harness harness)
    {
        harness.BindXdg();
        harness.MapWindow(8, 11, 12);
        var client = harness.Client;
        client.SendRequest(20, "wl_seat", "get_keyboard", WireArgument.NewId(21));
        client.RegisterObject(21, "wl_keyboard");
        var keymap = client.ReadUntil(21, "keymap");
        XkbKeymap.Close(keymap.Arguments[1].AsFileDescriptor());
        var focus = harness.Scene.Surfaces.Single(surface => surface.Id == 8);
        harness.Seat.SetKeyboardFocus(focus, []);
        Assert.Equal(8u, client.ReadUntil(21, "enter").Arguments[1].AsObject());
        AssertModifiers(harness, 0);
        return focus;
    }

    private static void ToggleWithShortcut(InputTests.Harness harness)
    {
        Key(harness, InputConstants.KeyLeftMeta, pressed: true);
        Key(harness, InputConstants.KeyK, pressed: true);
        Key(harness, InputConstants.KeyK, pressed: false);
        Key(harness, InputConstants.KeyLeftMeta, pressed: false);
    }

    private static PinnedLauncher ResolveKeyboardPin() =>
        PinnedApps.Resolve(Bar.IconSize, [], [], [[OnScreenKeyboard.DesktopId]]).Single();

    private static Rect KeyBounds(KeyboardLayout layout, ushort code) => layout.Keys.Single(cell => cell.Key.Code == code).Bounds;

    private static (int X, int Y) Centre(Rect rect) => (rect.X + rect.W / 2, rect.Y + rect.H / 2);

    private static void Tap(InputTests.Harness harness, Rect rect, ushort button = InputConstants.ButtonLeft)
    {
        MoveTouch(harness, rect);
        Key(harness, button, pressed: true);
        Key(harness, button, pressed: false);
    }

    private static void MoveTouch(InputTests.Harness harness, Rect rect)
    {
        var (width, height) = harness.Scene.OutputSize;
        var (x, y) = Centre(rect);
        harness.Router.MoveTouchscreenPointer((double)x / (width - 1), (double)y / (height - 1), 100);
    }

    private static void Key(InputTests.Harness harness, ushort code, bool pressed) =>
        harness.Router.ProcessEvent(new InputEvent(0, 100000, InputConstants.EventKey, code,
            pressed ? InputConstants.KeyPressed : InputConstants.KeyReleased));

    private static void AssertModifiers(InputTests.Harness harness, uint depressed)
    {
        var message = harness.NextEventOn(21);
        Assert.Equal("modifiers", harness.Client.EventName(message));
        Assert.Equal(depressed, message.Arguments[1].AsUInt32());
    }

    private static void AssertKey(InputTests.Harness harness, ushort code, bool pressed)
    {
        var message = harness.NextEventOn(21);
        Assert.Equal("key", harness.Client.EventName(message));
        Assert.Equal(code, message.Arguments[2].AsUInt32());
        Assert.Equal(pressed ? 1u : 0u, message.Arguments[3].AsUInt32());
    }

    private static byte[] Paint(Scene scene)
    {
        var (logicalWidth, logicalHeight) = scene.OutputSize;
        var (width, height) = (logicalWidth * scene.Scale, logicalHeight * scene.Scale);
        var pixels = new byte[width * height * 4];
        scene.RenderRegion(pixels, width, height, width * 4, 0, DamageRect.For(width, height), includePointer: false);
        return pixels;
    }
}
