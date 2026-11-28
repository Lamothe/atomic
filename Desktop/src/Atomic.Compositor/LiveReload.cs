using System.Reflection.Metadata;

[assembly: MetadataUpdateHandler(typeof(Atomic.Desktop.Compositor.LiveReload))]

namespace Atomic.Desktop.Compositor;

internal static class LiveReload
{
    internal static Action? Repaint { get; set; }

    internal static void ReportProcess()
    {
        if (Environment.GetEnvironmentVariable("DOTNET_WATCH") == "1" &&
            Environment.GetEnvironmentVariable("ATOMIC_LIVE_PROCESS_FILE") is { } path)
        {
            File.WriteAllText(path, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Environment.SetEnvironmentVariable("ATOMIC_LIVE_PROCESS_FILE", null);
        }
    }

    public static void ClearCache(Type[]? updatedTypes) => PowerIcons.ClearCache();

    public static void UpdateApplication(Type[]? updatedTypes) => Repaint?.Invoke();
}
