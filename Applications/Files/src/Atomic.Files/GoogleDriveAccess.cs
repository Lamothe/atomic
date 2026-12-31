using Atomic.Drive;

namespace Atomic.Files;

// Files chooses its browsing view independently of the limited grant used by Browser.
internal readonly record struct GoogleDriveAccess(bool ReadOnly, bool? LimitedConnected)
{
    public bool Connected => ReadOnly || LimitedConnected == true;
    public bool CanWriteFiles => !ReadOnly && LimitedConnected == true;
    public bool CanConfigurePasswords => LimitedConnected == true;

    public static async Task<GoogleDriveAccess> ReadAsync(Func<CancellationToken, Task<bool>> readBrowse,
        Func<CancellationToken, Task<bool>> readLimited, CancellationToken cancellation)
    {
        var readOnly = await readBrowse(cancellation);
        if (!readOnly)
            return new(false, await readLimited(cancellation));

        // A failure or an in-flight operation on the separate limited connection must not
        // stop a working read-only session from listing its files.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try { return new(true, await readLimited(deadline.Token)); }
        catch (GoogleDriveException) { return new(true, null); }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return new(true, null); }
    }
}
