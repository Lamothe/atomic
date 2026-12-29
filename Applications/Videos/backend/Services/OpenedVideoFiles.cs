using System.Collections.Concurrent;

namespace Atomic.Videos.Services;

// Process-lifetime grants for files selected through the desktop launcher.
// The library resolver still only handles paths under the configured root.
public sealed class OpenedVideoFiles
{
    private readonly ConcurrentDictionary<Guid, string> paths = new();

    public Guid Register(string path)
    {
        var id = Guid.NewGuid();
        paths[id] = path;
        return id;
    }

    public bool TryGetPath(string id, out string path)
    {
        if (Guid.TryParseExact(id, "D", out var key) && paths.TryGetValue(key, out var registered))
        {
            path = registered;
            return true;
        }
        path = "";
        return false;
    }
}
