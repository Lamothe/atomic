using System.Text.Json.Serialization;

namespace Atomic.AudioStudio.Backend;

public sealed record AudioStudioProject(
    [property: JsonRequired] int Version,
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] string Name,
    [property: JsonRequired] AudioStudioTrack[] Tracks,
    AudioStudioMetronome? Metronome = null,
    AudioStudioEqSettings? MasterEq = null)
{
    public AudioStudioEqSettings MasterEq { get; init; } = MasterEq ?? new();
}

// Low/high shelf frequencies are fixed at 200/6000 Hz in the audio engine.
public sealed record AudioStudioEqSettings(
    bool Enabled = true,
    double HighPass = 20,
    double LowGain = 0,
    double MidGain = 0,
    double MidFrequency = 1000,
    double HighGain = 0);

public sealed record AudioStudioMetronome(
    [property: JsonRequired] bool Enabled,
    [property: JsonRequired] double Bpm,
    [property: JsonRequired] int BeatsPerBar,
    [property: JsonRequired] double Volume,
    int CountInBars = 0);

public sealed record AudioStudioTrack(
    [property: JsonRequired] string Id,
    [property: JsonRequired] string Name,
    [property: JsonRequired] double Volume,
    [property: JsonRequired] double Pan,
    [property: JsonRequired] double Reverb,
    [property: JsonRequired] bool Mute,
    [property: JsonRequired] bool Solo,
    [property: JsonRequired] AudioStudioClip[] Clips,
    AudioStudioEqSettings? Eq = null);

public sealed record AudioStudioClip(
    [property: JsonRequired] string Id,
    [property: JsonRequired] Guid AssetId,
    [property: JsonRequired] double Start,
    [property: JsonRequired] double Offset,
    [property: JsonRequired] double Duration);

public sealed record AudioStudioProjectSummary(Guid Id, string Name, DateTimeOffset UpdatedAt);
