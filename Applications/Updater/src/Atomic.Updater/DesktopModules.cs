using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Atomic.Updater;

internal sealed record ModuleStatus(string Id, string Name, string Active, string Installed, string LastReload, string Path)
{
    public bool CanReload => Path != "unavailable" && Regex.IsMatch(Installed, "^[a-f0-9]{64}$");
    public bool ReloadAvailable => CanReload && Active != Installed;
}

internal static class DesktopModules
{
    public static async Task<IReadOnlyList<ModuleStatus>> List()
    {
        var results = new List<ModuleStatus>();
        var fields = new Dictionary<string, string>();
        string id = "", name = "";
        void Flush()
        {
            if (name.Length > 0)
                results.Add(new(id, name, fields.GetValueOrDefault("active", ""), fields.GetValueOrDefault("installed", ""),
                    fields.GetValueOrDefault("last reload", "none"), fields.GetValueOrDefault("module file", "")));
            fields.Clear();
        }

        foreach (var line in (await Request("modules").ConfigureAwait(false)).Split('\n'))
        {
            if (line.StartsWith("  ", StringComparison.Ordinal))
            {
                var field = line.Trim().Split(": ", 2, StringSplitOptions.None);
                if (field.Length == 2)
                    fields[field[0]] = field[1];
            }
            else
            {
                Flush();
                var heading = line.Split("  ", 2, StringSplitOptions.None);
                name = heading.Length == 2 && Regex.IsMatch(heading[0], "^[a-z0-9-]+$") ? heading[1] : "";
                id = heading[0];
            }
        }
        Flush();
        return results.Count > 0 ? results : throw new IOException("ATOMIC Desktop reported no modules.");
    }

    public static Task<string> Reload(ModuleStatus module) => Request($"reload {module.Id}");

    public static bool SessionReloadPending(IReadOnlyList<ModuleStatus> modules)
    {
        var taskbar = modules.FirstOrDefault(module => module.Id == "taskbar")?.Path;
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrEmpty(data))
            data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        var root = Path.Combine(data, "atomic", "updater");
        var current = Path.Combine(root, "current");
        if (string.IsNullOrEmpty(taskbar) || !Directory.Exists(Path.Combine(current, "desktop", "session")))
            return false;

        try
        {
            var set = new DirectoryInfo(current).ResolveLinkTarget(true)?.FullName ?? current;
            var route = Path.Combine(set, "desktop");
            var published = new DirectoryInfo(route).ResolveLinkTarget(true)?.FullName ?? route;
            var releases = Path.Combine(root, "releases") + Path.DirectorySeparatorChar;
            return taskbar.StartsWith(releases, StringComparison.Ordinal) &&
                !taskbar.StartsWith(Path.Combine(published, "session") + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
        catch (IOException) { return false; }
    }

    private static async Task<string> Request(string command)
    {
        var path = Path.Combine(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? "/tmp", "atomic-control.sock");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), timeout.Token).ConfigureAwait(false); }
        catch (SocketException error) when (error.SocketErrorCode is SocketError.AddressNotAvailable or SocketError.ConnectionRefused || !File.Exists(path))
        {
            throw new IOException("No active ATOMIC Desktop session was found.", error);
        }
        using var stream = new NetworkStream(socket);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(command + "\n"), timeout.Token).ConfigureAwait(false);
        var header = new byte[4096];
        for (var index = 0; index < header.Length; index++)
        {
            await stream.ReadExactlyAsync(header.AsMemory(index, 1), timeout.Token).ConfigureAwait(false);
            if (header[index] != '\n')
                continue;
            var text = Encoding.UTF8.GetString(header, 0, index);
            if (text.StartsWith("ERR ", StringComparison.Ordinal))
                throw new IOException(text[4..]);
            if (text.StartsWith("OK ", StringComparison.Ordinal) &&
                int.TryParse(text.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var size) && size <= 65536)
            {
                var reply = new byte[size];
                await stream.ReadExactlyAsync(reply, timeout.Token).ConfigureAwait(false);
                return Encoding.UTF8.GetString(reply).Trim('\n');
            }
            break;
        }
        throw new IOException("ATOMIC Desktop sent an incomplete or invalid reply.");
    }
}
