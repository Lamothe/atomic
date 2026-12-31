using System.Text.Json;

namespace Atomic.Updater;

internal sealed record FleetPackage(string Name, string Version, string Architecture, string Repository);

internal sealed record FleetPackageUpdate(FleetPackage Package, FleetPackage[] Replaces)
{
    // The ATOMIC repositories also carry third-party prerequisites. Those do
    // not count as ATOMIC components, even when served by the same repository.
    public bool IsAtomic => Package.Name.StartsWith("atomic-", StringComparison.Ordinal);
}

internal static class FleetPackages
{
    public static string CountLabel(int count) => count == 1 ? "1 update" : $"{count} updates";

    public static FleetPackageUpdate[] ParseUpdates(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw InvalidList();

        var packages = new List<FleetPackageUpdate>();
        foreach (var section in document.RootElement.EnumerateObject())
        {
            if (section.Name is not ("upgrades" or "obsoleting_packages") || section.Value.ValueKind != JsonValueKind.Array)
                throw InvalidList();
            foreach (var row in section.Value.EnumerateArray())
            {
                var package = ParsePackage(row);
                FleetPackage[] replaces = [];
                if (row.TryGetProperty("obsoletes", out var obsolete))
                {
                    if (obsolete.ValueKind != JsonValueKind.Array) throw InvalidList();
                    replaces = obsolete.EnumerateArray().Select(ParsePackage).ToArray();
                }
                packages.Add(new(package, replaces));
            }
        }
        return packages.GroupBy(entry => (entry.Package.Name, entry.Package.Architecture, entry.Package.Version))
            .Select(group => new FleetPackageUpdate(group.First().Package, group.SelectMany(entry => entry.Replaces).Distinct().ToArray()))
            .OrderBy(entry => entry.Package.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Package.Architecture, StringComparer.Ordinal)
            .ThenBy(entry => entry.Package.Version, StringComparer.Ordinal).ToArray();
    }

    internal static FleetPackage ParsePackage(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object) throw InvalidList();
        var repository = row.TryGetProperty("repository", out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() ?? "" : throw InvalidList();
        return new(Read("name"), Read("evr"), Read("arch"), repository);

        string Read(string key) => row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
            value.GetString() is { Length: > 0 } text ? text : throw InvalidList();
    }

    private static IOException InvalidList() => new("DNF returned an unrecognised pending package list.");
}
