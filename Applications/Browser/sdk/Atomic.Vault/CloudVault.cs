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
public sealed record RewrapRequest(string Directory, string CurrentCredential, string NewCredential);
file sealed record VaultFile(int Version, VaultEntry[] Entries);
internal sealed record VaultKeySlot(string Label, string Salt, string Nonce, string Ciphertext, string Tag);
internal sealed record CloudEnvelope(int Version, string Salt, string Nonce, string Ciphertext, string Tag,
    string WrappedCiphertext = "", string WrappedNonce = "", string WrappedTag = "", VaultKeySlot[]? Slots = null);
internal sealed record LoadedEnvelope(CloudEnvelope Envelope, byte[] Salt, byte[] Nonce, byte[] Tag, byte[] Ciphertext,
    byte[] WrappedCiphertext, byte[] WrappedNonce, byte[] WrappedTag);

/// <summary>
/// Encrypted vault file (schema v3): entries are encrypted under a random
/// master key; the master key is wrapped (AES-GCM) by a key derived from
/// the vault credential with PBKDF2-SHA256. The credential is the vault
/// passphrase for Browser sync, or the user's login password after
/// rewrapping for Desktop login unlock — the master key itself never
/// leaves the Desktop broker. Schema v1/v2 files (passphrase-derived
/// encryption directly) remain readable and upgrade to v3 on next save.
/// </summary>
public static class CloudVault
{
    public const string BrowserAppId = "atomic-browser";
    public const string FileName = "atomic-vault.encrypted";

    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int Iterations = 600_000;
    private const int FileLimit = 32 * 1024 * 1024;
    private const int ValueLimit = 65_536;
    private static readonly byte[] FormatV1 = "ATOMIC vault version 1"u8.ToArray();
    private static readonly byte[] FormatV2 = "ATOMIC vault version 2"u8.ToArray();
    private static readonly byte[] FormatV3 = "ATOMIC vault version 3"u8.ToArray();
    private static readonly byte[] FormatV3Wrap = "ATOMIC vault version 3 wrap"u8.ToArray();
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Legacy login-only sync. Preserves any other existing vault entries.</summary>
    public static LoginRecord[] Sync(CloudRequest request) => SyncLogins(request, browserOnly: false);

    /// <summary>Sync Browser’s dedicated vault, rejecting data outside of its login set.</summary>
    public static LoginRecord[] SyncBrowser(CloudRequest request) => SyncLogins(request, browserOnly: true);

    private static bool IsBrowserLogin(VaultEntry entry) => entry.Kind == VaultEntry.LoginKind && entry.IsAccessibleTo(BrowserAppId);

    public static void VerifyBrowserVault(string directory, string credential) => RequireBrowserLogins(ReadEntries(directory, credential));

    private static void RequireBrowserLogins(VaultEntry[] entries)
    {
        if (entries.Any(entry => !IsBrowserLogin(entry)))
            throw new InvalidOperationException("This file contains entries outside the Browser vault.");
    }

    private static LoginRecord[] SyncLogins(CloudRequest request, bool browserOnly)
    {
        if (request.Local is null || request.Local.Any(record => record is null))
            throw new InvalidOperationException("The encrypted vault contains unsupported entries.");
        var entries = SyncEntries(new VaultSyncRequest(request.Directory, request.Passphrase,
            request.Local.Select(ToEntry).ToArray()), browserOnly);
        return entries.Where(IsBrowserLogin).Select(ToLogin).ToArray();
    }

    public static VaultEntry[] SyncEntries(VaultSyncRequest request) => SyncEntries(request, browserOnly: false);

    private static VaultEntry[] SyncEntries(VaultSyncRequest request, bool browserOnly)
    {
        ValidateDirectory(request.Directory);
        ValidatePassphrase(request.Passphrase);
        if (request.Entries is null)
            throw new InvalidOperationException("The encrypted vault contains unsupported entries.");

        var filename = Path.Combine(request.Directory, FileName);
        var local = request.Entries.Select(Normalize).ToArray();
        Validate(local);
        var (remote, masterKey, version, slots) = ReadInternal(filename, request.Passphrase);
        try
        {
            if (browserOnly) RequireBrowserLogins(remote);
            var records = MergeEntries(remote, local);
            if (!records.SequenceEqual(remote) || version is 1 or 2)
            {
                masterKey ??= RandomNumberGenerator.GetBytes(KeySize);
                Save(filename, request.Passphrase, masterKey, records, slots);
            }
            return records;
        }
        finally
        {
            if (masterKey is not null)
                CryptographicOperations.ZeroMemory(masterKey);
        }
    }

    /// <summary>Merge entries and save using an already-unwrapped master
    /// key, preserving every existing key slot verbatim. Used by the
    /// Desktop broker for application writes (for example Browser logins)
    /// without the broker ever holding a credential.</summary>
    public static VaultEntry[] SyncEntriesWithMasterKey(string directory, byte[] masterKey, VaultEntry[] entries)
    {
        ValidateDirectory(directory);
        if (masterKey is null || masterKey.Length != KeySize)
            throw new InvalidOperationException("The vault master key is invalid.");
        if (entries is null)
            throw new InvalidOperationException("The encrypted vault contains unsupported entries.");
        var filename = Path.Combine(directory, FileName);
        var local = entries.Select(Normalize).ToArray();
        Validate(local);
        var loaded = LoadEnvelopeFull(filename, allowMissing: true)
            ?? throw new InvalidOperationException("The cloud vault could not be opened. Check the passphrase and file.");
        if (loaded.Envelope.Version != 3)
            throw new InvalidOperationException("The encrypted cloud vault must be migrated before master-key access.");
        var remote = DecryptEntries(loaded.Envelope, masterKey, FormatV3);
        var records = MergeEntries(remote, local);
        if (!records.SequenceEqual(remote))
            SaveWithMaster(filename, masterKey, records, SlotsOf(loaded.Envelope));
        return records;
    }

    private static VaultEntry[] MergeEntries(VaultEntry[] remote, VaultEntry[] local)
    {
        var merged = new Dictionary<string, VaultEntry>();
        foreach (var entry in remote.Concat(local))
        {
            if (!merged.TryGetValue(entry.Id, out var other) || entry.Updated > other.Updated ||
                (entry.Updated == other.Updated &&
                    (entry.Password is null || other.Password is not null &&
                        string.CompareOrdinal(entry.Password, other.Password) > 0)))
                merged[entry.Id] = entry;
        }
        return merged.Values.OrderBy(entry => entry.Kind, StringComparer.Ordinal)
            .ThenBy(entry => entry.Origin, StringComparer.Ordinal)
            .ThenBy(entry => entry.Username, StringComparer.Ordinal).ToArray();
    }

    private static void SaveWithMaster(string path, byte[] masterKey, VaultEntry[] records, VaultKeySlot[] slots)
    {
        if (slots.Length == 0)
            throw new InvalidOperationException("The encrypted cloud vault has no key slot to preserve.");
        var payloadNonce = RandomNumberGenerator.GetBytes(NonceSize);
        var payloadTag = new byte[TagSize];
        var clear = JsonSerializer.SerializeToUtf8Bytes(new VaultFile(3, records), Json);
        var encrypted = new byte[clear.Length];
        try
        {
            using var cipher = new AesGcm(masterKey, TagSize);
            cipher.Encrypt(payloadNonce, clear, encrypted, payloadTag, FormatV3);
            var primary = slots[0];
            var envelope = new CloudEnvelope(3, primary.Salt, Convert.ToBase64String(payloadNonce),
                Convert.ToBase64String(encrypted), Convert.ToBase64String(payloadTag),
                primary.Ciphertext, primary.Nonce, primary.Tag, slots);
            WriteEnvelope(path, envelope);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    /// <summary>Read and decrypt the vault without merging or saving,
    /// unwrapping the master key with the credential (vault passphrase
    /// or, after rewrapping, the login password). Used by the Desktop
    /// vault broker.</summary>
    public static VaultEntry[] ReadEntries(string directory, string credential)
    {
        ValidateDirectory(directory);
        var (entries, masterKey, _, _) = ReadInternal(Path.Combine(directory, FileName), credential);
        if (masterKey is not null)
            CryptographicOperations.ZeroMemory(masterKey);
        return entries;
    }

    /// <summary>Read entries with an already-unwrapped master key (the
    /// Desktop broker after login unlock). v1/v2 files must first be
    /// migrated by a passphrase sync or <see cref="Rewrap"/>.</summary>
    public static VaultEntry[] ReadEntries(string directory, byte[] masterKey)
    {
        ValidateDirectory(directory);
        if (masterKey is null || masterKey.Length != KeySize)
            throw new InvalidOperationException("The vault master key is invalid.");
        var (envelope, _, _, _, _) = LoadEnvelope(Path.Combine(directory, FileName), allowMissing: true);
        if (envelope is null)
            return [];
        if (envelope.Version != 3)
            throw new InvalidOperationException("The encrypted cloud vault must be migrated before master-key access.");
        try
        {
            return DecryptEntries(envelope, masterKey, FormatV3);
        }
        catch (Exception error) when (error is CryptographicException or FormatException or JsonException or ArgumentNullException)
        {
            throw new InvalidOperationException("The cloud vault could not be opened. Check the passphrase and file.", error);
        }
    }

    /// <summary>Unwrap the master key with a credential (1..256 chars, so a
    /// login password qualifies). Caller owns the returned bytes and must
    /// zero them. Returns null when no vault file exists yet.</summary>
    public static byte[]? UnwrapMasterKey(string directory, string credential)
    {
        ValidateDirectory(directory);
        if (string.IsNullOrEmpty(credential) || credential.Length > 256)
            throw new InvalidOperationException("Use a vault credential of 1 to 256 characters.");
        var (_, masterKey, _, _) = ReadInternal(Path.Combine(directory, FileName), credential);
        return masterKey;
    }

    /// <summary>Rewrap the master key from one credential to another
    /// (for example vault passphrase to login password at migration).
    /// Entries and the master key are unchanged.</summary>
    public static void Rewrap(string directory, string currentCredential, string newCredential)
    {
        ValidateDirectory(directory);
        if (string.IsNullOrEmpty(newCredential) || newCredential.Length > 256)
            throw new InvalidOperationException("Use a vault credential of 1 to 256 characters.");
        var filename = Path.Combine(directory, FileName);
        var (entries, masterKey, _, slots) = ReadInternal(filename, currentCredential);
        try
        {
            masterKey ??= RandomNumberGenerator.GetBytes(KeySize);
            Save(filename, newCredential, masterKey, entries, slots);
        }
        finally
        {
            if (masterKey is not null)
                CryptographicOperations.ZeroMemory(masterKey);
        }
    }

    /// <summary>Add (or replace) a credential slot wrapping the same master
    /// key, e.g. a greeter PIN slot alongside the account-password slot, so
    /// either credential unlocks the vault (LUKS-style multi-slot).</summary>
    public static void AddCredentialSlot(string directory, string currentCredential, string label, string slotCredential)
    {
        ValidateDirectory(directory);
        if (string.IsNullOrWhiteSpace(label) || label.Length > 32 || label.Any(char.IsControl))
            throw new InvalidOperationException("Use a vault slot label of 1 to 32 characters.");
        if (string.IsNullOrEmpty(slotCredential) || slotCredential.Length > 256)
            throw new InvalidOperationException("Use a vault credential of 1 to 256 characters.");
        var filename = Path.Combine(directory, FileName);
        var (_, masterKey, version, slots) = ReadInternal(filename, currentCredential);
        if (masterKey is null || version != 3)
            throw new InvalidOperationException("The cloud vault could not be opened. Check the passphrase and file.");
        try
        {
            var loaded = LoadEnvelopeFull(filename, allowMissing: false)!;
            var slot = WrapMasterKey(label, slotCredential, masterKey);
            var allSlots = slots.Where(existing => existing.Label != label).Append(slot).ToArray();
            var envelope = loaded.Envelope with { Slots = allSlots };
            WriteEnvelope(filename, envelope);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(masterKey);
        }
    }

    private static VaultKeySlot WrapMasterKey(string label, string credential, byte[] masterKey)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var tag = new byte[TagSize];
        var wrapped = new byte[KeySize];
        var wrappingKey = DeriveKey(credential, salt);
        try
        {
            using var cipher = new AesGcm(wrappingKey, TagSize);
            cipher.Encrypt(nonce, masterKey, wrapped, tag, FormatV3Wrap);
            return new VaultKeySlot(label, Convert.ToBase64String(salt), Convert.ToBase64String(nonce),
                Convert.ToBase64String(wrapped), Convert.ToBase64String(tag));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrappingKey);
        }
    }

    private static VaultKeySlot[] SlotsOf(CloudEnvelope envelope)
    {
        var slots = new List<VaultKeySlot>();
        if (!string.IsNullOrEmpty(envelope.WrappedCiphertext))
            slots.Add(new VaultKeySlot("password", envelope.Salt, envelope.WrappedNonce, envelope.WrappedCiphertext, envelope.WrappedTag));
        if (envelope.Slots is not null)
        {
            foreach (var slot in envelope.Slots)
            {
                if (!slots.Any(existing => existing.Salt == slot.Salt && existing.Nonce == slot.Nonce &&
                        existing.Ciphertext == slot.Ciphertext))
                    slots.Add(slot);
            }
        }
        return slots.ToArray();
    }

    private static void WriteEnvelope(string path, CloudEnvelope envelope)
    {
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

    private static void ValidateDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            throw new InvalidOperationException("Choose an existing vault directory.");
    }

    private static void ValidatePassphrase(string passphrase)
    {
        if (passphrase is null || passphrase.Length < 12 || passphrase.Length > 256)
            throw new InvalidOperationException("Use a vault passphrase of 12 to 256 characters.");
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

    private static (CloudEnvelope? Envelope, byte[] Salt, byte[] Nonce, byte[] Tag, byte[] Ciphertext) LoadEnvelope(string path, bool allowMissing)
    {
        var loaded = LoadEnvelopeFull(path, allowMissing);
        return (loaded?.Envelope, loaded?.Salt ?? [], loaded?.Nonce ?? [], loaded?.Tag ?? [], loaded?.Ciphertext ?? []);
    }

    private static LoadedEnvelope? LoadEnvelopeFull(string path, bool allowMissing)
    {
        try
        {
            using var source = File.OpenRead(path);
            if (source.Length > FileLimit)
                throw new InvalidOperationException("The encrypted cloud vault is too large.");
            var envelope = JsonSerializer.Deserialize<CloudEnvelope>(source, Json);
            if (envelope?.Version is not (1 or 2 or 3))
                throw new InvalidOperationException("This encrypted cloud vault version is unsupported.");
            var salt = Convert.FromBase64String(envelope.Salt);
            var nonce = Convert.FromBase64String(envelope.Nonce);
            var tag = Convert.FromBase64String(envelope.Tag);
            var ciphertext = Convert.FromBase64String(envelope.Ciphertext);
            var wrappedCiphertext = Convert.FromBase64String(envelope.WrappedCiphertext);
            var wrappedNonce = Convert.FromBase64String(envelope.WrappedNonce);
            var wrappedTag = Convert.FromBase64String(envelope.WrappedTag);
            if (salt.Length != SaltSize || nonce.Length != NonceSize || tag.Length != TagSize ||
                (envelope.Version == 3 && (wrappedCiphertext.Length != KeySize || wrappedNonce.Length != NonceSize || wrappedTag.Length != TagSize)))
                throw new InvalidOperationException("The encrypted cloud vault header is invalid.");
            return new LoadedEnvelope(envelope, salt, nonce, tag, ciphertext, wrappedCiphertext, wrappedNonce, wrappedTag);
        }
        catch (FileNotFoundException) when (allowMissing)
        {
            return null;
        }
        catch (Exception error) when (error is CryptographicException or FormatException or JsonException or ArgumentNullException)
        {
            throw new InvalidOperationException("The cloud vault could not be opened. Check the passphrase and file.", error);
        }
    }

    private static (VaultEntry[] Entries, byte[]? MasterKey, int Version, VaultKeySlot[] Slots) ReadInternal(string path, string credential)
    {
        var loaded = LoadEnvelopeFull(path, allowMissing: true);
        if (loaded is null)
            return ([], null, 0, []);
        var envelope = loaded.Envelope;
        var slots = envelope.Version == 3 ? SlotsOf(envelope) : [];
        try
        {
            if (envelope.Version == 3)
            {
                foreach (var slot in slots)
                {
                    var wrappingKey = DeriveKey(credential, Convert.FromBase64String(slot.Salt));
                    byte[] candidate;
                    try
                    {
                        candidate = new byte[KeySize];
                        using var wrapCipher = new AesGcm(wrappingKey, TagSize);
                        wrapCipher.Decrypt(Convert.FromBase64String(slot.Nonce), Convert.FromBase64String(slot.Ciphertext),
                            Convert.FromBase64String(slot.Tag), candidate, FormatV3Wrap);
                    }
                    catch (CryptographicException)
                    {
                        continue;
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(wrappingKey);
                    }
                    try
                    {
                        return (DecryptEntries(envelope, candidate, FormatV3), candidate, envelope.Version, slots);
                    }
                    catch (CryptographicException)
                    {
                        CryptographicOperations.ZeroMemory(candidate);
                    }
                }
                throw new CryptographicException("No vault key slot accepted the credential.");
            }

            var masterKey = DeriveKey(credential, loaded.Salt);
            try
            {
                var format = envelope.Version == 1 ? FormatV1 : FormatV2;
                return (DecryptEntries(envelope, masterKey, format), masterKey, envelope.Version, slots);
            }
            catch
            {
                CryptographicOperations.ZeroMemory(masterKey);
                throw;
            }
        }
        catch (Exception error) when (error is CryptographicException or FormatException or JsonException or ArgumentNullException)
        {
            throw new InvalidOperationException("The cloud vault could not be opened. Check the passphrase and file.", error);
        }
    }

    private static VaultEntry[] DecryptEntries(CloudEnvelope envelope, byte[] key, byte[] format)
    {
        var salt = Convert.FromBase64String(envelope.Salt);
        var nonce = Convert.FromBase64String(envelope.Nonce);
        var tag = Convert.FromBase64String(envelope.Tag);
        var encrypted = Convert.FromBase64String(envelope.Ciphertext);
        var clear = new byte[encrypted.Length];
        try
        {
            using var cipher = new AesGcm(key, TagSize);
            cipher.Decrypt(nonce, encrypted, tag, clear, format);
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
                if (file?.Version is not (2 or 3) || file.Entries is null)
                    throw new InvalidOperationException("The encrypted cloud vault is empty.");
                records = file.Entries.Select(Normalize).ToArray();
            }
            Validate(records);
            return records;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    private static void Save(string path, string credential, byte[] masterKey, VaultEntry[] records,
        VaultKeySlot[]? preservedSlots = null)
    {
        if (masterKey.Length != KeySize)
            throw new InvalidOperationException("The vault master key is invalid.");
        var payloadNonce = RandomNumberGenerator.GetBytes(NonceSize);
        var payloadTag = new byte[TagSize];
        var clear = JsonSerializer.SerializeToUtf8Bytes(new VaultFile(3, records), Json);
        var encrypted = new byte[clear.Length];
        var wrapSalt = RandomNumberGenerator.GetBytes(SaltSize);
        var wrapNonce = RandomNumberGenerator.GetBytes(NonceSize);
        var wrapTag = new byte[TagSize];
        var wrappedMaster = new byte[KeySize];
        var wrappingKey = DeriveKey(credential, wrapSalt);
        try
        {
            using (var cipher = new AesGcm(masterKey, TagSize))
                cipher.Encrypt(payloadNonce, clear, encrypted, payloadTag, FormatV3);
            using (var wrapCipher = new AesGcm(wrappingKey, TagSize))
                wrapCipher.Encrypt(wrapNonce, masterKey, wrappedMaster, wrapTag, FormatV3Wrap);
            var primarySlot = new VaultKeySlot("password", Convert.ToBase64String(wrapSalt),
                Convert.ToBase64String(wrapNonce), Convert.ToBase64String(wrappedMaster), Convert.ToBase64String(wrapTag));
            var extraSlots = preservedSlots?.Where(slot => slot.Label != "password").ToArray() ?? [];
            var allSlots = new[] { primarySlot }.Concat(extraSlots).ToArray();
            var envelope = new CloudEnvelope(3, Convert.ToBase64String(wrapSalt), Convert.ToBase64String(payloadNonce),
                Convert.ToBase64String(encrypted), Convert.ToBase64String(payloadTag),
                Convert.ToBase64String(wrappedMaster), Convert.ToBase64String(wrapNonce), Convert.ToBase64String(wrapTag),
                allSlots);
            WriteEnvelope(path, envelope);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            CryptographicOperations.ZeroMemory(wrappingKey);
        }
    }

    private static byte[] DeriveKey(string credential, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(credential, salt, Iterations, HashAlgorithmName.SHA256, KeySize);
}
