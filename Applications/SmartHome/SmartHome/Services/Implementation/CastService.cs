using System.Collections.Concurrent;
using Atomic.SmartHome.Models;
using GoogleCast;
using GoogleCast.Channels;
using GoogleCast.Models.Media;
using KokoroSharp;
using KokoroSharp.Core;
using KokoroSharp.Processing;
using Microsoft.Extensions.Options;

namespace Atomic.SmartHome.Services.Implementation;

public class CastService : ICastService, IDisposable
{
    private readonly CastOptions _options;
    private readonly ILogger<CastService> _logger;
    private readonly ConcurrentDictionary<string, byte[]> _announcements = new();
    private KokoroTTS? _tts;
    private KokoroVoice? _voice;
    private readonly SemaphoreSlim _initLock = new(1, 1);

    private static readonly Dictionary<string, (string Accent, string Gender)> VoicePrefixes = new()
    {
        ["a"] = ("American English", "Female"),
        ["b"] = ("British English", "Female"),
        ["j"] = ("Japanese", "Female"),
        ["z"] = ("Mandarin Chinese", "Female"),
        ["e"] = ("Spanish", "Female"),
        ["f"] = ("French", "Female"),
        ["h"] = ("Hindi", "Female"),
        ["i"] = ("Italian", "Female"),
        ["p"] = ("Brazilian Portuguese", "Female"),
    };

    public IReadOnlyList<VoiceDto> GetVoices()
    {
        var voicesPath = Path.Combine(AppContext.BaseDirectory, "voices");
        if (!Directory.Exists(voicesPath))
            return Array.Empty<VoiceDto>();

        return Directory.GetFiles(voicesPath, "*.npy")
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .OrderBy(v => v)
            .Select(v =>
            {
                var prefix = v.Length >= 2 ? v[..1] : "";
                var gender = v.Length >= 2 && v[1] == 'm' ? "Male" : "Female";
                var accent = VoicePrefixes.TryGetValue(prefix, out var info) ? info.Accent : "Unknown";
                var underscoreIdx = v.IndexOf('_');
                var rawName = underscoreIdx >= 0 ? v[(underscoreIdx + 1)..] : v;
                var name = char.ToUpperInvariant(rawName[0]) + rawName[1..];
                return new VoiceDto
                {
                    Id = v,
                    Name = name,
                    Accent = accent,
                    Gender = gender,
                };
            })
            .ToList();
    }

    public CastService(IOptions<CastOptions> options, ILogger<CastService> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public byte[]? GetAnnouncement(string id)
        => _announcements.TryGetValue(id, out var data) ? data : null;

    public async Task<string> AnnounceAsync(string message, string? voice = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_options.AnnouncementUrlBase))
        {
            throw new InvalidOperationException("Set Cast:AnnouncementUrlBase to an HTTP(S) address reachable by the speaker.");
        }

        await EnsureInitialisedAsync(voice, ct);

        var id = Guid.NewGuid().ToString("N")[..8];

        var wav = await SynthesiseAsync(message, ct);

        _announcements[id] = wav;

        var url = $"{_options.AnnouncementUrlBase.TrimEnd('/')}/api/smart-home/announcement/{id}";

        try
        {
            IReceiver receiver;

            if (!string.IsNullOrWhiteSpace(_options.SpeakerIp))
            {
                receiver = new GoogleCast.Receiver
                {
                    FriendlyName = _options.SpeakerName,
                    IPEndPoint = new System.Net.IPEndPoint(System.Net.IPAddress.Parse(_options.SpeakerIp), 8009),
                };
                _logger.LogInformation("Connecting to speaker by IP {Ip}", _options.SpeakerIp);
            }
            else
            {
                var receivers = await new DeviceLocator().FindReceiversAsync();
                _logger.LogInformation("mDNS found {Count} cast devices: {Devices}",
                    receivers.Count(), string.Join(", ", receivers.Select(r => r.FriendlyName)));

                IReceiver? found = string.IsNullOrWhiteSpace(_options.SpeakerName)
                    ? receivers.FirstOrDefault()
                    : receivers.FirstOrDefault(r =>
                        r.FriendlyName.Contains(_options.SpeakerName, StringComparison.OrdinalIgnoreCase));

                if (found == null)
                {
                    _logger.LogWarning("Google speaker '{Name}' not found", _options.SpeakerName);
                    return id;
                }

                receiver = found;
            }

            var sender = new Sender();
            await sender.ConnectAsync(receiver);
            var mediaChannel = sender.GetChannel<IMediaChannel>();
            await sender.LaunchAsync(mediaChannel);

            await mediaChannel.LoadAsync(new MediaInformation
            {
                ContentId = url,
            });

            _logger.LogInformation("Announcement {Id} cast to {Speaker}", id, receiver.FriendlyName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to cast announcement {Id}", id);
        }

        while (_announcements.Count > 20)
        {
            var oldest = _announcements.Keys.First();
            _announcements.TryRemove(oldest, out _);
        }

        return id;
    }

    private async Task EnsureInitialisedAsync(string? voiceOverride, CancellationToken ct)
    {
        var voiceName = string.IsNullOrWhiteSpace(voiceOverride) ? _options.VoiceName : voiceOverride;

        if (_tts != null && _voice != null && _voice.Name == voiceName) return;

        await _initLock.WaitAsync(ct);
        try
        {
            if (_tts != null && _voice != null && _voice.Name == voiceName) return;

            _tts ??= KokoroTTS.LoadModel();
            _logger.LogInformation("Loading Kokoro voice: {Voice}", voiceName);
            _voice = KokoroVoiceManager.GetVoice(voiceName);
            _logger.LogInformation("KokoroTTS initialised with voice {Voice}", voiceName);
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task<byte[]> SynthesiseAsync(string text, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<float[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        var tokens = Tokenizer.Tokenize(text);
        var segments = SegmentationSystem.SplitToSegments(tokens, new DefaultSegmentationConfig());

        var allSamples = new List<float[]>();
        var segmentsRemaining = segments.Count;

        foreach (var segment in segments)
        {
            var job = KokoroJob.Create(segment, _voice!, speed: 1f, samples =>
            {
                allSamples.Add(samples);
                if (Interlocked.Decrement(ref segmentsRemaining) == 0)
                {
                    var total = allSamples.Sum(a => a.Length);
                    var combined = new float[total];
                    var offset = 0;
                    foreach (var a in allSamples)
                    {
                        Array.Copy(a, 0, combined, offset, a.Length);
                        offset += a.Length;
                    }
                    tcs.TrySetResult(combined);
                }
            });

            _tts!.EnqueueJob(job);
        }

        using var ctr = ct.Register(() => tcs.TrySetCanceled());
        var audio = await tcs.Task;

        return ConvertToWav(audio);
    }

    private static byte[] ConvertToWav(float[] samples, int sampleRate = 24000)
    {
        var numSamples = samples.Length;
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        bw.Write(0x46464952); // "RIFF"
        bw.Write(36 + numSamples * 2);
        bw.Write(0x45564157); // "WAVE"

        bw.Write(0x20746d66); // "fmt "
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)1); // mono
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2); // byte rate
        bw.Write((short)2); // block align
        bw.Write((short)16); // bits per sample

        bw.Write(0x61746164); // "data"
        bw.Write(numSamples * 2);

        foreach (var s in samples)
        {
            var sample = Math.Clamp(s * 32767f, -32768, 32767);
            bw.Write((short)sample);
        }

        return ms.ToArray();
    }

    public void Dispose()
    {
        _tts?.Dispose();
        _announcements.Clear();
        _initLock.Dispose();
    }
}