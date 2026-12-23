using Atomic.Desktop.Input;

namespace Atomic.Desktop.Compositor;

/// <summary>
/// Maps the legacy single-pointer stream of a direct evdev device to a pointer contact.
/// Multitouch screens also expose this stream; their slot events must not reach the trackpad policy.
/// </summary>
internal sealed class TouchscreenPointer(TouchscreenAxes axes)
{
    private int _x = axes.X.Value;
    private int _y = axes.Y.Value;
    private bool _contact;
    private bool _pressed;
    private bool _moved;

    internal readonly record struct Frame(double X, double Y, bool? Pressed);

    internal Frame? Process(InputEvent input)
    {
        switch (input)
        {
            case { Type: InputConstants.EventAbsolute, Code: InputConstants.AbsoluteX }:
                _x = input.Value;
                _moved = true;
                break;
            case { Type: InputConstants.EventAbsolute, Code: InputConstants.AbsoluteY }:
                _y = input.Value;
                _moved = true;
                break;
            case { Type: InputConstants.EventKey, Code: InputConstants.ButtonTouch }:
                _contact = input.Value == InputConstants.KeyPressed;
                break;
            case { Type: InputConstants.EventSyn, Code: InputConstants.SynReport }:
                // Apply both coordinates before the click, even when BTN_TOUCH arrives first.
                var changed = _contact != _pressed;
                var report = changed || (_contact && _moved);
                _pressed = _contact;
                _moved = false;
                if (report)
                {
                    return new Frame(axes.X.Normalise(_x), axes.Y.Normalise(_y), changed ? _pressed : null);
                }
                break;
        }

        return null;
    }
}
