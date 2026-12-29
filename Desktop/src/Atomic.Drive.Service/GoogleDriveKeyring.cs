using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Atomic.Drive;

internal interface IGoogleDriveGrantStore
{
    Task<GoogleDriveGrant?> LoadAsync(CancellationToken cancellation);
    Task SaveAsync(GoogleDriveGrant grant, CancellationToken cancellation);
    Task ClearAsync(CancellationToken cancellation);
}

internal sealed class GoogleDriveKeyring(DriveGrantPurpose purpose = DriveGrantPurpose.PerFile) : IGoogleDriveGrantStore
{
    public async Task<GoogleDriveGrant?> LoadAsync(CancellationToken cancellation)
    {
        var result = await RunAsync("lookup", null, cancellation);
        return result is null ? null : JsonSerializer.Deserialize<GoogleDriveGrant>(result);
    }

    public Task SaveAsync(GoogleDriveGrant grant, CancellationToken cancellation) =>
        RunAsync("store", JsonSerializer.Serialize(grant), cancellation);

    public Task ClearAsync(CancellationToken cancellation) => RunAsync("clear", null, cancellation);

    private async Task<string?> RunAsync(string operation, string? input, CancellationToken cancellation)
    {
        var start = new ProcessStartInfo("/usr/bin/secret-tool")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add(operation);
        var browse = purpose == DriveGrantPurpose.FilesReadOnly;
        if (operation == "store")
            start.ArgumentList.Add(browse ? "--label=ATOMIC Files — Google Drive read-only" : "--label=ATOMIC Desktop — Google Drive");
        // Keep the existing grant's lookup key; the Files-only grant uses a separate key.
        foreach (var argument in new[] { "application", "atomic-files", "service", browse ? "google-drive-read-only" : "google-drive" })
            start.ArgumentList.Add(argument);
        Process process;
        try { process = Process.Start(start) ?? throw new GoogleDriveException("The system keyring helper did not start."); }
        catch (Win32Exception) { throw new GoogleDriveException("The system keyring helper (secret-tool) is unavailable."); }
        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync(cancellation);
            var errors = process.StandardError.ReadToEndAsync(cancellation);
            try
            {
                if (input is not null)
                    await process.StandardInput.WriteAsync(input.AsMemory(), cancellation);
                process.StandardInput.Close();
                await process.WaitForExitAsync(cancellation);
                var text = await output;
                var failed = !string.IsNullOrWhiteSpace(await errors);
                if (process.ExitCode == 0)
                    return text.TrimEnd();
                if (!failed && process.ExitCode == 1 && operation is "lookup" or "clear")
                    return null;
            }
            catch (IOException)
            {
                throw new GoogleDriveException("Could not talk to the system keyring. Check that it is unlocked.");
            }
            finally
            {
                if (!process.HasExited)
                {
                    try { process.Kill(); }
                    catch (InvalidOperationException) { }
                }
            }
        }
        throw new GoogleDriveException("Could not use the system keyring. Check that it is unlocked.");
    }
}
