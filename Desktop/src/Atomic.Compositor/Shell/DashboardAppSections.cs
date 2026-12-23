using System.Text.Json;

namespace Atomic.Desktop.Compositor;

internal sealed record DashboardAppSection(string Name, string[] AppIds);

internal static class DashboardAppSections
{
    internal const int MaximumNameLength = 64;

    internal static string DefaultPath()
    {
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var root = config is not null && Path.IsPathFullyQualified(config) ? config :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(root, "atomic", "app-sections.json");
    }

    internal static DashboardAppSection[] Read(string path)
    {
        DashboardAppSection[]? sections;
        try
        {
            using var file = File.OpenRead(path);
            sections = JsonSerializer.Deserialize<DashboardAppSection[]>(file);
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (sections is null || sections.Any(section => section is null || !ValidName(section.Name) ||
            !names.Add(section.Name) || section.AppIds is null ||
            section.AppIds.Any(id => id is null || !PinnedConfiguration.IsValidDesktopId(id) || !ids.Add(id))))
        {
            throw new InvalidDataException("Invalid app section configuration.");
        }
        var searchDirs = DesktopLocator.DefaultSearchDirs();
        ids.Clear();
        return [.. sections.Select(section => section with
        {
            AppIds = [.. section.AppIds.Select(id => DesktopLocator.PreferCurrentId(id, searchDirs)).Where(ids.Add)]
        })];
    }

    internal static void Save(string path, DashboardAppSection[] sections)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(sections, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal static DashboardAppSection[] Move(DashboardAppSection[] sections, string appId, string? name, bool create)
    {
        if (!PinnedConfiguration.IsValidDesktopId(appId))
        {
            throw new InvalidDataException("Invalid desktop entry ID.");
        }
        name = create ? NormalizeName(name) : name?.Trim();

        var destination = Array.FindIndex(sections, section => section.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (create && destination >= 0)
        {
            throw new InvalidDataException("A section with that name already exists.");
        }
        if (!create && name is not null && destination < 0)
        {
            throw new InvalidDataException("That section is no longer available.");
        }

        var updated = sections.Select((section, index) => index == destination
            ? section with { AppIds = [.. section.AppIds.Where(id => id != appId), appId] }
            : section.AppIds.Contains(appId) ? section with { AppIds = [.. section.AppIds.Where(id => id != appId)] } : section);
        return create ? [.. updated, new(name!, [appId])] : [.. updated];
    }

    internal static DashboardAppSection[] Rename(DashboardAppSection[] sections, string currentName, string newName)
    {
        newName = NormalizeName(newName);
        var index = Array.FindIndex(sections, section => section.Name == currentName);
        if (index < 0)
        {
            throw new InvalidDataException("That section is no longer available.");
        }
        if (currentName == newName)
        {
            return sections;
        }
        if (sections.Any(section => section.Name != currentName && section.Name.Equals(newName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("A section with that name already exists.");
        }

        var updated = sections.ToArray();
        updated[index] = updated[index] with { Name = newName };
        return updated;
    }

    private static string NormalizeName(string? name)
    {
        var trimmed = name?.Trim();
        return trimmed is not null && ValidName(trimmed) ? trimmed :
            throw new InvalidDataException($"Enter a section name of up to {MaximumNameLength} characters.");
    }

    private static bool ValidName(string? name) => name is { Length: > 0 and <= MaximumNameLength } &&
        name == name.Trim() && !name.Any(char.IsControl);
}
