using System.Text.Json;

namespace Atomic.Files;

internal sealed record Bookmark(string Uri, string Name);

internal sealed class Preferences
{
    private const int DefaultListIconSize = 64;
    private const int DefaultGridIconSize = 96;
    private static readonly int[] ListIconSizes = [16, 32, 64];
    private static readonly int[] GridIconSizes = [48, 64, 96, 168, 256];

    private static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "atomic", "files");
    private static readonly string SettingsPath = Path.Combine(DirectoryPath, "settings.json");

    public bool ShowHidden { get; set; }
    public bool ListView { get; set; }
    public int ListIconSize { get; set; } = DefaultListIconSize;
    public int GridIconSize { get; set; } = DefaultGridIconSize;
    public List<Bookmark> Bookmarks { get; set; } = [];
    public List<Bookmark> Starred { get; set; } = [];
    public List<Bookmark> Servers { get; set; } = [];

    // Keep these suggestions in Files; adding a system MIME association can also create an implicit default.
    public Dictionary<string, List<string>> OpenWithLaunchers { get; set; } = [];

    public bool RememberLauncher(string type, string path)
    {
        if (!OpenWithLaunchers.TryGetValue(type, out var paths))
            OpenWithLaunchers[type] = paths = [];
        if (paths.Count > 0 && paths[0] == path)
            return false;
        paths.Remove(path);
        paths.Insert(0, path);
        if (paths.Count > 10)
            paths.RemoveRange(10, paths.Count - 10);
        return true;
    }

    public event Action? Changed;

    public static ReadOnlySpan<int> IconSizes(bool listView) => listView ? ListIconSizes : GridIconSizes;

    public static int DefaultIconSize(bool listView) => listView ? DefaultListIconSize : DefaultGridIconSize;

    public int GetIconSize(bool listView)
    {
        var size = listView ? ListIconSize : GridIconSize;
        return IconSizes(listView).Contains(size) ? size : DefaultIconSize(listView);
    }

    public static Preferences Load()
    {
        try
        {
            if (System.IO.File.Exists(SettingsPath))
                return JsonSerializer.Deserialize<Preferences>(System.IO.File.ReadAllText(SettingsPath)) ?? new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Console.Error.WriteLine($"ATOMIC Files settings: {error.Message}");
        }

        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            var temporary = SettingsPath + ".tmp";
            using (var stream = System.IO.File.Create(temporary))
                JsonSerializer.Serialize(stream, this);
            System.IO.File.Move(temporary, SettingsPath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"ATOMIC Files settings: {error.Message}");
        }

        Changed?.Invoke();
    }

    public void RememberServer(Gio.File location)
    {
        var uri = location.GetUri();
        // Credentials are handled by GTK and the system keyring.
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || parsed.UserInfo.Contains(':'))
            return;

        Servers.RemoveAll(server => server.Uri == uri);
        Servers.Insert(0, new Bookmark(uri, location.GetParseName()));
        if (Servers.Count > 10)
            Servers.RemoveAt(Servers.Count - 1);
        Save();
    }
}
