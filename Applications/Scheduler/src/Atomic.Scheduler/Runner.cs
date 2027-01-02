using Atomic.Scheduling;

namespace Atomic.Scheduler;

internal sealed class Runner(Store store)
{
    public const string Unit = "atomic-scheduler.service";
    private readonly Dictionary<string, Task> active = [];

    public async Task Run()
    {
        using var lease = SchedulerJobs.TryLease(store.State, "runner.lock");
        if (lease is null) return;
        store.RecoverInterrupted(DateTimeOffset.Now);
        while (true)
        {
            var (jobs, errors) = await RegisteredJob.Discover();
            foreach (var error in errors) Console.Error.WriteLine(error);
            foreach (var item in jobs)
            {
                try { Tick(item, DateTimeOffset.Now); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or FormatException or System.Text.Json.JsonException)
                { Console.Error.WriteLine($"{item.Job.Name}: {e.Message}"); }
            }
            await Task.Delay(TimeSpan.FromSeconds(10));
        }
    }

    internal static string Key(DateTimeOffset date, bool manual) => $"{date.UtcTicks:D19}-{(manual ? "manual" : "scheduled")}";

    internal static Schedule EnsureSchedule(Store store, Job job, DateTimeOffset now)
    {
        var schedule = store.Get(job.Id);
        if (schedule is null && job.DefaultTime is not null)
            schedule = store.Initialise(job.Id, Schedule.Default(job, now));
        if (schedule is not null && job.Id == SchedulerJobs.Fleet && File.Exists(SchedulerJobs.LegacyNightly))
        {
            // The old resident version checks this file on each tick. Retire
            // it only after saving the replacement schedule, before dispatch.
            File.Move(SchedulerJobs.LegacyNightly, SchedulerJobs.LegacyNightly + ".scheduler-migrated", overwrite: true);
        }
        return schedule ?? Schedule.Default(job, now);
    }

    internal void Tick(RegisteredJob item, DateTimeOffset now)
    {
        var id = item.Job.Id;
        var schedule = EnsureSchedule(store, item.Job, now);
        if (active.TryGetValue(id, out var task))
        {
            if (!task.IsCompleted) return;
            if (task.Exception is { } failure) Console.Error.WriteLine(failure.GetBaseException().Message);
            active.Remove(id);
        }
        var due = schedule.Occurrence(now, TimeZoneInfo.Local, next: false);
        if (due is { } occurrence && store.Record(id, Key(occurrence, false)) is null)
        {
            var key = Key(occurrence, false);
            if (now - occurrence >= TimeSpan.FromMinutes(id == SchedulerJobs.Fleet ? 5 : 1))
                store.Record(id, key, new RunRecord(occurrence, null, now, "Missed", "Outside its allowed start window; not replayed.", []));
            else if (!item.Job.Available)
                store.Record(id, key, new RunRecord(occurrence, null, now, "Blocked", "The job is disabled in its owning app.", []));
            else { active[id] = Dispatch(item, occurrence, false); return; }
        }
        if (store.TakeRequest(id) is { } requested && store.Record(id, Key(requested, true)) is null)
        {
            if (now - requested >= TimeSpan.FromMinutes(2) || requested > now.AddSeconds(10))
                store.Record(id, Key(requested, true), new RunRecord(requested, null, now, "Missed", "Run now request expired; submit it again if needed.", []));
            else active[id] = Dispatch(item, requested, true);
        }
    }

    private async Task Dispatch(RegisteredJob item, DateTimeOffset due, bool manual)
    {
        var id = item.Job.Id;
        var key = Key(due, manual);
        var run = new RunRecord(due, DateTimeOffset.Now, null, "Running", manual ? "Started manually." : "Started on schedule.", []);
        store.Record(id, key, run); // Durably claim the occurrence before calling the app.
        JobResult result;
        try
        {
            result = !item.Job.Available ? JobResult.Blocked("The job is disabled in its owning app.") :
                await item.Provider.Run(id, line =>
                {
                    if (string.IsNullOrWhiteSpace(line)) return;
                    run = run with { Details = [.. run.Details.TakeLast(79), line.Length > 600 ? line[..600] : line] };
                    try { store.Record(id, key, run); }
                    catch (IOException e) { Console.Error.WriteLine(e.Message); }
                }, CancellationToken.None);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { result = JobResult.Failed(e.Message); }
        store.Record(id, key, run with { Finished = DateTimeOffset.Now, Outcome = result.Outcome, Summary = result.Summary,
            Details = result.Details.Length == 0 ? run.Details : result.Details });
    }
}
