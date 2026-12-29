using System.Diagnostics;

namespace Atomic.Updater;

internal sealed record FleetProcessResult(int ExitCode, string Output, string Error)
{
    public string Log => string.Join("\n\n", new[] { Output.Trim(), Error.Trim() }.Where(text => text.Length > 0));
}

internal delegate Task<FleetProcessResult> FleetCommand(string program, IReadOnlyList<string> arguments, TimeSpan timeout);

internal static class FleetProcess
{
    public static async Task<FleetProcessResult> Run(string program, IReadOnlyList<string> arguments, TimeSpan timeout)
    {
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["LC_ALL"] = "C";
        using var process = Process.Start(start) ?? throw new IOException($"Couldn’t start {program}.");
        process.StandardInput.Close();
        using var deadline = new CancellationTokenSource(timeout);
        var output = ReadTail(process.StandardOutput, deadline.Token);
        var error = ReadTail(process.StandardError, deadline.Token);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(deadline.Token), output, error).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new TimeoutException($"No result from {Path.GetFileName(program)} within {timeout.TotalMinutes:0.##} minutes.");
        }
        return new(process.ExitCode, output.Result, error.Result);
    }

    private static async Task<string> ReadTail(StreamReader reader, CancellationToken cancellationToken)
    {
        const int limit = 24000;
        var text = new System.Text.StringBuilder();
        var buffer = new char[4096];
        var truncated = false;
        while (await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false) is var count && count > 0)
        {
            text.Append(buffer, 0, count);
            if (text.Length <= limit) continue;
            text.Remove(0, text.Length - limit);
            truncated = true;
        }
        return truncated ? "[Earlier output omitted]\n" + text : text.ToString();
    }
}
