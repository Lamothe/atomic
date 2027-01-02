using System.Diagnostics;
using Atomic.Desktop.Drm;

namespace Atomic.Desktop.Compositor;

/// <summary>
/// Drives one output: two dumb buffers, software-rendered test pattern, and a
/// page-flip loop. Restores the previous CRTC state on disposal.
/// </summary>
internal sealed class Scanout : IDisposable
{
    private const uint BitsPerPixel = 32;
    private const uint Depth = 24;
    private const int FlipTimeoutMilliseconds = 2_000;

    private readonly DrmDevice _device;
    private readonly DrmOutput _output;
    private readonly Scene _scene;
    private readonly ScreenPower? _screenPower;
    private readonly BraviaPower? _bravia;
    private readonly bool _disconnectWhenDpmsUnavailable;
    private readonly DrmFlipQueue? _flips;
    private readonly DrmCrtcState _savedState;
    private readonly uint[] _savedConnectors;
    private readonly DrmDumbBuffer[] _buffers = new DrmDumbBuffer[2];
    private readonly uint[] _framebuffers = new uint[2];
    private byte[] _compositePixels;
    private FractionalScanout? _fractional;
    private byte[]? _scaledPixels;
    private ScaleRequest? _scaleRequest;
    private sealed record ScaleRequest(OutputScale Scale, Action<(int Width, int Height)> Apply, Action Failed);
    private readonly bool _streamingScanout;
    private readonly GpuWindowCompositor? _gpuWindows;
    private volatile uint _displayFramebuffer;
    private bool _loggedGpuFlip;
    private bool _gpuWindowsFailed;
    private bool _disposed;
    private bool _initialized;

    /// <summary>Index of the buffer currently scanned out (diagnostics).</summary>
    private volatile int _front;

    /// <summary>Whether this output has stopped displaying its desktop.</summary>
    private volatile bool _blanked;
    private bool _crtcDisabled;
    private bool _restoringBravia;
    private bool _braviaRestoreLogged;
    private static readonly TimeSpan PowerRetryDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>The release/acquire handshake with the VT switch signals.</summary>
    private readonly SwitchGate _switchGate = new();

    /// <summary>What each dumb buffer still owes a repaint (see <see cref="BufferAge"/>).</summary>
    private readonly BufferAge _age = new();

    /// <summary>Set when the loop must re-modeset (a failed acquire retry).</summary>
    private volatile bool _remodeset;
    private int _hotplugPending;
    private bool _connectorDisconnected;
    private bool _reconnectPending;
    private bool _reconnectFailureLogged;

    internal void NotifyHotplug(uint? connectorId)
    {
        if (connectorId is null || connectorId == _output.Connector.Id)
        {
            Interlocked.Exchange(ref _hotplugPending, 1);
            _scene.MarkDirty();
        }
    }

    public Scanout(DrmDevice device, DrmOutput output, Scene scene, ScreenPower? screenPower = null, DrmFlipQueue? flips = null,
        DmaBufReader? gpuReader = null)
    {
        _device = device;
        _output = output;
        _scene = scene;
        _screenPower = screenPower;
        _flips = flips;
        _streamingScanout = output.Mode.Area >= 3_000_000 && device.GetVersion().Name == "nvidia-drm";
        (_compositePixels, _fractional, _scaledPixels) = CreateRaster(new OutputScale(scene.OutputScalePercent));
        _savedState = device.GetCrtc(output.CrtcId);
        _savedConnectors = flips is null ? [output.Connector.Id] : SavedConnectors(device, output.CrtcId);
        try
        {
            for (var i = 0; i < 2; i++)
            {
                _buffers[i] = device.CreateDumb(output.Mode.HDisplay, output.Mode.VDisplay, BitsPerPixel);
                _framebuffers[i] = device.AddFramebuffer(
                    output.Mode.HDisplay,
                    output.Mode.VDisplay,
                    _buffers[i].Pitch,
                    BitsPerPixel,
                    Depth,
                    _buffers[i].Handle);
            }
        }
        catch
        {
            Dispose();
            throw;
        }

        // The GPU presenter currently targets the physical mode directly.
        // The fractional pass uses the software raster (including DMA-BUF readback).
        if (gpuReader is not null)
        {
            _gpuWindows = GpuWindowCompositor.TryCreate(device, gpuReader, output.Mode.HDisplay, output.Mode.VDisplay);
            scene.GpuWindows = _gpuWindows is not null && _fractional is null;
        }

        if (screenPower is not null)
        {
            var vendor = MonitorVendor(device, output.Connector);
            _disconnectWhenDpmsUnavailable = vendor == "DEL";
            if (vendor == "SNY")
            {
                _bravia = BraviaPower.FromConfiguration();
                if (_bravia is not null)
                {
                    Console.WriteLine($"atomic: {GnomeConnectorName(output.Connector)} power via BRAVIA Simple IP Control");
                }
            }
        }
    }

    internal void RequestScale(OutputScale scale, Action<(int Width, int Height)> apply, Action failed)
    {
        Interlocked.Exchange(ref _scaleRequest, new ScaleRequest(scale, apply, failed));
        _scene.MarkDirty();
    }

    private (byte[] Composite, FractionalScanout? Fractional, byte[]? Resampled) CreateRaster(OutputScale scale)
    {
        var (width, height) = OutputSize;
        if (!scale.IsFractional) return (new byte[checked(width * height * 4)], null, null);
        var (logicalWidth, logicalHeight) = scale.LogicalSize(width, height);
        var rasterWidth = logicalWidth * scale.RasterScale;
        var rasterHeight = logicalHeight * scale.RasterScale;
        return (new byte[checked(rasterWidth * rasterHeight * 4)],
            new FractionalScanout(width, height, rasterWidth, rasterHeight), new byte[checked(width * height * 4)]);
    }

    // Only the render loop swaps buffers. KMS keeps scanning the old frame
    // until the next flip; clients and the router then use the new geometry.
    private void ApplyRequestedScale()
    {
        if (Interlocked.Exchange(ref _scaleRequest, null) is not { } request) return;
        if (request.Scale.Percent != _scene.OutputScalePercent)
        {
            if (request.Scale.IsFractional || _fractional is not null)
            {
                try
                {
                    (_compositePixels, _fractional, _scaledPixels) = CreateRaster(request.Scale);
                }
                catch (Exception error) when (error is OutOfMemoryException or OverflowException)
                {
                    Console.Error.WriteLine($"atomic: could not allocate the scale raster: {error.Message}");
                    request.Failed();
                    return;
                }
            }
            _scene.GpuWindows = _fractional is null && !_gpuWindowsFailed && _gpuWindows is not null;
            _age.MarkFull();
        }
        var (width, height) = OutputSize;
        request.Apply(request.Scale.LogicalSize(width, height));
    }

    private static uint[] SavedConnectors(DrmDevice device, uint crtc)
    {
        var connectors = new List<uint>();
        foreach (var id in device.GetResources().ConnectorIds)
        {
            try
            {
                var connector = device.GetConnector(id);
                if (connector.EncoderId != 0 && device.GetEncoder(connector.EncoderId).CrtcId == crtc)
                {
                    connectors.Add(id);
                }
            }
            catch (DrmException)
            {
                // A disconnected connector or encoder may have vanished.
            }
        }
        return [.. connectors];
    }

    /// <summary>
    /// Selects a connected output and its preferred mode for the greeter.
    /// </summary>
    internal static (DrmDevice Device, DrmOutput Output)? DetectGreeter()
    {
        var result = DetectDisplays(independentDesktops: false, out _);
        return result is { } detection ? (detection.Device, detection.Outputs[0]) : null;
    }

    internal static (DrmDevice Device, DrmOutput[] Outputs)? DetectDesktops() => DetectDesktops(out _);

    internal static (DrmDevice Device, DrmOutput[] Outputs)? DetectDesktops(out bool allDisconnected, bool refreshDisconnected = false) =>
        DetectDisplays(independentDesktops: true, out allDisconnected, refreshDisconnected);

    private static (DrmDevice Device, DrmOutput[] Outputs)? DetectDisplays(
        bool independentDesktops, out bool allDisconnected, bool refreshDisconnected = false)
    {
        allDisconnected = false;
        var sawDisconnected = false;
        var sawOtherStatus = false;
        var devices = new List<DrmDevice>();
        var connected = new Dictionary<string, (DrmDevice Device, DrmOutput? Output)>(StringComparer.Ordinal);
        (DrmDevice Device, DrmOutput Output)? fallback = null;
        DrmDevice? selectedDevice = null;
        var ambiguous = false;
        try
        {
            foreach (var path in DrmDevice.CardPaths())
            {
                DrmDevice? device = null;
                try
                {
                    device = DrmDevice.Open(path);
                    devices.Add(device);
                    var resources = device.GetResources();
                    foreach (var connectorId in resources.ConnectorIds)
                    {
                        try
                        {
                            var connector = device.GetConnector(connectorId);
                            if (refreshDisconnected && connector.Status == DrmConstants.ConnectorDisconnected &&
                                device.GetConnectorStatus(connectorId, forceProbe: true) != DrmConstants.ConnectorDisconnected)
                            {
                                connector = device.GetConnector(connectorId);
                            }
                            sawDisconnected |= connector.Status == DrmConstants.ConnectorDisconnected;
                            sawOtherStatus |= connector.Status != DrmConstants.ConnectorDisconnected;
                            if (!connector.IsConnected)
                            {
                                continue;
                            }
                            var output = TrySelectOutput(device, resources, connectorId);
                            if (output is not null && fallback is null)
                            {
                                fallback = (device, output);
                            }
                            if (!connected.TryAdd(GnomeConnectorName(connector), (device, output)))
                            {
                                ambiguous = true;
                            }
                        }
                        catch (DrmException)
                        {
                            // The topology is incomplete, so do not apply a saved configuration.
                            ambiguous = true;
                        }
                    }
                }
                catch (Exception exception) when (exception is DrmException or IOException or UnauthorizedAccessException)
                {
                    // Another card may still be usable, but its topology is unknown.
                    ambiguous = true;
                }
            }

            var primary = independentDesktops && !ambiguous ? ReadDesktopMonitorConfiguration(connected) : null;
            if (independentDesktops && TrySelectSonyDell(connected.Values, primary) is { } pair)
            {
                selectedDevice = pair.Device;
                return pair;
            }

            if (primary is not null && connected.TryGetValue(primary.Connector, out var candidate) && candidate.Output is not null)
            {
                var output = candidate.Output with
                {
                    Mode = DrmSelection.SelectMode(candidate.Output.Connector.Modes, primary.Width, primary.Height, primary.Rate, primary.Interlaced),
                };
                selectedDevice = candidate.Device;
                Console.Error.WriteLine($"atomic: GNOME primary {primary.Connector}, mode {output.Mode.HDisplay}x{output.Mode.VDisplay}@{output.Mode.RefreshHz:F3}");
                return (candidate.Device, [output]);
            }

            if (fallback is { } result)
            {
                selectedDevice = result.Device;
                var modeSource = independentDesktops ? "no matching GNOME primary; using" : "greeter automatic mode for";
                Console.Error.WriteLine($"atomic: {modeSource} {GnomeConnectorName(result.Output.Connector)}, mode {result.Output.Mode.HDisplay}x{result.Output.Mode.VDisplay}@{result.Output.Mode.RefreshHz:F3}");
            }
            // A missing or unusable device, an unknown status, or a connected
            // output with no usable mode is not the same as a powered-off screen.
            allDisconnected = !ambiguous && sawDisconnected && !sawOtherStatus;
            return fallback is { } single ? (single.Device, [single.Output]) : null;
        }
        finally
        {
            foreach (var device in devices)
            {
                if (device != selectedDevice)
                {
                    device.Dispose();
                }
            }
        }
    }

    private static GnomePrimaryMonitor? ReadDesktopMonitorConfiguration(
        IReadOnlyDictionary<string, (DrmDevice Device, DrmOutput? Output)> connected)
    {
        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrEmpty(configHome) || !Path.IsPathFullyQualified(configHome))
        {
            configHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        }
        return GnomeMonitorConfiguration.SelectFile(Path.Combine(configHome, "monitors.xml"), connected);
    }

    private static (DrmDevice Device, DrmOutput[] Outputs)? TrySelectSonyDell(
        IEnumerable<(DrmDevice Device, DrmOutput? Output)> connected, GnomePrimaryMonitor? primary)
    {
        var identified = connected.Where(candidate => candidate.Output is not null)
            .Select(candidate => (candidate.Device, Output: candidate.Output!,
                Vendor: MonitorVendor(candidate.Device, candidate.Output!.Connector))).ToArray();
        var sony = identified.Where(candidate => candidate.Vendor == "SNY").ToArray();
        var dell = identified.Where(candidate => candidate.Vendor == "DEL").ToArray();
        if (sony.Length != 1 || dell.Length != 1 || sony[0].Device != dell[0].Device)
        {
            return null;
        }

        var card = sony[0].Device;
        try
        {
            var resources = card.GetResources();
            var first = sony[0].Output;
            var second = dell[0].Output;
            foreach (var sonyCrtc in CompatibleCrtcs(card, resources, first))
            {
                var dellCrtc = CompatibleCrtcs(card, resources, second).FirstOrDefault(crtc => crtc != sonyCrtc);
                if (dellCrtc != 0)
                {
                    var dellOutput = second with { CrtcId = dellCrtc };
                    dellOutput = primary?.Connector == GnomeConnectorName(dellOutput.Connector)
                        ? WithSavedMode(dellOutput, primary)
                        // Two refresh opportunities per 60 fps video frame, at native resolution.
                        : dellOutput with { Mode = DrmSelection.PreferRefreshRate(dellOutput.Connector.Modes, dellOutput.Mode, 120) };
                    return (card, [WithSavedMode(first with { CrtcId = sonyCrtc }, primary),
                        dellOutput]);
                }
            }
        }
        catch (DrmException exception)
        {
            Console.Error.WriteLine($"atomic: could not assign independent Sony and Dell outputs: {exception.Message}");
        }

        return null;
    }

    private static DrmOutput WithSavedMode(DrmOutput output, GnomePrimaryMonitor? primary) =>
        primary is not null && primary.Connector == GnomeConnectorName(output.Connector)
            ? output with { Mode = DrmSelection.SelectMode(output.Connector.Modes, primary.Width, primary.Height, primary.Rate, primary.Interlaced) }
            : output;

    private static IEnumerable<uint> CompatibleCrtcs(DrmDevice device, DrmResources resources, DrmOutput output)
    {
        yield return output.CrtcId;
        foreach (var encoderId in OrderedEncoderIds(output.Connector))
        {
            var encoder = device.GetEncoder(encoderId);
            for (var i = 0; i < Math.Min(resources.CrtcIds.Count, 32); i++)
            {
                if ((encoder.PossibleCrtcs & (1u << i)) != 0 && resources.CrtcIds[i] != output.CrtcId)
                {
                    yield return resources.CrtcIds[i];
                }
            }
        }
    }

    private static string? MonitorVendor(DrmDevice device, DrmConnector connector)
    {
        var name = connector.Type == DrmConstants.ConnectorTypeDisplayPort ? "DP" : connector.TypeName;
        var path = $"/sys/class/drm/{Path.GetFileName(device.Path)}-{name}-{connector.TypeId}/edid";
        try
        {
            return EdidVendor(File.ReadAllBytes(path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string? EdidVendor(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 128 || !bytes[..8].SequenceEqual(new byte[] { 0, 255, 255, 255, 255, 255, 255, 0 }))
        {
            return null;
        }

        var code = (bytes[8] << 8) | bytes[9];
        return new string([(char)('A' - 1 + ((code >> 10) & 31)), (char)('A' - 1 + ((code >> 5) & 31)),
            (char)('A' - 1 + (code & 31))]);
    }

    /// <summary>Mutter connector spelling differs from the kernel for DisplayPort and HDMI-A.</summary>
    internal static string GnomeConnectorName(DrmConnector connector) => connector.Type switch
    {
        0 => $"Unknown-{connector.TypeId}",
        1 => $"VGA-{connector.TypeId}",
        2 => $"DVI-I-{connector.TypeId}",
        4 => $"DVI-A-{connector.TypeId}",
        5 => $"Composite-{connector.TypeId}",
        6 => $"SVIDEO-{connector.TypeId}",
        8 => $"Component-{connector.TypeId}",
        9 => $"DIN-{connector.TypeId}",
        DrmConstants.ConnectorTypeDisplayPort => $"DP-{connector.TypeId}",
        DrmConstants.ConnectorTypeHdmiA or DrmConstants.ConnectorTypeHdmiB => $"HDMI-{connector.TypeId}",
        13 => $"TV-{connector.TypeId}",
        15 => $"Virtual-{connector.TypeId}",
        16 => $"DSI-{connector.TypeId}",
        17 => $"DPI-{connector.TypeId}",
        18 => $"Writeback-{connector.TypeId}",
        19 => $"SPI-{connector.TypeId}",
        20 => $"USB-{connector.TypeId}",
        _ => $"{connector.TypeName}-{connector.TypeId}",
    };

    /// <summary>One connector's selection attempt; failures stay local to the connector.</summary>
    private static DrmOutput? TrySelectOutput(DrmDevice device, DrmResources resources, uint connectorId)
    {
        try
        {
            var connector = device.GetConnector(connectorId);
            if (!connector.IsConnected || connector.Modes.Count == 0 || connector.EncoderIds.Count == 0)
            {
                return null;
            }

            var mode = DrmSelection.SelectMode(connector.Modes);
            foreach (var encoderId in OrderedEncoderIds(connector))
            {
                try
                {
                    var encoder = device.GetEncoder(encoderId);
                    var crtcId = DrmSelection.SelectCrtc(resources.CrtcIds, encoder);
                    return new DrmOutput(connector, crtcId, mode);
                }
                catch (DrmException)
                {
                    // Try the connector's next encoder.
                }
                catch (InvalidOperationException)
                {
                    // Encoder/CRTC pairing did not work out; try the next encoder.
                }
            }
        }
        catch (DrmException)
        {
            // Connector query failed; skip it and keep the card's other connectors.
        }

        return null;
    }

    /// <summary>The connector's current encoder first, then the rest.</summary>
    private static IEnumerable<uint> OrderedEncoderIds(DrmConnector connector)
    {
        if (connector.EncoderId != 0)
        {
            yield return connector.EncoderId;
        }

        foreach (var encoderId in connector.EncoderIds)
        {
            if (encoderId != connector.EncoderId)
            {
                yield return encoderId;
            }
        }
    }

    /// <summary>
    /// Runs the flip loop until the token is cancelled. Composites only when
    /// the scene is dirty (commits, cursor moves, shell state) or the clock
    /// face turns its minute over — an idle desktop burns no CPU. Frames
    /// repaint their damage plus any changes the back buffer missed on the
    /// previous flip. While the screen is blanked nothing is
    /// rendered at all: the panel is unlit (DPMS off), so there is no point
    /// drawing into it.
    /// </summary>
    public void Run(CancellationToken token)
    {
        // Read the clock before the first frame: the loop must notice a turn
        // that happens while that frame is being drawn.
        var clock = _scene.Shell?.Taskbar.Module.ClockString() ?? Bar.ClockString();
        Initialize();

        var front = 0;
        long frame = 1;
        var blankState = new BlankState();
        var recoveringFlip = false;
        Span<DamageRect> damage = stackalloc DamageRect[DamageTracker.Capacity];
        Span<DamageRect> repaint = stackalloc DamageRect[DamageTracker.Capacity];

        // Neither buffer has had its damage history initialized yet.
        _age.MarkFull();
        var timing = new FrameTiming(GnomeConnectorName(_output.Connector), _output.Mode.RefreshHz);
        Console.WriteLine("atomic: frame timing enabled");
        while (!token.IsCancellationRequested)
        {
            // Another VT owns the display: stop flipping entirely and let
            // Release() hand the hardware over on its own thread. TryPark
            // latches only while the release is still in force — an acquire
            // that landed first leaves no stale latch for the next release.
            if (_switchGate.IsReleased && _switchGate.TryPark())
            {
                if (!_scene.WaitForDirty(TimeSpan.FromSeconds(30), token))
                {
                    break;
                }

                continue;
            }

            if (Interlocked.Exchange(ref _hotplugPending, 0) != 0)
            {
                ProbeHotplug();
            }

            // Keep the desktop and its buffers alive while the display is away.
            if (_connectorDisconnected)
            {
                ServePendingDiagnostics();
                _scene.WaitForDirty(TimeSpan.FromSeconds(30), token);
                continue;
            }

            // Keep this output in step with its idle policy. The render loop
            // owns DRM changes, and the BRAVIA worker handles its network requests.
            _screenPower?.Tick(_scene.IdleInhibited());
            var wantBlank = _screenPower?.IsBlanked == true;

            if (_reconnectPending && !wantBlank)
            {
                // A sleeping BRAVIA must receive its network wake before KMS can drive it.
                if (_blanked && _bravia is not null)
                {
                    SetBlanked(false);
                }
                if (!RestoreReconnectedOutput())
                {
                    ServePendingDiagnostics();
                    token.WaitHandle.WaitOne(PowerRetryDelay);
                    continue;
                }
                _age.MarkFull();
                _scene.MarkDirty();
            }

            // A failed acquire needs the modeset retried; the device work
            // belongs here, on the loop that owns the device.
            if (_remodeset && !_reconnectPending)
            {
                try
                {
                    SetOutputMode(_displayFramebuffer);
                    _remodeset = false;
                }
                catch (DrmException exception)
                {
                    if (_restoringBravia)
                    {
                        RetryBraviaScanout(exception, token);
                        continue;
                    }
                    if (!recoveringFlip)
                    {
                        Console.Error.WriteLine($"atomic: re-modeset after VT switch failed: {exception.Message}; retrying");
                    }
                    token.WaitHandle.WaitOne(PowerRetryDelay);
                    continue;
                }
            }
            // Put up a black frame first, while scanout is still active. The
            // latch keeps it up if the hardware transition needs a retry.
            if (blankState.NeedsBlackFlip(wantBlank))
            {
                ServePendingDiagnostics();
                FlipBlack(token, ref front, ref frame);
            }

            if (wantBlank != _blanked)
            {
                SetBlanked(wantBlank);
                if (!wantBlank && _blanked)
                {
                    token.WaitHandle.WaitOne(PowerRetryDelay);
                    continue;
                }
            }

            var blanked = wantBlank;

            // While the panel is unlit there is nothing to draw: wait for
            // input rather than the clock. Awake, the only thing that changes
            // on its own is the clock face, so the idle bound is the next
            // minute boundary — or the blank policy's own deadline, whichever
            // comes first, so going dark is never late.
            var wait = blanked ? TimeSpan.FromSeconds(30) : IdleWait();
            if (!_scene.WaitForDirty(wait, token))
            {
                break;
            }

            if (Volatile.Read(ref _hotplugPending) != 0)
            {
                continue;
            }

            if (blanked)
            {
                // The panel is unlit and the front buffer holds the black
                // frame — a capture serves the screen exactly as it is.
                // This must happen here: leaving a request pending would
                // wedge the control socket's timeout and poison every later
                // capture.
                ServePendingDiagnostics();
                continue;
            }

            if (_scene.DesktopLock?.IsLocked != true) ProcessScreenshot(frame);
            ApplyRequestedScale();

            // The clock string the bar draws is the one thing that changes
            // without a commit, so its turn is this loop's own damage.
            if (_scene.Shell is { DockVisible: true } shell) shell.OutputAudio.PollOutput();

            var clockNow = _scene.Shell?.Taskbar.Module.ClockString() ?? Bar.ClockString();
            if (!string.Equals(clock, clockNow, StringComparison.Ordinal))
            {
                clock = clockNow;
                MarkClockDamage();
            }

            var (rasterWidth, rasterHeight) = RasterSize;
            var pieces = _scene.TakeDamage(rasterWidth, rasterHeight, damage);
            if (_fractional is { } fractional)
            {
                for (var i = 0; i < pieces; i++)
                {
                    damage[i] = fractional.PhysicalRegion(damage[i]);
                }
            }
            if (pieces == 0)
            {
                // Nothing changed: the wake was the clock bound, a capture or
                // a stale pulse. No paint, no flip, no frame callback.
                ServePendingDiagnostics();
                continue;
            }

            var back = 1 - front;
            var (width, height) = OutputSize;
            var repaintCount = _age.Take(back, damage[..pieces], width, height, repaint);
            if (repaintCount == 0)
            {
                continue;
            }

            ServePendingDiagnostics();
            var renderStarted = Stopwatch.GetTimestamp();
            var lockAtRender = _scene.DesktopLock?.IsLocked == true;
            uint gpuFramebuffer = 0;
            if (!lockAtRender && _scene.GpuWindows)
            {
                try
                {
                    gpuFramebuffer = _gpuWindows!.Render(back, _scene, _compositePixels, frame);
                }
                catch (InvalidOperationException exception)
                {
                    DisableGpuWindows(exception);
                    repaint[0] = DamageRect.For(width, height);
                    repaintCount = 1;
                }
            }
            if (gpuFramebuffer == 0)
            {
                RenderDamage(back, frame, repaint[..repaintCount]);
            }
            else
            {
                // The software buffers did not receive this frame.
                _age.MarkFull();
            }

            var framebuffer = gpuFramebuffer == 0 ? _framebuffers[back] : gpuFramebuffer;
            var flipStarted = Stopwatch.GetTimestamp();
            using var wakeDeadline = _restoringBravia ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
            wakeDeadline?.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                Task? flip;
                if (_scene.DesktopLock is { } locker)
                {
                    lock (locker.Presentation)
                    {
                        if (lockAtRender != locker.IsLocked)
                        {
                            _age.MarkFull();
                            _scene.MarkDirty();
                            continue;
                        }
                        flip = QueueFlip(framebuffer, frame);
                    }
                }
                else flip = QueueFlip(framebuffer, frame);
                // Let clients prepare the next frame while KMS waits for vblank.
                _scene.CompleteFrame();
                WaitForFlip(frame, flip, wakeDeadline?.Token ?? token);
                _restoringBravia = false;
                _braviaRestoreLogged = false;
                recoveringFlip = false;
            }
            catch (Exception exception) when (_restoringBravia && !token.IsCancellationRequested &&
                exception is DrmException or TimeoutException or OperationCanceledException)
            {
                frame++;
                RetryBraviaScanout(exception, token);
                continue;
            }
            catch (DrmException) when (NoteDisconnectAfterFlipFailure())
            {
                _age.MarkFull();
                frame++;
                continue;
            }
            catch (DrmException exception) when (gpuFramebuffer != 0)
            {
                DisableGpuWindows(exception);
                frame++;
                continue;
            }
            catch (TimeoutException) when (!token.IsCancellationRequested)
            {
                if (!recoveringFlip)
                {
                    Console.Error.WriteLine($"atomic: flip timed out on CRTC {_output.CrtcId}; restoring scanout");
                }
                if (gpuFramebuffer != 0)
                {
                    DisableGpuWindows(null);
                }

                recoveringFlip = true;
                // The completion event may have been lost after scanout
                // switched buffers. Re-establish the known front buffer
                // before writing the other buffer again.
                _remodeset = true;
                _age.MarkFull();
                _scene.MarkDirty();
                frame++;
                continue;
            }
            var app = _scene.FocusedWindow?.MainSurface.XdgRole?.RootToplevelSurface?.XdgRole?.Toplevel?.AppId;
            timing.Record(renderStarted, flipStarted, app, repaint[..repaintCount]);
            if (gpuFramebuffer != 0 && !_loggedGpuFlip)
            {
                _loggedGpuFlip = true;
                Console.Error.WriteLine($"atomic: GPU window compositing presented on {GnomeConnectorName(_output.Connector)}");
            }

            front = back;
            _front = back;
            _displayFramebuffer = framebuffer;
            frame++;
        }
    }

    private void DisableGpuWindows(Exception? error)
    {
        _gpuWindowsFailed = true;
        _scene.GpuWindows = false;
        _age.MarkFull();
        _remodeset = true;
        _scene.MarkDirty();
        Console.Error.WriteLine($"atomic: using software composition after GPU failure: {error?.Message ?? "flip timed out"}");
    }

    private void ProbeHotplug()
    {
        try
        {
            var status = _device.GetConnectorStatus(_output.Connector.Id, forceProbe: true);
            if (status == DrmConstants.ConnectorDisconnected)
            {
                NoteDisconnect();
            }
            else if (status == DrmConstants.ConnectorConnected)
            {
                _connectorDisconnected = false;
            }
        }
        catch (DrmException exception)
        {
            Console.Error.WriteLine($"atomic: could not probe {GnomeConnectorName(_output.Connector)} after hotplug: {exception.Message}");
        }
    }

    private bool NoteDisconnectAfterFlipFailure()
    {
        if (_device.GetConnectorStatus(_output.Connector.Id) != DrmConstants.ConnectorDisconnected)
        {
            // The kernel event may already be queued even if its status is stale.
            return Volatile.Read(ref _hotplugPending) != 0;
        }

        NoteDisconnect();
        return true;
    }

    private void NoteDisconnect()
    {
        if (!_connectorDisconnected)
        {
            Console.WriteLine($"atomic: {GnomeConnectorName(_output.Connector)} disconnected");
        }
        _connectorDisconnected = true;
        _reconnectPending = true;
    }

    private bool RestoreReconnectedOutput()
    {
        try
        {
            // The driver may still have the old mode committed. Disable the
            // CRTC first so the following modeset brings up a fresh link.
            _device.DisableCrtc(_output.CrtcId);
            SetOutputMode(_displayFramebuffer);
        }
        catch (DrmException exception)
        {
            if (!_reconnectFailureLogged)
            {
                Console.Error.WriteLine($"atomic: could not restore {GnomeConnectorName(_output.Connector)} after reconnect: {exception.Message}; retrying");
                _reconnectFailureLogged = true;
            }
            return false;
        }

        _crtcDisabled = false;
        _remodeset = false;
        _reconnectPending = false;
        _reconnectFailureLogged = false;
        Console.WriteLine($"atomic: {GnomeConnectorName(_output.Connector)} scanout restored after reconnect");
        return true;
    }

    internal void Initialize()
    {
        if (_initialized)
        {
            return;
        }

        RenderDamage(0, frame: 0, [DamageRect.For(OutputSize.Width, OutputSize.Height)]);
        SetOutputMode(_framebuffers[0]);
        _displayFramebuffer = _framebuffers[0];
        _initialized = true;
    }

    private void SetOutputMode(uint framebuffer)
    {
        if (_scene.DesktopLock is { } locker)
        {
            lock (locker.Presentation)
            {
                // A hotplug, VT return or blanking transition can remodeset
                // before the next flip. Never restore an old desktop frame.
                if (locker.IsLocked)
                {
                    RenderDamage(_front, frame: 0, [DamageRect.For(OutputSize.Width, OutputSize.Height)]);
                    _displayFramebuffer = framebuffer = _framebuffers[_front];
                }
                _device.SetCrtc(_output.CrtcId, framebuffer, [_output.Connector.Id], _output.Mode);
            }
        }
        else _device.SetCrtc(_output.CrtcId, framebuffer, [_output.Connector.Id], _output.Mode);
        // Atomic composites its own pointer. Legacy modesetting can keep
        // the previous session's independent cursor plane enabled.
        try
        {
            _device.ClearHardwareCursor(_output.CrtcId);
        }
        catch (DrmException exception) when (exception.Error is 6 or 38 or 95)
        {
            // This display controller does not expose a legacy cursor.
        }
        catch (DrmException exception)
        {
            Console.Error.WriteLine($"atomic: could not clear the hardware cursor on CRTC {_output.CrtcId}: {exception.Message}");
        }
    }

    /// <summary>Physical output size, from the mode the buffers were made for.</summary>
    private (int Width, int Height) OutputSize => (_output.Mode.HDisplay, _output.Mode.VDisplay);

    private (int Width, int Height) RasterSize => _fractional is { } fractional
        ? (fractional.RasterWidth, fractional.RasterHeight) : OutputSize;

    /// <summary>
    /// How long the loop may sleep with nothing to do: the clock face only
    /// changes on a minute boundary. A small bias past the boundary keeps the
    /// wake from landing a millisecond early (and then sleeping another
    /// minute); the clamp keeps a stepped clock, or an arithmetic slip, from
    /// wedging the loop.
    /// </summary>
    internal static TimeSpan NextClockWake(DateTime now)
    {
        var intoMinute = now.Ticks % TimeSpan.TicksPerMinute;
        var remaining = TimeSpan.TicksPerMinute - intoMinute + TimeSpan.FromMilliseconds(20).Ticks;
        return TimeSpan.FromTicks(Math.Clamp(remaining, TimeSpan.FromMilliseconds(50).Ticks, TimeSpan.TicksPerMinute));
    }

    private TimeSpan IdleWait() => _scene.UntilShellTransitionTick ??
        IdleWait(DateTime.Now, _screenPower?.UntilIdle, _scene.UntilPointerShrinks,
            _scene.UntilSpinnerTick, _scene.UntilVolumePopupExpires,
            _scene.Shell is { DockVisible: true } ? SettingsPanel.OutputPollInterval : null);

    /// <summary>
    /// The awake idle bound: the next clock change, shortened to the blank
    /// policy's deadline, the shrinking pointer's deadline and the launch
    /// spinner's next step and the volume popup's expiry (even on an idle
    /// desktop), and never so short that the loop spins.
    /// </summary>
    internal static TimeSpan IdleWait(DateTime now, TimeSpan? untilBlank, TimeSpan? untilShrink,
        TimeSpan? untilSpinner = null, TimeSpan? untilVolumePopup = null, TimeSpan? untilOutputPoll = null)
    {
        var wait = NextClockWake(now);
        if (untilBlank is { } blank && blank < wait)
        {
            wait = blank;
        }

        if (untilShrink is { } shrink && shrink < wait)
        {
            wait = shrink;
        }

        if (untilSpinner is { } spinner && spinner < wait)
        {
            wait = spinner;
        }

        if (untilVolumePopup is { } expiry && expiry < wait)
        {
            wait = expiry;
        }

        if (untilOutputPoll is { } poll && poll < wait)
        {
            wait = poll;
        }

        return wait < MinimumWait ? MinimumWait : wait;
    }

    private static readonly TimeSpan MinimumWait = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// The clock and battery can reflow the taskbar and move the hover label.
    /// </summary>
    private void MarkClockDamage()
    {
        if (_scene.Shell is not { DockVisible: true } shell)
        {
            return;
        }

        if (shell.FloatingSettings is not null)
        {
            // A change in dock width also moves the clock's open panel.
            _scene.MarkDirty();
            return;
        }

        var (width, height) = RasterSize;
        var scale = Math.Max(1, _scene.Scale);
        var bandTop = Math.Max(0, (height / scale - Shell.BarHeight - DockLabel.SpaceAboveAnchor) * scale);
        _scene.MarkDirty(new DamageRect(0, bandTop, width, height - bandTop));
    }

    /// <summary>
    /// Repaints the regions this back buffer owes. Buffer age accounts for
    /// changes since it last flipped, so we never read from the front buffer.
    /// </summary>
    private void RenderDamage(int back, long frame, ReadOnlySpan<DamageRect> damage)
    {
        var targetBuffer = _buffers[back];
        var target = targetBuffer.Pixels;
        var (width, height) = OutputSize;
        var targetStride = checked((int)targetBuffer.Pitch);
        var (rasterWidth, rasterHeight) = RasterSize;
        var compositeStride = rasterWidth * 4;
        foreach (var region in damage)
        {
            // Translucent layers read the pixels behind them. Composite in
            // cached memory and write finished pixels to the DRM mapping.
            var rasterRegion = _fractional?.RasterRegion(region) ?? region;
            _scene.RenderRegion(_compositePixels, rasterWidth, rasterHeight, compositeStride, frame, rasterRegion);
            if (_fractional is { } fractional)
            {
                fractional.Sample(_compositePixels, _scaledPixels!, region);
            }
            Blitter.CopyToScanout(target, width, height, targetStride, _scaledPixels ?? _compositePixels, region, _streamingScanout);
        }
    }

    private void ProcessScreenshot(long frame)
    {
        if (_scene.Shell?.Screenshot is not { } screenshot)
        {
            return;
        }

        var (width, height) = RasterSize;
        if (screenshot.SnapshotRequest() is { } request)
        {
            // Snapshot once on the first render wake after the keypress.
            // The selector reads from cached RAM rather than the DRM buffer.
            var stride = checked(width * 4);
            var pixels = new byte[checked(stride * height)];
            _scene.RenderRegion(pixels, width, height, stride, frame, DamageRect.For(width, height), includePointer: false);
            var dimmed = request.Dim ? ScreenshotSelection.Dim(pixels) : null;
            screenshot.SetSnapshot(request.Generation, pixels, dimmed, stride);
        }

        if (screenshot.TakeCapture() is not { } capture)
        {
            return;
        }

        var selection = capture.Region;
        var scale = Math.Max(1, _scene.Scale);
        var scaled = selection.Scaled(scale);
        // Include any last physical row or column on an odd-sized HiDPI mode.
        var right = selection.X + selection.W == _scene.OutputSize.Width ? width : scaled.X + scaled.W;
        var bottom = selection.Y + selection.H == _scene.OutputSize.Height ? height : scaled.Y + scaled.H;
        var region = new DamageRect(scaled.X, scaled.Y, right - scaled.X, bottom - scaled.Y)
            .Intersect(DamageRect.For(width, height));
        if (region.IsEmpty)
        {
            capture.Reply?.TrySetResult([]);
            return;
        }

        var resampler = _fractional;
        var (physicalWidth, physicalHeight) = OutputSize;
        _ = Task.Run(() =>
        {
            try
            {
                var pixels = capture.Frame.Pixels;
                var stride = capture.Frame.Stride;
                var bounds = region;
                if (resampler is { } fractional)
                {
                    var sampled = new byte[checked(physicalWidth * physicalHeight * 4)];
                    bounds = fractional.PhysicalRegion(region);
                    fractional.Sample(pixels, sampled, bounds);
                    pixels = sampled;
                    stride = physicalWidth * 4;
                }

                if (capture.Reply is { } reply)
                    reply.TrySetResult(FrameDump.EncodePng(pixels, stride, bounds));
                else
                    FrameDump.SaveScreenshot(pixels, stride, bounds, png => _scene.Seat?.Clipboard.CopyPng(png));
            }
            catch (Exception exception)
            {
                if (capture.Reply is { } reply)
                    reply.TrySetException(exception);
                else
                    Console.Error.WriteLine($"atomic: could not capture screenshot: {exception.Message}");
            }
        });
    }

    private sealed class FrameTiming(string output, double refreshHz)
    {
        private const int SampleCount = 120;
        private readonly double[] _renders = new double[SampleCount];
        private long _started;
        private long _lastFinished;
        private int _frames;
        private int _overBudget;
        private double _renderTotal;
        private double _presentTotal;
        private double _idleTotal;
        private long _pixels;
        private string? _app;

        internal void Record(long renderStarted, long flipStarted, string? app, ReadOnlySpan<DamageRect> damage)
        {
            var finished = Stopwatch.GetTimestamp();
            var gap = _lastFinished == 0 ? 0 : Stopwatch.GetElapsedTime(_lastFinished, renderStarted).TotalMilliseconds;
            _lastFinished = finished;
            if (!string.Equals(_app, app, StringComparison.Ordinal) || gap > 1000)
            {
                Reset(app);
            }

            if (_frames == 0)
            {
                _started = renderStarted;
            }
            else
            {
                _idleTotal += gap;
            }

            var render = Stopwatch.GetElapsedTime(renderStarted, flipStarted).TotalMilliseconds;
            _renders[_frames++] = render;
            if (refreshHz > 0 && render > 1000 / refreshHz)
            {
                _overBudget++;
            }

            _renderTotal += render;
            _presentTotal += Stopwatch.GetElapsedTime(flipStarted, finished).TotalMilliseconds;
            foreach (var region in damage)
            {
                _pixels += region.Area;
            }

            if (_frames < SampleCount)
            {
                return;
            }

            Array.Sort(_renders);
            var elapsed = Stopwatch.GetElapsedTime(_started, finished).TotalSeconds;
            var label = string.IsNullOrEmpty(app) ? "-" : new string(app.Take(80).Select(c => char.IsControl(c) ? ' ' : c).ToArray());
            Console.Error.WriteLine(
                $"atomic: timing {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} output={output}@{refreshHz:F2}Hz app={label} " +
                $"{_frames / elapsed:F1} flips/s, render {_renderTotal / _frames:F2} ms avg / {_renders[113]:F2} p95 / {_renders[^1]:F2} max, " +
                $"over refresh budget {_overBudget}/{_frames}, flip + callbacks {_presentTotal / _frames:F2} ms avg, " +
                $"between frames {_idleTotal / (_frames - 1):F2} ms avg, {_pixels / _frames:N0} pixels repainted/flip");
            Reset(app);
        }

        private void Reset(string? app)
        {
            _app = app;
            _frames = _overBudget = 0;
            _pixels = 0;
            _renderTotal = _presentTotal = _idleTotal = 0;
        }
    }

    private volatile bool _dumpRequested;
    private readonly object _captureGate = new();
    private TaskCompletionSource<byte[]>? _capture;
    private bool _fileDumpPending;

    /// <summary>
    /// Serves whatever diagnostics are pending against the front buffer: a
    /// control-socket capture gets the frame as bytes, the signal path writes
    /// the file. Both may be pending in the same wake; both are served. Runs
    /// on the render loop (which owns the buffers), so it must never be
    /// called from anywhere else.
    /// </summary>
    private void ServePendingDiagnostics()
    {
        if (!_dumpRequested)
        {
            return;
        }

        TaskCompletionSource<byte[]>? capture;
        bool fileDump;
        lock (_captureGate)
        {
            capture = _capture;
            _capture = null;
            fileDump = _fileDumpPending;
            _fileDumpPending = false;
            _dumpRequested = false;
        }

        if (_scene.DesktopLock?.IsLocked == true)
        {
            capture?.TrySetException(new InvalidOperationException("Session is locked."));
            return;
        }

        try
        {
            var (width, height) = OutputSize;
            var index = _front;
            var front = _buffers[index];
            var ppm = _displayFramebuffer != _framebuffers[index] && _gpuWindows is not null
                ? FrameDump.EncodePpm(width, height, (uint)width * 4, _gpuWindows.ReadFront(index))
                : FrameDump.EncodePpm(width, height, front.Pitch, front.Pixels);
            capture?.TrySetResult(ppm);

            if (fileDump)
            {
                const string path = "/tmp/atomic-frame.ppm";
                File.WriteAllBytes(path, ppm);
                Console.Error.WriteLine($"atomic: frame dumped to {path}");
                foreach (var line in _scene.DescribeSurfaces())
                {
                    Console.Error.WriteLine($"atomic: {line}");
                }
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            capture?.TrySetException(exception);
            Console.Error.WriteLine($"atomic: {exception.Message}");
        }
    }

    /// <summary>
    /// Requests a diagnostics dump of the on-screen frame. Signal-safe:
    /// only sets flags — the render loop performs the write on its next
    /// wake (the buffers are owned by the loop; writing from a signal
    /// thread races it).
    /// </summary>
    internal void RequestDump()
    {
        lock (_captureGate)
        {
            _fileDumpPending = true;
            _dumpRequested = true;
        }
    }

    /// <summary>
    /// Captures the on-screen frame as PPM bytes. Handshakes with the
    /// render loop (which owns the buffers): wakes the loop and completes
    /// when the loop has encoded the frame. Only one capture may be in
    /// flight; concurrent callers get a clear error instead of a lost
    /// request. Blocks the caller — never call from the render loop.
    /// </summary>
    internal Task<byte[]> CaptureFrame()
    {
        var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_captureGate)
        {
            if (_capture is not null)
            {
                throw new InvalidOperationException("a frame capture is already in flight");
            }

            _capture = tcs;
            _dumpRequested = true;
        }

        // Wake the loop without inventing damage: a capture reads the front
        // buffer, so nothing needs repainting.
        _scene.MarkDirty(DamageRect.Empty);
        return tcs.Task;
    }

    /// <summary>Called on shutdown: a pending capture must not outlive the loop.</summary>
    internal void CancelPendingCapture()
    {
        lock (_captureGate)
        {
            _capture?.TrySetCanceled();
            _capture = null;
        }
    }

    /// <summary>
    /// Stops this output's loop before the VT handover restores the card.
    /// </summary>
    internal void Park()
    {
        if (!_switchGate.BeginRelease(TimeSpan.FromSeconds(2), _scene.MarkDirty))
        {
            // A wedged loop still must not hold the hardware hostage.
            Console.Error.WriteLine("atomic: render loop did not park for VT release; taking the device anyway");
            return;
        }

        if (_blanked)
        {
            SetBlanked(false);
        }
    }

    /// <summary>
    /// Re-modesets the output once the VT handover takes DRM master back.
    /// </summary>
    internal void Resume()
    {
        _screenPower?.MarkActivity();
        try
        {
            SetOutputMode(_displayFramebuffer);
        }
        catch (DrmException exception)
        {
            Console.Error.WriteLine($"atomic: re-modeset on VT acquire failed: {exception.Message}; the render loop will retry");
            _remodeset = true;
        }

        if (_connectorDisconnected)
        {
            // A hotplug may have completed while another VT had DRM master.
            NotifyHotplug(_output.Connector.Id);
        }
        _switchGate.EndRelease();
        _scene.MarkDirty();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // Wake outputs before restoring the previous display configuration.
        for (var attempt = 0; attempt < 3 && _blanked; attempt++)
        {
            SetBlanked(false);
        }

        _bravia?.Dispose();
        Restore();
        _gpuWindows?.Dispose();

        for (var i = 0; i < 2; i++)
        {
            if (_framebuffers[i] != 0)
            {
                try
                {
                    _device.RemoveFramebuffer(_framebuffers[i]);
                }
                catch (DrmException)
                {
                    // Already gone.
                }
            }

            _buffers[i]?.Dispose();
        }
    }

    internal void Restore()
    {
        if (!_initialized)
        {
            return;
        }

        try
        {
            if (_savedConnectors.Length != 0 && _savedState is { ModeValid: true, Mode: { } mode })
            {
                _device.SetCrtc(_savedState.Id, _savedState.FramebufferId, _savedConnectors, mode, _savedState.X, _savedState.Y);
            }
            else
            {
                _device.DisableCrtc(_output.CrtcId);
            }
        }
        catch (DrmException)
        {
            // The next session will re-modeset when its framebuffer is ready.
        }
    }

    /// <summary>
    /// Flips to a black frame: the floor under DPMS in the blank state. A
    /// panel that cannot be powered down must not freeze the last bright
    /// frame (burn-in), so the screen shows nothing while blanked, lit or
    /// not. Runs on the render loop, before the panel is undriven so the
    /// flip happens while scanout is still active; a rejected or stalling
    /// flip degrades to DPMS-only instead of killing the session.
    /// </summary>
    private void FlipBlack(CancellationToken token, ref int front, ref long frame)
    {
        var back = 1 - front;
        _buffers[back].Pixels.Clear();
        _age.MarkFull();

        Task? flip;
        try
        {
            flip = QueueFlip(_framebuffers[back], frame);
        }
        catch (DrmException exception)
        {
            Console.Error.WriteLine($"atomic: blank flip failed: {exception.Message}; continuing on DPMS alone");
            frame++;
            return;
        }

        // Bounded: a driver that stalls scanout must not wedge the blank.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            WaitForFlip(frame, flip, deadline.Token);
        }
        catch (Exception exception) when (!token.IsCancellationRequested && exception is OperationCanceledException or TimeoutException)
        {
            // The flip was accepted; only its event never came. It will
            // land (or the panel is already unlit) — move on either way.
            Console.Error.WriteLine("atomic: blank flip event timed out; continuing on DPMS alone");
        }

        front = back;
        _front = back;
        _displayFramebuffer = _framebuffers[back];
        frame++;
    }

    /// <summary>
    /// Drives the connector's power or hands the request to the BRAVIA worker.
    /// DRM failures leave the previous state in place so the loop can retry.
    /// </summary>
    private void SetBlanked(bool blank)
    {
        if (_bravia is not null)
        {
            _bravia.SetBlanked(blank);
            _restoringBravia = !blank;
            _blanked = blank;
            if (!blank)
            {
                _scene.MarkDirty();
            }
            return;
        }

        try
        {
            if (_crtcDisabled)
            {
                SetOutputMode(_displayFramebuffer);
                _crtcDisabled = false;
            }
            else if (!_device.SetDpms(_output.Connector.Id, !blank))
            {
                if (blank && _disconnectWhenDpmsUnavailable)
                {
                    _device.DisableCrtc(_output.CrtcId);
                    _crtcDisabled = true;
                }
                else if (!_dpmsMissingLogged)
                {
                    _dpmsMissingLogged = true;
                    Console.Error.WriteLine($"atomic: {GnomeConnectorName(_output.Connector)} has no DPMS property");
                }
            }
        }
        catch (DrmException exception)
        {
            Console.Error.WriteLine($"atomic: DPMS {(blank ? "off" : "on")} failed: {exception.Message}; retrying");
            return;
        }

        _blanked = blank;
        Console.Error.WriteLine($"atomic: {GnomeConnectorName(_output.Connector)} {(blank ? "blanked" : "awake")}");

        // The panel is back on: show something immediately rather than
        // waiting for the next scene change.
        if (!blank)
        {
            _scene.MarkDirty();
        }
    }

    private bool _dpmsMissingLogged;

    private void RetryBraviaScanout(Exception exception, CancellationToken token)
    {
        if (!_braviaRestoreLogged)
        {
            Console.Error.WriteLine($"atomic: waiting for BRAVIA HDMI to return: {exception.Message}");
            _braviaRestoreLogged = true;
        }
        _remodeset = true;
        _age.MarkFull();
        _scene.MarkDirty();
        token.WaitHandle.WaitOne(PowerRetryDelay);
    }

    private ulong FlipCookie(long frame) => ((ulong)_output.CrtcId << 32) | (uint)frame;

    private Task? QueueFlip(uint framebuffer, long frame)
    {
        var cookie = FlipCookie(frame);
        if (_flips is not null)
        {
            return _flips.Submit(_output.CrtcId, framebuffer, cookie);
        }

        _device.PageFlip(_output.CrtcId, framebuffer, cookie);
        return null;
    }

    private void WaitForFlip(long frame, Task? completion, CancellationToken token)
    {
        var userData = FlipCookie(frame);
        if (completion is not null)
        {
            try
            {
                completion.WaitAsync(TimeSpan.FromMilliseconds(FlipTimeoutMilliseconds), token).GetAwaiter().GetResult();
            }
            finally
            {
                _flips!.Forget(userData);
            }
            return;
        }

        var deadline = Environment.TickCount64 + FlipTimeoutMilliseconds;
        while (true)
        {
            foreach (var flipEvent in _device.ReadEvents(token, deadline))
            {
                if (IsTargetFlip(flipEvent, userData))
                {
                    return;
                }
            }
        }
    }

    /// <summary>Whether an event is the completion of our flip, ignoring stale ones.</summary>
    internal static bool IsTargetFlip(DrmFlipEvent flipEvent, ulong userData)
    {
        return flipEvent.Type == DrmConstants.EventFlipComplete && flipEvent.UserData == userData;
    }
}
