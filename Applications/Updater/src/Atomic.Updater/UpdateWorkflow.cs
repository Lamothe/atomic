using System.Diagnostics;
using System.Text.Json;

namespace Atomic.Updater;

internal enum UpdateAction { Check, Install }

internal sealed record UpdateInfo(string Revision, string State, string[] Untracked, string[] Local, Change[] Commits);
internal sealed record Change(string Subject, string Body, string[] Components);
internal sealed record UpdateResult(int ExitCode, UpdateInfo? Info = null);
internal delegate Task<UpdateResult> RunUpdate(UpdateAction action, string? revision, Action<string> log);

internal sealed class UpdateWorkflow(string assets)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<UpdateResult> Run(UpdateAction action, string? revision, Action<string> log)
    {
        var check = action == UpdateAction.Check;
        var start = new ProcessStartInfo("python3")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            WorkingDirectory = assets,
        };
        foreach (var arg in new[] { "-B", "-u", Path.Combine(assets, "workflow.py") })
            start.ArgumentList.Add(arg);
        foreach (var arg in check ? ["check", "--json"] : new[] { "update", "--all", "--revision", revision! })
            start.ArgumentList.Add(arg);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the updater workflow.");
        process.StandardInput.Close();
        var output = check ? process.StandardOutput.ReadToEndAsync() : Drain(process.StandardOutput, log);
        var errors = Drain(process.StandardError, log);
        await Task.WhenAll(output, errors, process.WaitForExitAsync()).ConfigureAwait(false);
        if (!check)
            return new(process.ExitCode);
        var payload = await output.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            log(payload);
            return new(process.ExitCode);
        }
        var info = JsonSerializer.Deserialize<UpdateInfo>(payload, Json);
        if (info?.State is not ("current" or "available" or "untracked") || info.Commits is null ||
            info.Untracked is null || info.Local is null || string.IsNullOrEmpty(info.Revision))
            throw new JsonException("The updater workflow returned invalid update information.");
        return new(0, info);
    }

    private static async Task<string> Drain(StreamReader reader, Action<string> log)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            log(line + "\n");
        return "";
    }
}
