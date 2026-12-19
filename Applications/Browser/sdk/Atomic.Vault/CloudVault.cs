using System.Security.Cryptography;
using System.Text.Json;

namespace Atomic.Vault;

public sealed record LoginRecord(string Origin, string Username, string? Password, long Updated);
public sealed record CloudRequest(string Directory, string Passphrase, LoginRecord[] Local);
file sealed record CloudEnvelope(int Version, string Salt, string Nonce, string Ciphertext, string Tag);

public static class CloudVault
{
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int Iterations = 600_000;
    private const int FileLimit = 32 * 1024 * 1024;
    private static readonly byte[] Format = "ATOMIC vault version 1"u8.ToArray();
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static LoginRecord[] Sync(CloudRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Directory) || !Directory.Exists(request.Directory))
            throw new InvalidOperationException("Choose an existing cloud-synced folder.");
        if (request.Passphrase is null || request.Passphrase.Length < 12 || request.Passphrase.Length > 256)
            throw new InvalidOperationException("Use a vault passphrase of 12 to 256 characters.");

        var filename = Path.Combine(request.Directory, "atomic-vault.encrypted");
        var local = request.Local;
        Validate(local);
        var remote = Read(filename, request.Passphrase);
        var merged = new Dictionary<(string Origin, string Username), LoginRecord>();
        foreach (var entry in remote.Concat(local))
        {
            var key = (entry.Origin, entry.Username);
            if (!merged.TryGetValue(key, out var other) || entry.Updated > other.Updated ||
                (entry.Updated == other.Updated &&
                    (entry.Password is null || other.Password is not null &&
                        string.CompareOrdinal(entry.Password, other.Password) > 0)))
                merged[key] = entry;
        }

        var records = merged.Values.OrderBy(entry => entry.Origin, StringComparer.Ordinal)
            .ThenBy(entry => entry.Username, StringComparer.Ordinal).ToArray();
        if (!records.SequenceEqual(remote))
            Save(filename, request.Passphrase, records);
        return records;
    }

    private static void Validate(LoginRecord[] records)
    {
        if (records is null || records.Length > 15_000 || records.Any(record => record is null ||
            record.Username is null || record.Updated < 0 || record.Updated >= 253402300799999 ||
            record.Origin is null || !Uri.TryCreate(record.Origin, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.UserInfo.Length != 0 || uri.GetLeftPart(UriPartial.Authority) != record.Origin))
            throw new InvalidOperationException("The encrypted vault contains unsupported login entries.");
    }

    private static LoginRecord[] Read(string path, string passphrase)
    {
        try
        {
            using var source = File.OpenRead(path);
            if (source.Length > FileLimit)
                throw new InvalidOperationException("The encrypted cloud vault is too large.");
            var envelope = JsonSerializer.Deserialize<CloudEnvelope>(source, Json);
            if (envelope?.Version != 1)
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
                cipher.Decrypt(nonce, encrypted, tag, clear, Format);
                var records = JsonSerializer.Deserialize<LoginRecord[]>(clear, Json)
                    ?? throw new InvalidOperationException("The encrypted cloud vault is empty.");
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

    private static void Save(string path, string passphrase, LoginRecord[] records)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var tag = new byte[TagSize];
        var clear = JsonSerializer.SerializeToUtf8Bytes(records, Json);
        var encrypted = new byte[clear.Length];
        var key = DeriveKey(passphrase, salt);
        try
        {
            using var cipher = new AesGcm(key, TagSize);
            cipher.Encrypt(nonce, clear, encrypted, tag, Format);
            var envelope = new CloudEnvelope(1, Convert.ToBase64String(salt), Convert.ToBase64String(nonce),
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
