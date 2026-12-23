using System.Net.Sockets;
using System.Runtime.InteropServices;
using Atomic.Desktop.Drm;

namespace Atomic.Desktop.Compositor.Greeter;

/// <summary>
/// The --greeter entry point: Atomic as greetd's login screen.
///
/// It is the same compositor — Scene, ScalePolicy, the evdev seat and
/// Scanout — with the desktop replaced by one full-frame overlay and the
/// greetd socket replacing the display server. It deliberately does not open
/// a Wayland socket or the control socket: a greeter owns the screen only
/// until it hands the VT to the authenticated session.
/// </summary>
internal static class GreeterApp
{
    internal static int Run()
    {
        InputHandoverLog.Write("greeter", "startup began");
        var socketPath = Environment.GetEnvironmentVariable("GREETD_SOCK");
        if (string.IsNullOrEmpty(socketPath))
        {
            Console.Error.WriteLine("atomic: --greeter must be started by greetd (GREETD_SOCK is not set)");
            return 1;
        }

        if (!File.Exists(GreeterController.SessionLauncher))
        {
            Console.Error.WriteLine("atomic: greeter: ATOMIC session launcher is missing");
            return 1;
        }

        var detection = Scanout.DetectGreeter();
        if (detection is null)
        {
            Console.Error.WriteLine("atomic: greeter: no usable connected output found");
            return 1;
        }

        var output = detection.Value.Output;

        // The native mode and shared scale policy also work before any user signs in.
        var scale = ScalePolicy.For(
            output.Mode.HDisplay,
            output.Mode.VDisplay,
            output.Connector.MmWidth,
            output.Connector.MmHeight);

        var scene = new Scene
        {
            Scale = scale,
            OutputSize = (output.Mode.HDisplay / scale, output.Mode.VDisplay / scale),
        };

        var defaultUser = GreeterUser.Default();
        var state = new GreeterState(defaultUser);
        var screen = new GreeterScreen(state, GreeterWallpaper.LoadCurrent(), pointer: () => scene.Cursor,
            cursorVisible: () => !scene.TouchscreenCursorHidden);
        var screenPower = new ScreenPower();
        using var caretTimer = new Timer(_ =>
        {
            if (state.CanEdit && !screenPower.IsBlanked)
            {
                scene.MarkDirty();
            }
        }, null, Timeout.Infinite, Timeout.Infinite);
        state.Dirty = () =>
        {
            screen.RestartCaretBlink();
            caretTimer.Change(GreeterScreen.CaretBlinkMilliseconds, GreeterScreen.CaretBlinkMilliseconds);
            scene.MarkDirty();
        };
        state.Dirty();
        scene.Overlay = screen;

        GreetdConnection connection;
        try
        {
            connection = GreetdConnection.Connect(socketPath);
        }
        catch (Exception exception) when (exception is SocketException or IOException)
        {
            Console.Error.WriteLine($"atomic: greeter: cannot connect to greetd at {socketPath}: {exception.Message}");
            return 1;
        }

        using var cancellation = new CancellationTokenSource();
        using var controller = new GreeterController(state, connection, cancellation.Cancel);

        var seat = new SeatState();
        using var input = new InputThread(
            scene,
            seat,
            () => cancellation.Cancel(),
            screenPower: screenPower,
            greeterKey: controller.Key,
            greeterClick: (x, y) => controller.Click(x, y, scene.OutputSize.Width, scene.OutputSize.Height));

        // greetd owns the VT, so there is no SessionSwitch here: the greeter user
        // cannot take VT_PROCESS. The evdev grab this process holds means
        // Ctrl+Alt+Fn never reaches the kernel console handler, and an
        // external VT switch (chvt over ssh) does not release the grab.
        // Ctrl+Alt+Esc leaves the graphical greeter and releases the input
        // devices before the wrapper starts the text prompt.
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            cancellation.Cancel();
        });
        using var sighup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, context =>
        {
            context.Cancel = true;
            cancellation.Cancel();
        });
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };

        using var device = detection.Value.Device;
        using var scanout = new Scanout(device, output, scene, screenPower);

        // Discover before Start: the reader threads exist per device, and the
        // hot-plug watcher only adds devices that appear later. Without this
        // the login screen would have no keyboard at all.
        input.Discover();
        input.Start();

        Console.WriteLine($"atomic: greeter on {output.Connector} at {output.Mode}, scale {scale} ({scene.OutputSize.Width}x{scene.OutputSize.Height} logical)");
        Console.WriteLine(defaultUser is null
            ? "atomic: greeter: asking for the username"
            : $"atomic: greeter: signing in as {defaultUser}");
        controller.Start();

        try
        {
            scanout.Run(cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown (SIGTERM from greetd, or a session was started).
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"atomic: greeter: scanout failed: {exception.Message}");
            return 1;
        }

        return controller.ExitCode;
    }

    internal static int Preview(string path, string wallpaper)
    {
        if (GreeterWallpaper.Load(wallpaper) is not { } image)
        {
            Console.Error.WriteLine("Could not read the preview wallpaper.");
            return 1;
        }

        const int width = 1440, height = 900, stride = width * 4;
        var state = new GreeterState(Environment.UserName);
        var pixels = new byte[stride * height];
        new GreeterScreen(state, image).Draw(pixels, width, height, stride, 1);
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        FrameDump.WritePng(output, pixels, stride, DamageRect.For(width, height));
        return 0;
    }
}
