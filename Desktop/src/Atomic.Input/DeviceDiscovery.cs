namespace Atomic.Desktop.Input;

/// <summary>Finds the evdev device nodes on the system.</summary>
public static class DeviceDiscovery
{
    /// <summary>
    /// The <c>/dev/input/event*</c> nodes in numeric order. Returns an empty
    /// list when /dev/input does not exist (headless CI, tests).
    /// </summary>
    public static IReadOnlyList<string> EnumeratePaths()
    {
        if (!Directory.Exists("/dev/input"))
        {
            return [];
        }

        return Directory.EnumerateFiles("/dev/input", "event*")
            .OrderBy(path => int.TryParse(Path.GetFileName(path).AsSpan("event".Length), out var number) ? number : int.MaxValue)
            .ToArray();
    }

    /// <summary>True for keyboards and separate volume control devices.</summary>
    public static bool IsKeyboard(EvdevDevice device) =>
        device.HasEventType(InputConstants.EventKey)
        && (device.HasKey(InputConstants.KeyEnter) || device.HasKey(InputConstants.KeyA)
            || device.HasKey(InputConstants.KeyMute) || device.HasKey(InputConstants.KeyVolumeDown)
            || device.HasKey(InputConstants.KeyVolumeUp));

    /// <summary>Direct finger input is not a trackpad or a pen, even if it reports multitouch axes.</summary>
    public static TouchscreenAxes? GetTouchscreenAxes(EvdevDevice device) =>
        device.HasEventType(InputConstants.EventAbsolute) && device.HasDirectInputProperty()
        && device.HasKey(InputConstants.ButtonTouch) && !device.HasKey(InputConstants.ButtonToolPen)
        && device.ReadAbsoluteAxis(InputConstants.AbsoluteX) is { } x
        && device.ReadAbsoluteAxis(InputConstants.AbsoluteY) is { } y
            ? new TouchscreenAxes(x, y) : null;

    /// <summary>
    /// True for devices that move a cursor: relative mice/trackpoints, or
    /// multitouch trackpads (protocol B: the bcm5974-class devices report
    /// ABS_MT_POSITION and no REL bits at all).
    /// </summary>
    public static bool IsPointer(EvdevDevice device) =>
        (device.HasEventType(InputConstants.EventRelative)
            && device.HasRelative(InputConstants.RelativeX)
            && device.HasRelative(InputConstants.RelativeY))
        || (device.HasEventType(InputConstants.EventAbsolute)
            && device.HasAbsolute(InputConstants.AbsMtPositionX)
            && device.HasAbsolute(InputConstants.AbsMtPositionY));
}
