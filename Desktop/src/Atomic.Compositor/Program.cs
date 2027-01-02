using Atomic.Desktop.Compositor.Locking;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Atomic.Desktop.Control;
using Atomic.Desktop.Compositor.Greeter;
using Atomic.Desktop.Drm;
using System.Net.Sockets;
using Atomic.Desktop.Server;

namespace Atomic.Desktop.Compositor;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args is ["--shell-dialog", .. var dialog])
            return ShellDialogProcess.Run(dialog);

        LiveReload.ReportProcess();

        if (args.Contains("--probe", StringComparer.Ordinal))
        {
            Probe.Run();
            if (Scanout.DetectDesktops() is { } selected)
            {
                using var probeDevice = selected.Device;
                foreach (var output in selected.Outputs)
                {
                    Console.WriteLine($"atomic: desktop {output.Connector} at {output.Mode}@{output.Mode.RefreshHz:F2} Hz via CRTC {output.CrtcId}");
                }
            }
            return 0;
        }

        // greetd greeter mode: Atomic draws the login screen itself, authenticates
        // through greetd's socket and hands the VT to ATOMIC. No display
        // server and no control socket are started; greetd owns the seat.
        if (args.FirstOrDefault() == "--greeter-preview")
        {
            if (args is ["--greeter-preview", var previewPath, var previewWallpaper])
            {
                return Atomic.Desktop.Compositor.Greeter.GreeterApp.Preview(previewPath, previewWallpaper);
            }

            Console.Error.WriteLine("Usage: Atomic.Compositor --greeter-preview OUTPUT.png WALLPAPER.jpg");
            return 2;
        }

        if (args.Contains("--greeter", StringComparer.Ordinal))
        {
            return Atomic.Desktop.Compositor.Greeter.GreeterApp.Run();
        }

        // The display server picks the first free socket (wayland-0 may already be
        // taken by another session's compositor in the same runtime directory).
        var runtimeDirectory = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? Path.GetTempPath();
        if (args is ["--headless", var headlessDisplay, var renderNode])
        {
            return HeadlessDisplay.Run(Path.Combine(runtimeDirectory, headlessDisplay), renderNode);
        }

        if (!DesktopStartupOptions.TryParse(args, out var startup))
        {
            Console.Error.WriteLine("Usage: Atomic.Compositor [DISPLAY] [--start-locked] [--lock-pin]");
            return 2;
        }
        var supervised = Environment.GetEnvironmentVariable("ATOMIC_SUPERVISED") == "1";
        var displayName = startup.DisplayName ?? Path.GetFileName(DisplayServer.FindFreeSocketPath(runtimeDirectory));
        var socketPath = Path.Combine(runtimeDirectory, displayName);

        // Single instance per seat, checked before any hardware is touched: a
        // sibling compositor's grab sweep would steal this session's devices the
        // moment it releases them, and the keyboard would die while the desktop
        // kept showing. Refuse to be either half of that pair.
        var controlPath = ControlClient.DefaultSocketPath;
        if (ControlServer.ListenerPresent(controlPath))
        {
            Console.Error.WriteLine("atomic: refusing to start — another compositor is already running");
            return 1;
        }

        using var cancellation = new CancellationTokenSource();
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

        var detection = DisplayStartup.WaitForOutput(
            refresh =>
            {
                var output = Scanout.DetectDesktops(out var allDisconnected, refresh);
                return (output, allDisconnected && VirtualTerminal.HasControllingConsole());
            },
            waiting: () => Console.Error.WriteLine("atomic: waiting for a display to connect"),
            retryInterval: TimeSpan.FromSeconds(2), cancellation.Token);
        if (detection is not { } displays)
        {
            if (cancellation.IsCancellationRequested)
            {
                return 0;
            }
            Console.Error.WriteLine("atomic: no usable connected output found");
            return 1;
        }

        using var device = displays.Device;
        if (cancellation.IsCancellationRequested)
        {
            return 0;
        }
        using var sessionSwitch = new SessionSwitch();
        if (sessionSwitch.VtState is null)
        {
            Console.Error.WriteLine("atomic: refusing to start — no controlling VT (run from a console login, not ssh)");
            return 1;
        }

        ApplyBrowserDefaults();

        var xWaylandHelper = XWaylandSession.FindHelper();
        var gpuWindows = Environment.GetEnvironmentVariable("ATOMIC_GPU_COMPOSITING") switch
        {
            null => AppContext.TryGetSwitch("Atomic.Desktop.GpuCompositing", out var enabled) && enabled,
            "1" => true,
            _ => false,
        };
        var nativeDmaBuf = gpuWindows || Environment.GetEnvironmentVariable("ATOMIC_DMABUF") == "1";
        using var renderReader = nativeDmaBuf || xWaylandHelper is not null
            ? DmaBufReader.TryOpen(DmaBufReader.FindRenderNode(device.Path))
            : null;
        var dmaBuf = nativeDmaBuf ? renderReader : null;
        using var flips = displays.Outputs.Length > 1 ? new DrmFlipQueue(device) : null;
        IconLoader.InitializeLocalVfs();
        using var primary = new DesktopSession(device, ResolutionPicker.Select(displays.Outputs[0]), socketPath, cancellation.Cancel, dmaBuf, flips, gpuReader: gpuWindows ? renderReader : null, supervised: supervised);

        DesktopSession? CreateDellDesktop(DrmOutput output)
        {
            try
            {
                var secondaryPath = Path.Combine(runtimeDirectory, $"{displayName}-dell");
                return new DesktopSession(device, output, secondaryPath, cancellation.Cancel, dmaBuf, flips, primary.Seat, secondary: true, gpuReader: gpuWindows ? renderReader : null, supervised: supervised);
            }
            catch (Exception exception) when (exception is DrmException or IOException or SocketException or InvalidOperationException)
            {
                Console.Error.WriteLine($"atomic: could not create the Dell desktop: {exception.Message}");
                return null;
            }
        }

        bool TryLightDellDesktop(DesktopSession desktop)
        {
            try
            {
                desktop.Scanout.Initialize();
                return true;
            }
            catch (DrmException exception)
            {
                Console.Error.WriteLine($"atomic: could not light the Dell desktop at {desktop.Output.Mode.RefreshHz:F2} Hz: {exception.Message}");
                return false;
            }
        }

        // Both CRTC snapshots must be taken before either modeset changes them.
        var secondaryCandidate = displays.Outputs.Length > 1 ? CreateDellDesktop(ResolutionPicker.Select(displays.Outputs[1])) : null;

        using var desktopLock = new DesktopLock(Environment.UserName,
            secondaryCandidate is { } lockSecond ? [primary.Scene, lockSecond.Scene] : [primary.Scene],
            startLocked: startup.StartLocked, preferPin: startup.PreferPin);
        InputThread? runningInput = null;
        InputRouter? secondaryRouter = null;
        InputThread ControlInput() => Volatile.Read(ref runningInput) ?? throw new InvalidOperationException("Atomic is starting or stopping");
        DesktopSession ActiveDesktop() => ControlInput().Router == secondaryRouter && secondaryCandidate is { } second ? second : primary;

        // Claim the seat's control endpoint before the first modeset or input grab.
        ControlServer? control = null;
        try
        {
            control = new ControlServer(ControlClient.DefaultSocketPath,
                new ControlAdapter(ActiveDesktop, ControlInput, () => sessionSwitch.VtState, desktopLock));
            Console.WriteLine($"atomic: control socket at {control.SocketPath}");
        }
        catch (ControlSocketInUseException exception)
        {
            Console.Error.WriteLine($"atomic: refusing to start — {exception.Message}");
            secondaryCandidate?.Dispose();
            return 1;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"atomic: control socket unavailable: {exception.Message}");
        }
        using var controlLifetime = control;

        try
        {
            try
            {
                primary.Scanout.Initialize();
            }
            catch (DrmException) when (primary.Output.Mode != displays.Outputs[0].Mode)
            {
                ResolutionPicker.Discard(primary.Output);
                Console.Error.WriteLine("atomic: display rejected the saved resolution; the next login will use the default");
                throw;
            }
            if (secondaryCandidate is { } other && !TryLightDellDesktop(other))
            {
                var output = other.Output;
                if (output.Mode != displays.Outputs[1].Mode)
                {
                    ResolutionPicker.Discard(output);
                }
                var fallback = DrmSelection.SelectMode(output.Connector.Modes);
                other.Dispose();
                secondaryCandidate = null;
                if (fallback != output.Mode)
                {
                    secondaryCandidate = CreateDellDesktop(output with { Mode = fallback });
                    if (secondaryCandidate is { } retry && !TryLightDellDesktop(retry))
                    {
                        retry.Dispose();
                        secondaryCandidate = null;
                    }
                    if (secondaryCandidate is { } replacement) desktopLock.Attach(replacement.Scene);
                }
            }
        }
        catch
        {
            secondaryCandidate?.Dispose();
            throw;
        }

        using var secondary = secondaryCandidate;
        secondaryRouter = secondary is { } dell
            ? new InputRouter(dell.Scene, dell.Seat, cancellation.Cancel, dell.Shell, dell.Power, sessionSwitch.SwitchTo)
            : null;
        using var input = new InputThread(primary.Scene, primary.Seat, cancellation.Cancel, primary.Shell,
            primary.Power, sessionSwitch.SwitchTo,
            secondary: secondary is not null && secondaryRouter is not null ? (secondaryRouter, secondary.Seat) : null);
        if (supervised) desktopLock.Unlocked = input.RevealEmptyDesktopAfterUnlock;
        primary.AttachInput(input.PrimaryRouter);
        if (secondary is not null && secondaryRouter is not null)
        {
            primary.Scene.OtherDesktop = secondary.Scene;
            secondary.Scene.OtherDesktop = primary.Scene;
            secondary.AttachInput(secondaryRouter);
        }
        input.Discover();

        void Repaint()
        {
            primary.Scene.MarkDirty();
            secondary?.Scene.MarkDirty();
        }

        LiveReload.Repaint = Repaint;
        var launchPreferences = AppLaunchPreferences.ForMachine();
        primary.Shell.LaunchPreferences = launchPreferences;
        if (secondary is not null)
        {
            secondary.Shell.LaunchPreferences = launchPreferences;
        }

        primary.Start(xWaylandHelper, renderReader);
        secondary?.Start(xWaylandHelper, renderReader);
        using var polkitAgent = PolkitAgentSession.Start(socketPath);
        using var desktopBus = new DesktopBus(primary.Shell.Notifications, inhibited =>
        {
            primary.Scene.SetSessionIdleInhibited(inhibited);
            secondary?.Scene.SetSessionIdleInhibited(inhibited);
        }, () => primary.Power.IsBlanked);
        using var portalSession = PortalSession.Start(primary.Display);
        using var driveSession = DriveSessionProcess.Start();
        using var vaultBroker = Vault.VaultBroker.StartFromEnvironment();
        var wallpaper = new WallpaperService(
            Path.Combine(
                Environment.GetEnvironmentVariable("XDG_CACHE_HOME")
                    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache"),
                "atomic"),
            primary.Output.Mode.HDisplay,
            primary.Output.Mode.VDisplay,
            Repaint,
            secondarySize: secondary is { } second ? (second.Output.Mode.HDisplay, second.Output.Mode.VDisplay) : null,
            publishLoginWallpaper: path => GreeterWallpaper.Publish(path));
        wallpaper.Start();

        using var sigwinch = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGWINCH, context =>
        {
            context.Cancel = true;
            if (!desktopLock.IsLocked && Volatile.Read(ref runningInput) is { } current)
            {
                (current.Router == secondaryRouter ? secondary : primary)?.Scanout.RequestDump();
            }
        });

        Scanout[] scanouts = secondary is null ? [primary.Scanout] : [primary.Scanout, secondary.Scanout];
        var exitCode = 0;

        void WatchHotplug()
        {
            try
            {
                DrmHotplug.Watch(device.Path, connector =>
                {
                    foreach (var scanout in scanouts)
                    {
                        scanout.NotifyHotplug(connector);
                    }
                }, cancellation.Token);
            }
            catch (Exception exception) when (exception is IOException or DllNotFoundException or EntryPointNotFoundException)
            {
                Console.Error.WriteLine($"atomic: display hotplug monitoring unavailable: {exception.Message}");
            }
        }

        void Run(Scanout scanout)
        {
            try
            {
                scanout.Run(cancellation.Token);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"atomic: scanout failed: {exception.Message}");
                Interlocked.Exchange(ref exitCode, 1);
            }
            finally
            {
                cancellation.Cancel();
            }
        }

        var hotplug = Task.Factory.StartNew(WatchHotplug, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            sessionSwitch.Attach(device, scanouts, input);
            launchPreferences.Launch(primary.Shell.Pinned, primary.Shell.Windows!, primary.Shell.ResolvePin!);
            input.Start();
            Volatile.Write(ref runningInput, input);
            if (secondary is not null)
            {
                var renderSecond = Task.Factory.StartNew(() => Run(secondary.Scanout),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                Run(primary.Scanout);
                renderSecond.GetAwaiter().GetResult();
            }
            else
            {
                Run(primary.Scanout);
            }
        }
        finally
        {
            cancellation.Cancel();
            hotplug.GetAwaiter().GetResult();
            InputHandoverLog.Write("desktop", "scanout stopped; beginning session handover");
            Volatile.Write(ref runningInput, null);
            sessionSwitch.Detach();
            foreach (var scanout in scanouts)
            {
                scanout.CancelPendingCapture();
            }
        }
        Console.WriteLine("atomic: scanout stopped");
        return exitCode;
    }

    private static void ApplyBrowserDefaults()
    {
        var script = Path.Combine(AppContext.BaseDirectory, "atomic-browser-default");
        if (!File.Exists(script)) return;
        try
        {
            using var process = Process.Start(new ProcessStartInfo("/usr/bin/bash") { ArgumentList = { script } });
            if (process is not null && process.WaitForExit(2000) && process.ExitCode != 0)
                Console.Error.WriteLine("atomic: could not register ATOMIC Browser as the system browser");
        }
        catch (Win32Exception error)
        {
            Console.Error.WriteLine($"atomic: could not register ATOMIC Browser: {error.Message}");
        }
    }

}
