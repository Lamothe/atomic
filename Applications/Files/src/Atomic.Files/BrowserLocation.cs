namespace Atomic.Files;

// Google Drive folder IDs belong to the API, not GIO. Only the built-in root has an address.
internal sealed record DriveFolderLocation(string Id, string Name, DriveFolderLocation? Parent);

internal readonly record struct BrowserLocation(Gio.File File, DriveFolderLocation? DriveFolder = null)
{
    public const string GoogleDriveUri = "atomic-google-drive:///";
    public const string GoogleDriveName = "Google Drive";
    public const string GoogleDriveIcon = "folder-remote-symbolic";

    public static Gio.File GoogleDriveRoot => Gio.FileHelper.NewForUri(GoogleDriveUri);
    public static bool IsGoogleDriveRoot(Gio.File file) => file.GetUri() == GoogleDriveUri;

    public bool IsGoogleDrive => IsGoogleDriveRoot(File);
    public string Label => IsGoogleDrive ? DriveFolder?.Name ?? GoogleDriveName : FileSystem.Label(File);
    public BrowserLocation? Parent => IsGoogleDrive
        ? DriveFolder is not null ? new BrowserLocation(File, DriveFolder.Parent) : null
        : File.GetParent() is { } parent ? new BrowserLocation(parent) : null;

    public bool SameAs(BrowserLocation other) => File.Equal(other.File) && DriveFolder == other.DriveFolder;
}
