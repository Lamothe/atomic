using System.Globalization;

namespace Atomic.Manager;

internal sealed class NightlySchedule(string settingsPath, string stateDirectory, Func<Action<string>, Task> run)
{
    private DateOnly? attempted;
    private bool running;

    public static string SettingsPath => Path.Combine(XdgPath("XDG_CONFIG_HOME", ".config"), "atomic-manager", "nightly-updates");
    public static string StateDirectory => Path.Combine(XdgPath("XDG_STATE_HOME", ".local/state"), "atomic-manager", "nightly");

    private static string XdgPath(string name, string fallback) => Environment.GetEnvironmentVariable(name) is { } value &&
        Path.IsPathFullyQualified(value) ? value : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), fallback);

    public static void Configure(bool enabled)
    {
        if (!enabled) { if (File.Exists(SettingsPath)) File.Delete(SettingsPath); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, "Daily at 04:00 local time\n");
    }

    public async Task Tick(DateTimeOffset now)
    {
        // Don't catch up during the day: unattended restarts are only expected overnight.
        if (running || now.Hour != 4 || now.Minute >= 5 || !File.Exists(settingsPath)) return;
        var date = DateOnly.FromDateTime(now.DateTime);
        if (attempted == date) return;
        attempted = date;
        var path = Path.Combine(stateDirectory, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
        try
        {
            Directory.CreateDirectory(stateDirectory);
            // Claim this date before changing any host. A process restart or clock rollback must not repeat the batch.
            using (File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { }
        }
        catch (IOException) when (File.Exists(path)) { return; }
        catch (Exception error) when (FleetBatch.IsExpected(error))
        {
            Console.Error.WriteLine($"Nightly update could not start: {error.Message}");
            return;
        }
        void Log(string message)
        {
            try { File.AppendAllText(path, $"{DateTimeOffset.Now:HH:mm:ss zzz}  {message}{Environment.NewLine}"); }
            catch (Exception error) when (FleetBatch.IsExpected(error)) { Console.Error.WriteLine($"{message} (could not write update log: {error.Message})"); }
        }
        running = true;
        Log("Starting nightly updates (local time).");
        try { await run(Log); Log("Nightly update run finished."); }
        catch (Exception error) when (FleetBatch.IsExpected(error)) { Log($"Nightly update run failed: {error.Message}"); }
        finally { running = false; }
    }
}
