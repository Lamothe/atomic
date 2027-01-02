using Atomic.Desktop.Drm;
using Atomic.Desktop.Server;

namespace Atomic.Desktop.Compositor;

/// <summary>One output's display socket, windows, dock and seat state.</summary>
internal sealed class DesktopSession : IDisposable
{
    private readonly DisplayServer _server;
    private readonly OutputState _outputState;
    private InputRouter? _inputRouter;
    private readonly SceneWindowRegistry _windows;
    private XWaylandBridge? _xWayland;
    internal Scene Scene { get; }
    internal SeatState Seat { get; }
    internal Shell Shell { get; }
    internal ScreenPower Power { get; } = new();
    internal Scanout Scanout { get; }
    internal string Display { get; }
    internal DrmOutput Output { get; }

    internal DesktopSession(DrmDevice device, DrmOutput output, string socketPath, Action quit,
        DmaBufReader? dmaBuf, DrmFlipQueue? flips, SeatState? sharedSeat = null, bool secondary = false, DmaBufReader? gpuReader = null, bool supervised = false)
    {
        Output = output;
        Seat = sharedSeat ?? new SeatState { HasOnScreenKeyboard = true };
        Display = Path.GetFileName(socketPath);
        var scalePicker = new DesktopScalePicker(output);
        var desktopScale = scalePicker.ActiveScale;
        var scale = desktopScale.RasterScale;
        Scene = new Scene
        {
            Scale = scale,
            PresentationScalePercent = desktopScale.Percent,
            WallpaperSize = (output.Mode.HDisplay, output.Mode.VDisplay),
            AnimateShell = true,
            FallbackBackground = supervised ? 0xFF000000u : null,
            OutputSize = desktopScale.LogicalSize(output.Mode.HDisplay, output.Mode.VDisplay),
        };

        var taskbarPath = TaskbarGeneration.PublishedPath(AppContext.BaseDirectory);
        PinnedLauncher[] ResolvePinned() => PinnedApps.Resolve(Bar.IconSize * Scene.Scale, Display, secondary);
        _windows = new SceneWindowRegistry(Scene, Seat, Display);
        var dashboard = new Dashboard();
        Shell = new Shell(new SystemActions(quit, supervised: supervised), taskbarPath: taskbarPath,
            windowChromePath: WindowChromeModules.PublishedPath(AppContext.BaseDirectory))
        {
            SocketName = Display,
            Windows = _windows,
            Pinned = ResolvePinned(),
            Dashboard = dashboard,
            ResolvePinned = ResolvePinned,
            SavePinRemoval = PinnedConfiguration.Remove,
            ResolvePin = id => PinnedApps.ResolvePin(id, Bar.IconSize * Scene.Scale, Display, secondary),
            SavePinAddition = PinnedConfiguration.Add,
            SavePinMove = PinnedConfiguration.Move,
        };
        Shell.ConfigureDashboardWidgets(DashboardWidgetModules.PublishedPath(AppContext.BaseDirectory));
        Scene.Shell = Shell;
        dashboard.Display.Scale = scalePicker;
        if (ResolutionPicker.Choices(output).Length > 1)
        {
            var layout = DashboardLayout.Create(Scene.OutputSize.Width, Scene.OutputSize.Height);
            dashboard.Display.Resolution = new ResolutionPicker(output, layout.DisplayHeightLimit);
        }

        var cursor = CursorSettings.Resolve();
        foreach (var name in new[] { cursor.Theme, cursor.Fallback, "default", "Adwaita" })
        {
            if (name is not null && CursorTheme.Open(name, cursor.Size) is { } theme && theme.Pointer(scale) is not null)
            {
                Scene.Cursors = theme;
                Console.Error.WriteLine($"atomic: cursor theme {name} at {cursor.Size}");
                break;
            }
        }

        if (Scene.Cursors is null)
        {
            Console.Error.WriteLine($"atomic: no cursor theme found ('{cursor.Theme}'); using the built-in arrow");
        }

        var outputInfo = new OutputInfo(output.Mode.HDisplay, output.Mode.VDisplay, output.Connector.MmWidth, output.Connector.MmHeight,
            (int)Math.Round(output.Mode.RefreshHz * 1000), scale, output.Connector.TypeName, output.Mode.Name,
            $"{output.Connector.TypeName}-{output.Connector.TypeId}", Scene.OutputSize);
        _outputState = new OutputState(outputInfo);
        var factory = new CompositorHandlerFactory(Scene, Seat, dmaBuf: dmaBuf, outputState: _outputState);
        _server = new DisplayServer(socketPath, factory.Globals, factory);
        try
        {
            Scanout = new Scanout(device, output, Scene, Power, flips, gpuReader);
            scalePicker.RequestScale = requested => Scanout.RequestScale(requested, logicalSize =>
            {
                if (Scene.OutputScalePercent != requested.Percent)
                {
                    void NotifyOutput()
                    {
                        _outputState.SetScale(requested, logicalSize);
                        scalePicker.Applied(requested);
                    }
                    if (_inputRouter is { } router) router.SetOutputScale(requested, logicalSize, NotifyOutput);
                    else Scene.SetOutputScale(requested, logicalSize, Scene.Cursor, NotifyOutput);
                }
                else scalePicker.Applied(requested);
                Scene.MarkDirty();
            }, () =>
            {
                scalePicker.ApplyFailed();
                Scene.MarkDirty();
            });
        }
        catch
        {
            _server.Dispose();
            Scene.Seat = null;
            throw;
        }
    }

    internal void Start(string? xWaylandHelper, DmaBufReader? xWaylandDmaBuf)
    {
        _server.Start();
        if (xWaylandHelper is not null)
        {
            _xWayland = new XWaylandBridge(xWaylandHelper, Scene, Seat, _outputState, xWaylandDmaBuf);
            _windows.XWayland = _xWayland;
        }
        Console.WriteLine($"atomic: {Display} driving {Output.Connector} at {Output.Mode}@{Output.Mode.RefreshHz:F2} Hz via CRTC {Output.CrtcId}, scale {Scene.OutputScalePercent}%");
    }

    internal void AttachInput(InputRouter router)
    {
        _inputRouter = router;
        Scene.ToplevelMapped = surface =>
        {
            if (surface.XdgRole?.Toplevel is { AppId.Length: > 0 } toplevel)
            {
                Console.WriteLine($"atomic: {Display} mapped {toplevel.AppId}");
            }
            router.FocusNewWindow(surface);
        };
        router.PlaceCursor(Scene.OutputSize.Width / 2, Scene.OutputSize.Height / 2);
    }

    public void Dispose()
    {
        Scanout.CancelPendingCapture();
        Shell.OutputAudio.Close();
        Shell.Settings.Close();
        _xWayland?.Dispose();
        _server.Dispose();
        Scene.Seat = null;
        Scanout.Dispose();
        Shell.Dashboard.Widgets.Unload();
    }
}
