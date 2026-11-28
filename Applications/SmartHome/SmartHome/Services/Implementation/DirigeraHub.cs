using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Atomic.SmartHome.Models;
using Microsoft.Extensions.Options;

namespace Atomic.SmartHome.Services.Implementation;

public class DirigeraHub : IDirigeraHub
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly DirigeraOptions _options;
    private readonly ILogger<DirigeraHub> _logger;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private string? _token;
    private string? _codeVerifier;
    private string? _authCode;
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _pingCts;

    public bool IsPaired => _token != null;

    public DirigeraHub(
        IHttpClientFactory httpClientFactory,
        IOptions<DirigeraOptions> options,
        ILogger<DirigeraHub> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
        _logger = logger;
        LoadToken();
    }

    private HttpClient CreateClient() => _httpClientFactory.CreateClient("Dirigera");

    public async Task<bool> ValidateTokenAsync(CancellationToken ct = default)
    {
        if (_token == null) return false;
        try
        {
            var client = CreateClient();
            var req = CreateRequest(HttpMethod.Get, "v1/devices");
            var resp = await client.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode) return true;

            _logger.LogWarning("Token validation failed with status {Status}", resp.StatusCode);
            _token = null;
            SaveToken();
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Token validation failed");
            _token = null;
            SaveToken();
            return false;
        }
    }

    public async Task<string> StartPairingAsync(CancellationToken ct = default)
    {
        _codeVerifier = GenerateCodeVerifier();
        var challenge = ComputeCodeChallenge(_codeVerifier);

        var url = $"v1/oauth/authorize?audience=homesmart.local&response_type=code&code_challenge={challenge}&code_challenge_method=S256";
        var client = CreateClient();
        var req = CreateRequest(HttpMethod.Get, url);
        var resp = await client.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        var body = await resp.Content.ReadAsStringAsync(ct);
        var doc = JsonDocument.Parse(body);
        _authCode = doc.RootElement.GetProperty("code").GetString();

        _logger.LogInformation("Pairing initiated, code: {Code}. Press the button on the hub.", _authCode);
        return _authCode!;
    }

    public async Task<bool> CompletePairingAsync(CancellationToken ct = default)
    {
        if (_codeVerifier == null || _authCode == null)
            throw new InvalidOperationException("StartPairingAsync must be called first");

        var url = "v1/oauth/token";
        var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = _authCode,
            ["code_verifier"] = _codeVerifier,
            ["name"] = Environment.MachineName,
            ["grant_type"] = "authorization_code",
        });

        var client = CreateClient();
        var req = CreateRequest(HttpMethod.Post, url);
        req.Content = content;

        var resp = await client.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogDebug("Token exchange not yet ready ({Status})", resp.StatusCode);
            return false;
        }

        var body = await resp.Content.ReadAsStringAsync(ct);
        var result = JsonSerializer.Deserialize<DirigeraTokenResponse>(body, JsonOpts);
        if (result?.AccessToken == null) return false;

        _token = result.AccessToken;
        SaveToken();

        _logger.LogInformation("Pairing complete, token saved to {Path}", _options.StorePath);
        _codeVerifier = null;
        _authCode = null;
        return true;
    }

    public async Task<IReadOnlyList<DirigeraDevice>> GetDevicesAsync(CancellationToken ct = default)
    {
        var client = CreateClient();
        var req = CreateRequest(HttpMethod.Get, "v1/devices");
        var resp = await client.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        var body = await resp.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<List<DirigeraDevice>>(body, JsonOpts) ?? [];
    }

    public async Task<DirigeraDevice> GetDeviceAsync(string id, CancellationToken ct = default)
    {
        var client = CreateClient();
        var req = CreateRequest(HttpMethod.Get, $"v1/devices/{id}");
        var resp = await client.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        var body = await resp.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<DirigeraDevice>(body, JsonOpts)
               ?? throw new InvalidOperationException("Failed to deserialize device");
    }

    public async Task PatchDeviceAsync(string id, DirigeraPatchOperation operation, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new object[] { operation }, JsonOpts);
        var client = CreateClient();
        var req = CreateRequest(new HttpMethod("PATCH"), $"v1/devices/{id}");
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        var resp = await client.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async IAsyncEnumerable<DirigeraEvent> ListenAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            DirigeraEvent? evt;
            try
            {
                evt = await ReadNextEventAsync(ct);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "WebSocket error, reconnecting in 5s");
                DisposeWebSocket();
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                continue;
            }

            if (evt != null)
                yield return evt;
        }
    }

    private async Task<DirigeraEvent?> ReadNextEventAsync(CancellationToken ct)
    {
        if (_ws == null || _ws.State != WebSocketState.Open)
        {
            DisposeWebSocket();

            _ws = new ClientWebSocket();
            _ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
            _ws.Options.SetRequestHeader("Authorization", $"Bearer {_token}");

            var hubIp = _options.Ip;
            await _ws.ConnectAsync(new Uri($"wss://{hubIp}:8443/v1/"), ct);

            _pingCts = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                while (!_pingCts.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(10), _pingCts.Token);
                        if (_ws?.State != WebSocketState.Open) break;
                        var ping = JsonSerializer.Serialize(new
                        {
                            id = Guid.NewGuid().ToString(),
                            time = DateTime.UtcNow.ToString("o"),
                            specversion = "1.1.0",
                            source = "urn:atomic:dirigera",
                            type = "ping",
                        });
                        var pingBytes = Encoding.UTF8.GetBytes(ping);
                        await _ws.SendAsync(pingBytes, WebSocketMessageType.Text, true, _pingCts.Token);
                    }
                    catch { break; }
                }
            }, ct);
        }

        var buffer = new byte[8192];
        var result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
        if (result.MessageType == WebSocketMessageType.Close)
        {
            DisposeWebSocket();
            return null;
        }

        var text = Encoding.UTF8.GetString(buffer, 0, result.Count);
        var evt = JsonSerializer.Deserialize<DirigeraEvent>(text, JsonOpts);
        if (evt?.Type == "pong") return null;
        return evt;
    }

    private void DisposeWebSocket()
    {
        _pingCts?.Cancel();
        _pingCts?.Dispose();
        _pingCts = null;
        try { _ws?.Dispose(); } catch { }
        _ws = null;
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string url)
    {
        var req = new HttpRequestMessage(method, url);
        if (_token != null)
            req.Headers.Authorization = new("Bearer", _token);
        return req;
    }

    private void LoadToken()
    {
        try
        {
            if (File.Exists(_options.StorePath))
            {
                var json = File.ReadAllText(_options.StorePath);
                var data = JsonSerializer.Deserialize<DirigeraTokenResponse>(json, JsonOpts);
                _token = data?.AccessToken;
                if (_token != null)
                    _logger.LogDebug("Loaded Dirigera token from {Path}", _options.StorePath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load token from {Path}", _options.StorePath);
        }
    }

    private void SaveToken()
    {
        try
        {
            var dir = Path.GetDirectoryName(_options.StorePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(new DirigeraTokenResponse { AccessToken = _token ?? "" }, JsonOpts);
            File.WriteAllText(_options.StorePath, json);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save token to {Path}", _options.StorePath);
        }
    }

    private static string GenerateCodeVerifier()
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~";
        var bytes = RandomNumberGenerator.GetBytes(128);
        return new string(bytes.Select(b => alphabet[b % alphabet.Length]).ToArray());
    }

    private static string ComputeCodeChallenge(string verifier)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(verifier));
        return Convert.ToBase64String(hash)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }
}
