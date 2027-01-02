using System.Globalization;
using System.Text.Json;
using Atomic.Scheduling;

namespace Atomic.Scheduler;

internal sealed record Schedule(bool Enabled, string Time, int[] Days, DateTimeOffset Effective)
{
    public static Schedule Default(Job job, DateTimeOffset now) => new(job.DefaultTime is not null,
        job.DefaultTime ?? "18:00", job.DefaultDays ?? [0, 1, 2, 3, 4, 5, 6], now);

    private TimeOnly Clock => TimeOnly.ParseExact(Time, "HH:mm", CultureInfo.InvariantCulture);
    public void Validate()
    {
        _ = Clock;
        if (Days is not { Length: > 0 and <= 7 } || Days.Any(day => day is < 0 or > 6) || Days.Distinct().Count() != Days.Length)
            throw new ArgumentException("Choose at least one day of the week.");
    }

    public DateTimeOffset? Occurrence(DateTimeOffset now, TimeZoneInfo zone, bool next)
    {
        if (!Enabled) return null;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        for (var i = 0; i <= 14; i++)
        {
            var day = today.AddDays(next ? i : -i);
            if (!Days.Contains((int)day.DayOfWeek)) continue;
            var local = day.ToDateTime(Clock);
            if (zone.IsInvalidTime(local)) continue; // A clock jump does not move a job to a different time.
            var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
            var candidate = new DateTimeOffset(local, offset);
            if (candidate >= Effective && (next ? candidate > now : candidate <= now)) return candidate;
        }
        return null;
    }
}

internal sealed record RunRecord(DateTimeOffset Due, DateTimeOffset? Started, DateTimeOffset? Finished,
    string Outcome, string Summary, string[] Details);

internal sealed class Store(string config, string state)
{
    public string State => state;
    public static Store Default() => new(SchedulerJobs.UserDirectory("XDG_CONFIG_HOME", ".config", "atomic-scheduler"),
        Path.Combine(SchedulerJobs.UserDirectory("XDG_STATE_HOME", ".local/state", "atomic-scheduler"), Environment.MachineName));
    private static string Id(string id) => SchedulerJobs.ValidId(id) ? id : throw new ArgumentException("Unknown job.");
    private string Settings(string id) => Path.Combine(config, Environment.MachineName, Id(id) + ".json");
    private string HistoryDirectory(string id) => Path.Combine(state, "history", Id(id));
    private string RequestPath(string id) => Path.Combine(state, "requests", Id(id) + ".json");
    public Schedule? Get(string id) => Read<Schedule>(Settings(id));
    public void Save(string id, Schedule schedule) { schedule.Validate(); Write(Settings(id), schedule); }
    public Schedule Initialise(string id, Schedule schedule)
    {
        schedule.Validate();
        var path = Settings(id);
        try { Write(path, schedule, overwrite: false); }
        catch (IOException) when (File.Exists(path)) { return Get(id) ?? schedule; }
        return schedule;
    }
    public void Request(string id, DateTimeOffset now) => Write(RequestPath(id), now);
    public DateTimeOffset? TakeRequest(string id)
    {
        var path = RequestPath(id);
        var claimed = path + ".claimed";
        // A request may be submitted again while a job is running. A claimed
        // request is never replayed after a crash.
        try { File.Move(path, claimed, overwrite: true); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        return Read<DateTimeOffset?>(claimed);
    }
    private string RecordPath(string id, string key) => Path.Combine(HistoryDirectory(id), key + ".json");
    public RunRecord? Record(string id, string key) => Read<RunRecord>(RecordPath(id, key));
    public void Record(string id, string key, RunRecord run) => Write(RecordPath(id, key), run);
    public IEnumerable<(string Key, RunRecord Run)> History(string id)
    {
        var path = HistoryDirectory(id);
        if (!Directory.Exists(path)) yield break;
        foreach (var file in Directory.EnumerateFiles(path, "*.json").OrderDescending(StringComparer.Ordinal))
            if (Read<RunRecord>(file) is { } run) yield return (Path.GetFileNameWithoutExtension(file), run);
    }
    public void RecoverInterrupted(DateTimeOffset now)
    {
        var history = Path.Combine(state, "history");
        if (!Directory.Exists(history)) return;
        foreach (var dir in Directory.EnumerateDirectories(history))
        {
            var id = Path.GetFileName(dir);
            if (!SchedulerJobs.ValidId(id)) continue;
            foreach (var (key, run) in History(id).Where(entry => entry.Run.Outcome == "Running"))
                Record(id, key, run with { Outcome = "Interrupted", Summary = "Scheduler stopped before a result was recorded.", Finished = now });
        }
    }
    private static T? Read<T>(string path)
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), SchedulerJobs.Json); }
        catch (FileNotFoundException) { return default; }
        catch (DirectoryNotFoundException) { return default; }
    }
    private static void Write<T>(string path, T value, bool overwrite = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, SchedulerJobs.Json));
            File.Move(temporary, path, overwrite);
        }
        finally { File.Delete(temporary); }
    }
}
