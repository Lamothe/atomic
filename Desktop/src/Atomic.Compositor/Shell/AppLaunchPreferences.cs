namespace Atomic.Desktop.Compositor;

/// <summary>Independent per-machine preferences for starting apps and opening their windows.</summary>
internal sealed class AppLaunchPreferences(string startupPath, string fullscreenPath)
{
    private readonly object _gate = new();

    internal static AppLaunchPreferences ForMachine()
    {
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrEmpty(config) || !Path.IsPathFullyQualified(config))
        {
            config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        }
        var folder = Path.Combine(config, "atomic");
        return new AppLaunchPreferences(Path.Combine(folder, $"startup-apps.{Environment.MachineName}"),
            Path.Combine(folder, $"fullscreen-apps.{Environment.MachineName}"));
    }

    internal bool StartsAtLogin(string desktopId) => Contains(startupPath, desktopId);
    internal bool StartsFullscreen(string desktopId) => Contains(fullscreenPath, desktopId);
    internal void ToggleStartup(string desktopId) => Toggle(startupPath, desktopId);
    internal void ToggleFullscreen(string desktopId) => Toggle(fullscreenPath, desktopId);

    internal bool StartsFullscreen(string appId, IReadOnlyList<PinnedLauncher> pins, Func<string, string?> findDesktopId)
    {
        HashSet<string> ids;
        lock (_gate)
        {
            ids = Read(fullscreenPath);
        }
        return ids.Count != 0 &&
            (pins.Any(p => ids.Contains(p.DesktopId) && PinnedMatch.Matches(appId, p.MatchKeys)) ||
                findDesktopId(appId) is { } desktopId && ids.Contains(desktopId));
    }

    private bool Contains(string path, string desktopId)
    {
        lock (_gate)
        {
            return Read(path).Contains(desktopId);
        }
    }

    private void Toggle(string path, string desktopId)
    {
        lock (_gate)
        {
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var ids = Read(path);
                if (!ids.Remove(desktopId))
                {
                    ids.Add(desktopId);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllLines(temporary, ids.Order(StringComparer.Ordinal));
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"app launch preferences: could not save {path}: {error.Message}");
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    try { File.Delete(temporary); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        Console.Error.WriteLine($"app launch preferences: could not remove {temporary}: {error.Message}");
                    }
                }
            }
        }
    }

    internal void Launch(IReadOnlyList<PinnedLauncher> pins, IWindowRegistry windows,
        Func<string, PinnedLauncher?> resolveApp)
    {
        HashSet<string> ids;
        lock (_gate)
        {
            ids = Read(startupPath);
        }

        foreach (var pin in pins)
        {
            if (ids.Remove(pin.DesktopId))
            {
                pin.Click(windows, atLogin: true);
            }
        }

        foreach (var id in ids.Order(StringComparer.Ordinal))
        {
            if (id != OnScreenKeyboard.DesktopId && PinnedConfiguration.IsValidDesktopId(id))
            {
                resolveApp(id)?.Click(windows, atLogin: true);
            }
        }
    }

    private static HashSet<string> Read(string path)
    {
        try
        {
            var searchDirs = DesktopLocator.DefaultSearchDirs();
            return File.ReadLines(path).Select(id => DesktopLocator.PreferCurrentId(id, searchDirs)).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"app launch preferences: could not read {path}: {error.Message}");
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }
}
