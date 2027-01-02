using Atomic.Scheduler;
using Atomic.Scheduling;
[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

var zone = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");
var utc = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
var schedule = new Schedule(true, "18:00", [0, 2, 5], utc);
Check(schedule.Occurrence(utc, zone, true) == utc.AddHours(7), "Next occurrence uses the local weekday and clock.");
Check(schedule.Occurrence(utc.AddHours(7), zone, false) == utc.AddHours(7), "Includes exact start time.");
Check((schedule with { Enabled = false }).Occurrence(utc, zone, true) is null, "Paused schedule has no next run.");
Check((schedule with { Effective = utc.AddHours(8) }).Occurrence(utc.AddHours(9), zone, false) is null, "A new edit does not fire retrospectively.");
var spring = new DateTimeOffset(2027, 10, 2, 0, 0, 0, TimeSpan.Zero);
var sunday = new Schedule(true, "02:30", [0], spring.AddDays(-300));
Check(sunday.Occurrence(spring, zone, true)?.Day == 10, "A skipped DST time does not run at a different time.");
var autumn = new DateTimeOffset(2027, 4, 3, 0, 0, 0, TimeSpan.Zero);
var first = sunday.Occurrence(autumn, zone, true)!.Value;
Check(first.Offset == TimeSpan.FromHours(11) && sunday.Occurrence(first, zone, true)?.Day == 11, "The repeated DST time is used once.");
var dir = Directory.CreateTempSubdirectory("atomic-scheduler-test-");
try
{
    var id = SchedulerJobs.Home(Guid.NewGuid());
    var store = new Store(dir.FullName, Path.Combine(dir.FullName, "state"));
    store.Save(id, schedule);
    store.Initialise(id, schedule with { Enabled = false });
    Check(store.Get(id)?.Enabled == true, "A default must not override an edited schedule.");
    store.Request(id, utc);
    Check(store.TakeRequest(id) == utc && store.TakeRequest(id) is null, "A manual request is claimed once.");
    var key = Runner.Key(utc, false);
    store.Record(id, key, new RunRecord(utc, utc, null, "Running", "Started", ["Progress"]));
    store.RecoverInterrupted(utc.AddMinutes(1));
    Check(store.Record(id, key) is { Outcome: "Interrupted", Details: ["Progress"] }, "A stopped job retains its claim and progress.");
    // Invoke a real child process with a named job, but never touch a hub or DNF.
    var launcher = Path.Combine(dir.FullName, "mock-home");
    File.WriteAllText(launcher, """
        #!/usr/bin/bash
        [[ "$1" == scheduler-run && "$2" == home-* ]] || exit 2
        printf '%s\n' 'Mock device replied' >&2
        printf '%s\n' '{"outcome":"Succeeded","summary":"Mock job succeeded","details":["Light: ok"]}'
        """);
    File.SetUnixFileMode(launcher, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    var name = SchedulerJobs.Home(Guid.NewGuid());
    var item = new RegisteredJob(new Provider("Home", launcher, "home-"), new Job(name, "Test light", true));
    var now = DateTimeOffset.Now;
    var recent = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, now.Offset);
    store.Save(name, new Schedule(true, recent.ToString("HH:mm"), [(int)recent.DayOfWeek], recent.AddMinutes(-1)));
    var runner = new Runner(store);
    runner.Tick(item, recent.AddSeconds(20));
    var dueKey = Runner.Key(recent, false);
    await WaitForResult(dueKey);
    new Runner(store).Tick(item, recent.AddSeconds(40)); // Service restart, same occurrence.
    Check(store.History(name).Count() == 1, "The same timed occurrence is not dispatched twice.");
    store.Request(name, recent.AddSeconds(25));
    await Task.Delay(50);
    runner.Tick(item, recent.AddSeconds(30));
    await WaitForResult(Runner.Key(recent.AddSeconds(25), true));
    store.Request(name, recent.AddMinutes(-3));
    runner.Tick(item, recent.AddSeconds(35));
    // The final persisted result may precede the task's completion by a tick.
    await Task.Delay(50);
    runner.Tick(item, recent.AddSeconds(36));
    Check(store.Record(name, Runner.Key(recent.AddMinutes(-3), true))?.Outcome == "Missed", "Stale manual runs are not replayed.");

    async Task WaitForResult(string runKey)
    {
        for (var i = 0; i < 100; i++)
        {
            if (store.Record(name, runKey) is { Outcome: "Succeeded", Details: ["Light: ok"] }) return;
            await Task.Delay(20);
        }
        throw new InvalidOperationException("No successful child job result recorded.");
    }

    using var shared = SchedulerJobs.TryLease(dir.FullName, "test.lock", exclusive: false);
    using var shared2 = SchedulerJobs.TryLease(dir.FullName, "test.lock", exclusive: false);
    Check(shared is not null && shared2 is not null && SchedulerJobs.TryLease(dir.FullName, "test.lock") is null,
        "Manual operations can share a lock but exclude a scheduled fleet run.");
}
finally { dir.Delete(recursive: true); }
Console.WriteLine("Passed Scheduler recurrence, DST, persisted history, run claims and operation locking.");
