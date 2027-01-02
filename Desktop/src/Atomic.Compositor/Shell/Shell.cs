namespace Atomic.Desktop.Compositor;

/// <summary>
/// The floating dock, quick settings and window switcher.
/// </summary>
internal sealed class Shell
{
    /// <summary>Taskbar height in logical pixels.</summary>
    internal const int BarHeight = 64;
    private const int RevealEdge = 2;
    private static readonly object PinnedGate = new();

    private volatile bool _dockRevealed;
    private volatile PinnedLauncher[] _pinned = [];
    private volatile WeakReference<SurfaceHandler>[] _taskOrder = [];
    private readonly ISystemActions _systemActions;
    private readonly IVolumeControl _volume;
    private readonly string? _taskbarPath;
    private readonly WindowChromeModules? _windowChrome;
    private volatile TaskbarGeneration _taskbar;
    private volatile string? _lastReload;

    internal bool DockVisible => _dockRevealed || Dashboard.IsOpen || Settings.IsOpen || OutputAudio.IsOpen ||
        Keyboard.IsOpen || DockMenu is { KeepsDockVisible: true } || TaskbarPress is not null;

    // The layout and the slide offset are published from the scene's paint pass.
    internal volatile int DockSlideOffset;
    internal bool DockOnScreen => DockVisible || DockSlideOffset is > 0 and < BarHeight;

    internal volatile DockMenu? DockMenu;
    internal volatile DockPress? TaskbarPress;

    /// <summary>Reveal at the bottom edge, with room to move up into the dock.</summary>
    internal bool UpdateDockReveal(int pointerY, int outputHeight)
    {
        var reveal = pointerY >= outputHeight - (DockVisible ? BarHeight : RevealEdge);
        if (reveal == _dockRevealed)
        {
            return false;
        }

        _dockRevealed = reveal;
        return true;
    }

    /// <summary>Menu text scale (the bitmap font's natural size is 8x16).</summary>
    internal const int FontScale = 2;

    internal Shell(ISystemActions? systemActions = null, IVolumeControl? volumeControl = null, TaskSwitcher? switcher = null,
        LaunchSpinner? spinner = null, string? taskbarPath = null, string? windowChromePath = null)
    {
        _systemActions = systemActions ?? new SystemActions(() => { });
        if (_systemActions is SystemActions actions)
        {
            actions.SetPresenter(ConfirmDialog.Ask);
        }
        _volume = volumeControl ?? new WpctlVolumeControl();
        OutputAudio = new SettingsPanel(_systemActions, _volume, outputOnly: true);
        _taskbarPath = taskbarPath;
        _windowChrome = windowChromePath is null ? null : new WindowChromeModules(windowChromePath);
        var builtIn = new TaskbarImplementation();
        _taskbar = new TaskbarGeneration(builtIn, builtIn.CreateSettings(_systemActions, _volume), null);
        if (_taskbarPath is not null && File.Exists(_taskbarPath))
        {
            try
            {
                ReloadTaskbar();
                _lastReload = null;
            }
            catch (InvalidOperationException)
            {
                // The built-in taskbar stays available if the module fails at login.
            }
        }
        if (_windowChrome is { } chrome && File.Exists(windowChromePath))
        {
            LoadAtStartup(() => chrome.Reload(startup: true));
        }
        Switcher = switcher ?? new TaskSwitcher();
        Spinner = spinner ?? new LaunchSpinner();
    }

    /// <summary>The clock-anchored system settings and power panel.</summary>
    internal ISettingsPanel Settings => Dashboard.Widgets.Active.Settings ?? _taskbar.Settings;
    internal SettingsPanel OutputAudio { get; }
    internal ISettingsPanel? FloatingSettings => Dashboard.IsOpen ? null :
        OutputAudio.IsOpen ? OutputAudio : Settings.IsOpen ? Settings : null;

    internal Rect FloatingSettingsBounds(ISettingsPanel panel, BarLayout layout, int width, int height) =>
        panel.PanelRect(ReferenceEquals(panel, OutputAudio) && layout.Volume.W > 0 ? layout.Volume : layout.Clock, width, height);

    internal (ISettingsPanel Settings, Rect Controls, Rect Bounds)? AudioDeviceMenu(int width, int height)
    {
        ISettingsPanel? settings;
        Rect panel;
        if (Dashboard.IsOpen)
        {
            var layout = Dashboard.Layout(width, height);
            if (layout.Compact && Dashboard.Page != DashboardPage.Audio) return null;
            settings = Settings;
            panel = Dashboard.AudioPanel(layout, settings);
        }
        else if (FloatingSettings is { } floating && LastBarLayout is { } bar)
        {
            settings = floating;
            panel = FloatingSettingsBounds(settings, bar, width, height);
        }
        else return null;

        var bounds = settings.DeviceMenuBounds(panel, width, Math.Max(0, height - BarHeight));
        return bounds.W > 0 ? (settings, panel, bounds) : null;
    }

    internal TaskbarGeneration Taskbar => _taskbar;
    internal bool CanReloadTaskbar => _taskbarPath is not null;
    internal IWindowChromeModule WindowChromeModule => _windowChrome?.Module ?? WindowChrome.BuiltIn;

    internal string DescribeModules()
    {
        var build = _taskbar.BuildId ?? "built-in";
        var installed = "unavailable";
        if (_taskbarPath is not null)
        {
            try
            {
                installed = TaskbarGeneration.InstalledBuild(_taskbarPath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                installed = error.Message;
            }
        }
        var status = $"taskbar  Taskbar & Quick Settings\n  display: {SocketName ?? "unknown"}\n  active: {build}\n" +
            $"  installed: {installed}\n" +
            $"  module file: {_taskbarPath ?? "unavailable"}\n" +
            $"  last reload: {_lastReload ?? "none"}";
        if (_windowChrome is { } chrome)
        {
            status += "\n" + chrome.Describe();
        }
        return Dashboard.Widgets.Available ? status + "\n" + Dashboard.Widgets.Describe() : status;
    }

    internal void ConfigureDashboardWidgets(string path)
    {
        var widgets = Dashboard.Widgets;
        widgets.Configure(path, _systemActions, _volume, PrepareDashboardSettings);
        if (File.Exists(path))
        {
            LoadAtStartup(() => ReloadDashboardWidgets(null));
        }
    }

    private void PrepareDashboardSettings(ISettingsPanel next)
    {
        var previous = Settings;
        next.InDashboard = previous.InDashboard;
        if (previous.IsOpen)
        {
            next.Toggle();
        }
        next.Dirty = previous.Dirty;
        if (previous != _taskbar.Settings)
        {
            previous.Dirty = null;
        }
        previous.Close();
    }

    internal string ReloadDashboardWidgets(DashboardPage? page)
    {
        try
        {
            var result = Dashboard.Widgets.Reload(page);
            if (page is null or DashboardPage.Applications)
            {
                Dashboard.Menu = null;
            }
            Console.WriteLine($"atomic: {SocketName ?? "startup"}: {result}");
            return result;
        }
        catch (InvalidOperationException error)
        {
            Console.Error.WriteLine($"atomic: {error.Message}");
            throw;
        }
        finally
        {
            Settings.Dirty?.Invoke();
        }
    }

    // Called before input starts, or under the input router's gate. Paint
    // takes one generation for layout and drawing without blocking input.
    internal string ReloadTaskbar()
    {
        lock (PinnedGate)
        {
            return ReloadTaskbarCore();
        }
    }

    private string ReloadTaskbarCore()
    {
        if (_taskbarPath is null)
        {
            throw new InvalidOperationException("Taskbar reload is unavailable in this build");
        }

        PinnedLauncher[] pinned;
        TaskbarGeneration next;
        try
        {
            pinned = ResolvePinned?.Invoke() ?? Pinned;
            next = TaskbarGeneration.Load(_taskbarPath, _systemActions, _volume);
        }
        catch (Exception error)
        {
            var message = $"Could not load taskbar module: {error.GetBaseException().Message}";
            _lastReload = "Reload failed · active build kept";
            Settings.Dirty?.Invoke();
            Console.Error.WriteLine($"atomic: {message}");
            throw new InvalidOperationException(message, error);
        }

        var previous = _taskbar;
        var reopenSettings = previous.Settings.IsOpen;
        previous.Settings.Close();
        next.Settings.Dirty = previous.Settings.Dirty;
        previous.Settings.Dirty = null;
        next.Settings.InDashboard = previous.Settings.InDashboard;
        DockMenu = null;
        TaskbarPress = null;
        Pinned = pinned;
        _taskbar = next;
        _lastReload = next.BuildId == previous.BuildId ? "Same build reloaded" : "New build loaded";
        if (reopenSettings)
        {
            next.Settings.Toggle();
        }
        previous.Context?.Unload();
        Settings.Dirty?.Invoke();
        var result = $"{_lastReload} · {next.BuildLabel}";
        Console.WriteLine($"atomic: taskbar for {SocketName ?? "startup"}: {result}");
        return result;
    }

    internal string ReloadWindowChrome()
    {
        var chrome = _windowChrome ?? throw new InvalidOperationException("Window chrome reload is unavailable");
        try
        {
            var result = chrome.Reload();
            Console.WriteLine($"atomic: window chrome for {SocketName ?? "startup"}: {result}");
            return result;
        }
        catch (InvalidOperationException error)
        {
            Console.Error.WriteLine($"atomic: {error.Message}");
            throw;
        }
        finally
        {
            Settings.Dirty?.Invoke();
        }
    }

    private static void LoadAtStartup(Func<string> reload)
    {
        try
        {
            reload();
        }
        catch (InvalidOperationException)
        {
            // Keep the built-in module if the published build fails to load.
        }
    }

    internal ISystemActions SystemPowerActions => _systemActions;

    internal void RunDashboardPowerAction(int index) => DashboardPower.Invoke(_systemActions, index);

    private static FrostedGlass CreateTaskbarGlass() => new(tinted: false, lightFinish: true);
    internal FrostedGlass DockGlass { get; } = CreateTaskbarGlass();
    internal FrostedGlass OutputAudioGlass { get; } = CreateTaskbarGlass();
    internal FrostedGlass VolumePopupGlass { get; } = CreateTaskbarGlass();
    internal FrostedGlass SettingsGlass { get; } = new(tinted: false);
    internal Dashboard Dashboard { get; init; } = new();
    internal OnScreenKeyboard Keyboard { get; } = new();

    internal ScreenshotSelection Screenshot { get; } = new();

    /// <summary>
    /// The in-compositor confirmation dialog for the power actions: drawn
    /// over the dashboard or settings panel, answered by the input router.
    /// </summary>
    internal ShellConfirmDialog ConfirmDialog { get; } = new();
    internal NotificationStack Notifications { get; } = new();
    internal VolumePopup VolumePopup { get; } = new();

    /// <summary>
    /// The Alt+Tab window switcher: a centred overlay drawn over the whole
    /// desktop, above the taskbar and the settings panel.
    /// </summary>
    internal TaskSwitcher Switcher { get; }

    /// <summary>
    /// The launch spinner: an animated pointer shown from
    /// the click that spawns an app until its window appears. The scene
    /// wires its clock, live-app check and dirty callback.
    /// </summary>
    internal LaunchSpinner Spinner { get; }

    internal AppLaunchPreferences? LaunchPreferences { get; set; }

    internal Func<PinnedLauncher[]>? ResolvePinned { get; init; }
    internal Func<string, string?> FindPinDesktopId { get; init; } =
        appId => PinnedApps.DesktopIdForWindow(appId, DesktopLocator.DefaultSearchDirs());
    internal Func<string, PinnedLauncher?>? ResolvePin { get; init; }
    internal Action<string>? SavePinRemoval { get; init; }
    internal Action<string>? SavePinAddition { get; init; }
    internal Action<string, string, bool>? SavePinMove { get; init; }

    /// <summary>The pinned taskbar launchers resolved at startup or on reload.</summary>
    internal PinnedLauncher[] Pinned { get => _pinned; set => _pinned = value; }

    internal void RemovePin(string desktopId, Shell? other)
    {
        lock (PinnedGate)
        {
            SavePinRemoval?.Invoke(desktopId);
            ForgetPin(desktopId);
            other?.ForgetPin(desktopId);
        }
    }

    private void ForgetPin(string desktopId)
    {
        Pinned = Pinned.Where(pin => pin.DesktopId != desktopId).ToArray();
    }

    internal void AddPin(string desktopId, Shell? other)
    {
        lock (PinnedGate)
        {
            if (Pinned.Any(pin => pin.DesktopId == desktopId))
            {
                return;
            }
            var launcher = ResolvePin?.Invoke(desktopId)
                ?? throw new InvalidOperationException("the app's launcher is no longer available");
            var remote = other?.ResolvePin?.Invoke(desktopId);
            SavePinAddition?.Invoke(desktopId);
            Pinned = [.. Pinned, launcher];
            if (other is not null && remote is not null && !other.Pinned.Any(pin => pin.DesktopId == desktopId))
            {
                other.Pinned = [.. other.Pinned, remote];
            }
        }
    }

    internal void MovePin(string desktopId, string anchorId, bool after, Shell? other)
    {
        lock (PinnedGate)
        {
            if (MoveRelative(Pinned, pin => pin.DesktopId == desktopId, pin => pin.DesktopId == anchorId, after) is not { } order)
            {
                return;
            }
            SavePinMove?.Invoke(desktopId, anchorId, after);
            Pinned = order;
            if (other is not null &&
                MoveRelative(other.Pinned, pin => pin.DesktopId == desktopId, pin => pin.DesktopId == anchorId, after) is { } remote)
            {
                other.Pinned = remote;
            }
        }
    }

    internal IReadOnlyList<BarTask> OrderTasks(IReadOnlyList<BarTask> tasks)
    {
        var order = _taskOrder;
        if (order.Length == 0 || tasks.Count < 2)
        {
            return tasks;
        }
        return tasks.OrderBy(task =>
        {
            var position = Array.FindIndex(order, reference => reference.TryGetTarget(out var surface) && surface == task.Surface);
            return position < 0 ? int.MaxValue : position;
        }).ToArray();
    }

    internal void MoveTask(IReadOnlyList<BarTask> tasks, SurfaceHandler window, SurfaceHandler anchor, bool after)
    {
        if (MoveRelative(OrderTasks(tasks).ToArray(), task => task.Surface == window, task => task.Surface == anchor, after) is { } order)
        {
            _taskOrder = order.Select(task => new WeakReference<SurfaceHandler>(task.Surface)).ToArray();
        }
    }

    private static T[]? MoveRelative<T>(T[] items, Predicate<T> source, Predicate<T> anchor, bool after)
    {
        var from = Array.FindIndex(items, source);
        var to = Array.FindIndex(items, anchor);
        if (from < 0 || to < 0 || from == to)
        {
            return null;
        }
        var insertion = to - (from < to ? 1 : 0) + (after ? 1 : 0);
        if (insertion == from)
        {
            return null;
        }
        var result = items.ToList();
        result.RemoveAt(from);
        result.Insert(insertion, items[from]);
        return result.ToArray();
    }

    /// <summary>The socket name launched apps should connect to.</summary>
    internal string? SocketName { get; set; }

    /// <summary>The taskbar's window registry (focus-or-launch); wired by the entry point.</summary>
    internal IWindowRegistry? Windows { get; set; }

    /// <summary>
    /// The taskbar layout the scanout drew last frame: the input thread
    /// hit-tests exactly this, so drawn and clicked rectangles never
    /// disagree.
    /// </summary>
    internal volatile BarLayout? LastBarLayout;

    internal BarLayout ComputeBarLayout(int width, int height, IReadOnlyList<BarTask> tasks)
    {
        var module = _taskbar.Module;
        return ComputeBarLayout(module, width, height, module.ClockString(), tasks);
    }

    internal BarLayout ComputeBarLayout(ITaskbarModule module, int width, int height, string clock, IReadOnlyList<BarTask> tasks)
    {
        var layout = module.ComputeLayout(width, height, clock, OrderTasks(tasks), Pinned);
        if (Keyboard.IsOpen)
        {
            var index = Array.FindIndex(layout.Pinned, button => button.Launcher.IsKeyboard);
            if (index >= 0)
            {
                layout.Pinned[index] = layout.Pinned[index] with { Running = true };
            }
        }
        return (layout with
        {
            Battery = Bar.BatteryHover(layout.Clock, clock),
            OutputLevel = OutputAudio.Level(AudioEndpoint.Output),
        }).SlideDown(DockSlideOffset);
    }

    internal DockLabel? HoverLabel(BarLayout layout, (int X, int Y)? pointer, int width)
    {
        if (!DockVisible || DockSlideOffset != 0 || DockMenu is not null || TaskbarPress is not null || Switcher.IsOpen ||
            ConfirmDialog.IsOpen || pointer is not { } point)
        {
            return null;
        }

        if (OutputAudio.IsOpen && layout.Volume.Contains(point.X, point.Y)) return null;

        if (layout.HoveredIcon(point) is { } item)
        {
            return DockLabel.Create(item.Anchor, item.Name, width);
        }

        return layout.Clock.Contains(point.X, point.Y)
            ? DockLabel.Create(layout.Clock, Bar.FormatFullDate(DateTime.Today), width) : null;
    }

    /// <summary>
    /// Draws the taskbar and, when open, the settings panel. Width and
    /// height are logical pixels; the chrome is drawn scaled onto the
    /// physical scanout. The pointer drives hover highlighting.
    /// </summary>
    internal void Draw(TaskbarGeneration taskbar, Span<byte> pixels, int width, int height, int stride, int scale, string clock,
        IReadOnlyList<BarTask> tasks, BarLayout layout, bool dockVisible, FrostedGlass dockGlass, ISettingsPanel? floatingSettings, Rect? settingsPanel, FrostedGlass? panelGlass, SurfaceHandler? focused,
        in DamageRect damage, (int X, int Y)? pointer)
    {
        if (dockVisible && dockGlass.HasDamage)
        {
            var press = TaskbarPress;
            taskbar.Module.Draw(pixels, width, height, stride, scale, layout, clock, focused, pointer, press?.PinIndex(layout) ?? -1, dockGlass);
            if (press is { Dragging: true } && pointer is { } point && press.DropAt(layout, point) is { } drop)
            {
                Chrome.FillRoundedRect(pixels, stride / 4, pixels.Length / stride, stride, drop.Marker, 1, Chrome.AccentBlue, scale);
            }
        }

        if (settingsPanel is { } panel && panelGlass is { HasDamage: true })
        {
            floatingSettings?.Draw(pixels, stride, scale, panel, pointer, panelGlass);
        }

        DockMenu?.Draw(pixels, stride, scale, pointer);
        HoverLabel(layout, pointer, width)?.Draw(pixels, stride, scale, damage);

        if (Switcher.IsOpen)
        {
            Switcher.Draw(pixels, width, height, stride, scale, tasks, Pinned);
        }

        if (ReferenceEquals(taskbar, _taskbar))
        {
            LastBarLayout = layout;
        }
    }
}

/// <summary>A shell context menu for a title bar or taskbar item.</summary>
internal sealed record DockMenu(Rect Bounds, SurfaceHandler[] CloseWindows, SurfaceHandler? MoveWindow, string? StartupId,
    bool StartsAtLogin, string? RemovePinId, string? AddPinId)
{
    private const int RowHeight = 36;
    private const int SeparatorHeight = 9;
    private enum Item { Move, TileLeft, TileRight, Restore, Pin, Startup, StartFullscreen, EnterFullscreen, ExitFullscreen, Close, Quit, Reload, Separator }

    internal bool ReloadTaskbar { get; init; }
    internal bool StartsFullscreen { get; init; }
    internal SurfaceHandler? EnterFullscreenWindow { get; init; }
    internal SurfaceHandler? FullscreenWindow { get; init; }
    internal string[]? QuitArgv { get; init; }
    internal SurfaceHandler? TileWindow { get; init; }
    internal bool KeepsDockVisible { get; init; } = true;
    private List<Item> Items { get; init; } = [];

    internal static DockMenu CreateTaskbarMenu(Rect clock, int outputWidth) =>
        Create(clock, outputWidth, []) with { ReloadTaskbar = true, Items = [Item.Reload] };

    internal static DockMenu Create(Rect anchor, int outputWidth, SurfaceHandler[] windows, SurfaceHandler? moveWindow = null,
        string? startupId = null, bool startsAtLogin = false, string? removePinId = null, string? addPinId = null, string[]? quitArgv = null,
        bool canQuit = false, SurfaceHandler? tileWindow = null, bool startsFullscreen = false, SurfaceHandler? fullscreenWindow = null)
    {
        var hasWideRow = moveWindow is not null || removePinId is not null || addPinId is not null || tileWindow is not null;
        var width = Math.Min(startupId is not null ? 210 : hasWideRow || fullscreenWindow is not null ? 180 : 144, outputWidth);
        var items = new List<Item>();
        if (moveWindow is not null) items.Add(Item.Move);
        AddTileChoices(items, tileWindow);
        if (fullscreenWindow is not null) items.Add(Item.ExitFullscreen);

        if (removePinId is not null || addPinId is not null || startupId is not null)
        {
            if (items.Count > 0) items.Add(Item.Separator);
            if (removePinId is not null || addPinId is not null) items.Add(Item.Pin);
            if (startupId is not null)
            {
                items.Add(Item.Startup);
                items.Add(Item.StartFullscreen);
            }
        }

        var showQuit = canQuit || quitArgv is not null;
        if (windows.Length > 0 || showQuit)
        {
            if (items.Count > 0) items.Add(Item.Separator);
            if (windows.Length > 0) items.Add(Item.Close);
            if (showQuit) items.Add(Item.Quit);
        }

        var height = Math.Max(RowHeight, items.Sum(HeightOf));
        var x = Math.Clamp(anchor.X + (anchor.W - width) / 2, 0, outputWidth - width);
        return new DockMenu(new Rect(x, Math.Max(0, anchor.Y - height - 14), width, height), windows, moveWindow, startupId,
            startsAtLogin, removePinId, addPinId)
        {
            QuitArgv = quitArgv,
            StartsFullscreen = startsFullscreen,
            FullscreenWindow = fullscreenWindow,
            TileWindow = tileWindow,
            Items = items,
        };
    }

    internal bool HitMove(int x, int y) => Row(Item.Move).Contains(x, y);
    internal bool HitClose(int x, int y) => Row(Item.Close).Contains(x, y);

    internal static DockMenu? CreateWindowMenu((int X, int Y) point, (int Width, int Height) output,
        XdgToplevelHandler toplevel)
    {
        var items = new List<Item>();
        var window = toplevel.Surface;
        var tileWindow = toplevel.CanDock ? window : null;
        var fullscreenWindow = toplevel.CanToggleFullscreen && !toplevel.IsFullscreen ? window : null;
        AddTileChoices(items, tileWindow);
        if (fullscreenWindow is not null) items.Add(Item.EnterFullscreen);
        if (items.Count == 0) return null;

        var width = Math.Min(180, output.Width);
        var height = items.Sum(HeightOf);
        var x = Math.Clamp(point.X, 0, output.Width - width);
        var anchorY = Math.Clamp(point.Y, 0, output.Height);
        var y = anchorY < output.Height - height ? anchorY + 1 : Math.Max(0, anchorY - height);
        return new DockMenu(new Rect(x, y, width, height), [], null, null, false, null, null)
        {
            TileWindow = tileWindow,
            EnterFullscreenWindow = fullscreenWindow,
            KeepsDockVisible = false,
            Items = items,
        };
    }

    private static void AddTileChoices(List<Item> items, SurfaceHandler? window)
    {
        if (window?.XdgRole?.Toplevel is not { } toplevel)
        {
            return;
        }
        items.Add(Item.TileLeft);
        items.Add(Item.TileRight);
        if (toplevel.Dock != WindowDock.None) items.Add(Item.Restore);
    }

    internal Rect TileChoice(WindowDock side) => side switch
    {
        WindowDock.Left => Row(Item.TileLeft),
        WindowDock.Right => Row(Item.TileRight),
        WindowDock.None => Row(Item.Restore),
        _ => default,
    };

    internal WindowDock? HitTileChoice(int x, int y) => TileChoice(WindowDock.Left).Contains(x, y) ? WindowDock.Left :
        TileChoice(WindowDock.Right).Contains(x, y) ? WindowDock.Right :
        TileChoice(WindowDock.None).Contains(x, y) ? WindowDock.None : null;

    internal bool HitStartup(int x, int y) => Row(Item.Startup).Contains(x, y);
    internal bool HitStartFullscreen(int x, int y) => Row(Item.StartFullscreen).Contains(x, y);
    internal Rect EnterFullscreenChoice => Row(Item.EnterFullscreen);
    internal bool HitExitFullscreen(int x, int y) => Row(Item.ExitFullscreen).Contains(x, y);
    internal bool HitRemovePin(int x, int y) => RemovePinId is not null && Row(Item.Pin).Contains(x, y);
    internal bool HitAddPin(int x, int y) => AddPinId is not null && Row(Item.Pin).Contains(x, y);
    internal bool HitQuit(int x, int y) => Row(Item.Quit).Contains(x, y);

    internal Rect HoverBounds((int X, int Y) pointer) => Rows()
        .FirstOrDefault(entry => entry.Item != Item.Separator && entry.Bounds.Contains(pointer.X, pointer.Y)).Bounds;

    private Rect Row(Item item) => Rows().FirstOrDefault(entry => entry.Item == item).Bounds;

    private static int HeightOf(Item item) => item == Item.Separator ? SeparatorHeight : RowHeight;

    private IEnumerable<(Item Item, Rect Bounds)> Rows()
    {
        var y = Bounds.Y;
        foreach (var item in Items)
        {
            var height = HeightOf(item);
            yield return (item, new Rect(Bounds.X, y, Bounds.W, height));
            y += height;
        }
    }

    internal void Draw(Span<byte> pixels, int stride, int scale, (int X, int Y)? pointer)
    {
        var clipW = stride / 4;
        var clipH = pixels.Length / stride;
        Chrome.FillRoundedRect(pixels, clipW, clipH, stride, Bounds, 10, 0xFF4B4D56, scale);
        var inset = new Rect(Bounds.X + 1, Bounds.Y + 1, Bounds.W - 2, Bounds.H - 2);
        Chrome.FillRoundedRect(pixels, clipW, clipH, stride, inset, 9, 0xFF23242A, scale);
        foreach (var (item, row) in Rows())
        {
            if (item == Item.Separator)
            {
                var line = new Rect(row.X + 12, row.Y + row.H / 2, row.W - 24, 1);
                Chrome.FillRoundedRect(pixels, clipW, clipH, stride, line, 0, 0xFF4B4D56, scale);
                continue;
            }
            DrawRow(pixels, stride, scale, row, Label(item), pointer);
            if ((item == Item.Startup && StartsAtLogin) || (item == Item.StartFullscreen && StartsFullscreen))
            {
                PowerIcons.Draw(pixels, clipW, clipH, stride, PowerGlyph.Check,
                    row.X + row.W - 16, row.Y + row.H / 2, 0xFF7BB7FF, scale, 16);
            }
        }
    }

    private string Label(Item item) => item switch
    {
        Item.Move => "Move to This Screen",
        Item.TileLeft => "Tile Left",
        Item.TileRight => "Tile Right",
        Item.Restore => "Restore Full Width",
        Item.Pin => RemovePinId is not null ? "Remove from Taskbar" : "Pin to taskbar",
        Item.Startup => "Start at Login",
        Item.StartFullscreen => "Start in Fullscreen",
        Item.EnterFullscreen => "Enter Fullscreen",
        Item.ExitFullscreen => "Exit Fullscreen",
        Item.Close => CloseWindows.Length == 1 ? "Close Window" : "Close All Windows",
        Item.Quit => "Quit",
        Item.Reload => "Reload Taskbar",
        _ => throw new ArgumentOutOfRangeException(nameof(item)),
    };

    private static void DrawRow(Span<byte> pixels, int stride, int scale, Rect row, string label, (int X, int Y)? pointer)
    {
        var clipW = stride / 4;
        var clipH = pixels.Length / stride;
        var hovered = pointer is { } point && row.Contains(point.X, point.Y);
        const uint hoverColor = 0xFF41434C;
        if (hovered)
        {
            Chrome.FillRoundedRect(pixels, clipW, clipH, stride,
                new Rect(row.X + 3, row.Y + 3, row.W - 6, row.H - 6), 7, hoverColor, scale);
        }
        var y = ShellText.InkCenteredY(label, ShellText.BarEm, row, scale);
        ShellText.DrawText(pixels, clipW, clipH, stride, label, (row.X + 12) * scale, y, 0xFFF4F4F5, ShellText.BarEm, scale);
    }
}
