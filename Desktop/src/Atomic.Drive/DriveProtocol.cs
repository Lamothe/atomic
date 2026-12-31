using System.Text.Json.Serialization;
using Atomic.Vault;

namespace Atomic.Drive;

public sealed class GoogleDriveException(string message) : Exception(message);

public sealed record GoogleDriveEntry(string Id, string Name, string MimeType, string? Version = null,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long? Size = null,
    DateTimeOffset? ModifiedTime = null,
    [property: JsonPropertyName("isAppAuthorized")] bool IsAppAuthorised = false)
{
    public const string FolderType = "application/vnd.google-apps.folder";
    public bool IsFolder => MimeType == FolderType;
    public bool IsBinary => !MimeType.StartsWith("application/vnd.google-apps.", StringComparison.Ordinal);
}

public sealed record DriveStatus(bool Connected, bool CanReuseClient = false);
public sealed record DriveFolder(string Parent, string Name);
public sealed record DriveSignIn(string? Url = null, string? Error = null, bool Connected = false);
public sealed record DriveFailure(string Error);
public sealed record DriveBookmarkReplica(string Id, string Name, string? Version);
public sealed record DriveBookmarkSet(string Folder, DriveBookmarkReplica[] Replicas);

public sealed record DrivePasswordPolicy(bool Enabled);
public sealed record DrivePasswordSetup(string Passphrase);
public sealed record DrivePasswordExchange(LoginRecord[]? Logins);

public sealed record DriveBrowserFile(string Folder, string? Revision, byte[]? Contents);

public enum BrowserFileKind { Rules, Vault }

public static class DriveProtocol
{
    public const int MaxClientBytes = 32 * 1024;
    public const int MaxBookmarkBytes = 32 * 1024 * 1024;

    public const int MaxSiteRuleBytes = 2 * 1024 * 1024;
    public const int MaxVaultBytes = 32 * 1024 * 1024;
    public const string BrowserFolderHeader = "X-Atomic-Folder";
    public const string BrowserRevisionHeader = "X-Atomic-Revision";

    public static string? SocketPath() => Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtime &&
        Path.IsPathFullyQualified(runtime) ? Path.Combine(runtime, "atomic-drive.sock") : null;
}
