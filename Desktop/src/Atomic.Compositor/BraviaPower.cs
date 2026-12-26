using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Atomic.Desktop.Compositor;

/// <summary>Drives one BRAVIA over Simple IP Control, independently of the render loop.</summary>
internal sealed class BraviaPower : IDisposable
{
    private const int Port = 20060;
    private const int HttpPort = 80;
    // On wake a BRAVIA can come back on Vivid; Game is the mode to restore.
    private const string GamePictureMode = "game";
    private const int PictureModeAttempts = 5;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan PictureModeRetryDelay = TimeSpan.FromSeconds(1);
    private readonly IPEndPoint _endpoint;
    private readonly string? _preSharedKey;
    private readonly Uri _videoUri;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<bool> _requests = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropOldest,
    });
    private readonly Task _worker;

    internal BraviaPower(IPEndPoint endpoint, string? preSharedKey = null, HttpClient? httpClient = null)
    {
        _endpoint = endpoint;
        _preSharedKey = string.IsNullOrWhiteSpace(preSharedKey) ? null : preSharedKey.Trim();
        var host = endpoint.Address.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{endpoint.Address}]"
            : endpoint.Address.ToString();
        _videoUri = new UriBuilder("http", host, HttpPort, "/sony/video").Uri;
        _ownsHttpClient = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        _worker = DriveAsync();
    }

    private sealed record BraviaSettings(IPAddress Address, string? PreSharedKey);

    private static BraviaSettings? ConfiguredSettings()
    {
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var homeConfig = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        const string filename = "gnome-bravia-screensaver.config";
        var path = Path.Combine(config is not null && Path.IsPathFullyQualified(config) ? config : homeConfig, filename);
        if (!File.Exists(path))
        {
            path = Path.Combine(homeConfig, filename);
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("BraviaSettings", out var settings) && settings.ValueKind == JsonValueKind.Object &&
                settings.TryGetProperty("IPAddress", out var address) && address.ValueKind == JsonValueKind.String &&
                IPAddress.TryParse(address.GetString(), out var parsed))
            {
                string? preSharedKey = null;
                if (settings.TryGetProperty("PreSharedKey", out var key) && key.ValueKind == JsonValueKind.String)
                {
                    preSharedKey = key.GetString();
                }
                return new BraviaSettings(parsed, preSharedKey);
            }

            Console.Error.WriteLine($"atomic: {path} has no valid BRAVIA IP address");
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // A Sony display can also be used without Simple IP Control.
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"atomic: could not read BRAVIA settings: {exception.Message}");
        }
        return null;
    }

    internal static BraviaPower? FromConfiguration() => ConfiguredSettings() is { } settings
        ? new(new IPEndPoint(settings.Address, Port), settings.PreSharedKey)
        : null;

    internal void SetBlanked(bool blank) => _requests.Writer.TryWrite(blank);

    private async Task DriveAsync()
    {
        // The TV may receive a standby command even when its reply is lost.
        // Send the wake in that case too, and serialize it behind the standby.
        var mayBeOff = false;
        bool? acknowledged = false;
        var blank = false;
        var failed = false;
        var token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            if (acknowledged == blank && !await _requests.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                return;
            }

            while (_requests.Reader.TryRead(out var requested))
            {
                blank = requested;
            }
            if (acknowledged == blank || (!blank && !mayBeOff))
            {
                continue;
            }

            mayBeOff = true;
            try
            {
                await SendPowerAsync(!blank, token).ConfigureAwait(false);
                acknowledged = blank;
                mayBeOff = blank;
                failed = false;
                Console.WriteLine($"atomic: BRAVIA {(blank ? "standby" : "wake")} acknowledged");
                if (!blank && _preSharedKey is not null)
                {
                    await RestoreGamePictureModeAsync(token).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (!token.IsCancellationRequested && exception is IOException or SocketException or OperationCanceledException)
            {
                acknowledged = null;
                if (!failed)
                {
                    Console.Error.WriteLine($"atomic: BRAVIA {(blank ? "standby" : "wake")} failed: {exception.Message}; retrying");
                    failed = true;
                }

                // A newer request (especially a wake) interrupts the retry delay.
                using var retry = CancellationTokenSource.CreateLinkedTokenSource(token);
                retry.CancelAfter(TimeSpan.FromSeconds(1));
                try
                {
                    if (!await _requests.Reader.WaitToReadAsync(retry.Token).ConfigureAwait(false))
                    {
                        return;
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                }
            }
        }
    }

    /// <summary>
    /// Restores Game picture mode after wake. Simple IP Control has no picture-mode
    /// command, so this uses the HTTP <c>video</c> service, which needs the display's
    /// pre-shared key (<c>X-Auth-PSK</c>). The getter at the same auth level lets us
    /// skip the write when the display already came back on Game.
    /// </summary>
    private async Task RestoreGamePictureModeAsync(CancellationToken token)
    {
        string? lastError = null;
        for (var attempt = 1; attempt <= PictureModeAttempts; attempt++)
        {
            if (token.IsCancellationRequested)
            {
                return;
            }
            // A standby requested while we were waking wins over the picture mode.
            if (_requests.Reader.TryPeek(out var pending) && pending)
            {
                return;
            }

            try
            {
                if (await GetPictureModeAsync(token).ConfigureAwait(false) == GamePictureMode)
                {
                    Console.WriteLine("atomic: BRAVIA picture mode is already game");
                    return;
                }

                await SetPictureModeAsync(GamePictureMode, token).ConfigureAwait(false);
                Console.WriteLine("atomic: BRAVIA picture mode set to game");
                return;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (BraviaVideoException exception) when (exception.Fatal)
            {
                Console.Error.WriteLine(
                    $"atomic: BRAVIA picture mode not set to game ({exception.Message}); " +
                    "check that PreSharedKey matches the display's IP-control pre-shared key");
                return;
            }
            catch (Exception exception) when (exception is IOException or SocketException or HttpRequestException
                or JsonException or TaskCanceledException or BraviaVideoException)
            {
                lastError = exception.Message;
            }

            if (attempt < PictureModeAttempts)
            {
                try
                {
                    await Task.Delay(PictureModeRetryDelay, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
            }
        }

        Console.Error.WriteLine($"atomic: BRAVIA picture mode not set to game: {lastError}; retrying at next wake");
    }

    private async Task<string?> GetPictureModeAsync(CancellationToken token)
    {
        using var document = await SendVideoAsync(
            """{"method":"getPictureQualitySettings","params":[{"target":"pictureMode"}],"id":1,"version":"1.0"}""",
            token).ConfigureAwait(false);
        var result = document.RootElement.GetProperty("result");
        var current = result[0][0].GetProperty("currentValue");
        return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
    }

    private async Task SetPictureModeAsync(string pictureMode, CancellationToken token)
    {
        var json = JsonSerializer.Serialize(new
        {
            method = "setPictureQualitySettings",
            @params = new object[] { new { settings = new[] { new { target = "pictureMode", value = pictureMode } } } },
            id = 1,
            version = "1.0",
        });
        using var _ = await SendVideoAsync(json, token).ConfigureAwait(false);
    }

    private async Task<JsonDocument> SendVideoAsync(string json, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        using var request = new HttpRequestMessage(HttpMethod.Post, _videoUri)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("X-Auth-PSK", _preSharedKey);
        using var response = await _http.SendAsync(request, deadline.Token).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new BraviaVideoException(
                $"HTTP {(int)response.StatusCode} {response.StatusCode}",
                response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound);
        }

        var document = JsonDocument.Parse(body);
        if (document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Array)
        {
            var code = error[0].ValueKind == JsonValueKind.Number ? error[0].GetInt32() : 0;
            var detail = error[1].ValueKind == JsonValueKind.String ? error[1].GetString() : null;
            document.Dispose();
            // 3/5/12/14/15 and 40800 are illegal-argument / unsupported-method style
            // answers: retrying the same write will not help. 40005 (display off),
            // 40600 (screen change in progress) and 7 (illegal state) pass while the
            // display is still waking, so those stay transient.
            throw new BraviaVideoException(
                detail is null ? $"video error {code}" : $"video error {code}: {detail}",
                code is 3 or 5 or 12 or 14 or 15 or 40800);
        }
        return document;
    }

    private sealed class BraviaVideoException(string message, bool fatal) : IOException(message)
    {
        internal bool Fatal { get; } = fatal;
    }

    private async Task SendPowerAsync(bool on, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(CommandTimeout);
        using var client = new TcpClient(_endpoint.AddressFamily);
        await client.ConnectAsync(_endpoint.Address, _endpoint.Port, deadline.Token).ConfigureAwait(false);
        using var stream = client.GetStream();
        var command = on ? "*SCPOWR0000000000000001\n"u8.ToArray() : "*SCPOWR0000000000000000\n"u8.ToArray();
        await stream.WriteAsync(command, deadline.Token).ConfigureAwait(false);

        // BRAVIAs can announce the current power state immediately on connect.
        // Only the matching answer acknowledges this command.
        var frame = new byte[24];
        while (true)
        {
            await stream.ReadExactlyAsync(frame, deadline.Token).ConfigureAwait(false);
            if (frame.AsSpan().StartsWith("*SAPOWR"u8))
            {
                if (!frame.AsSpan().SequenceEqual("*SAPOWR0000000000000000\n"u8))
                {
                    throw new IOException("The BRAVIA rejected the power command");
                }
                return;
            }
        }
    }

    public void Dispose()
    {
        SetBlanked(false);
        _requests.Writer.TryComplete();
        _stop.CancelAfter(CommandTimeout * 2);
        try
        {
            _worker.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("atomic: timed out restoring BRAVIA power at logout");
        }
        finally
        {
            _stop.Dispose();
            if (_ownsHttpClient)
            {
                _http.Dispose();
            }
        }
    }
}
