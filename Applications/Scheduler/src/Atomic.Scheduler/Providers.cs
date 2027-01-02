using System.Diagnostics;
using System.Text.Json;
using Atomic.Scheduling;

namespace Atomic.Scheduler;

internal sealed record Provider(string Name, string Launcher, string Prefix)
{
    public static Provider[] Installed()
    {
        var root = Environment.GetEnvironmentVariable("ATOMIC_SCHEDULER_ROOT") ?? "/usr/local/lib/atomic-suite/current";
        var providers = new List<Provider>();
        Add("Home", "atomic-home", "Home/Atomic.Home.Desktop", "home-");
        Add("Manager", "atomic-manager", "Manager", "manager-");
        return [.. providers];

        void Add(string name, string app, string payload, string prefix)
        {
            if (File.Exists($"/usr/lib/atomic-suite/apps/{app}/Applications/{payload}/scheduler-provider-v1"))
                providers.Add(new(name, $"/usr/bin/{app}", prefix));
            else if (File.Exists(Path.Combine(root, "Applications", payload, "scheduler-provider-v1")))
                providers.Add(new(name, Path.Combine(root, "bin", app), prefix));
        }
    }

    public async Task<Job[]> List()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var (_, output) = await Invoke(["scheduler-jobs"], null, deadline.Token);
        return (JsonSerializer.Deserialize<Job[]>(output, SchedulerJobs.Json) ?? [])
            .Where(job => SchedulerJobs.ValidId(job.Id) && job.Id.StartsWith(Prefix, StringComparison.Ordinal))
            .DistinctBy(job => job.Id).ToArray();
    }

    public async Task<JobResult> Run(string id, Action<string> progress, CancellationToken token)
    {
        var (code, output) = await Invoke(["scheduler-run", id], progress, token);
        try
        {
            if (JsonSerializer.Deserialize<JobResult>(output, SchedulerJobs.Json) is { } result
                && result.Outcome is "Succeeded" or "Partially succeeded" or "Failed" or "Blocked") return result;
        }
        catch (JsonException) { }
        return JobResult.Failed($"{Name} didn't report a job result (exit {code}).");
    }

    private async Task<(int Code, string Output)> Invoke(string[] arguments, Action<string>? progress, CancellationToken token)
    {
        var info = new ProcessStartInfo(Launcher) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new IOException($"Could not start {Name}.");
        var output = process.StandardOutput.ReadToEndAsync(token);
        async Task ReadErrors()
        {
            while (await process.StandardError.ReadLineAsync(token) is { } line) progress?.Invoke(line);
        }
        var errors = ReadErrors();
        try
        {
            await process.WaitForExitAsync(token);
            await errors;
            return (process.ExitCode, await output);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Discovery is read-only and bounded. Do not kill a running DNF
            // transaction merely because Scheduler is stopping.
            if (progress is null && !process.HasExited) process.Kill();
            throw;
        }
    }
}

internal sealed record RegisteredJob(Provider Provider, Job Job)
{
    public static async Task<(RegisteredJob[] Jobs, string[] Errors)> Discover()
    {
        var jobs = new List<RegisteredJob>();
        var errors = new List<string>();
        foreach (var provider in Provider.Installed())
        {
            try { jobs.AddRange((await provider.List()).Select(job => new RegisteredJob(provider, job))); }
            catch (Exception e) when (e is IOException or JsonException or System.ComponentModel.Win32Exception or OperationCanceledException)
            { errors.Add($"{provider.Name}: {e.Message}"); }
        }
        return ([.. jobs], [.. errors]);
    }
}
