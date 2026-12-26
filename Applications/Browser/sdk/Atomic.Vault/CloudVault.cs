using System.Security.Cryptography;
using System.Text.Json;

namespace Atomic.Vault;

public sealed record LoginRecord(string Origin, string Username, string? Password, long Updated);

/// <summary>
/// One vault entry. <see cref="Kind"/> is "login" (Browser credentials,
/// <see cref="Origin"/> is the site origin) or "secret" (a general
/// encrypted value, <see cref="Username"/> is its label and
/// <see cref="Origin"/> is empty). <see cref="Password"/> holds the
/// login password or the secret value, and is null for a deletion.
/// <see cref="AllowedApps"/> lists the ATOMIC application IDs allowed
/// to read the entry; access control itself is enforced by ATOMIC
/// Desktop as gatekeeper (see packaging/vault-design.md).
/// </summary>
public sealed record VaultEntry(string Id, string Kind, string Origin, string Username, string? Password, long Updated, string[] AllowedApps)
{
    public const string LoginKind = "login";
    public const string SecretKind = "secret";

    public bool IsAccessibleTo(string appId) =>
        AllowedApps is not null && AllowedApps.Contains(appId, StringComparer.Ordinal);

    public bool Equals(VaultEntry? other) =>
        other is not null && Id == other.Id && Kind == other.Kind && Origin == other.Origin &&
        Username == other.Username && Password == other.Password && Updated == other.Updated &&
        (AllowedApps ?? []).SequenceEqual(other.AllowedApps ?? []);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Id); hash.Add(Kind); hash.Add(Origin); hash.Add(Username); hash.Add(Password); hash.Add(Updated);
        if (AllowedApps is not null)
            foreach (var app in AllowedApps) hash.Add(app);
        return hash.ToHashCode();
    }
}

public sealed record CloudRequest(string Directory, string Passphrase, LoginRecord[] Local);
public sealed record VaultSyncRequest(string Directory, string Passphrase, VaultEntry[] Entries);
file sealed record VaultFile(int Version, VaultEntry[] Entries);
file sealed record CloudEnvelope(int Version, string Salt, string Nonce, string Ciphertext, string Tag);

public static class CloudVault
{
    public const string BrowserAppId = "atomic-browser";

    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int Iterations = 600_000;
    private const int FileLimit = 32 * 1024 * 1024;
    private const int ValueLimit = 65_536;
    private static readonly byte[] FormatV1 = "ATOMIC vault version 1"u8.ToArray();
    private static readonly byte[] FormatV2 = "ATOMIC vault version 2"u8.ToArray();
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Legacy login-only sync used by ATOMIC Browser. Secrets
    /// already in the vault (schema v2) are preserved untouched.</summary>
    public static LoginRecord[] Sync(CloudRequest request)
    {
        var entries = SyncEntries(new VaultSyncRequest(request.Directory, request.Passphrase,
            request.Local.Select(ToEntry).ToArray()));
        return entries.Where(entry => entry.Kind == VaultEntry.LoginKind).Select(ToLogin).ToArray();
    }

    public static VaultEntry[] SyncEntries(VaultSyncRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Directory) || !Directory.Exists(request.Directory))
            throw new InvalidOperationException("Choose an existing cloud-synced folder.");
        if (request.Passphrase is null || request.Passphrase.Length < 12 || request.Passphrase.Length > 256)
            throw new InvalidOperationException("Use a vault passphrase of 12 to 256 characters.");
        if (request.Entries is null)
            throw new InvalidOperationException("The encrypted vault contains unsupported entries.");

        var filename = Path.Combine(request.Directory, "atomic-vault.encrypted");
        var local = request.Entries.Select(Normalize).ToArray();
        Validate(local);
        var remote = Read(filename, request.Passphrase);
        var merged = new Dictionary<string, VaultEntry>();
        foreach (var entry in remote.Concat(local))
        {
            if (!merged.TryGetValue(entry.Id, out var other) || entry.Updated > other.Updated ||
                (entry.Updated == other.Updated &&
                    (entry.Password is null || other.Password is not null &&
                        string.CompareOrdinal(entry.Password, other.Password) > 0)))
                merged[entry.Id] = entry;
        }

        var records = merged.Values.OrderBy(entry => entry.Kind, StringComparer.Ordinal)
            .ThenBy(entry => entry.Origin, StringComparer.Ordinal)
            .ThenBy(entry => entry.Username, StringComparer.Ordinal).ToArray();
        if (!records.SequenceEqual(remote))
            Save(filename, request.Passphrase, records);
        return records;
    }

    /// <summary>Read and decrypt the vault without merging or saving.
    /// Used by the Desktop vault broker to serve entries to applications.</summary>
    public static VaultEntry[] ReadEntries(string directory, string passphrase)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            throw new InvalidOperationException("Choose an existing cloud-synced folder.");
        if (passphrase is null || passphrase.Length < 12 || passphrase.Length > 256)
            throw new InvalidOperationException("Use a vault passphrase of 12 to 256 characters.");
        return Read(Path.Combine(directory, "atomic-vault.encrypted"), passphrase);
    }

    private static VaultEntry Normalize(VaultEntry entry)
    {
        var kind = string.IsNullOrWhiteSpace(entry.Kind) ? VaultEntry.LoginKind : entry.Kind;
        var origin = kind == VaultEntry.LoginKind ? entry.Origin : "";
        var allowed = entry.AllowedApps is { Length: > 0 } apps
            ? apps.Select(app => app == "atomic.browser" ? BrowserAppId : app).ToArray()
            : kind == VaultEntry.LoginKind ? [BrowserAppId] : [];
        var username = entry.Username;
        return entry with
        {
            Id = $"{kind}\u001f{origin}\u001f{username}",
            Kind = kind,
            Origin = origin,
            AllowedApps = allowed,
        };
    }

    private static VaultEntry ToEntry(LoginRecord record) => Normalize(new VaultEntry(
        "", VaultEntry.LoginKind, record.Origin, record.Username, record.Password, record.Updated, [BrowserAppId]));

    private static LoginRecord ToLogin(VaultEntry entry) =>
        new(entry.Origin, entry.Username, entry.Password, entry.Updated);

    private static void Validate(VaultEntry[] records)
    {
        if (records.Length > 15_000 || records.Any(record => record is null ||
            record.Username is null || record.Updated < 0 || record.Updated >= 253402300799999 ||
            record.Password is { Length: > ValueLimit } || !IsValid(record)))
            throw new InvalidOperationException("The encrypted vault contains unsupported entries.");
    }

    private static bool IsValid(VaultEntry record)
    {
        if (record.AllowedApps is null || record.AllowedApps.Any(app => !IsAppId(app)))
            return false;
        if (record.Kind == VaultEntry.LoginKind)
        {
            return Uri.TryCreate(record.Origin, UriKind.Absolute, out var uri) &&
                uri.Scheme == "https" && uri.UserInfo.Length == 0 &&
                uri.GetLeftPart(UriPartial.Authority) == record.Origin;
        }
        return record.Kind == VaultEntry.SecretKind && record.Origin.Length == 0 &&
            record.Username.Length is > 0 and <= 128 && !record.Username.Any(char.IsControl) &&
            record.AllowedApps.Length > 0;
    }

    private static bool IsAppId(string? appId) =>
        appId is not null &&
        (appId.StartsWith("atomic.", StringComparison.Ordinal) || appId.StartsWith("atomic-", StringComparison.Ordinal)) &&
        appId.Length > "atomic.".Length && !appId.EndsWith('.') && !appId.EndsWith('-') &&
        appId.All(ch => ch is >= 'a' and <= 'z' || char.IsDigit(ch) || ch is '.' or '-');

    private static VaultEntry[] Read(string path, string passphrase)
    {
        try
        {
            using var source = File.OpenRead(path);
            if (source.Length > FileLimit)
                throw new InvalidOperationException("The encrypted cloud vault is too large.");
            var envelope = JsonSerializer.Deserialize<CloudEnvelope>(source, Json);
            if (envelope?.Version is not (1 or 2))
                throw new InvalidOperationException("This encrypted cloud vault version is unsupported.");
            var salt = Convert.FromBase64String(envelope.Salt);
            var nonce = Convert.FromBase64String(envelope.Nonce);
            var tag = Convert.FromBase64String(envelope.Tag);
            var encrypted = Convert.FromBase64String(envelope.Ciphertext);
            if (salt.Length != SaltSize || nonce.Length != NonceSize || tag.Length != TagSize)
                throw new InvalidOperationException("The encrypted cloud vault header is invalid.");

            var clear = new byte[encrypted.Length];
            var key = DeriveKey(passphrase, salt);
            try
            {
                using var cipher = new AesGcm(key, TagSize);
                cipher.Decrypt(nonce, encrypted, tag, clear, envelope.Version == 1 ? FormatV1 : FormatV2);
                VaultEntry[] records;
                if (envelope.Version == 1)
                {
                    var logins = JsonSerializer.Deserialize<LoginRecord[]>(clear, Json)
                        ?? throw new InvalidOperationException("The encrypted cloud vault is empty.");
                    records = logins.Select(ToEntry).ToArray();
                }
                else
                {
                    var file = JsonSerializer.Deserialize<VaultFile>(clear, Json);
                    if (file?.Version != 2 || file.Entries is null)
                        throw new InvalidOperationException("The encrypted cloud vault is empty.");
                    records = file.Entries.Select(Normalize).ToArray();
                }
                Validate(records);
                return records;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(clear);
            }
        }
        catch (FileNotFoundException)
        {
            return [];
        }
        catch (Exception error) when (error is CryptographicException or FormatException or JsonException or ArgumentNullException)
        {
            throw new InvalidOperationException("The cloud vault could not be opened. Check the passphrase and file.", error);
        }
    }

    private static void Save(string path, string passphrase, VaultEntry[] records)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var tag = new byte[TagSize];
        var clear = JsonSerializer.SerializeToUtf8Bytes(new VaultFile(2, records), Json);
        var encrypted = new byte[clear.Length];
        var key = DeriveKey(passphrase, salt);
        try
        {
            using var cipher = new AesGcm(key, TagSize);
            cipher.Encrypt(nonce, clear, encrypted, tag, FormatV2);
            var envelope = new CloudEnvelope(2, Convert.ToBase64String(salt), Convert.ToBase64String(nonce),
                Convert.ToBase64String(encrypted), Convert.ToBase64String(tag));
            var data = JsonSerializer.SerializeToUtf8Bytes(envelope, Json);
            if (data.Length > FileLimit)
                throw new InvalidOperationException("The encrypted cloud vault exceeds the supported size.");
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, data);
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    private static byte[] DeriveKey(string passphrase, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, Iterations, HashAlgorithmName.SHA256, 32);
}
