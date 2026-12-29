using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Atomic.Drive;

internal sealed record GoogleDriveClient(string ClientId, string ClientSecret)
{
    public static async Task<GoogleDriveClient> ImportAsync(Stream stream, CancellationToken cancellation)
    {
        const int limit = DriveProtocol.MaxClientBytes;
        var bytes = new byte[limit + 1];
        var size = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, cancellation);
        if (size > limit)
            throw new GoogleDriveException("Choose the Desktop OAuth client JSON downloaded from Google Cloud.");
        using var document = JsonDocument.Parse(bytes.AsMemory(0, size));
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("installed", out var installed) || installed.ValueKind != JsonValueKind.Object ||
            !installed.TryGetProperty("client_id", out var id) || id.ValueKind != JsonValueKind.String ||
            !installed.TryGetProperty("client_secret", out var secret) || secret.ValueKind != JsonValueKind.String ||
            id.GetString() is not { Length: > 26 and <= 256 } clientId ||
            !clientId.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal) ||
            secret.GetString() is not { Length: > 0 and <= 256 } clientSecret)
            throw new GoogleDriveException("Choose the Desktop OAuth client JSON downloaded from Google Cloud.");
        // Ignore any URLs in the file. Credentials only go to Google's fixed endpoints.
        return new GoogleDriveClient(clientId, clientSecret);
    }
}

internal sealed record GoogleDriveGrant(GoogleDriveClient Client, string RefreshToken);

internal enum DriveGrantPurpose { PerFile, FilesReadOnly }

internal sealed class GoogleDriveSession(HttpClient http, IGoogleDriveGrantStore store,
    DriveGrantPurpose purpose = DriveGrantPurpose.PerFile)
{
    internal const string Scope = "https://www.googleapis.com/auth/drive.file";
    internal const string BrowseScope = "https://www.googleapis.com/auth/drive.readonly";
    private string RequestedScope => purpose == DriveGrantPurpose.FilesReadOnly ? BrowseScope : Scope;
    private const string TokenUrl = "https://oauth2.googleapis.com/token";
    private const string CallbackResponse = "You can close this tab and return to ATOMIC Desktop.";

    private Token? token;
    private DateTimeOffset refreshAfter;
    private GoogleDriveGrant? grant;

    public bool Connected => grant is not null;
    internal GoogleDriveClient? OAuthClient => grant?.Client;

    public async Task RestoreAsync(CancellationToken cancellation) => grant = await store.LoadAsync(cancellation);

    public async Task ConnectAsync(GoogleDriveClient client, Func<Uri, Task> launchBrowser, CancellationToken cancellation)
    {
        using var listener = OpenCallback(out var redirect);
        var state = RandomText();
        var verifier = RandomText();
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var parameters = new Dictionary<string, string>
        {
            ["client_id"] = client.ClientId, ["redirect_uri"] = redirect, ["response_type"] = "code", ["scope"] = RequestedScope,
            ["state"] = state, ["code_challenge"] = challenge, ["code_challenge_method"] = "S256",
            ["access_type"] = "offline", ["prompt"] = "consent select_account", ["include_granted_scopes"] = "false",
        };
        var query = string.Join('&', parameters.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"));
        var signIn = new Uri($"https://accounts.google.com/o/oauth2/v2/auth?{query}");
        await launchBrowser(signIn).WaitAsync(cancellation);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        var code = await WaitForCodeAsync(listener, state, deadline.Token);
        listener.Stop();
        var result = await ExchangeAsync(client, new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = redirect, ["code_verifier"] = verifier,
        }, cancellation);
        if (string.IsNullOrEmpty(result.RefreshToken))
            throw new GoogleDriveException("Google did not grant offline access. Try connecting again.");
        var next = new GoogleDriveGrant(client, result.RefreshToken);
        await store.SaveAsync(next, cancellation);
        grant = next;
        Cache(result);
    }

    public async Task<string> GetAccessTokenAsync(CancellationToken cancellation)
    {
        var current = grant ?? throw new GoogleDriveException("Connect your Google account first.");
        if (token is not null && DateTimeOffset.UtcNow < refreshAfter)
            return token.AccessToken;
        var result = await ExchangeAsync(current.Client, new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token", ["refresh_token"] = current.RefreshToken,
        }, cancellation);
        if (!string.IsNullOrEmpty(result.RefreshToken) && result.RefreshToken != current.RefreshToken)
        {
            var next = current with { RefreshToken = result.RefreshToken };
            await store.SaveAsync(next, cancellation);
            grant = next;
        }
        Cache(result);
        return result.AccessToken;
    }

    public async Task DisconnectAsync(CancellationToken cancellation)
    {
        await store.ClearAsync(cancellation);
        grant = null;
        token = null;
    }

    private void Cache(Token result)
    {
        token = result;
        refreshAfter = DateTimeOffset.UtcNow.AddSeconds(Math.Max(0, result.ExpiresIn - 60));
    }

    private async Task<Token> ExchangeAsync(GoogleDriveClient client, Dictionary<string, string> parameters,
        CancellationToken cancellation)
    {
        parameters["client_id"] = client.ClientId;
        parameters["client_secret"] = client.ClientSecret;
        using var form = new FormUrlEncodedContent(parameters);
        using var response = await http.PostAsync(TokenUrl, form, cancellation);
        if (!response.IsSuccessStatusCode)
            throw new GoogleDriveException("Google did not accept the sign-in. Check the Desktop OAuth client or reconnect.");
        var result = await response.Content.ReadFromJsonAsync<Token>(cancellation);
        var scopeRequired = parameters["grant_type"] == "authorization_code";
        if (result is null || string.IsNullOrEmpty(result.AccessToken) || result.ExpiresIn <= 0 ||
            !string.Equals(result.Type, "Bearer", StringComparison.OrdinalIgnoreCase) ||
            ((scopeRequired || result.Scope is not null) && !string.Equals(result.Scope, RequestedScope, StringComparison.Ordinal)))
            throw new GoogleDriveException(purpose == DriveGrantPurpose.FilesReadOnly
                ? "Google did not grant the requested read-only Drive access."
                : "Google did not grant the requested per-file Drive access.");
        return result;
    }

    internal static HttpListener OpenCallback(out string redirect)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            int port;
            using (var reserve = new TcpListener(IPAddress.Loopback, 0))
            {
                reserve.Start();
                port = ((IPEndPoint)reserve.LocalEndpoint).Port;
            }
            var listener = new HttpListener();
            redirect = $"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/";
            listener.Prefixes.Add(redirect);
            try
            {
                listener.Start();
                return listener;
            }
            catch (HttpListenerException)
            {
                listener.Close();
            }
        }
        throw new GoogleDriveException("Could not open a local callback for Google sign-in.");
    }

    internal static async Task<string> WaitForCodeAsync(HttpListener listener, string state, CancellationToken cancellation)
    {
        while (true)
        {
            var context = await listener.GetContextAsync().WaitAsync(cancellation);
            var query = context.Request.QueryString;
            var valid = context.Request.HttpMethod == "GET" && context.Request.Url?.AbsolutePath == "/" &&
                query.GetValues("state") is [var received] && string.Equals(received, state, StringComparison.Ordinal);
            var code = valid && query.GetValues("code") is [var value] && !string.IsNullOrWhiteSpace(value) ? value : null;
            var declined = valid && query.GetValues("error") is [var failure] && !string.IsNullOrWhiteSpace(failure);
            var accepted = code is not null && !declined;
            try
            {
                using var response = context.Response;
                response.StatusCode = accepted || declined ? 200 : 400;
                response.ContentType = "text/plain; charset=utf-8";
                response.Headers["Cache-Control"] = "no-store";
                response.Headers["Referrer-Policy"] = "no-referrer";
                var text = Encoding.UTF8.GetBytes(accepted || declined ? CallbackResponse : "Invalid Google sign-in callback.");
                response.ContentLength64 = text.Length;
                await response.OutputStream.WriteAsync(text, cancellation);
            }
            catch (HttpListenerException)
            {
                // The browser may close the page after the callback was received.
            }
            if (declined)
                throw new GoogleDriveException("Google sign-in was cancelled or access was declined.");
            if (accepted)
                return code!;
        }
    }

    private static string RandomText() => Base64Url(RandomNumberGenerator.GetBytes(32));
    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record Token(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("token_type")] string Type,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("scope")] string? Scope);
}
