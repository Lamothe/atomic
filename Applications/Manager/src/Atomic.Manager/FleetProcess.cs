using System.Diagnostics;

namespace Atomic.Manager;

internal sealed record FleetProcessResult(int ExitCode, string Output, string Error, bool OutputTruncated = false)
{
    public string Log => string.Join("\n\n", new[] { Output.Trim(), Error.Trim() }.Where(text => text.Length > 0));
}

internal delegate Task<FleetProcessResult> FleetCommand(string program, IReadOnlyList<string> arguments, TimeSpan timeout, bool structuredOutput = false);

internal static class FleetProcess
{
    public static async Task<FleetProcessResult> Run(string program, IReadOnlyList<string> arguments, TimeSpan timeout, bool structuredOutput = false)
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
        // Structured package lists must be read intact, rather than using the
        // small diagnostic tail. Still cap memory on malformed remote output.
        var output = ReadOutput(process.StandardOutput, structuredOutput ? 4 * 1024 * 1024 : 24000, deadline.Token, keepBeginning: structuredOutput);
        var error = ReadOutput(process.StandardError, 24000, deadline.Token);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(deadline.Token), output, error).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new TimeoutException($"No result from {Path.GetFileName(program)} within {timeout.TotalMinutes:0.##} minutes.");
        }
        return new(process.ExitCode, output.Result.Text, error.Result.Text, output.Result.Truncated);
    }

    private static async Task<(string Text, bool Truncated)> ReadOutput(StreamReader reader, int limit, CancellationToken cancellationToken, bool keepBeginning = false)
    {
        var text = new System.Text.StringBuilder();
        var buffer = new char[4096];
        var truncated = false;
        while (await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false) is var count && count > 0)
        {
            if (keepBeginning)
            {
                var keep = Math.Min(count, limit - text.Length);
                text.Append(buffer, 0, keep);
                truncated |= keep < count;
                continue;
            }
            text.Append(buffer, 0, count);
            if (text.Length <= limit) continue;
            text.Remove(0, text.Length - limit);
            truncated = true;
        }
        return (truncated && !keepBeginning ? "[Earlier output omitted]\n" + text : text.ToString(), truncated);
    }
}
