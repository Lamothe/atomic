using Atomic.Desktop.Input;

namespace Atomic.Desktop.Compositor.Greeter;

/// <summary>A greeter keyboard action, decoupled from evdev for testing.</summary>
internal enum GreeterKeyAction
{
    None,
    Character,
    Enter,
    Escape,
    Backspace,
    Tab,
    ToggleMode,
}

/// <summary>One translated key: an action and, for Character, the text.</summary>
internal readonly record struct GreeterKey(GreeterKeyAction Action, char Character = '\0');

/// <summary>Translates evdev keys to login-form actions using the desktop's shared key mapping.</summary>
internal static class GreeterKeys
{
    internal static GreeterKey Map(ushort code, bool shift) => code switch
    {
        InputConstants.KeyEnter or InputConstants.KeyPadEnter => new(GreeterKeyAction.Enter),
        InputConstants.KeyEsc => new(GreeterKeyAction.Escape),
        InputConstants.KeyTab => new(GreeterKeyAction.Tab),
        InputConstants.KeyF2 => new(GreeterKeyAction.ToggleMode),
        InputConstants.KeyBackspace => new(GreeterKeyAction.Backspace),
        _ => UsKeyText.Map(code, shift) is { } character ? new(GreeterKeyAction.Character, character) : default,
    };
}
