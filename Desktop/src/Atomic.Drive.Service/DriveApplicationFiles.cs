namespace Atomic.Drive;

// The shared Google grant can see all of My Drive. Browser must not pick up
// arbitrary files with the same names as its private app-created state.
internal static class DriveApplicationFiles
{
    internal static async Task<GoogleDriveEntry> FindFolderAsync(GoogleDriveApi google, string name, string? expected,
        CancellationToken cancellation)
    {
        var entries = await google.ListAsync("root", cancellation, name);
        if (entries.Length == 0 && expected is null)
        {
            await google.CreateFolderAsync("root", name, cancellation);
            entries = await google.ListAsync("root", cancellation, name);
        }
        var authorised = entries.Where(entry => entry.IsAppAuthorised).ToArray();
        if (authorised.Length > 1)
            throw new GoogleDriveException($"More than one authorised {name} folder is visible. Keep only the intended folder in My Drive.");
        if (authorised is [{ IsFolder: true } folder] && (expected is null || folder.Id == expected))
            return folder;
        throw new GoogleDriveException($"The original {name} folder is unavailable. Check the account and OAuth client connected in ATOMIC Files.");
    }

    internal static GoogleDriveEntry? FindFile(GoogleDriveEntry[] entries, string name)
    {
        if (entries.Length == 0) return null;
        if (entries.Where(entry => entry.IsAppAuthorised).Take(2).ToArray() is [{ IsBinary: true } file]) return file;
        throw new GoogleDriveException($"Google Drive contains a duplicate, unsupported or unauthorised {name} file.");
    }
}
