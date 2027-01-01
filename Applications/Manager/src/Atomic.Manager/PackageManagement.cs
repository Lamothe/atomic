using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Atomic.Manager;

internal sealed record FleetPackageChange(string Identity, string Action, string Reason);

internal enum PackageOperation { Install, Remove }

internal sealed record FleetPackagePlan(FleetPackage Package, PackageOperation Operation, string Digest, FleetPackageChange[] Changes);

internal interface IFleetPackageManager
{
    Task<FleetPackage[]> ListInstalledPackages(FleetComputer computer);
    Task<FleetPackage[]> SearchAvailablePackages(FleetComputer computer, string term);
    Task<FleetPackagePlan> PreviewPackage(FleetComputer computer, FleetPackage package, PackageOperation operation);
    Task<FleetResult> ApplyPackage(FleetComputer computer, FleetPackagePlan plan);
}

internal static partial class PackageManagement
{
    [GeneratedRegex(@"\A[a-zA-Z0-9._+\-]{2,80}\z", RegexOptions.CultureInvariant)]
    public static partial Regex SearchTerm();

    [GeneratedRegex(@"\A[a-zA-Z0-9][a-zA-Z0-9._+\-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    [GeneratedRegex(@"\A(?:[0-9]+:)?[a-zA-Z0-9._+~^]+-[a-zA-Z0-9._+~^]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Evr();

    public static string ExactPackage(FleetPackage package, PackageOperation operation)
    {
        if (!Identifier().IsMatch(package.Name) || !Identifier().IsMatch(package.Architecture) ||
            (operation == PackageOperation.Install && !Identifier().IsMatch(package.Repository)) || !Evr().IsMatch(package.Version))
            throw new IOException("DNF returned an invalid package identity.");
        return $"{package.Name}-{package.Version}.{package.Architecture}";
    }

    public static FleetPackage[] ParseSearch(string json, string term, bool installed)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw InvalidList();
        var present = new List<FleetPackage>();
        var available = new List<FleetPackage>();
        foreach (var section in document.RootElement.EnumerateObject())
        {
            if (section.Value.ValueKind != JsonValueKind.Array) throw InvalidList();
            var target = section.Name switch
            {
                "installed_packages" => present,
                "available_packages" => available,
                _ => throw InvalidList(),
            };
            target.AddRange(section.Value.EnumerateArray().Select(FleetPackages.ParsePackage));
        }
        // An installed package belongs under Installed or Updates, not the install catalogue.
        var installedNames = present.Select(package => package.Name).ToHashSet(StringComparer.Ordinal);
        var matches = installed ? present : available.Where(package => !installedNames.Contains(package.Name));
        return matches.Where(package => package.Name.Contains(term, StringComparison.OrdinalIgnoreCase)).Distinct()
            .OrderByDescending(package => package.Name.Equals(term, StringComparison.OrdinalIgnoreCase))
            .ThenBy(package => package.Name, StringComparer.OrdinalIgnoreCase).ThenBy(package => package.Architecture, StringComparer.Ordinal).ToArray();
    }

    public static FleetPackagePlan ParsePlan(FleetPackage package, PackageOperation operation, string json)
    {
        var identity = ExactPackage(package, operation);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || Read(root, "version") != "1.0" ||
            !root.TryGetProperty("rpms", out var rpms) || rpms.ValueKind != JsonValueKind.Array ||
            root.EnumerateObject().Any(property => property.Name is not ("version" or "rpms")))
            throw InvalidList();
        var changes = new List<FleetPackageChange>();
        var includesRequest = false;
        foreach (var rpm in rpms.EnumerateArray())
        {
            var nevra = Read(rpm, "nevra");
            var action = Read(rpm, "action");
            var reason = Read(rpm, "reason");
            var repo = Read(rpm, "repo_id");
            if (operation == PackageOperation.Remove && (action != "Remove" || repo != "@System"))
                throw new IOException("DNF proposed changes other than removing installed packages.");
            if (action is not ("Install" or "Upgrade" or "Downgrade" or "Reinstall" or "Remove" or "Replaced" or "Reason Change"))
                throw InvalidList();
            var matchesIdentity = nevra == identity || package.Version.StartsWith("0:", StringComparison.Ordinal) &&
                nevra == $"{package.Name}-{package.Version[2..]}.{package.Architecture}";
            includesRequest |= matchesIdentity && (operation == PackageOperation.Remove
                ? action == "Remove" : action == "Install" && repo == $"@stored_transaction({package.Repository})");
            changes.Add(new(nevra, action, reason));
        }
        if (!includesRequest) throw new IOException(operation == PackageOperation.Remove
            ? "The selected package version is no longer installed. Refresh the list."
            : "The selected package is no longer installable at that version. Search again.");
        return new(package, operation, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json))), changes.ToArray());
    }

    private static string Read(JsonElement row, string key) => row.ValueKind == JsonValueKind.Object &&
        row.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String && field.GetString() is { Length: > 0 } text
        ? text : throw InvalidList();

    private static IOException InvalidList() => new("DNF returned an unrecognised package list or transaction.");
}
