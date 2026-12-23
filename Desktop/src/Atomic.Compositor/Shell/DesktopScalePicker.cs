using System.Globalization;
using Atomic.Desktop.Drm;

namespace Atomic.Desktop.Compositor;

internal sealed class DesktopScalePicker : DisplayPicker
{
    private static readonly int[] Percentages = [100, 125, 150, 200, 300];
    internal static IReadOnlyList<int> Choices { get; } = Array.AsReadOnly(Percentages);
    private readonly string _path;
    private readonly DrmMode _mode;
    private int _activePercent;
    internal OutputScale ActiveScale => new(Volatile.Read(ref _activePercent));
    internal Action<OutputScale>? RequestScale { get; set; }

    internal DesktopScalePicker(DrmOutput output) : this(output, DisplayPreferenceFile.PathFor("scale", output.Connector)) { }

    internal DesktopScalePicker(DrmOutput output, string path) : this(output.Mode, path, Read(output, path)) { }

    private DesktopScalePicker(DrmMode mode, string path, OutputScale startup)
        : base("Desktop scale", Percentages.Select(Label).ToArray(), Viewport(mode, startup), compactColumns: true, nextLogin: false)
    {
        _mode = mode;
        _path = path;
        _activePercent = startup.Percent;
        SelectedIndex = Array.IndexOf(Percentages, startup.Percent);
        Summary = Label(startup.Percent);
    }

    private static int Viewport(DrmMode mode, OutputScale startup)
    {
        var (width, height) = startup.LogicalSize(mode.HDisplay, mode.VDisplay);
        return DashboardLayout.Create(width, height).DisplayHeightLimit;
    }

    private static string Label(int percent) => $"{percent}%";

    private static OutputScale Read(DrmOutput output, string path)
    {
        try
        {
            var value = File.ReadAllText(path).Trim();
            if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var percent))
            {
                if (percent is >= 1 and <= 3) percent *= 100; // Legacy whole-number scales.
                if (Percentages.Contains(percent)) return new(percent);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A missing or unreadable preference leaves the default in place.
        }
        var mode = output.Mode;
        var automatic = ScalePolicy.For(mode.HDisplay, mode.VDisplay, output.Connector.MmWidth, output.Connector.MmHeight);
        return new(Percentages.Last(percent => percent <= automatic * 100));
    }

    protected override void Select(int index)
    {
        var scale = new OutputScale(Percentages[index]);
        if (RequestScale is { } request) request(scale);
        else Applied(scale);
    }

    internal void ApplyFailed()
    {
        Summary = $"{Label(ActiveScale.Percent)} · Could not apply";
    }

    internal void Applied(OutputScale scale)
    {
        var percent = scale.Percent;
        if (scale != ActiveScale) Resize(Viewport(_mode, scale));
        Volatile.Write(ref _activePercent, percent);
        SelectedIndex = Array.IndexOf(Percentages, percent);
        Summary = Label(percent);
        try
        {
            DisplayPreferenceFile.Save(_path, percent.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Summary = $"{Label(percent)} · Could not save";
            Console.Error.WriteLine($"atomic: {error.Message}");
        }
    }
}
