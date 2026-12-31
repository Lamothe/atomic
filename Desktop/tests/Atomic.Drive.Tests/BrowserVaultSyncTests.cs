using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
using Atomic.Vault;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Atomic.Drive.Tests;

public sealed class BrowserVaultSyncTests
{
    [Fact]
    public async Task BrowserMigratesTheKeyLocallyAndDesktopTransportsOnlyEncryptedVaultBytes()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var directory = Directory.CreateTempSubdirectory("atomic-vault-sync-");
        var socket = Path.Combine(directory.FullName, "drive.sock");
        const string phrase = "fixture-browser-vault-passphrase";
        const string newFolder = "other-account-folder";
        var folder = "existing-browser-folder";
        var entry = new LoginRecord("https://example.org", "fixture-account", "fixture-site-password", 10);
        var writes = 0;
        var operations = 0;
        byte[]? encrypted = null;
        var current = new MemoryItem();
        var legacy = new MemoryItem { Value = JsonSerializer.Serialize(new { Folder = folder, Passphrase = phrase }) };
        using var http = new HttpClient(new GoogleDriveTests.Stub(async (request, cancellation) =>
        {
            operations++;
            var uri = request.RequestUri!;
            Assert.Equal("test-grant", request.Headers.Authorization?.Parameter);
            Assert.DoesNotContain(phrase, uri.AbsoluteUri, StringComparison.Ordinal);
            if (request.Method == HttpMethod.Put)
            {
                Assert.StartsWith("/upload/drive/v3/files", uri.AbsolutePath, StringComparison.Ordinal);
                encrypted = await request.Content!.ReadAsByteArrayAsync(cancellation);
                var envelope = Encoding.UTF8.GetString(encrypted);
                foreach (var secret in new[] { entry.Origin, entry.Username, entry.Password!, phrase })
                    Assert.DoesNotContain(secret, envelope, StringComparison.Ordinal);
                Assert.NotNull(JsonSerializer.Deserialize<JsonElement>(envelope).GetProperty("ciphertext").GetString());
                writes++;
                return Json(VaultFile());
            }
            if (uri.AbsolutePath.StartsWith("/upload/", StringComparison.Ordinal))
            {
                Assert.Equal(encrypted is null ? HttpMethod.Post : HttpMethod.Patch, request.Method);
                var metadata = await request.Content!.ReadAsStringAsync(cancellation);
                Assert.DoesNotContain(entry.Password!, metadata, StringComparison.Ordinal);
                Assert.DoesNotContain(phrase, metadata, StringComparison.Ordinal);
                var upload = Json(new { });
                upload.Headers.Location = new Uri("https://www.googleapis.com/upload/drive/v3/files?upload_id=vault");
                return upload;
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            if (uri.AbsolutePath == "/drive/v3/files/vault-file" && uri.Query == "?alt=media")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(encrypted!) };
            var query = HttpUtility.ParseQueryString(uri.Query)["q"];
            GoogleDriveEntry[] files = query switch
            {
                $"'root' in parents and trashed = false and name = '{BrowserDrive.FolderName}'" =>
                    [new(folder, BrowserDrive.FolderName, GoogleDriveEntry.FolderType, IsAppAuthorised: true)],
                _ when query == $"'{folder}' in parents and trashed = false and name = '{CloudVault.FileName}'" =>
                    encrypted is null ? [] : [VaultFile()],
                _ => throw new InvalidOperationException("Unexpected vault query."),
            };
            return Json(new { files });
        }));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.ListenUnixSocket(socket, listener => listener.Use(next => connection =>
        {
            connection.Features.Set(new DrivePeer.Access(BrowserOnly: true));
            return next(connection);
        })));
        try
        {
            await using var app = builder.Build();
            app.Use(DrivePeer.RestrictAsync);
            var google = new GoogleDriveApi(http, _ => Task.FromResult("test-grant"));
            DriveEndpoints.Map(app, new GoogleDriveSession(http, new GoogleDriveTests.MemoryGrantStore()), google);
            new BrowserDrive(google).Map(app);
            await app.StartAsync(token);
            using var client = new DesktopDriveClient(socket);
            var unconfigured = new BrowserVaultSync(client, new BrowserVaultKeys(new MemoryItem().RunAsync, new MemoryItem().RunAsync));
            Assert.Null((await unconfigured.ExchangeAsync([entry], token)).Logins);
            Assert.Equal(0, operations);

            var vault = new BrowserVaultSync(client, new BrowserVaultKeys(current.RunAsync, legacy.RunAsync));
            Assert.True((await vault.StateAsync(token)).Configured);
            Assert.Null(legacy.Value);
            Assert.Contains(phrase, current.Value!, StringComparison.Ordinal);
            Assert.Equal(0, operations);
            Assert.Equal(entry, Assert.Single((await vault.ExchangeAsync([entry], token)).Logins!));
            Assert.Equal(1, writes);

            // A second browser receives the encrypted file, checks the provided key locally
            // and cannot replace the existing vault or save a key until it unlocks it.
            var secondItem = new MemoryItem();
            var second = new BrowserVaultSync(client, new BrowserVaultKeys(secondItem.RunAsync, new MemoryItem().RunAsync));
            await Assert.ThrowsAsync<InvalidOperationException>(() => second.SetPassphraseAsync("wrong-fixture-passphrase", token));
            Assert.Null(secondItem.Value);
            Assert.True((await second.SetPassphraseAsync(phrase, token)).Configured);
            Assert.Equal(entry, Assert.Single((await second.ExchangeAsync([], token)).Logins!));
            Assert.Equal(1, writes);
            var deletion = entry with { Password = null, Updated = 30 };
            await vault.ExchangeAsync([deletion], token);
            Assert.Equal(deletion, Assert.Single((await second.ExchangeAsync([entry], token)).Logins!));
            Assert.Equal(2, writes);
            folder = newFolder;
            await Assert.ThrowsAsync<GoogleDriveException>(() => vault.ExchangeAsync([entry], token));
            Assert.Equal(2, writes);
            await app.StopAsync(token);
        }
        finally { directory.Delete(recursive: true); }

        GoogleDriveEntry VaultFile() => new("vault-file", CloudVault.FileName, "application/octet-stream", writes.ToString(), IsAppAuthorised: true);
    }

    [Fact]
    public async Task FailedKeyringMigrationKeepsTheOriginalCredential()
    {
        var current = new MemoryItem { IgnoreWrites = true };
        var legacy = new MemoryItem { Value = JsonSerializer.Serialize(new { Folder = "original", Passphrase = "fixture-migration-passphrase" }) };
        var keys = new BrowserVaultKeys(current.RunAsync, legacy.RunAsync);
        await Assert.ThrowsAsync<InvalidOperationException>(() => keys.LoadAsync(CancellationToken.None));
        Assert.NotNull(legacy.Value);
        Assert.Null(current.Value);
    }

    [Fact]
    public void DedicatedVaultRejectsNonBrowserSecretsWithoutOverwritingTheFile()
    {
        var directory = Directory.CreateTempSubdirectory("atomic-browser-only-");
        try
        {
            const string phrase = "fixture-shared-vault-passphrase";
            var item = new VaultEntry("", VaultEntry.SecretKind, "", "fixture-terminal-only", "fixture-secret", 10, ["atomic-terminal"]);
            _ = CloudVault.SyncEntries(new VaultSyncRequest(directory.FullName, phrase, [item]));
            var filename = Path.Combine(directory.FullName, CloudVault.FileName);
            var original = File.ReadAllBytes(filename);
            Assert.Throws<InvalidOperationException>(() => CloudVault.VerifyBrowserVault(directory.FullName, phrase));
            Assert.Throws<InvalidOperationException>(() => CloudVault.SyncBrowser(new CloudRequest(directory.FullName, phrase, [])));
            Assert.Equal(original, File.ReadAllBytes(filename));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private sealed class MemoryItem
    {
        public string? Value { get; set; }
        public bool IgnoreWrites { get; init; }

        public Task<string?> RunAsync(string action, string? value, CancellationToken cancellation)
        {
            if (action == "store" && !IgnoreWrites) Value = value;
            if (action == "clear") Value = null;
            return Task.FromResult(action == "lookup" ? Value : null);
        }
    }
}
