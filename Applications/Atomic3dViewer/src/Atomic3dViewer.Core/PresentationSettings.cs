using System.Globalization;

namespace Atomic3dViewer.Core;

/// <summary>Asset-independent studio presentation; radiance is linear, exposure is in stops.</summary>
public sealed record PresentationSettings
{
    public bool Enabled { get; init; } = true;
    public float EnvironmentIntensity { get; init; } = 1.12f;
    public float EnvironmentRotation { get; init; } = 0f;
    public float FallbackLightIntensity { get; init; } = 0f;
    public float Exposure { get; init; } = 0f;
    public float Brightness { get; init; } = 0.04f;
    public float Contrast { get; init; } = -0.12f;
    public float Saturation { get; init; } = 0.73f;
    public float SpecularAntialiasing { get; init; } = 0f;
    public string EnvironmentCubemap { get; init; } = "";
    public float CubemapIntensity { get; init; } = 8f;
    public bool TrilinearFiltering { get; init; } = false;
    public float SubsurfaceScattering { get; init; } = 0f;
    public float SubsurfaceRadius { get; init; } = 0.002f;
    public float SkinDiffusion { get; init; } = 0f;
    public string SkinFamilies { get; init; } = "skin,head,face,body";

    /// <summary>Do not invent a screen-space optical distance for live glass.
    /// The legacy offset is retained for pinned evidence.</summary>
    public float DefaultRefractionScale => Enabled ? 0f : 0.02f;

    /// <summary>Do not add a synthetic hard key on top of IBL unless requested.
    /// Legacy/pinned views retain their original light intensity.</summary>
    public float EffectiveFallbackLightIntensity => Enabled ? FallbackLightIntensity : 2.5f;

    public static PresentationSettings Legacy { get; } = new() { Enabled = false, SkinDiffusion = 0f };

    public static readonly IReadOnlyList<string> Variables = Array.AsReadOnly(new[]
    {
        "ATOMIC_3D_VIEWER_SSS", "ATOMIC_3D_VIEWER_SSS_RADIUS", "ATOMIC_3D_VIEWER_ENV_CUBEMAP", "ATOMIC_3D_VIEWER_CUBEMAP_INTENSITY", "ATOMIC_3D_VIEWER_SPECULAR_AA", "ATOMIC_3D_VIEWER_TRILINEAR", "ATOMIC_3D_VIEWER_FALLBACK_LIGHT", "ATOMIC_3D_VIEWER_PRESENTATION", "ATOMIC_3D_VIEWER_ENV_INTENSITY", "ATOMIC_3D_VIEWER_ENV_ROTATION",
        "ATOMIC_3D_VIEWER_EXPOSURE", "ATOMIC_3D_VIEWER_BRIGHTNESS", "ATOMIC_3D_VIEWER_CONTRAST",
        "ATOMIC_3D_VIEWER_SATURATION", "ATOMIC_3D_VIEWER_SKIN_DIFFUSION", "ATOMIC_3D_VIEWER_SKIN_MATERIAL",
    });

    public static PresentationSettings FromEnvironment() => Parse(Environment.GetEnvironmentVariable, Console.Error.WriteLine);

    public static PresentationSettings Parse(Func<string, string?> read, Action<string>? warn = null)
    {
        var defaults = new PresentationSettings();
        float Number(string name, float fallback, float min, float max)
        {
            var text = read(name);
            if (string.IsNullOrEmpty(text))
            {
                return fallback;
            }
            if (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                && float.IsFinite(value) && value >= min && value <= max)
            {
                return value;
            }
            warn?.Invoke($"warning: {name}={text} is outside [{min}, {max}]; using {fallback}");
            return fallback;
        }

        var enabled = read("ATOMIC_3D_VIEWER_PRESENTATION");
        if (enabled is not (null or "" or "0" or "1"))
        {
            warn?.Invoke("warning: ATOMIC_3D_VIEWER_PRESENTATION expects 0 or 1; using 1");
        }
        var trilinear = read("ATOMIC_3D_VIEWER_TRILINEAR");
        if (trilinear is not (null or "" or "0" or "1"))
        {
            warn?.Invoke("warning: ATOMIC_3D_VIEWER_TRILINEAR expects 0 or 1; using 0");
        }
        return defaults with
        {
            Enabled = enabled != "0",
            SubsurfaceScattering = Number("ATOMIC_3D_VIEWER_SSS", defaults.SubsurfaceScattering, 0f, 1f),
            SubsurfaceRadius = Number("ATOMIC_3D_VIEWER_SSS_RADIUS", defaults.SubsurfaceRadius, 0.0001f, 0.01f),
            EnvironmentCubemap = read("ATOMIC_3D_VIEWER_ENV_CUBEMAP") ?? "",
            CubemapIntensity = Number("ATOMIC_3D_VIEWER_CUBEMAP_INTENSITY", defaults.CubemapIntensity, 0f, 128f),
            SpecularAntialiasing = Number("ATOMIC_3D_VIEWER_SPECULAR_AA", defaults.SpecularAntialiasing, 0f, 1f),
            TrilinearFiltering = trilinear == "1",
            EnvironmentIntensity = Number("ATOMIC_3D_VIEWER_ENV_INTENSITY", defaults.EnvironmentIntensity, 0f, 16f),
            EnvironmentRotation = Number("ATOMIC_3D_VIEWER_ENV_ROTATION", defaults.EnvironmentRotation, -360f, 360f),
            FallbackLightIntensity = Number("ATOMIC_3D_VIEWER_FALLBACK_LIGHT", defaults.FallbackLightIntensity, 0f, 16f),
            Exposure = Number("ATOMIC_3D_VIEWER_EXPOSURE", defaults.Exposure, -8f, 8f),
            Brightness = Number("ATOMIC_3D_VIEWER_BRIGHTNESS", defaults.Brightness, -0.5f, 0.5f),
            Contrast = Number("ATOMIC_3D_VIEWER_CONTRAST", defaults.Contrast, -1f, 1f),
            Saturation = Number("ATOMIC_3D_VIEWER_SATURATION", defaults.Saturation, 0f, 2f),
            SkinDiffusion = Number("ATOMIC_3D_VIEWER_SKIN_DIFFUSION", defaults.SkinDiffusion, 0f, 1f),
            SkinFamilies = read("ATOMIC_3D_VIEWER_SKIN_MATERIAL") ?? defaults.SkinFamilies,
        };
    }
}
