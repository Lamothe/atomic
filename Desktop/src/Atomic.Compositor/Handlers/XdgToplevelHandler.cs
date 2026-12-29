using System.Net.Sockets;
using Atomic.Desktop.Protocol;
using Atomic.Desktop.Server;

namespace Atomic.Desktop.Compositor;

internal enum WindowDock { None, Left, Right }

/// <summary>
/// Handles <c>xdg_toplevel</c>: the window's identity (title, app id) and
/// its state requests. Ordinary windows fill the work area or dock to a half.
/// Dialogs and fixed-size utility windows open at their natural size.
/// </summary>
internal sealed class XdgToplevelHandler : IRequestHandler, IXdgRoleObject
{
    private static readonly HashSet<uint> ValidResizeEdges = [0, 1, 2, 4, 5, 6, 8, 9, 10];

    private readonly XdgSurfaceHandler _surface;
    private ClientSession? _session;
    private ServerObject? _self;
    private XdgToplevelHandler? _parent;
    private bool _capabilitiesSent;
    private volatile bool _fullscreen;
    private bool _checkedInitialFullscreen;
    private volatile WindowDock _dock;
    private XdgDecoration? _decoration;
    private ServerObject? _decorationResource;
    private bool _serverDecorated;
    private int _minWidth;
    private int _minHeight;
    private int _maxWidth;
    private int _maxHeight;
    private (int MinWidth, int MinHeight, int MaxWidth, int MaxHeight) _sizeLimits;
    private volatile Resize? _resize;
    private (int X, int Y)? _dialogPosition;
    private Move? _move;

    private sealed record Move((int X, int Y) Start, (int X, int Y) Pointer);

    private sealed record Resize(uint Edges, Rect Start, (int X, int Y) Pointer, int Width, int Height, bool Active)
    {
        internal bool Left => (Edges & 4) != 0;
        internal bool Right => (Edges & 8) != 0;
        internal bool Top => (Edges & 1) != 0;
        internal bool Bottom => (Edges & 2) != 0;
    }

    public XdgToplevelHandler(XdgSurfaceHandler surface)
    {
        _surface = surface;
    }

    /// <summary>The window title, for the shell (M7).</summary>
    internal string Title { get; private set; } = "";

    /// <summary>The app id, for the shell (M7).</summary>
    internal string AppId { get; private set; } = "";

    // The login prompt is a standalone GTK toplevel, with its own app ID.
    private bool IsKeyringPrompt => AppId is "gcr-prompter" or "org.gnome.keyring.SystemPrompter" or "org.gnome.keyring.PrivatePrompter";

    // Toolkits can present a utility window (such as a toast) as an independent xdg_toplevel.
    // Only matching, positive limits in both dimensions identify a fixed-size window.
    private bool HasFixedSize
    {
        get
        {
            var (minWidth, minHeight, maxWidth, maxHeight) = _sizeLimits;
            return minWidth > 0 && minWidth == maxWidth && minHeight > 0 && minHeight == maxHeight;
        }
    }

    // Shell prompts can be standalone Wayland windows with their own app ID.
    private bool UsesNaturalSize => IsKeyringPrompt || (!_fullscreen &&
        (HasFixedSize || _parent is { IsMapped: true } || AppId is "zenity" or "org.gnome.Zenity" or
            "org.atomic.Uninstall" or "org.atomic.GtaViPicker" or ShellDialog.AppId or "xdg-desktop-portal-gtk"));

    /// <summary>Whether the window holds keyboard focus (xdg state 4, activated).</summary>
    internal bool Activated { get; set; }

    internal SurfaceHandler Surface => _surface.Surface;

    internal bool IsMapped => _surface.IsMapped;

    internal XdgToplevelHandler? Parent => _parent is { IsMapped: true } parent ? parent : null;

    internal void ParentUnmapped(XdgToplevelHandler parent)
    {
        if (_parent == parent)
        {
            _parent = parent.Parent;
            _surface.ReflowAndConfigure();
        }
    }

    internal WindowDock Dock => _dock;

    internal bool IsFullscreen => _fullscreen;

    internal bool CanToggleFullscreen => _fullscreen || CanStartFullscreen;

    private bool CanStartFullscreen => _parent is null && !UsesNaturalSize;

    internal bool ApplyInitialFullscreen()
    {
        if (_checkedInitialFullscreen || string.IsNullOrWhiteSpace(AppId))
            return false;
        _checkedInitialFullscreen = true;
        var shell = _surface.Scene.Shell;
        if (_fullscreen || !CanStartFullscreen || shell?.LaunchPreferences is not { } preferences ||
            !preferences.StartsFullscreen(AppId, shell.Pinned, shell.FindPinDesktopId))
            return false;
        _fullscreen = true;
        return true;
    }

    internal void SetFullscreen(bool fullscreen) => Surface.WithScene(_ =>
    {
        _fullscreen = fullscreen;
        _surface.ReflowAndConfigure();
    });

    internal bool CanDock => _surface.Scene.Shell is not null && !_fullscreen && !UsesNaturalSize &&
        _surface.WorkArea.Width >= 2 * WindowChrome.MinimumWidth;

    internal bool HasTitleBar => ShowsTitleBar(_serverDecorated);

    private bool ShowsTitleBar(bool decorated) => decorated && !_fullscreen && _surface.WorkArea.Height > WindowChrome.TitleBarHeight;

    internal XdgDecoration? RequestedServerDecoration => _decoration is { WantsServerSide: true } decoration ? decoration : null;

    internal bool ApplyDecoration(XdgDecoration? decoration)
    {
        var serverDecorated = decoration is not null && decoration == _decoration;
        var changed = _serverDecorated != serverDecorated;
        _serverDecorated = serverDecorated;
        return changed;
    }

    internal void AddDecoration(XdgDecoration decoration, ServerObject resource) => SetDecorationPreference(() =>
    {
        if (_decoration is not null)
        {
            throw new ProtocolErrorException(resource.Id, 1, "toplevel already has a decoration object");
        }
        if (_surface.HasCommittedBuffer)
        {
            throw new ProtocolErrorException(resource.Id, 0, "decoration created after a buffer commit");
        }

        _decoration = decoration;
        _decorationResource = resource;
    });

    internal void RemoveDecoration() => SetDecorationPreference(() =>
    {
        _decoration = null;
        _decorationResource = null;
    });

    internal void SetDecorationPreference(Action change) => _surface.UpdateDecoration(change);

    internal void SetDock(WindowDock dock)
    {
        _dock = dock;
        _surface.ReflowAndConfigure();
    }

    internal void ResetWindowMode()
    {
        _fullscreen = false;
        _dock = WindowDock.None;
        _resize = null;
        _move = null;
        _dialogPosition = null;
        _minWidth = _minHeight = _maxWidth = _maxHeight = 0;
        _sizeLimits = default;
        _serverDecorated = false;
        _decoration?.Reset();
    }

    internal void Bind(ClientSession session, ServerObject self)
    {
        _session = session;
        _self = self;
    }

    public void HandleRequest(ClientSession session, ServerObject target, DecodedMessage request)
    {
        var description = HandlerSupport.Require(target, request);
        switch (description.Name)
        {
            case "destroy":
                if (_decorationResource is { } decoration)
                {
                    throw new ProtocolErrorException(decoration.Id, 2, "decoration must be destroyed before the toplevel");
                }
                _surface.OnRoleDestroyed();
                session.DestroyObject(target);
                break;

            case "set_parent":
            {
                var usedNaturalSize = UsesNaturalSize;
                var parentId = request.Arguments[0].AsObject();
                if (parentId == 0)
                {
                    Surface.WithScene(scene => SetParent(null, scene));
                }
                else
                {
                    if (!session.TryGetObject(parentId, out var parent) || parent.Handler is not XdgToplevelHandler toplevel || IsSelfOrAncestor(toplevel))
                    {
                        throw new ProtocolErrorException(target.Id, XdgErrors.InvalidParent, $"invalid toplevel parent {parentId}");
                    }

                    if (!Scene.AttachToParent(Surface, toplevel.Surface, scene => SetParent(toplevel, scene),
                        requireMappedParent: true))
                    {
                        Surface.WithScene(scene => SetParent(null, scene));
                    }
                }

                if (usedNaturalSize != UsesNaturalSize)
                {
                    Surface.WithScene(_ => _surface.ReflowAndConfigure());
                }
                break;
            }

            case "set_title":
                Title = request.Arguments[0].AsNullableString() ?? "";
                _surface.MarkSceneDirty();
                break;

            case "set_app_id":
            {
                Surface.WithScene(_ =>
                {
                    var usedNaturalSize = UsesNaturalSize;
                    AppId = request.Arguments[0].AsNullableString() ?? "";
                    var startsFullscreen = _surface.InitialConfigureSent && ApplyInitialFullscreen();
                    if (startsFullscreen || usedNaturalSize != UsesNaturalSize)
                    {
                        _surface.ReflowAndConfigure();
                    }

                    _surface.MarkSceneDirty();
                });
                break;
            }

            case "show_window_menu":
                ShowWindowMenu(session, request.Arguments[0].AsObject(), request.Arguments[1].AsUInt32(),
                    request.Arguments[2].AsInt32(), request.Arguments[3].AsInt32());
                break;

            case "move":
                StartClientDialogDrag(session, request.Arguments[0].AsObject(), request.Arguments[1].AsUInt32(), resizeEdge: null);
                break;

            case "resize":
            {
                var edge = request.Arguments[2].AsUInt32();
                if (!ValidResizeEdges.Contains(edge))
                {
                    throw new ProtocolErrorException(target.Id, XdgErrors.InvalidResizeEdge, $"invalid resize edge {edge}");
                }

                if (edge != 0)
                    StartClientDialogDrag(session, request.Arguments[0].AsObject(), request.Arguments[1].AsUInt32(), edge);
                break;
            }

            case "set_max_size":
            {
                var width = request.Arguments[0].AsInt32();
                var height = request.Arguments[1].AsInt32();
                ValidateSizeHint(target, width, height);
                _maxWidth = width;
                _maxHeight = height;
                break;
            }

            case "set_min_size":
            {
                var width = request.Arguments[0].AsInt32();
                var height = request.Arguments[1].AsInt32();
                ValidateSizeHint(target, width, height);
                _minWidth = width;
                _minHeight = height;
                break;
            }

            case "set_maximized":
            case "unset_maximized":
                // The shell controls whether the window is maximised or docked.
                _surface.SendStateConfigure();
                break;

            case "set_fullscreen":
            case "unset_fullscreen":
                // There is one output, so it is used for any fullscreen request.
                SetFullscreen(description.Name == "set_fullscreen");
                break;

            case "set_minimized":
                // Compositor-side hide; the taskbar is the way back (the
                // protocol has no "unminimize" request).
                _surface.Minimize();
                break;

            default:
                throw new ProtocolErrorException(target.Id, ClientSession.ErrorInvalidMethod, $"unhandled request '{description.Name}'");
        }
    }

    /// <summary>Sends the window state and the size chosen by the window policy.</summary>
    public void SendRoleConfigure()
    {
        if (!_capabilitiesSent && _self!.Version >= 5)
        {
            _capabilitiesSent = true;
            _session!.SendEvent(_self, "wm_capabilities",
                WireArgument.Array(_surface.Scene.Shell is not null
                    ? [.. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(3u), .. BitConverter.GetBytes(4u)]
                    : [.. BitConverter.GetBytes(3u), .. BitConverter.GetBytes(4u)]));
        }

        _decoration?.Configure();
        var hasTitleBar = ShowsTitleBar(RequestedServerDecoration is not null);
        var bounds = ContentBounds(hasTitleBar);
        var states = new List<byte>();
        if (UsesNaturalSize)
        {
            var resize = _resize;
            bounds = resize is not null ? new Rect(0, 0, resize.Width, resize.Height) : default;
            if (resize is { Active: true })
                states.AddRange(BitConverter.GetBytes(3u));
        }
        else if (!CanDock || _dock == WindowDock.None)
        {
            // xdg_toplevel.state: fullscreen = 2, maximized = 1.
            states.AddRange(BitConverter.GetBytes(_fullscreen ? 2u : 1u));
        }
        else if (_self!.Version >= 2)
        {
            // The tile abuts the tiling grid on all four edges.
            foreach (var edge in new[] { 5u, 6u, 7u, 8u })
            {
                states.AddRange(BitConverter.GetBytes(edge));
            }
        }
        if (Activated)
        {
            states.AddRange(BitConverter.GetBytes(4u));
        }

        _session!.SendEvent(_self!, "configure", WireArgument.Int32(bounds.W), WireArgument.Int32(bounds.H), WireArgument.Array([.. states]));
    }

    /// <summary>
    /// Places normal windows below the title bar and keeps floating windows within the work area.
    /// </summary>
    public (int Width, int Height, (int X, int Y)? Corner) GetPlacement(SurfaceHandler surface, (int X, int Y, int Width, int Height) geometry)
    {
        if (UsesNaturalSize)
        {
            var area = DialogArea;
            var factor = Math.Min(1d, Math.Min(area.W / (double)Math.Max(1, geometry.Width),
                area.H / (double)Math.Max(1, geometry.Height)));
            var width = Math.Max(1, (int)(geometry.Width * factor));
            var height = Math.Max(1, (int)(geometry.Height * factor));
            var position = _dialogPosition ?? (area.X + (area.W - width) / 2, area.Y + (area.H - height) / 2);
            if (_resize is { } resize)
            {
                // Use the size the client actually committed. A terminal, for example,
                // may round the requested size to a whole number of cells.
                position = (resize.Left ? resize.Start.X + resize.Start.W - width : resize.Start.X,
                    resize.Top ? resize.Start.Y + resize.Start.H - height : resize.Start.Y);
            }

            return (width, height, ClampPosition(position, area, width, height));
        }

        var hasTitleBar = HasTitleBar;
        var bounds = ContentBounds(hasTitleBar);
        return (bounds.W, bounds.H, hasTitleBar || (CanDock && _dock != WindowDock.None) ? (bounds.X, bounds.Y) : null);
    }

    private Rect DialogArea => ContentBounds(HasTitleBar);

    private bool CanDragDialog => UsesNaturalSize && !_fullscreen && Surface.IsInputVisible && Surface.XdgRole?.Toplevel == this;

    private bool CanStartDialogDrag => CanDragDialog && _move is null && _resize is not { Active: true };

    private void ShowWindowMenu(ClientSession session, uint seatId, uint serial, int x, int y)
    {
        if (!session.TryGetObject(seatId, out var bound) || bound.Handler is not SeatHandler seat)
            return;

        Surface.WithScene(scene =>
        {
            if (HasTitleBar || scene.Seat != seat.State || !seat.State.CanShowWindowMenu(Surface, session, serial))
                return;

            scene.OpenWindowMenu(Surface, Surface.ScenePoint(x, y));
        });
    }

    private void StartClientDialogDrag(ClientSession session, uint seatId, uint serial, uint? resizeEdge)
    {
        if (!session.TryGetObject(seatId, out var bound) || bound.Handler is not SeatHandler seat)
            return;

        Surface.WithScene(scene =>
        {
            var cursor = scene.Cursor;
            if (!CanStartDialogDrag || (resizeEdge is not null && HasFixedSize) ||
                seat.State.TryGrabDialogDrag(this, session, serial, cursor) is not { } pointer)
                return;

            var (x, y, width, height) = Surface.Visible;
            if (resizeEdge is { } edge)
            {
                _dialogPosition = null;
                _resize = new Resize(edge, new Rect(x, y, width, height), pointer, width, height, Active: true);
                SendResizeConfigure();
            }
            else
            {
                var move = new Move((x, y), pointer);
                _move = move;
                MoveDialog(scene, move, cursor);
            }
        });
    }

    internal bool TryStartTitleBarMove(SeatState seat, int button, (int X, int Y) pointer)
    {
        var started = false;
        Surface.WithScene(_ =>
        {
            if (!HasTitleBar || !CanStartDialogDrag || !seat.TryGrabTitleBarDrag(this, button))
                return;
            var (x, y, _, _) = Surface.Visible;
            _move = new Move((x, y), pointer);
            started = true;
        });
        return started;
    }

    internal void UpdateDialogDrag(Scene scene, (int X, int Y) pointer)
    {
        Surface.WithScene(current =>
        {
            if (current != scene || !CanDragDialog)
                return;
            if (_move is { } move)
            {
                MoveDialog(scene, move, pointer);
                return;
            }
            if (_resize is not { Active: true } resize)
                return;

            var area = DialogArea;
            var start = resize.Start;
            var dx = pointer.X - resize.Pointer.X;
            var dy = pointer.Y - resize.Pointer.Y;
            var (minWidth, minHeight, maxWidth, maxHeight) = _sizeLimits;
            var width = resize.Left
                ? LimitSize(start.W - dx, minWidth, maxWidth, start.X + start.W - area.X)
                : resize.Right ? LimitSize(start.W + dx, minWidth, maxWidth, area.X + area.W - start.X) : start.W;
            var height = resize.Top
                ? LimitSize(start.H - dy, minHeight, maxHeight, start.Y + start.H - area.Y)
                : resize.Bottom ? LimitSize(start.H + dy, minHeight, maxHeight, area.Y + area.H - start.Y) : start.H;
            if (resize.Width == width && resize.Height == height)
                return;

            _resize = resize with { Width = width, Height = height };
            SendResizeConfigure();
        });
    }

    internal void FinishDialogDrag()
    {
        Surface.WithScene(_ =>
        {
            _move = null;
            if (_resize is { Active: true } resize)
            {
                _resize = resize with { Active = false };
                if (IsMapped && Surface.XdgRole?.Toplevel == this)
                    SendResizeConfigure();
            }
        });
    }

    private void MoveDialog(Scene scene, Move move, (int X, int Y) pointer)
    {
        var (x, y, width, height) = Surface.Visible;
        var offset = (move.Start.X + (pointer.X - move.Pointer.X), move.Start.Y + (pointer.Y - move.Pointer.Y));
        var position = ClampPosition(offset, DialogArea, width, height);
        if (position == (x, y))
            return;

        _resize = null;
        _dialogPosition = position;
        scene.ReflowMovedDialog(Surface);
    }

    private static (int X, int Y) ClampPosition((int X, int Y) position, Rect area, int width, int height) =>
        (Math.Clamp(position.X, area.X, area.X + Math.Max(0, area.W - width)),
            Math.Clamp(position.Y, area.Y, area.Y + Math.Max(0, area.H - height)));

    private void SendResizeConfigure()
    {
        try
        {
            _surface.SendStateConfigure();
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException)
        {
            // The client can disconnect while the pointer is still dragging.
        }
    }

    private static int LimitSize(int value, int minimum, int maximum, int available)
    {
        var limit = Math.Max(1, maximum > 0 ? Math.Min(available, maximum) : available);
        return Math.Clamp(value, Math.Min(limit, Math.Max(1, minimum)), limit);
    }

    private Rect ContentBounds(bool hasTitleBar)
    {
        var area = _surface.Scene.WorkArea;
        if (hasTitleBar)
        {
            area = area with { Y = area.Y + WindowChrome.TitleBarHeight, H = area.H - WindowChrome.TitleBarHeight };
        }

        if (!CanDock)
        {
            return area;
        }

        var leftWidth = area.W / 2;
        return _dock switch
        {
            WindowDock.Left => area with { W = leftWidth },
            WindowDock.Right => area with { X = area.X + leftWidth, W = area.W - leftWidth },
            _ => area,
        };
    }

    /// <summary>Asks the compositor to close the window (M6+ input, M7 shell).</summary>
    internal void Close()
    {
        if (_session is { } session && _self is { } self)
        {
            session.TrySendEvent(self, "close");
        }
    }

    private void SetParent(XdgToplevelHandler? parent, Scene scene)
    {
        if (_parent != parent)
        {
            _parent = parent;
            scene.MarkDirty();
        }
    }

    private bool IsSelfOrAncestor(XdgToplevelHandler candidate)
    {
        for (var current = candidate; current is not null; current = current._parent)
        {
            if (ReferenceEquals(current, this))
            {
                return true;
            }
        }

        return false;
    }

    internal SurfaceHandler RootSurface
    {
        get
        {
            var root = this;
            while (root.Parent is { } parent)
            {
                root = parent;
            }
            return root._surface.Surface;
        }
    }

    private static void ValidateSizeHint(ServerObject target, int width, int height)
    {
        if (width < 0 || height < 0)
        {
            throw new ProtocolErrorException(target.Id, XdgErrors.ToplevelInvalidSize, "size hints must not be negative");
        }
    }

    // Both hints are double-buffered. A pair of requests may temporarily
    // cross while replacing both bounds before a single surface commit.
    internal bool CommitSizeHints()
    {
        if ((_maxWidth != 0 && _minWidth != 0 && _maxWidth < _minWidth)
            || (_maxHeight != 0 && _minHeight != 0 && _maxHeight < _minHeight))
        {
            throw new ProtocolErrorException(_self!.Id, XdgErrors.ToplevelInvalidSize, "maximum size must not be smaller than minimum size");
        }
        var usedNaturalSize = UsesNaturalSize;
        _sizeLimits = (_minWidth, _minHeight, _maxWidth, _maxHeight);
        return usedNaturalSize != UsesNaturalSize;
    }
}
