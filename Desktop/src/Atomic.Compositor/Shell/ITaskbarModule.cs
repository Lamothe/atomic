namespace Atomic.Desktop.Compositor;

internal interface ITaskbarModule
{
    string ClockString();

    BarLayout ComputeLayout(int width, int height, string clock, IReadOnlyList<BarTask> tasks,
        IReadOnlyList<PinnedLauncher> pinned);

    void Draw(Span<byte> pixels, int width, int height, int stride, int scale, BarLayout layout,
        string clock, SurfaceHandler? focused, (int X, int Y)? pointer, int pressedPin, FrostedGlass glass);

    ISettingsPanel CreateSettings(ISystemActions systemActions, IVolumeControl volume);

    IVolumePopupRenderer? CreateVolumePopupRenderer() => null;
}

internal interface IVolumePopupRenderer
{
    Rect Bounds(int width, int height);
    void Draw(Span<byte> pixels, int width, int height, int stride, int scale, in DamageRect damage, AudioLevel? level, FrostedGlass? glass = null);
}

internal interface ISettingsPanel
{
    Action? Dirty { get; set; }
    bool InDashboard { get; set; }

    // Retained for compatibility with published taskbar and Dashboard modules.
    TaskbarModuleControls? Modules { get; set; }
    bool ModulesOpen { get; }
    void OpenModules();

    bool IsOpen { get; }
    bool IsDraggingSlider { get; }
    void HandleVolumeKey(ushort code, int value);
    void HandleVolumeKey(ushort code, int value, Action<AudioLevel> showLevel) => HandleVolumeKey(code, value);
    void Toggle();
    void Close();
    bool HandleKey(ushort key);
    Rect PanelRect(Rect clock, int outputWidth, int outputHeight);
    bool HandlePointer(int x, int y, Rect clock, int outputWidth, int outputHeight, bool pressed);
    bool HandlePointer(int x, int y, Rect panel, bool pressed);
    Rect DeviceMenuBounds(Rect panel, int width, int height) => default;
    void PressDeviceMenu(Rect bounds, int x, int y) { }
    bool CloseDeviceMenu() => false;
    void DrawDeviceMenu(Span<byte> pixels, int stride, int scale, Rect bounds, (int X, int Y)? pointer, in DamageRect damage) { }
    void PointerReleased();
    void PointerMoved(int x, Rect clock, int outputWidth, int outputHeight);
    void PointerMoved(int x, Rect panel);
    void Draw(Span<byte> pixels, int stride, int scale, Rect panel, (int X, int Y)? pointer, FrostedGlass? glass);
    void DrawControls(Span<byte> pixels, int stride, int scale, Rect panel, (int X, int Y)? pointer);
}

internal sealed record ModuleReloadChoice(string Label, Func<(string Build, string? Result)> ReadStatus, Action Reload);

internal sealed class TaskbarModuleControls(IReadOnlyList<ModuleReloadChoice> choices)
{

    internal TaskbarModuleControls(Func<(string Build, string? Result)> readStatus, Action reload)
        : this([new ModuleReloadChoice("Taskbar & Quick Settings", readStatus, reload)]) { }

    internal IReadOnlyList<ModuleReloadChoice> Choices => choices;
    internal ModuleReloadChoice Selected => choices[0];
    internal bool HasChoices => choices.Count > 1;
    internal (string Build, string? Result) ReadStatus() => Selected.ReadStatus();
}
