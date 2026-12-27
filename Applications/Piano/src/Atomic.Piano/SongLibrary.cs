using System.Globalization;

namespace Atomic.Piano;

internal sealed record LibrarySong(string Path, string Title, string? Composer)
{
    public string Credit => Composer ?? "Unknown composer";

    public bool Matches(string query) => query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .All(word => Contains(Title, word) || Contains(Credit, word));

    private static bool Contains(string value, string word) => CultureInfo.CurrentCulture.CompareInfo.IndexOf(value, word,
        CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;
}

internal sealed record SongLibrary(IReadOnlyList<LibrarySong> Songs, int Skipped)
{
    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", "Piano");

    public static async Task<SongLibrary> ScanAsync(string folder, CancellationToken token)
    {
        var songs = new List<LibrarySong>();
        var skipped = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(folder))
            {
                token.ThrowIfCancellationRequested();
                var extension = Path.GetExtension(path);
                if (!extension.Equals(".mid", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".midi", StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    var document = await MidiReader.OpenAsync(path, token).ConfigureAwait(false);
                    if (!document.Tracks.Any(track => track.Notes.Any(note => note.Channel != 9 && MidiPart.InRange(note))))
                    {
                        skipped++;
                        continue;
                    }
                    songs.Add(new(path, document.Metadata?.Title ?? MidiSong.Untitled, document.Metadata?.Composer));
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    skipped++;
                }
            }
        }
        catch (DirectoryNotFoundException) { }
        return new(songs.OrderBy(song => song.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(song => song.Composer, StringComparer.CurrentCultureIgnoreCase).ToArray(), skipped);
    }
}
