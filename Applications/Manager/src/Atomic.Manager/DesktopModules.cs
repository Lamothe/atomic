using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace Atomic.Manager;

internal sealed record DesktopModule(string Id, string Name, string Active, string Installed, string? Path = null)
{
    public bool Pending => Installed.Length == 64 && Installed.All(char.IsAsciiHexDigit)
        && !Installed.Equals(Active, StringComparison.OrdinalIgnoreCase);
}

// SessionSuperseded only records that the running session started from a
// different release directory than the currently installed one. It says
// nothing about whether any session code actually changed (rebuilt binaries
// differ on every build), so it must never be presented as a claim that
// signing in is needed to finish an update; it only withholds module
// reloads into a session from another release.
internal sealed record DesktopModuleState(DesktopModule[] Modules, bool SessionSuperseded = false)
{
    public IEnumerable<DesktopModule> Pending => SessionSuperseded ? [] : Modules.Where(module => module.Pending);
}

internal interface IDesktopModules
{
    Task<DesktopModuleState> Check();
    Task Reload(string moduleId);
}

internal sealed class DesktopModules : IDesktopModules
{
    private static readonly HashSet<string> ReloadableIds = new(StringComparer.Ordinal)
    {
        "taskbar", "window-chrome", "dashboard-apps", "dashboard-weather", "dashboard-calendar", "dashboard-display", "dashboard-audio",
    };

    public async Task<DesktopModuleState> Check()
    {
        var modules = Parse(await Request("modules").ConfigureAwait(false));
        return new(modules, SessionIsSuperseded(modules, "/usr/lib/atomic-suite"));
    }

    public async Task Reload(string moduleId)
    {
        if (!ReloadableIds.Contains(moduleId)) throw new ArgumentException("Unknown desktop module.", nameof(moduleId));
        await Request($"reload {moduleId}").ConfigureAwait(false);
    }

    internal static DesktopModule[] Parse(string reply)
    {
        var result = new List<DesktopModule>();
        DesktopModule? module = null;
        foreach (var rawLine in reply.Split('\n'))
        {
            var line = rawLine.TrimEnd();
            if (!line.StartsWith("  ", StringComparison.Ordinal))
            {
                if (module is not null) result.Add(module);
                var parts = line.Split("  ", 2, StringSplitOptions.None);
                module = parts.Length == 2 && ReloadableIds.Contains(parts[0]) ? new(parts[0], parts[1], "", "") : null;
                continue;
            }

            if (module is null) continue;
            var field = line.TrimStart().Split(": ", 2, StringSplitOptions.None);
            if (field.Length != 2) continue;
            module = field[0] switch
            {
                "active" => module with { Active = field[1] },
                "installed" => module with { Installed = field[1] },
                "module file" => module with { Path = field[1] },
                _ => module,
            };
        }
        if (module is not null) result.Add(module);
        return [.. result];
    }

    internal static bool SessionIsSuperseded(IEnumerable<DesktopModule> modules, string suiteRoot)
    {
        var path = modules.FirstOrDefault(module => module.Id == "taskbar")?.Path;
        var releases = Path.Combine(suiteRoot, "releases") + Path.DirectorySeparatorChar;
        if (path is null || !path.StartsWith(releases, StringComparison.Ordinal)) return false;
        try
        {
            var current = new DirectoryInfo(Path.Combine(suiteRoot, "current")).ResolveLinkTarget(returnFinalTarget: true);
            if (current is null) return false;
            var session = Path.Combine(current.FullName, "session");
            return Directory.Exists(session) && !path.StartsWith(session + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static async Task<string> Request(string command)
    {
        var path = Path.Combine(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? "/tmp", "atomic-control.sock");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), timeout.Token).ConfigureAwait(false);
        using var stream = new NetworkStream(socket);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(command + "\n"), timeout.Token).ConfigureAwait(false);
        var header = new byte[4096];
        for (var offset = 0; offset < header.Length; offset++)
        {
            await stream.ReadExactlyAsync(header.AsMemory(offset, 1), timeout.Token).ConfigureAwait(false);
            if (header[offset] != '\n') continue;
            var text = Encoding.UTF8.GetString(header, 0, offset);
            if (text.StartsWith("ERR ", StringComparison.Ordinal)) throw new IOException(text[4..]);
            if (text.StartsWith("OK ", StringComparison.Ordinal) &&
                int.TryParse(text.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var size) && size <= 65536)
            {
                var reply = new byte[size];
                await stream.ReadExactlyAsync(reply, timeout.Token).ConfigureAwait(false);
                return Encoding.UTF8.GetString(reply);
            }
            break;
        }
        throw new IOException("ATOMIC Desktop sent an invalid control reply.");
    }
}

internal sealed class LocalModuleActions(IDesktopModules backend)
{
    public async Task<DesktopModuleState?> Check()
    {
        try { return await backend.Check(); }
        catch (Exception error) when (FleetBatch.IsExpected(error))
        {
            // Fleet also runs outside ATOMIC and in sessions without module reload support.
            return null;
        }
    }

    public async Task<string?> ReloadPending()
    {
        var pending = (await Check())?.Pending.ToArray() ?? [];
        if (pending.Length == 0) return null;
        var reloaded = 0;
        var failures = new List<string>();
        foreach (var module in pending)
        {
            try { await backend.Reload(module.Id); reloaded++; }
            catch (Exception error) when (FleetBatch.IsExpected(error)) { failures.Add($"{module.Name}: {error.Message}"); }
        }
        var result = reloaded switch
        {
            0 => "No desktop modules were reloaded.",
            1 => "Reloaded 1 desktop module.",
            _ => $"Reloaded {reloaded} desktop modules.",
        };
        return failures.Count == 0 ? result : $"{result} Couldn’t reload {string.Join("; ", failures)}";
    }
}
