namespace Atomic.Vault;

public static class CloudVaultStorage
{
    public static string GoogleDriveRoot(string home) => Path.Combine(home, "Google Drive");

    /// <summary>Prefer ATOMIC inside the conventional Drive folder, but keep using an
    /// existing root-level vault until all of its clients are ready for the move.</summary>
    public static string ResolveDirectory(string home, string directory, bool create = false)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return directory;

        var drive = GoogleDriveRoot(home);
        var atomic = Path.Combine(drive, "ATOMIC");
        var selected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(selected, drive, comparison) && !string.Equals(selected, atomic, comparison))
            return directory;

        if (VaultExists(drive))
        {
            if (VaultExists(atomic))
                throw new InvalidOperationException("Two Google Drive vaults exist. Move one out of the sync locations before continuing.");
            return drive;
        }
        if (create && Directory.Exists(drive))
            Directory.CreateDirectory(atomic);
        return atomic;
    }

    private static bool VaultExists(string directory)
    {
        try
        {
            var attributes = File.GetAttributes(Path.Combine(directory, CloudVault.FileName));
            if ((attributes & FileAttributes.Directory) != 0)
                throw new InvalidOperationException("The Google Drive vault path is a folder, not a file.");
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }
}
