using System.Globalization;

namespace Atomic.Desktop.Compositor;

internal sealed record DashboardApp(string Id, string Name, string Icon, string? LauncherPath = null)
{
    private static readonly DashboardApp Keyboard = new("org.atomic.Keyboard.desktop", OnScreenKeyboard.Name, "");

    internal bool IsKeyboard => Id == Keyboard.Id;

    internal static DashboardApp[] Search(DashboardApp[] apps, string query)
    {
        const CompareOptions options = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
        var comparison = CultureInfo.CurrentCulture.CompareInfo;
        var phrase = query.Trim();
        var words = phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return [.. apps.Select(app => (App: app, Rank: Rank(app)))
            .Where(result => result.Rank > 0).OrderBy(result => result.Rank).Select(result => result.App)];

        int Rank(DashboardApp app)
        {
            if (comparison.Compare(app.Name, phrase, options) == 0) return 1;
            if (comparison.IsPrefix(app.Name, phrase, options)) return 2;
            if (words.All(word => comparison.IndexOf(app.Name, word, options) >= 0)) return 3;
            // Allow searching for a launcher ID without matching the .desktop suffix.
            var id = app.Id.EndsWith(".desktop", StringComparison.Ordinal) ? app.Id[..^8] : app.Id;
            return words.All(word => id.Contains(word, StringComparison.OrdinalIgnoreCase)) ? 4 : 0;
        }
    }

    internal static DashboardApp[] Installed(IReadOnlyList<string> searchDirs)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { Keyboard.Id };
        var apps = new List<DashboardApp> { Keyboard };
        foreach (var directory in searchDirs)
        {
            try
            {
                foreach (var path in Directory.EnumerateFiles(directory, "*.desktop"))
                {
                    var id = Path.GetFileName(path);
                    if (PinnedConfiguration.IsValidDesktopId(id) && seen.Add(id) &&
                        DesktopLocator.PreferCurrentId(id, searchDirs) == id &&
                        DesktopEntry.ParseFile(path) is { IsHidden: false } entry &&
                        DesktopEntry.ParseExec(entry.Exec) is { Length: > 0 })
                    {
                        var name = string.IsNullOrWhiteSpace(entry.Name) ? id[..^8] : entry.Name.Trim();
                        apps.Add(new(id, name, IconResolver.AppIcon(entry) ?? "", path));
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // One missing application directory should not hide the others.
            }
        }

        return [.. apps.OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(app => app.Id, StringComparer.Ordinal)];
    }
}
