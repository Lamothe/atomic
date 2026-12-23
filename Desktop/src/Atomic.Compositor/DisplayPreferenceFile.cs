using Atomic.Desktop.Drm;

namespace Atomic.Desktop.Compositor;

internal static class DisplayPreferenceFile
{
    internal static string PathFor(string setting, DrmConnector connector)
    {
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (config is null || !Path.IsPathFullyQualified(config))
        {
            config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        }
        return Path.Combine(config, "atomic", $"{setting}-{Environment.MachineName}-{Scanout.GnomeConnectorName(connector)}");
    }

    internal static void Save(string path, string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".new";
        File.WriteAllText(temporary, value + "\n");
        File.Move(temporary, path, overwrite: true);
    }
}
