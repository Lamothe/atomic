using Atomic.Desktop.Drm;

namespace Atomic.Desktop.Compositor;

internal sealed class ResolutionPicker : DisplayPicker
{
    private readonly string _path;
    private readonly DrmMode[] _modes;

    internal ResolutionPicker(DrmOutput output, int viewportHeight = int.MaxValue)
        : this(output, Choices(output), viewportHeight) { }

    private ResolutionPicker(DrmOutput output, DrmMode[] modes, int viewportHeight)
        : base("Resolution", modes.Select(Label).ToArray(), viewportHeight)
    {
        _path = PathFor(output);
        _modes = modes;
        Summary = Label(output.Mode);
    }

    internal static DrmMode[] Choices(DrmOutput output) => output.Connector.Modes
        .Where(mode => !mode.IsInterlaced).OrderByDescending(mode => mode.Area).ThenByDescending(mode => mode.RefreshHz)
        .DistinctBy(Preference).ToArray();

    internal static string Label(DrmMode mode) => $"{mode.HDisplay} × {mode.VDisplay} · {mode.RefreshHz:0.##} Hz";
    private static string Size(DrmMode mode) => $"{mode.HDisplay}x{mode.VDisplay}";
    internal static string Preference(DrmMode mode) =>
        FormattableString.Invariant($"{Size(mode)}@{mode.RefreshHz:0.00}");

    internal static DrmOutput Select(DrmOutput current)
    {
        try
        {
            return Select(current, File.ReadAllText(PathFor(current)).Trim());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return current;
        }
    }

    internal static DrmOutput Select(DrmOutput current, string preference) => Choices(current)
        .Where(mode => Preference(mode) == preference || Size(mode) == preference)
        .OrderBy(mode => Math.Abs(mode.RefreshHz - current.Mode.RefreshHz))
        .Select(mode => current with { Mode = mode }).FirstOrDefault() ?? current;

    private static string PathFor(DrmOutput output) => DisplayPreferenceFile.PathFor("resolution", output.Connector);

    internal static void Discard(DrmOutput output)
    {
        try
        {
            File.Delete(PathFor(output));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"atomic: could not clear the rejected resolution: {error.Message}");
        }
    }

    protected override void Select(int index)
    {
        var mode = _modes[index];
        try
        {
            DisplayPreferenceFile.Save(_path, Preference(mode));
            Summary = Label(mode) + " · Next login";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Summary = "Could not save resolution";
            Console.Error.WriteLine($"atomic: {error.Message}");
        }
    }
}
