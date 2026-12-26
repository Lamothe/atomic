#if ATOMIC_TASKBAR
using Atomic.Desktop.Compositor;

namespace Atomic.Desktop.Taskbar;
#else
namespace Atomic.Desktop.Compositor;
#endif

/// <summary>Resolves and decodes taskbar icons off the scanout thread.</summary>
internal sealed class TaskbarIcons(IReadOnlyList<string>? dataRoots = null, Action? redrawPinned = null)
{
    private const int CacheSize = 128;
    private readonly Dictionary<(string Source, int Size, bool IsPath), Task<IconImage?>> _icons = [];

    internal IconImage? Get(string appId, int size, Scene scene) =>
        Get((appId.Trim(), size, false), scene);

    internal IconImage? GetPinned(string path, int size) => Get((path, size, true), null);

    private IconImage? Get((string Source, int Size, bool IsPath) key, Scene? scene)
    {
        if (!_icons.TryGetValue(key, out var loading))
        {
            if (!key.IsPath && (key.Source.Length is 0 or > 256 || key.Source.Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-'))))
            {
                return null;
            }

            if (_icons.Count == CacheSize)
            {
                var completed = _icons.FirstOrDefault(entry => entry.Value.IsCompleted);
                if (completed.Value is null)
                {
                    return null;
                }

                _icons.Remove(completed.Key);
            }

            loading = Task.Run(() => key.IsPath
                ? IconLoader.Load(key.Source, key.Size)
                : Load(key.Source, key.Size, dataRoots ?? DesktopLocator.DefaultDataRoots()));
            _icons.Add(key, loading);
            _ = loading.ContinueWith(result =>
            {
                if (result.Result is not null)
                {
                    if (scene is not null)
                    {
                        scene.MarkDirty();
                    }
                    else
                    {
                        redrawPinned?.Invoke();
                    }
                }
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        }

        return loading.IsCompletedSuccessfully ? loading.Result : null;
    }

    private static IconImage? Load(string appId, int size, IReadOnlyList<string> roots)
    {
        if (!IconLoader.Available)
        {
            return null;
        }

        var name = appId.EndsWith(".desktop", StringComparison.OrdinalIgnoreCase) ? appId[..^8] : appId;
        var directories = roots.Select(root => Path.Combine(root, "applications")).ToArray();
        var desktopId = name + ".desktop";
        var desktop = DesktopLocator.FindDesktopFile([desktopId, desktopId.ToLowerInvariant()], directories);
        var entry = desktop is null ? null : DesktopEntry.ParseFile(desktop);
        var path = IconResolver.Resolve(IconResolver.AppIcon(entry, name), roots)
            ?? (entry is null ? null : IconResolver.Resolve(name, roots));
        if (path is null && desktop is null)
        {
            entry = FindByDesktopMetadata(name, desktopId, directories);
            path = IconResolver.Resolve(IconResolver.AppIcon(entry), roots);
        }

        return path is null ? null : IconLoader.Load(path, size);
    }

    private static DesktopEntry? FindByDesktopMetadata(string appId, string desktopId, IReadOnlyList<string> directories)
    {
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        DesktopEntry? nameMatch = null;
        var ambiguousName = false;
        foreach (var directory in directories)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*.desktop"))
                {
                    var entry = DesktopEntry.ParseFile(file);
                    if (entry is null || !seenIds.Add(entry.Id) || entry.Hidden)
                    {
                        continue;
                    }

                    if (entry.Id.Equals(desktopId, StringComparison.OrdinalIgnoreCase) ||
                        entry.StartupWMClass.Equals(appId, StringComparison.OrdinalIgnoreCase))
                    {
                        return entry;
                    }

                    // Electron can derive its Wayland ID from the product name.
                    // Use this fallback only when a single desktop entry matches.
                    var nameId = string.Join("-", entry.Name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                    if (nameId.Equals(appId, StringComparison.OrdinalIgnoreCase))
                    {
                        ambiguousName |= nameMatch is not null;
                        nameMatch = entry;
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // XDG search paths may include absent or unreadable directories.
            }
        }

        return ambiguousName ? null : nameMatch;
    }
}
