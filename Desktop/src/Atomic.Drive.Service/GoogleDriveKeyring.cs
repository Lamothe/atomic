using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Atomic.Drive;

internal interface IGoogleDriveGrantStore
{
    Task<GoogleDriveGrant?> LoadAsync(CancellationToken cancellation);
    Task SaveAsync(GoogleDriveGrant grant, CancellationToken cancellation);
    Task ClearAsync(CancellationToken cancellation);
    Task<GoogleDriveClient?> LoadLegacyClientAsync(CancellationToken cancellation) => Task.FromResult<GoogleDriveClient?>(null);
}

internal sealed class GoogleDriveKeyring : IGoogleDriveGrantStore
{
    // Do not read a narrower refresh token as a full grant, or give a full token
    // to an earlier release. The old slots are consulted only for the client setup.
    private static readonly SecretTool full = new("atomic-files", "google-drive-full", "ATOMIC Desktop — Google Drive read and write");
    private static readonly SecretTool oldLimited = new("atomic-files", "google-drive", "ATOMIC Desktop — Google Drive");
    private static readonly SecretTool oldReadOnly = new("atomic-files", "google-drive-read-only", "ATOMIC Files — Google Drive read-only");

    public Task<GoogleDriveGrant?> LoadAsync(CancellationToken cancellation) => LoadAsync(full, cancellation);

    public async Task<GoogleDriveClient?> LoadLegacyClientAsync(CancellationToken cancellation) =>
        (await LoadAsync(oldLimited, cancellation) ?? await LoadAsync(oldReadOnly, cancellation))?.Client;

    public Task SaveAsync(GoogleDriveGrant grant, CancellationToken cancellation) =>
        full.RunAsync("store", JsonSerializer.Serialize(grant), cancellation);

    public async Task ClearAsync(CancellationToken cancellation)
    {
        await oldLimited.RunAsync("clear", null, cancellation);
        await oldReadOnly.RunAsync("clear", null, cancellation);
        await full.RunAsync("clear", null, cancellation);
    }

    private static async Task<GoogleDriveGrant?> LoadAsync(SecretTool item, CancellationToken cancellation) =>
        await item.RunAsync("lookup", null, cancellation) is { } result ? JsonSerializer.Deserialize<GoogleDriveGrant>(result) : null;
}

internal sealed class SecretTool(string application, string service, string label)
{
    public async Task<string?> RunAsync(string operation, string? input, CancellationToken cancellation)
    {
        var start = new ProcessStartInfo("/usr/bin/secret-tool")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add(operation);
        if (operation == "store")
            start.ArgumentList.Add($"--label={label}");
        foreach (var argument in new[] { "application", application, "service", service })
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
