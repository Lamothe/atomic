using System.Diagnostics;
using System.Text.Json;

namespace Atomic.Scheduling;

internal sealed record Job(string Id, string Name, bool Available, string? DefaultTime = null, int[]? DefaultDays = null);
internal sealed record JobResult(string Outcome, string Summary, string[] Details)
{
    public static JobResult Failed(string message) => new("Failed", message, []);
    public static JobResult Blocked(string message) => new("Blocked", message, []);
}

internal static class SchedulerJobs
{
    public const string Fleet = "manager-nightly";
    public static string Home(Guid id) => $"home-{id:D}";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static bool ValidId(string id) => id == Fleet ||
        (id.StartsWith("home-", StringComparison.Ordinal) && Guid.TryParseExact(id[5..], "D", out var guid) && id == Home(guid));

    public static string UserDirectory(string variable, string fallback, string app)
    {
        var dir = Environment.GetEnvironmentVariable(variable);
        return Path.Combine(Path.IsPathFullyQualified(dir ?? "") ? dir! : Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), fallback), app);
    }

    public static void Open(string id)
    {
        if (!ValidId(id)) throw new ArgumentException("Unknown Scheduler job.");
        // Installed RPMs use /usr/bin; the source installer uses the current suite release.
        var command = File.Exists("/usr/bin/atomic-scheduler") ? "/usr/bin/atomic-scheduler" : "/usr/local/lib/atomic-suite/current/bin/atomic-scheduler";
        using var process = Process.Start(new ProcessStartInfo(command) { ArgumentList = { "--job", id } });
    }

    public static string LegacyNightly => Path.Combine(UserDirectory("XDG_CONFIG_HOME", ".config", "atomic-manager"), "nightly-updates");

    public static FileStream? TryLease(string directory, string name, bool exclusive = true)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, exclusive ? FileShare.None : FileShare.ReadWrite); }
        catch (IOException) when (File.Exists(path)) { return null; }
    }
}
