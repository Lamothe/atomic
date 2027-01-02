namespace Atomic.Desktop.Compositor;

internal readonly record struct DesktopStartupOptions(string? DisplayName, bool StartLocked, bool PreferPin)
{
    internal static bool TryParse(string[] arguments, out DesktopStartupOptions options)
    {
        string? displayName = null;
        var startLocked = false;
        var preferPin = false;
        foreach (var argument in arguments)
        {
            switch (argument)
            {
                case "--start-locked" when !startLocked: startLocked = true; break;
                case "--lock-pin" when !preferPin: preferPin = true; break;
                default:
                    if (displayName is not null || argument.Length == 0 || argument[0] == '-' ||
                        argument is "." or ".." || argument.IndexOf('/') >= 0 || argument.Any(char.IsControl))
                    {
                        options = default;
                        return false;
                    }
                    displayName = argument;
                    break;
            }
        }
        options = new(displayName, startLocked, preferPin);
        return true;
    }
}
