namespace Atomic.Drive;

public sealed class GoogleDriveException(string message) : Exception(message);

public sealed record GoogleDriveEntry(string Id, string Name, string MimeType)
{
    public const string FolderType = "application/vnd.google-apps.folder";
    public bool IsFolder => MimeType == FolderType;
    public bool IsBinary => !MimeType.StartsWith("application/vnd.google-apps.", StringComparison.Ordinal);
}

public sealed record DriveStatus(bool Connected);
public sealed record DriveFolder(string Parent, string Name);
public sealed record DriveSignIn(string? Url = null, string? Error = null, bool Connected = false);
public sealed record DriveFailure(string Error);

public static class DriveProtocol
{
    public const int MaxClientBytes = 32 * 1024;

    public static string? SocketPath() => Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtime &&
        Path.IsPathFullyQualified(runtime) ? Path.Combine(runtime, "atomic-drive.sock") : null;
}
