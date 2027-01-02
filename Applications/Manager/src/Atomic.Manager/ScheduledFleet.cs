using Atomic.Scheduling;

namespace Atomic.Manager;

internal sealed class ScheduledFleet(IFleetBackend backend)
{
    internal static FileStream? TryLease(bool exclusive) => SchedulerJobs.TryLease(
        SchedulerJobs.UserDirectory("XDG_RUNTIME_DIR", ".local/state", "atomic-manager"), "fleet-operation.lock", exclusive);

    internal async Task<JobResult> Run(FleetComputer[] computers, Action<string> log)
    {
        var batch = new FleetBatch(backend);
        var output = new Dictionary<FleetComputer, FleetResult>();
        using var slots = new SemaphoreSlim(4);
        async Task Handle(FleetComputer computer, Func<Task<bool>> canRestart)
        {
            var result = await batch.RunNightlyOne(computer, text => log($"{computer.Endpoint}: {text}"), canRestart);
            log(Describe(computer, result));
            lock (output) output.Add(computer, result);
        }
        var remotes = Task.WhenAll(computers.Select(async computer =>
        {
            await slots.WaitAsync();
            try { await Handle(computer, static () => Task.FromResult(true)); }
            finally { slots.Release(); }
        }));
        var local = Handle(FleetComputer.Local, async () => { await remotes; return true; });
        await Task.WhenAll(remotes, local);
        var ok = output.Values.Count(result => result.Outcome == FleetOutcome.Succeeded);
        return new(ok == output.Count ? "Succeeded" : ok == 0 ? "Failed" : "Partially succeeded",
            $"{ok} of {output.Count} computers completed successfully.",
            [.. computers.Append(FleetComputer.Local).Select(computer => Describe(computer, output[computer]))]);
    }

    private static string Describe(FleetComputer computer, FleetResult result) => $"{computer.Endpoint}: {result.Summary}" +
        (result.Outcome == FleetOutcome.Succeeded || string.IsNullOrWhiteSpace(result.Detail) ? "" : $" — {FleetRow.ShortDetail(result.Detail)}");
}
