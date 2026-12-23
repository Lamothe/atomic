using System.Text.Json;

namespace Atomic.Terminal;

internal sealed record TabState(string Directory, string? Title);
internal sealed record SessionState(int Width, int Height, TabState[] Tabs, int Selected);

internal sealed class SessionStore(string path)
{
    internal static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    internal static SessionStore ForUser()
    {
        var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        return new(Path.Combine(Path.IsPathFullyQualified(state ?? "") ? state! : Path.Combine(Home, ".local/state"),
            "atomic", "terminal", "session.json"));
    }

    internal SessionState? Load()
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 256 * 1024 || JsonSerializer.Deserialize<SessionState>(stream) is not { Tabs: not null } state)
                return null;
            return state with
            {
                Tabs = state.Tabs.Take(64).Select(tab => new TabState(UsableDirectory(tab?.Directory) ?? Home, tab?.Title)).ToArray(),
                Selected = Math.Clamp(state.Selected, 0, Math.Max(0, Math.Min(state.Tabs.Length, 64) - 1)),
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal void Save(SessionState state)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using (var stream = File.Open(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            }))
                JsonSerializer.Serialize(stream, state);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"ATOMIC Terminal: could not save the session: {error.Message}");
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static string? UsableDirectory(string? path) =>
        Path.IsPathFullyQualified(path ?? "") && Directory.Exists(path) ? path : null;
}
