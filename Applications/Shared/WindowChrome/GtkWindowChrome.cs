namespace Atomic.Shared.WindowChrome;

internal static class GtkWindowChrome
{
    internal static string? DecorationLayout =>
        Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")?.Split(':').Contains("ATOMIC") == true ||
        Environment.GetEnvironmentVariable("ATOMIC_SERVER_DECORATIONS") == "1"
            ? ":minimize,close"
            : null;
}
