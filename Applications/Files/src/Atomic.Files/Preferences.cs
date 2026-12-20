using System.Text.Json;

namespace Atomic.Files;

internal sealed record Bookmark(string Uri, string Name);

internal sealed class Preferences
{
    private static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "atomic", "files");
    private static readonly string SettingsPath = Path.Combine(DirectoryPath, "settings.json");

    public bool FoldersSidebar { get; set; } = true;
    public bool ShowHidden { get; set; }
    public bool ListView { get; set; }
    public List<Bookmark> Bookmarks { get; set; } = [];
    public List<Bookmark> Starred { get; set; } = [];
    public List<Bookmark> Servers { get; set; } = [];

    public event Action? Changed;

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
