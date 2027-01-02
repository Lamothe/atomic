using Atomic.Desktop.Compositor.Locking;
using Atomic.Desktop.Server;

using System.Runtime.InteropServices;

namespace Atomic.Desktop.Compositor;

/// <summary>
/// A full-frame overlay drawn instead of the desktop scene: the greeter's
/// login screen. It has no clients underneath and paints every pixel itself
/// (background included), so the scene never composites the desktop or the
/// pointer while one is set.
/// </summary>
internal interface ISceneOverlay
{
    /// <summary>
    /// Paints the whole output. The buffer is physical pixels; the overlay
    /// scales its own logical layout by <paramref name="scale"/>.
    /// </summary>
    void Draw(Span<byte> pixels, int width, int height, int stride, int scale);
}

/// <summary>
/// The compositor's scene: windows in mapping order over the desktop
/// background, shared between client threads and the scanout loop.
/// </summary>
public sealed partial class Scene
{
    private static int _nextLockOrder;
    private readonly int _lockOrder = Interlocked.Increment(ref _nextLockOrder);
    private readonly object _gate = new();
    private readonly List<SurfaceHandler> _surfaces = new();
    private readonly List<XdgPopupHandler> _popupGrabs = new();
    private bool _dirty = true;
    // Synchronized clients can commit indefinitely without a parent commit.
    // Bound retained copies and state-only closures separately for each client.
    internal const long MaxCachedCommitBytes = 128L * 1024 * 1024;
    internal const int MaxCachedCommitCount = 1024;
    // Bound all recursive tree, geometry and cached-commit traversals, including
    // trees assembled bottom-up or reattached with existing descendants.
    internal const int MaxSubsurfaceDepth = 64;
    private sealed class CacheBudget
    {
        internal long Bytes;
        internal int Count;
    }
    private readonly object _cacheGate = new();
    private readonly Dictionary<object, CacheBudget> _cacheBudgets = new();

    /// <summary>The pixels this frame has to repaint (guarded by <see cref="_gate"/>).</summary>
    private readonly DamageTracker _damage = new();

    internal uint? FallbackBackground { get; init; }

    internal bool AnimateShell { get; init; }
    internal volatile bool GpuWindows;
    private ShellTransition _dockSlide;
    private ShellTransition _dashboardFade;
    private const int DashboardOpenMilliseconds = 180;
    private int _dashboardOpacity;
    private long _lastTransitionTick;
    private byte[] _dashboardLayer = [];
    private (Dashboard Owner, int Opening, (int Width, int Height, int Scale) Size)? _dashboardBackdrop;
    private long _dashboardRevision;
    private long _dashboardLayerRevision;
    private long _lastDashboardPaint;
    private (int Width, int Height, int Scale) _dashboardLayerSize;

    /// <summary>Scratch for the parts of a damage region no opaque window covers; render-loop only.</summary>
    private readonly RectList _uncovered = new();
    private readonly Dictionary<SurfaceHandler, int> _idleInhibitors = new();
    private readonly RectList _inhibitorVisible = new();
    private bool _sessionIdleInhibited;

    internal object Gate => _gate;
    internal Scene? OtherDesktop { get; set; }

    internal bool TryMoveWindowHere(SurfaceHandler selected)
    {
        if (OtherDesktop is not { } source || selected.Scene != source || !selected.IsMapped || selected.Gone)
        {
            return false;
        }

        var window = selected.XdgRole?.Toplevel?.RootSurface ?? selected;
        foreach (var task in source.TaskWindows())
        {
            if (BelongsTo(task.Surface, window))
            {
                source.DismissDescendantPopups(task.Surface);
            }
        }
        SurfaceHandler[] moved = [];
        WithBoth(source, this, () =>
        {
            if (selected.Scene != source || !selected.IsMapped || selected.Gone || selected.XdgRole?.Toplevel is null)
            {
                return;
            }

            window = selected.XdgRole.Toplevel.RootSurface;
            moved = source._surfaces.Where(surface => BelongsTo(surface, window)).ToArray();
            foreach (var surface in moved)
            {
                source.TransferSurface(surface, this);
                if (surface.XdgRole is { Toplevel: not null } role && surface.IsMapped)
                {
                    role.Reflow();
                }
            }
            selected.Hidden = false;
            Raise(selected);
            source.MarkDirty();
            MarkDirty();
        });

        foreach (var surface in moved)
        {
            surface.OutputChanged();
        }
        return moved.Length > 0;
    }

    private static bool BelongsTo(SurfaceHandler surface, SurfaceHandler window)
    {
        var main = surface.MainSurface;
        var toplevel = main.XdgRole?.RootToplevelSurface ?? main;
        return ReferenceEquals(toplevel.XdgRole?.Toplevel?.RootSurface ?? toplevel, window);
    }

    private static bool IsInWindowBranch(SurfaceHandler surface, SurfaceHandler window)
    {
        var main = surface.MainSurface;
        var owner = main.XdgRole?.RootToplevelSurface ?? main;
        for (SurfaceHandler? current = owner; current is not null;
            current = current.XdgRole?.Toplevel?.Parent?.Surface)
        {
            if (current == window)
            {
                return true;
            }
        }

        return false;
    }

    internal void ReparentDialogs(XdgToplevelHandler parent)
    {
        lock (_gate)
        {
            foreach (var surface in _surfaces)
            {
                surface.XdgRole?.Toplevel?.ParentUnmapped(parent);
            }
            MarkDirty();
        }
    }

    internal static bool AttachToParent(SurfaceHandler child, SurfaceHandler parent, Action<Scene> attach,
        bool requireMappedParent = false)
    {
        while (true)
        {
            var from = child.Scene;
            var to = parent.Scene;
            SurfaceHandler[] transferred = [];
            var finished = false;
            var attached = false;
            WithBoth(from, to, () =>
            {
                if (child.Scene != from || parent.Scene != to)
                {
                    return;
                }

                finished = true;
                if (requireMappedParent && (!parent.IsMapped || parent.Gone))
                {
                    return;
                }

                var children = from == to ? [] : from._surfaces.Where(surface =>
                    surface.MainSurface == child || IsInWindowBranch(surface, child)).ToArray();
                // Validate the protocol request before changing ownership.
                attach(to);
                if (from != to)
                {
                    foreach (var surface in children)
                    {
                        from.TransferSurface(surface, to);
                        if (surface.XdgRole is { Toplevel: not null } role && surface.IsMapped)
                        {
                            role.Reflow();
                        }
                    }
                    transferred = children;
                    from.MarkDirty();
                    to.MarkDirty();
                }
                attached = true;
            });

            if (finished)
            {
                foreach (var surface in transferred)
                {
                    surface.OutputChanged();
                }
                return attached;
            }
        }
    }

    private void TransferSurface(SurfaceHandler surface, Scene destination)
    {
        _surfaces.Remove(surface);
        destination._surfaces.Add(surface);
        if (_idleInhibitors.Remove(surface, out var count))
        {
            destination._idleInhibitors[surface] = count;
        }
        _popupGrabs.RemoveAll(popup => popup.Surface == surface);
        surface.Scene = destination;
    }

    internal static void WithBoth(Scene a, Scene b, Action action)
    {
        var (first, second) = a._lockOrder <= b._lockOrder ? (a, b) : (b, a);
        lock (first._gate)
        lock (second._gate)
        {
            action();
        }
    }

    internal void AddIdleInhibitor(SurfaceHandler surface)
    {
        lock (_gate)
        {
            _idleInhibitors[surface] = _idleInhibitors.GetValueOrDefault(surface) + 1;
            MarkDirty(DamageRect.Empty);
        }
    }

    internal void RemoveIdleInhibitor(SurfaceHandler surface)
    {
        lock (_gate)
        {
            if (_idleInhibitors.TryGetValue(surface, out var count))
            {
                if (count == 1)
                {
                    _idleInhibitors.Remove(surface);
                }
                else
                {
                    _idleInhibitors[surface] = count - 1;
                }
                MarkDirty(DamageRect.Empty);
            }
        }
    }

    internal void SetSessionIdleInhibited(bool inhibited)
    {
        lock (_gate)
        {
            if (_sessionIdleInhibited != inhibited)
            {
                _sessionIdleInhibited = inhibited;
                MarkDirty(DamageRect.Empty);
            }
        }
    }

    internal bool IdleInhibited()
    {
        lock (_gate)
        {
            if (DesktopLock?.IsLocked == true) return false;
            if (_sessionIdleInhibited)
            {
                return true;
            }

            if (_idleInhibitors.Count == 0)
            {
                return false;
            }

            var output = DamageRect.For(OutputSize.Width, OutputSize.Height);
            var ordered = OrderedSurfaces().ToArray();
            for (var index = ordered.Length - 1; index >= 0; index--)
            {
                var surface = ordered[index];
                if (surface.IsCursorSurface || !_idleInhibitors.ContainsKey(surface))
                {
                    continue;
                }

                _inhibitorVisible.Reset(WindowRect(surface, 1).Intersect(output));
                for (var above = index + 1; above < ordered.Length && _inhibitorVisible.Count > 0; above++)
                {
                    if (IsOpaqueWindow(ordered[above]))
                    {
                        _inhibitorVisible.Subtract(WindowRect(ordered[above], 1));
                    }
                }

                if (_inhibitorVisible.Overflowed || _inhibitorVisible.Count > 0)
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Something on screen changed: the scanout loop composites on the next
    /// wake instead of sleeping. Everything visible funnels through here —
    /// commits, cursor moves, focus, shell state — so an idle desktop does
    /// no rendering work at all.
    /// </summary>
    internal void MarkDirty()
    {
        lock (_gate)
        {
            _dirty = true;
            _damage.MarkFull();
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>
    /// Something changed only inside <paramref name="rect"/>: the loop wakes
    /// and repaints that region instead of the whole output. Callers that
    /// cannot say what changed keep using the no-argument overload, which
    /// means "repaint everything" — over-painting is a cost, under-painting
    /// is a bug.
    /// </summary>
    internal void MarkDirty(in DamageRect rect)
    {
        lock (_gate)
        {
            _dirty = true;
            _damage.Add(rect);
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>
    /// Takes this frame's damage, clipped to an output of the given size.
    /// Zero rects means nothing changed (the loop can skip the frame
    /// entirely); one whole-output rect means everything did.
    /// </summary>
    internal int TakeDamage(int width, int height, Span<DamageRect> destination)
    {
        ExpireMagnify();
        ExpireSpinner();
        Shell?.VolumePopup.Expire();
        lock (_gate)
        {
            AdvanceShellTransitions(width, height);
            if (DesktopLock?.IsLocked != true && Shell?.Screenshot.TakeDamage(width, height, destination) is { } screenshotDamage)
            {
                return screenshotDamage;
            }

            var count = _damage.Take(width, height, destination);
            if (count > 0 && EffectiveOverlay is not null)
            {
                // A full-frame overlay can change more than the cursor footprint
                // on pointer motion. Present one complete draw, not patches from
                // different draws, and record it for both scanout buffers.
                destination[0] = DamageRect.For(width, height);
                return 1;
            }

            if (count == 0 || (count == 1 && destination[0] == DamageRect.For(width, height)) ||
                Shell is not { } shell)
            {
                return count;
            }

            // A client update just outside the glass can change its blurred edge.
            // Include that edge before the scanout records damage for both buffers.
            var scale = Math.Max(1, Scale);
            var dock = DamageRect.Empty;
            var panel = DamageRect.Empty;
            var audioPanel = false;
            if (shell is { DockOnScreen: true, LastBarLayout: { } layout })
            {
                dock = layout.Bounds.ToDamage(scale);
                if (shell.FloatingSettings is { } settings)
                {
                    panel = shell.FloatingSettingsBounds(settings, layout, width / scale, height / scale).ToDamage(scale);
                    audioPanel = ReferenceEquals(settings, shell.OutputAudio);
                }
            }
            var keyboard = shell.Keyboard.IsOpen
                ? shell.Keyboard.Layout(width / scale, height / scale).Bounds.ToDamage(scale) : DamageRect.Empty;
            var volume = shell.VolumePopup.TryGetLevel(out _)
                ? shell.Taskbar.VolumePopupRenderer.Bounds(width / scale, height / scale).ToDamage(scale) : DamageRect.Empty;
            if (dock.IsEmpty && panel.IsEmpty && keyboard.IsEmpty && volume.IsEmpty)
            {
                return count;
            }
            for (var i = 0; i < count; i++)
            {
                var spread = destination[i].Inflate(FrostedGlass.BlurRadius * scale);
                // Dock drawing advances all hover animations together. Repaint
                // the whole dock so the scanout cannot mix two animation steps.
                var taskbarSpread = spread.Inflate(DesktopBackdropBlur.LogicalReach * scale);
                var dockDamage = taskbarSpread.Intersects(dock) ? dock : DamageRect.Empty;
                var panelDamage = (audioPanel ? taskbarSpread : spread).Intersect(panel);
                _damage.Add(destination[i].Union(dockDamage).Union(panelDamage)
                    .Union(spread.Intersect(keyboard)).Union(taskbarSpread.Intersect(volume)));
            }

            return _damage.Take(width, height, destination);
        }
    }

    /// <summary>
    /// Advances the launch spinner before the frame takes its damage: a
    /// rotation step or a resolved launch is a picture change, and the
    /// spinner dirties whatever it changed.
    /// </summary>
    private void ExpireSpinner() => Shell?.Spinner.Advance();

    /// <summary>
    /// Waits until the scene is dirty or <paramref name="maxWait"/> passes
    /// (bound for clock ticks). Returns false when the token is cancelled.
    /// Consumes the dirty flag; a change arriving during the subsequent
    /// render re-arms it and the next frame picks it up.
    /// </summary>
    internal bool WaitForDirty(TimeSpan maxWait, CancellationToken token)
    {
        // Cancellation must end the wait promptly: the token itself pulses
        // the gate, so the loop below re-checks it on every wake.
        using var wake = token.Register(() =>
        {
            lock (_gate)
            {
                Monitor.PulseAll(_gate);
            }
        });

        lock (_gate)
        {
            while (!_dirty)
            {
                if (token.IsCancellationRequested)
                {
                    return false;
                }

                if (!Monitor.Wait(_gate, maxWait))
                {
                    break;
                }
            }

            _dirty = false;
            return !token.IsCancellationRequested;
        }
    }

    /// <summary>Registers a surface; it gets its position in the cascade.</summary>
    internal void Register(SurfaceHandler surface)
    {
        lock (_gate)
        {
            surface.Position = Cascade(_surfaces.Count);
            _surfaces.Add(surface);

            // Joining, leaving and restacking change what is on screen in
            // ways the scene cannot name: damage the whole output. A wake
            // with no damage would otherwise paint nothing and leave the
            // departed window's pixels up (see MarkDirty).
            _damage.MarkFull();
            _dirty = true;
            Monitor.PulseAll(_gate);
        }
    }

    internal void Remove(SurfaceHandler surface)
    {
        surface.WithScene(scene =>
        {
            // Gone first: a stale hit-test reference must not be re-focused.
            surface.Gone = true;
            scene.DetachTree(surface);
            scene._surfaces.Remove(surface);
            scene._idleInhibitors.Remove(surface);
            scene._popupGrabs.RemoveAll(popup => ReferenceEquals(popup.Surface, surface));
            scene.MarkDirty();
        });

        // Destroy paths only: the surface id is dying or gone, so focus is
        // cleared without leave events (they would name a dead object).
        surface.Scene.Seat?.OnSurfaceHidden(surface, canSendLeave: false);
    }

    internal void AddSubsurface(ClientSession session, Atomic.Desktop.Server.ServerObject target, uint id, SurfaceHandler child, SurfaceHandler parent)
    {
        lock (_gate)
        {
            if (child.HasAnyRole && child.Subsurface is not { IsDefunct: true })
            {
                throw new Atomic.Desktop.Server.ProtocolErrorException(target.Id, 0, "surface already has a role");
            }

            var parentDepth = 0;
            for (SurfaceHandler? ancestor = parent; ancestor is not null; ancestor = ancestor.Subsurface?.Parent)
            {
                if (ancestor == child)
                {
                    throw new Atomic.Desktop.Server.ProtocolErrorException(target.Id, 1, "invalid subsurface parent");
                }
                parentDepth++;
            }

            // PendingChildren includes descendants not yet published by a commit.
            // Count them too: a role can be attached after its subtree exists.
            var pending = new Stack<(SurfaceHandler Surface, int Depth)>();
            pending.Push((child, parentDepth));
            while (pending.TryPop(out var item))
            {
                if (item.Depth > MaxSubsurfaceDepth)
                {
                    throw new Atomic.Desktop.Server.ProtocolErrorException(1, ClientSession.ErrorNoMemory, "subsurface depth limit exceeded");
                }
                foreach (var descendant in item.Surface.PendingChildren)
                {
                    if (descendant != item.Surface)
                    {
                        pending.Push((descendant, item.Depth + 1));
                    }
                }
            }

            var role = new SubsurfaceHandler(child, parent);
            HandlerSupport.CreateChild(session, target, "wl_subsurface", role, id);
            child.AssignSubsurface(role);
            EnsureStack(parent);
            parent.PendingChildren.Add(child);
        }
    }

    private static void EnsureStack(SurfaceHandler surface)
    {
        if (surface.PendingChildren.Count == 0)
        {
            surface.PendingChildren.Add(surface);
            surface.Children.Add(surface);
        }
    }

    internal void SetSubsurfacePosition(SubsurfaceHandler role, (int X, int Y) position)
    {
        lock (_gate) { role.PendingPosition = position; }
    }

    internal void RestackSubsurface(SubsurfaceHandler role, SurfaceHandler reference, bool above, Atomic.Desktop.Server.ServerObject target)
    {
        lock (_gate)
        {
            var parent = role.Parent;
            if (parent is null || reference == role.Surface || !parent.PendingChildren.Contains(reference))
            {
                throw new Atomic.Desktop.Server.ProtocolErrorException(target.Id, 0, "not a parent or sibling");
            }

            parent.PendingChildren.Remove(role.Surface);
            var index = parent.PendingChildren.IndexOf(reference);
            parent.PendingChildren.Insert(index + (above ? 1 : 0), role.Surface);
        }
    }

    internal void SetSubsurfaceSync(SubsurfaceHandler role, bool sync)
    {
        lock (_gate)
        {
            role.Sync = sync;
            FlushDesynchronised(role.Surface);
        }
    }

    private void FlushDesynchronised(SurfaceHandler surface)
    {
        if (surface.Subsurface is { EffectiveSync: false })
        {
            foreach (var commit in TakeCached(surface)) { commit.Apply(); }
        }

        foreach (var child in surface.PendingChildren.ToArray())
        {
            if (child != surface) { FlushDesynchronised(child); }
        }
    }

    /// <summary>Called after a toplevel's first buffer is visible, outside the scene lock.</summary>
    internal Action<SurfaceHandler>? ToplevelMapped { get; set; }

    internal void ApplySurfaceCommit(SurfaceHandler surface, CachedSurfaceCommit content)
    {
        lock (_gate)
        {
            var stack = surface.PendingChildren.ToArray();
            var positions = stack.Where(child => child != surface && child.Subsurface?.Parent == surface)
                .Select(child => (Role: child.Subsurface!, Position: child.Subsurface!.PendingPosition)).ToArray();
            var childCommits = stack.Where(child => child != surface && child.Subsurface?.EffectiveSync == true)
                .SelectMany(TakeCached).ToArray();
            var role = surface.Subsurface;
            void Cancel()
            {
                content.Cancel();
                foreach (var child in childCommits) { child.Cancel(); }
            }
            void Apply()
            {
                if (surface.Gone || (role is not null && (role.IsDefunct || surface.Subsurface != role)))
                {
                    Cancel();
                    return;
                }
                var treeChanged = !surface.Children.SequenceEqual(stack.Where(child => child == surface || child.Subsurface?.Parent == surface))
                    || positions.Any(item => item.Role.Parent == surface && item.Role.Position != item.Position);
                content.Apply();
                surface.Children.Clear();
                surface.Children.AddRange(stack.Where(child => child == surface || child.Subsurface?.Parent == surface));
                foreach (var (childRole, position) in positions)
                {
                    if (childRole.Parent == surface) { childRole.Position = position; }
                }
                foreach (var child in childCommits) { child.Apply(); }
                if (treeChanged) { surface.Scene.MarkDirty(); }
            }

            if (surface.Subsurface is { EffectiveSync: true })
            {
                // Cached closures can outlive a detached tree and be nested again
                // after reattachment, so bound their depth independently.
                var commitDepth = 1 + childCommits.Select(commit => commit.Depth).DefaultIfEmpty(0).Max();
                if (commitDepth > MaxSubsurfaceDepth)
                {
                    Cancel();
                    throw new Atomic.Desktop.Server.ProtocolErrorException(1, ClientSession.ErrorNoMemory, "synchronized commit depth limit exceeded");
                }
                // Unbound surfaces are used by unit tests; group them by their tree.
                var owner = (object?)surface.Session ?? surface.MainSurface;
                var home = surface.HomeScene;
                CacheBudget? budget;
                lock (home._cacheGate)
                {
                    if (!home._cacheBudgets.TryGetValue(owner, out budget))
                    {
                        budget = new CacheBudget();
                        home._cacheBudgets.Add(owner, budget);
                    }
                    if (budget.Count >= MaxCachedCommitCount || content.CopiedBytes > MaxCachedCommitBytes - budget.Bytes)
                    {
                        budget = null;
                    }
                    else
                    {
                        budget.Count++;
                        budget.Bytes += content.CopiedBytes;
                    }
                }
                if (budget is null)
                {
                    Cancel();
                    throw new Atomic.Desktop.Server.ProtocolErrorException(1, ClientSession.ErrorNoMemory, "synchronized commit cache limit exceeded");
                }
                void Release()
                {
                    lock (home._cacheGate)
                    {
                        budget.Count--;
                        budget.Bytes -= content.CopiedBytes;
                        if (budget.Count == 0) { home._cacheBudgets.Remove(owner); }
                    }
                }
                surface.CachedCommits.Add(new CachedSurfaceCommit(
                    () => { Release(); Apply(); }, () => { Release(); Cancel(); }, Depth: commitDepth));
            }
            else { Apply(); }
        }
    }

    private static CachedSurfaceCommit[] TakeCached(SurfaceHandler surface)
    {
        var actions = surface.CachedCommits.ToArray();
        surface.CachedCommits.Clear();
        return actions;
    }

    internal void RemoveSubsurface(SubsurfaceHandler role)
    {
        lock (_gate)
        {
            // Clear descendant focus while the ancestry is still intact.
            role.Surface.UnmapContent();
            if (role.Parent is { } parent)
            {
                parent.Children.Remove(role.Surface);
                parent.PendingChildren.Remove(role.Surface);
            }
            role.Parent = null;
            role.Surface.DiscardCachedCommits();
            FlushDesynchronised(role.Surface);
            MarkDirty();
        }
    }

    internal void DetachTree(SurfaceHandler surface)
    {
        lock (_gate)
        {
            foreach (var child in surface.PendingChildren.ToArray())
            {
                if (child != surface && child.Subsurface is { } role) { RemoveSubsurface(role); }
            }
        }
    }

    private IEnumerable<SurfaceHandler> OrderedSurfaces()
    {
        // Both transient toplevels and popups stack above their owners,
        // regardless of when their wl_surface was created.
        var children = _surfaces
            .Select(surface => (Surface: surface, Parent: StackParent(surface)))
            .Where(item => item.Parent is not null)
            .ToLookup(item => item.Parent!, item => item.Surface);
        var pending = new Stack<SurfaceHandler>();
        for (var index = _surfaces.Count - 1; index >= 0; index--)
        {
            var surface = _surfaces[index];
            if (surface.Subsurface is null && StackParent(surface) is null)
            {
                pending.Push(surface);
            }
        }

        while (pending.TryPop(out var surface))
        {
            if (surface.Gone || !surface.IsMapped || surface.Hidden)
            {
                continue;
            }

            foreach (var item in OrderedTree(surface)) { yield return item; }
            foreach (var child in children[surface].Reverse()) { pending.Push(child); }
        }
    }

    internal static SurfaceHandler? StackParent(SurfaceHandler surface) =>
        surface.XdgRole?.PopupParent?.Surface ?? surface.XdgRole?.Toplevel?.Parent?.Surface;

    private static IEnumerable<SurfaceHandler> OrderedTree(SurfaceHandler surface)
    {
        if (surface.Gone || !surface.IsMapped || surface.Hidden) { yield break; }
        if (surface.Children.Count == 0) { yield return surface; yield break; }
        foreach (var child in surface.Children)
        {
            if (child == surface) { yield return surface; }
            else { foreach (var item in OrderedTree(child)) { yield return item; } }
        }
    }

    /// <summary>The logical workspace after applying the requested output scale.</summary>
    internal (int Width, int Height) OutputSize { get; set; } = (1920, 1080);

    /// <summary>The physical output dimensions used to look up the cover-fitted wallpaper.</summary>
    internal (int Width, int Height)? WallpaperSize { get; init; }

    /// <summary>
    /// Integer raster pixels per logical pixel. The scanout may downsample
    /// this raster to the requested fractional scale.
    /// </summary>
    internal int Scale { get; set; } = 1;
    internal int? PresentationScalePercent { get; set; }
    internal int OutputScalePercent => PresentationScalePercent ?? Math.Max(1, Scale) * 100;

    /// <summary>Reflow the desktop without destroying the windows or changing the DRM mode.</summary>
    internal void SetOutputScale(OutputScale scale, (int Width, int Height) logicalSize, (int X, int Y) pointer,
        Action notifyOutput)
    {
        SurfaceHandler[] surfaces;
        lock (_gate)
        {
            OutputSize = logicalSize;
            Scale = scale.RasterScale;
            PresentationScalePercent = scale.Percent;
            CancelFullscreenControlsReveal();
            _cursor = pointer;
            _dashboardBackdrop = null;
            if (Shell is { } shell)
            {
                shell.LastBarLayout = null;
                shell.DockMenu = null;
                shell.TaskbarPress = null;
                shell.Settings.PointerReleased();
                shell.Screenshot.Cancel();
                shell.Dashboard.OutputScaleChanged(logicalSize.Width, logicalSize.Height);
                shell.UpdateDockReveal(pointer.Y, logicalSize.Height);
            }
            surfaces = OrderedSurfaces().ToArray();
            foreach (var surface in surfaces)
            {
                if (surface.IsMapped && surface.XdgRole is { } role) role.Reflow();
            }
            MarkDirty();
        }
        // The new logical size must reach clients before their surface configures.
        notifyOutput();
        foreach (var surface in surfaces) surface.OutputChanged();
    }

    /// <summary>Where windows live: the output minus the taskbar band.</summary>
    internal Rect WorkArea => new(0, 0, OutputSize.Width, OutputSize.Height);

    /// <summary>
    /// The greeter's login screen, when this scene belongs to a greeter. A
    /// full-screen overlay owns every pixel, so a partial damage region still
    /// produces a complete frame (see <see cref="RenderRegion"/>).
    /// </summary>
    internal ISceneOverlay? Overlay { get; set; }
    internal ISceneOverlay? LockScreen { get; set; }
    internal DesktopLock? DesktopLock { get; set; }
    private ISceneOverlay? EffectiveOverlay => DesktopLock?.IsLocked == true ? LockScreen : Overlay;

    /// <summary>The desktop shell, when one is wired in (taskbar and settings panel).</summary>
    internal Shell? Shell
    {
        get => _shell;
        set
        {
            _shell = value;
            if (value is not null)
            {
                value.DockSlideOffset = AnimateShell ? Atomic.Desktop.Compositor.Shell.BarHeight : 0;
                // Dashboard Audio can supply the visible settings panel, but the taskbar
                // still uses its own panel's callback to redraw weather and icons.
                value.Taskbar.Settings.Dirty = MarkDirty;
                value.Settings.Dirty = MarkDirty;
                value.OutputAudio.Dirty = MarkDirty;
                value.Dashboard.Dirty = () =>
                {
                    Interlocked.Increment(ref _dashboardRevision);
                    MarkDirty();
                };
                value.Notifications.Dirty = MarkDirty;
                value.VolumePopup.Now = Now;
                value.VolumePopup.Dirty = () =>
                {
                    var (width, height) = OutputSize;
                    MarkDirty(value.Taskbar.VolumePopupRenderer.Bounds(width, height).ToDamage(Scale));
                };
                value.Switcher.Dirty = MarkDirty;
                value.ConfirmDialog.Dirty = MarkDirty;
                // The spinner needs the scene's clock, its list of live app
                // ids (a window appearing ends the spin), and the dirty
                // callback so a rotation step re-composites.
                value.Spinner.Now = Now;
                value.Spinner.LiveAppIds = () => TaskWindows().Select(task => task.AppId).ToArray();
                value.Spinner.Dirty = MarkCursorDirty;
            }
        }
    }

    private Shell? _shell;

    internal int DashboardDialogProcess => Shell?.Dashboard is { IsOpen: true } dashboard ? dashboard.DialogProcess : 0;

    internal static bool IsDashboardDialog(SurfaceHandler? surface, int process) =>
        process > 0 && surface?.Session?.PeerPid == process &&
        surface.MainSurface.XdgRole?.RootToplevelSurface?.XdgRole?.Toplevel?.AppId == ShellDialog.AppId;

    internal SurfaceHandler? DashboardDialogWindow(int process)
    {
        lock (_gate)
        {
            return _surfaces.LastOrDefault(surface => surface.XdgRole?.Toplevel is not null &&
                surface.IsInputVisible && IsDashboardDialog(surface, process));
        }
    }

    /// <summary>
    /// The input seat, notified when surfaces hide or go away. Setting it
    /// wires the seat's dirty callback (cursor image changes re-composite).
    /// </summary>
    internal SeatState? Seat
    {
        get => _seat;
        set
        {
            if (_seat is not null)
            {
                _seat.Dirty -= MarkActiveCursorDirty;
            }
            _seat = value;
            if (value is not null)
            {
                value.Dirty += MarkActiveCursorDirty;
            }
        }
    }

    private SeatState? _seat;

    private void MarkActiveCursorDirty()
    {
        if (_desktopActive)
        {
            MarkDirty();
        }
    }

    internal SurfaceHandler? FocusedWindow => Seat?.KeyboardFocus is { } focus && focus.Scene == this ? focus : null;

    /// <summary>Where the cursor arrow's hotspot sits (guarded by the scene gate).</summary>
    internal (int X, int Y) Cursor
    {
        get
        {
            lock (_gate)
            {
                return _cursor;
            }
        }

        set
        {
            // Read the pointer footprint before taking the gate: the seat and
            // surface locks are never taken underneath it.
            var footprint = CursorFootprint(Magnified);
            lock (_gate)
            {
                var previous = _cursor;
                if (previous == value)
                {
                    return;
                }

                _cursor = value;
                _dirty = true;

                var shell = Shell;
                var scale = Math.Max(1, Scale);
                // The screenshot has its own damage while the live scene is hidden.
                if (shell?.Screenshot.PointerMoved(previous, value, scale) != true)
                {
                    if (shell?.UpdateDockReveal(value.Y, OutputSize.Height) == true)
                    {
                        _damage.MarkFull();
                    }
                    else if (_desktopActive && shell is not null)
                    {
                        if (shell is { DockOnScreen: true, LastBarLayout: { } layout })
                        {
                            var previousTile = layout.HoverBounds(previous);
                            var currentTile = layout.HoverBounds(value);
                            if (previousTile != currentTile)
                            {
                                DamageHoverChange(previousTile, currentTile, scale);
                                DamageHoverChange(shell.HoverLabel(layout, previous, OutputSize.Width)?.Bounds ?? default,
                                    shell.HoverLabel(layout, value, OutputSize.Width)?.Bounds ?? default, scale);
                            }
                        }
                        if (shell.AudioDeviceMenu(OutputSize.Width, OutputSize.Height) is { } devices &&
                            (devices.Bounds.Contains(previous.X, previous.Y) || devices.Bounds.Contains(value.X, value.Y)))
                        {
                            _damage.Add(devices.Bounds.ToDamage(scale));
                        }
                        if (shell.DockMenu is { } menu)
                        {
                            DamageHoverChange(menu.HoverBounds(previous), menu.HoverBounds(value), scale);
                        }
                        if (shell.Keyboard.IsOpen)
                        {
                            var keyboard = shell.Keyboard.Layout(OutputSize.Width, OutputSize.Height);
                            DamageHoverChange(keyboard.Hit(previous)?.Bounds ?? default, keyboard.Hit(value)?.Bounds ?? default, scale);
                        }
                    }

                    if (_desktopActive)
                        DamageHoverChange(WindowControlAt(previous).Bounds, WindowControlAt(value).Bounds, scale);

                    _damage.Add(CursorDamage(previous, footprint));
                    _damage.Add(CursorDamage(value, footprint));
                }

                Monitor.PulseAll(_gate);
            }
        }
    }

    private (int X, int Y) _cursor;
    private volatile bool _desktopActive = true;
    private volatile bool _touchscreenCursorHidden;

    /// <summary>Suppresses the cursor image without changing the pointer's position or focus.</summary>
    internal bool TouchscreenCursorHidden
    {
        get => _touchscreenCursorHidden;
        set
        {
            if (_touchscreenCursorHidden == value)
            {
                return;
            }

            // Hiding must erase the last image, including a magnified or client cursor,
            // even when the new input lands at the same position as the old pointer.
            var footprint = CursorFootprint(Magnified);
            lock (_gate)
            {
                _touchscreenCursorHidden = value;
                if (value)
                {
                    _magnifyUntil = 0;
                    CancelFullscreenControlsReveal();
                }
                _dirty = true;
                _damage.Add(CursorDamage(_cursor, footprint));
                Monitor.PulseAll(_gate);
            }
        }
    }

    // A hover transition changes the whole highlight, outside the cursor footprint.
    private void DamageHoverChange(Rect previous, Rect current, int scale)
    {
        if (previous != current)
        {
            _damage.Add(previous.ToDamage(scale));
            _damage.Add(current.ToDamage(scale));
        }
    }

    internal void SetDesktopActive(bool active)
    {
        lock (_gate)
        {
            _desktopActive = active;
            Shell?.UpdateDockReveal(active ? _cursor.Y : -1, OutputSize.Height);
            MarkDirty();
        }
    }

    /// <summary>How much larger a shaken pointer is drawn.</summary>
    internal const int MagnifyFactor = 3;

    /// <summary>How long the enlarged pointer stays before shrinking back.</summary>
    internal static readonly TimeSpan MagnifyHold = TimeSpan.FromMilliseconds(1000);

    /// <summary>Milliseconds since boot, injectable so tests can age the pointer.</summary>
    internal Func<long> Now { get; set; } = () => Environment.TickCount64;

    /// <summary>When the enlargement ends (guarded by <see cref="_gate"/>); 0 when not magnified.</summary>
    private long _magnifyUntil;

    /// <summary>Whether the pointer is currently drawn enlarged (guarded by <see cref="_gate"/>).</summary>
    private bool Magnified
    {
        get
        {
            lock (_gate)
            {
                return _magnifyUntil != 0;
            }
        }
    }

    /// <summary>
    /// Enlarges the pointer for a moment — the shake-to-find gesture. The
    /// pointer grows around its hotspot and shrinks back after
    /// <see cref="MagnifyHold"/>; shaking again during the hold restarts the
    /// clock. The growth is a different image from the theme (crisp, not a
    /// resample) at <see cref="MagnifyFactor"/> the nominal size.
    /// </summary>
    internal void MagnifyCursor()
    {
        // Both footprints are read before the gate: the seat and surface
        // locks are never taken underneath it.
        var normal = CursorFootprint(magnified: false);
        var large = CursorFootprint(magnified: true);
        lock (_gate)
        {
            _magnifyUntil = Now() + (long)MagnifyHold.TotalMilliseconds;
            _dirty = true;
            _damage.Add(CursorDamage(_cursor, normal));
            _damage.Add(CursorDamage(_cursor, large));
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>
    /// How long until an enlarged pointer shrinks back, or null when it is
    /// not enlarged. The scanout loop sleeps no longer than this, so the
    /// shrink happens on time even on an idle desktop.
    /// </summary>
    internal TimeSpan? UntilPointerShrinks
    {
        get
        {
            lock (_gate)
            {
                if (_magnifyUntil == 0)
                {
                    return null;
                }

                var remaining = _magnifyUntil - Now();
                return remaining <= 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(remaining);
            }
        }
    }

    /// <summary>
    /// Ends an enlargement whose hold has passed. Whole-output damage: the
    /// large image has to be painted over wherever it was, and one full
    /// repaint a second after a shake is cheaper than tracking the old box
    /// through concurrent pointer moves (over-painting is a cost, under-
    /// painting is a bug).
    /// </summary>
    private void ExpireMagnify()
    {
        lock (_gate)
        {
            if (_magnifyUntil == 0 || Now() < _magnifyUntil)
            {
                return;
            }

            _magnifyUntil = 0;
            _dirty = true;
            _damage.MarkFull();
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>
    /// Atomic's own pointer art, loaded from the Xcursor theme the client
    /// toolkits use. Null keeps the built-in arrow (no theme found, or the
    /// compositor started before any icons were installed).
    /// </summary>
    internal CursorTheme? Cursors { get; set; }

    /// <summary>
    /// The union of every pointer image's box relative to the pointer, in
    /// physical pixels: (X, Y) is the top-left offset, Width/Height the
    /// extent. The themed pointer and a client cursor surface have
    /// independent hotspots — a client's may be negative — so they cannot
    /// share one width/hotspot pair without under-covering one of them.
    /// </summary>
    private (int X, int Y, int Width, int Height) CursorFootprint(bool magnified)
    {
        var scale = Math.Max(1, Scale);
        var factor = magnified ? MagnifyFactor : 1;
        var own = OwnPointerFootprint(scale, factor);
        var ownBox = (-own.HotspotX, -own.HotspotY, own.Width, own.Height);
        var cursor = Seat?.CurrentCursor() ?? default;
        var clientBox = cursor.Surface is { } surface
            ? ClientCursorBox(surface.ContentWidth, surface.ContentHeight, cursor.HotspotX, cursor.HotspotY, scale, factor)
            : ((int X, int Y, int Width, int Height)?)null;
        var footprint = Union(ownBox, clientBox);
        if (Seat?.Drag.Icon is { IsMapped: true, Gone: false } icon && icon.Scene == this)
        {
            footprint = Union(footprint, (0, 0, icon.ContentWidth * scale, icon.ContentHeight * scale));
        }
        return Shell is null ? footprint : Union(footprint, BusyCursorBox(scale));
    }

    private (int X, int Y, int Width, int Height) BusyCursorBox(int scale)
    {
        if (Cursors?.LaunchAnimation(scale) is { } animation)
        {
            return animation.Bounds;
        }

        var radius = LaunchSpinner.CursorRadius * scale;
        return (-radius, -radius, (2 * radius) + 1, (2 * radius) + 1);
    }

    /// <summary>Invalidates the pointer footprint after an image update at the same size.</summary>
    internal void MarkCursorDirty() => MarkCursorDirty(null);

    internal void MarkCursorDirty(SurfaceHandler? committedCursor)
    {
        if (committedCursor is not null && !ReferenceEquals(Seat?.CurrentCursor().Surface, committedCursor))
        {
            return;
        }

        var footprint = CursorFootprint(Magnified);
        lock (_gate)
        {
            MarkDirty(CursorDamage(_cursor, footprint));
        }
    }

    /// <summary>
    /// A client cursor's physical box relative to the pointer. The hotspot
    /// may be negative (the protocol allows it), and the enlargement scales
    /// the image about that hotspot, so the box keeps its own origin.
    /// </summary>
    internal static (int X, int Y, int Width, int Height) ClientCursorBox(
        int contentWidth,
        int contentHeight,
        int hotspotX,
        int hotspotY,
        int scale,
        int factor) =>
        (
            -hotspotX * scale * factor,
            -hotspotY * scale * factor,
            contentWidth * scale * factor,
            contentHeight * scale * factor
        );

    /// <summary>
    /// The union of two pointer-image boxes relative to the pointer. Each
    /// keeps its own origin: clamping or re-deriving one from the union
    /// would leave part of that image outside the damage rect.
    /// </summary>
    internal static (int X, int Y, int Width, int Height) Union(
        (int X, int Y, int Width, int Height) first,
        (int X, int Y, int Width, int Height)? second)
    {
        if (second is not { } other)
        {
            return first;
        }

        var left = Math.Min(first.X, other.X);
        var top = Math.Min(first.Y, other.Y);
        var right = Math.Max(first.X + first.Width, other.X + other.Width);
        var bottom = Math.Max(first.Y + first.Height, other.Y + other.Height);
        return (left, top, Math.Max(1, right - left), Math.Max(1, bottom - top));
    }

    /// <summary>
    /// The compositor's own pointer box in physical pixels: the themed bitmap
    /// is native physical pixels (as Chrome's set_cursor bitmaps are), and
    /// the arrow sprite is logical, so it scales up. Keeping this physical is
    /// what lets the damage rect use the drawn origin exactly — dividing a
    /// hotspot down and back multiplies rounding error into missing columns.
    /// </summary>
    private (int Width, int Height, int HotspotX, int HotspotY) OwnPointerFootprint(int scale, int factor)
    {
        if (Cursors?.Pointer(scale, factor) is { } bitmap)
        {
            return (bitmap.Width, bitmap.Height, bitmap.HotspotX, bitmap.HotspotY);
        }

        return (CursorSprite.Width * scale * factor, CursorSprite.Height * scale * factor, 0, 0);
    }

    /// <summary>The physical box any pointer image can touch at a position (one pixel of slack).</summary>
    private DamageRect CursorDamage((int X, int Y) position, (int X, int Y, int Width, int Height) footprint)
    {
        var scale = Math.Max(1, Scale);
        return new DamageRect(
            (position.X * scale) + footprint.X,
            (position.Y * scale) + footprint.Y,
            footprint.Width + 1,
            footprint.Height + 1);
    }

    /// <summary>Focus teardown for the seat (unmap = leave, destroy = silent).</summary>
    internal void OnSurfaceHidden(SurfaceHandler surface, bool canSendLeave)
    {
        Seat?.OnSurfaceHidden(surface, canSendLeave);
    }

    /// <summary>
    /// Places an ordinary toplevel at the work-area origin and raises it.
    /// </summary>
    internal (int X, int Y) PlaceWindow(SurfaceHandler surface, int windowWidth, int windowHeight)
    {
        lock (_gate)
        {
            _surfaces.Remove(surface);
            _surfaces.Add(surface);
            _damage.MarkFull();
            _dirty = true;
            Monitor.PulseAll(_gate);
            return (WorkArea.X, WorkArea.Y);
        }
    }

    /// <summary>One line per surface (diagnostics: the runtime truth behind a render report).</summary>
    internal string[] DescribeSurfaces()
    {
        SurfaceHandler[] snapshot;
        lock (_gate)
        {
            snapshot = _surfaces.ToArray();
        }

        return snapshot.Select(s => s.Describe()).ToArray();
    }

    /// <summary>
    /// Draws the background, the windows, the shell chrome, and the cursor —
    /// all in logical pixels scaled to the scene raster by Scale.
    /// </summary>
    public void Render(Span<byte> pixels, int width, int height, int stride, long frame)
    {
        lock (_gate)
        {
            AdvanceShellTransitions(width, height);
        }
        RenderRegion(pixels, width, height, stride, frame, DamageRect.For(width, height));
    }

    /// <summary>
    /// How long until the spinner's next rotation step, or null when
    /// nothing is loading. Like the blank policy and the pointer shrink,
    /// it bounds the scanout loop's idle sleep so the dots turn on time.
    /// </summary>
    internal TimeSpan? UntilSpinnerTick => Shell?.Spinner.UntilNextTick();
    internal TimeSpan? UntilVolumePopupExpires => Shell?.VolumePopup.UntilExpiry();

    // Scanout waits for the page flip too. Subtract time spent rendering and
    // waiting for vblank so a full sleep does not skip the next refresh.
    internal TimeSpan? UntilShellTransitionTick =>
        _dockSlide.InProgress || _dashboardFade.InProgress || _fullscreenControlsSlide.InProgress
            ? TimeSpan.FromMilliseconds(Math.Clamp(12 - (Now() - _lastTransitionTick), 1, 12))
            : null;

    private void AdvanceShellTransitions(int width, int height)
    {
        var now = Now();
        AdvanceFullscreenControls(now);
        if (!AnimateShell || Shell is not { } shell)
        {
            return;
        }

        const int dockDuration = 160;
        const int dashboardCloseDuration = 150;
        const int heightOfBar = Atomic.Desktop.Compositor.Shell.BarHeight;
        _lastTransitionTick = now;
        var dock = _dockSlide.Advance(now, shell.DockVisible, dockDuration);
        var dashboardOpen = shell.Dashboard.IsOpen;
        var dashboard = _dashboardFade.Advance(now, dashboardOpen, dashboardOpen ? DashboardOpenMilliseconds : dashboardCloseDuration);
        var offset = (int)Math.Round((1 - dock) * heightOfBar);
        var opacity = (int)Math.Round(dashboard * 256);
        if (opacity != _dashboardOpacity)
        {
            _dashboardOpacity = opacity;
            _damage.MarkFull();
        }

        if (offset != shell.DockSlideOffset)
        {
            shell.DockSlideOffset = offset;
            if (offset == heightOfBar)
            {
                shell.LastBarLayout = null;
            }

            // Include the old position and the hover label above the dock.
            var band = Math.Min(height, (heightOfBar + DockLabel.SpaceAboveAnchor) * Math.Max(1, Scale));
            _damage.Add(new DamageRect(0, height - band, width, band));
        }
    }

    /// <summary>
    /// Repaints one damage region of a frame from scene content. Pixels
    /// inside <paramref name="damage"/> come out identical to what a full
    /// <see cref="Render"/> would put there, while the untouched pixels cost
    /// nothing. Returns what was written — the number damage tracking exists
    /// to shrink.
    /// </summary>
    internal RenderCost RenderRegion(Span<byte> pixels, int width, int height, int stride, long frame, in DamageRect damage, bool includePointer = true)
    {
        var scale = Math.Max(1, Scale);
        var region = damage.Intersect(DamageRect.For(width, height));
        if (region.IsEmpty)
        {
            return default;
        }

        // The greeter's overlay paints the entire frame — background, card
        // and fields — so a partial damage region still yields a complete
        // picture without drawing any of the desktop under it.
        if (EffectiveOverlay is { } overlay)
        {
            overlay.Draw(pixels, width, height, stride, scale);
            return new RenderCost((long)width * height, 0, 0);
        }

        if (includePointer && Shell?.Screenshot.Draw(pixels, stride, scale, region, Cursor) == true)
        {
            return new RenderCost(region.Area, 0, 0);
        }

        var shell = Shell;
        var taskbar = shell?.Taskbar;
        var dashboard = shell?.Dashboard;
        var dashboardOpen = dashboard?.IsOpen == true;
        var dialogProcess = dashboardOpen ? dashboard!.DialogProcess : 0;
        var dashboardWeight = dialogProcess != 0 ? 256 :
            dashboard is null ? 0 : AnimateShell ? _dashboardOpacity : dashboardOpen ? 256 : 0;
        var dashboardSize = (width, height, scale);
        if (AnimateShell && !dashboardOpen && _dashboardLayerSize != dashboardSize)
        {
            dashboardWeight = 0;
        }

        var pointer = _desktopActive && dialogProcess == 0 ? Cursor : ((int X, int Y)?)null;
        var cost = dashboardWeight < 256
            ? RenderWindows(pixels, width, height, stride, scale, region)
            : new RenderCost(region.Area, 0, 0);
        if (dashboard is not null && shell is not null)
        {
            var backdrop = (dashboard, dashboard.Opening, dashboardSize);
            var captureBackdrop = dashboardOpen && _dashboardBackdrop != backdrop;
            if (captureBackdrop)
            {
                // Compose the whole output before the dashboard and its shell chrome.
                var full = DamageRect.For(width, height);
                var scene = GlassBackdrop(stride, height);
                var captureCost = RenderWindows(scene, width, height, stride, scale, full);
                dashboard.CaptureBackdrop(scene, width, height, stride, scale);
                _dashboardBackdrop = backdrop;
                cost = new RenderCost(cost.BackgroundPixels + captureCost.BackgroundPixels,
                    cost.SurfacePixels + captureCost.SurfacePixels, Math.Max(cost.Surfaces, captureCost.Surfaces));
            }

            if (AnimateShell)
            {
                var dashboardStride = width * 4;
                var revision = Interlocked.Read(ref _dashboardRevision);
                if (captureBackdrop)
                {
                    if (_dashboardLayerSize != dashboardSize)
                    {
                        _dashboardLayer = GC.AllocateUninitializedArray<byte>(checked(dashboardStride * height));
                        _dashboardLayerSize = dashboardSize;
                    }
                    dashboard.Draw(_dashboardLayer, width, height, dashboardStride, scale, DamageRect.For(width, height),
                        shell.Settings, pointer, shell.SystemPowerActions);
                    _dashboardLayerRevision = revision;
                    _lastDashboardPaint = Now();
                    if (dashboardWeight == 0)
                    {
                        // The first blur builds the cached backdrop. Start the
                        // fade after it is ready so that work cannot eat its frames.
                        _lastTransitionTick = Now();
                        _dashboardFade = default;
                        _dashboardFade.Advance(_lastTransitionTick, true, DashboardOpenMilliseconds);
                    }
                }
                else if (dashboardOpen && (dashboardWeight == 256 ||
                    (revision != _dashboardLayerRevision && Now() - _lastDashboardPaint >= 55)))
                {
                    dashboard.Draw(_dashboardLayer, width, height, dashboardStride, scale, region, shell.Settings, pointer, shell.SystemPowerActions);
                    _dashboardLayerRevision = revision;
                    _lastDashboardPaint = Now();
                }

                if (dashboardWeight > 0)
                {
                    // Reuse the Dashboard between fade ticks, coalescing async
                    // icon loads so their arrival does not force a redraw every tick.
                    Blitter.Crossfade(pixels, stride, _dashboardLayer, dashboardStride, region, dashboardWeight);
                }
            }
            else if (dashboardOpen)
            {
                dashboard.Draw(pixels, width, height, stride, scale, region, shell.Settings, pointer, shell.SystemPowerActions);
            }
        }

        var keyboard = shell?.Keyboard;
        var keyboardLayout = keyboard?.IsOpen == true && !dashboardOpen
            ? keyboard.Layout(width / scale, height / scale) : null;
        if (keyboardLayout is not null && region.Intersects(keyboardLayout.Bounds.ToDamage(scale)))
        {
            // Use the same live, tinted glass as the taskbar. Sample before
            // drawing either shell panel, and before compositing the pointer.
            var keyboardCost = PrepareGlass(keyboard!.Glass, pixels, width, height, stride, scale, keyboardLayout.Bounds, region,
                dashboard, dashboardWeight);
            cost = new RenderCost(cost.BackgroundPixels + keyboardCost.BackgroundPixels,
                cost.SurfacePixels + keyboardCost.SurfacePixels, Math.Max(cost.Surfaces, keyboardCost.Surfaces));
        }
        else
        {
            keyboardLayout = null;
        }

        AudioLevel? popupLevel = null;
        var popupBounds = shell is not null && taskbar is not null && shell.VolumePopup.TryGetLevel(out popupLevel)
            ? taskbar.VolumePopupRenderer.Bounds(width / scale, height / scale) : default;
        if (shell is not null && region.Intersects(popupBounds.ToDamage(scale)))
        {
            var popupCost = PrepareTaskbarGlass(shell.VolumePopupGlass, pixels, width, height, stride, scale, popupBounds, region,
                desktopIsUncovered: dashboardWeight == 0);
            cost = new RenderCost(cost.BackgroundPixels + popupCost.BackgroundPixels,
                cost.SurfacePixels + popupCost.SurfacePixels, Math.Max(cost.Surfaces, popupCost.Surfaces));
        }

        var dockOnScreen = shell is not null && (AnimateShell
            ? shell.DockSlideOffset < Atomic.Desktop.Compositor.Shell.BarHeight
            : shell.DockVisible);
        if (shell is not null && taskbar is not null && NeedsChrome(region, scale, width, height, pointer, dockOnScreen))
        {
            var clock = taskbar.Module.ClockString();
            var tasks = TaskWindows();
            var layout = shell.ComputeBarLayout(taskbar.Module, width / scale, height / scale, clock, tasks);
            var floatingSettings = shell.FloatingSettings;
            var panel = floatingSettings is not null
                ? shell.FloatingSettingsBounds(floatingSettings, layout, width / scale, height / scale) : (Rect?)null;
            var dockVisible = dockOnScreen || panel.HasValue;
            var dockGlass = shell.DockGlass;

            // Sample the freshly composited desktop, before either panel or
            // the pointer has been drawn. Clip blur work to the damaged area.
            if (dockVisible)
            {
                var dockCost = PrepareTaskbarGlass(dockGlass, pixels, width, height, stride, scale, layout.Bounds, region,
                    desktopIsUncovered: dashboardWeight == 0);
                cost = new RenderCost(cost.BackgroundPixels + dockCost.BackgroundPixels,
                    cost.SurfacePixels + dockCost.SurfacePixels, Math.Max(cost.Surfaces, dockCost.Surfaces));
            }
            FrostedGlass? panelGlass = null;
            if (panel is { } settings)
            {
                var outputAudio = ReferenceEquals(floatingSettings, shell.OutputAudio);
                panelGlass = outputAudio ? shell.OutputAudioGlass : shell.SettingsGlass;
                var panelCost = outputAudio
                    ? PrepareTaskbarGlass(panelGlass, pixels, width, height, stride, scale, settings, region,
                        desktopIsUncovered: dashboardWeight == 0)
                    : PrepareGlass(panelGlass, pixels, width, height, stride, scale, settings, region);
                cost = new RenderCost(cost.BackgroundPixels + panelCost.BackgroundPixels,
                    cost.SurfacePixels + panelCost.SurfacePixels, Math.Max(cost.Surfaces, panelCost.Surfaces));
            }

            shell.Draw(taskbar, pixels, width / scale, height / scale, stride, scale, clock, tasks, layout,
                dockVisible, dockGlass, floatingSettings, panel, panelGlass, FocusedWindow, region, pointer);
        }
        if (shell?.AudioDeviceMenu(width / scale, height / scale) is { } devices)
        {
            devices.Settings.DrawDeviceMenu(pixels, stride, scale, devices.Bounds, pointer, region);
        }
        DrawFullscreenControls(pixels, stride, scale, region);
        shell?.Notifications.Draw(pixels, width, height, stride, scale, region, inDashboard: dashboardOpen);
        if (keyboardLayout is not null)
        {
            keyboard!.Draw(pixels, stride, scale, keyboardLayout, region, pointer);
        }
        if (dialogProcess != 0)
        {
            cost = DrawDashboardDialog(pixels, width, height, stride, scale, region, dialogProcess, cost);
        }
        shell?.ConfirmDialog.Draw(pixels, width, height, stride, scale, region);
        if (shell is not null && taskbar is not null && region.Intersects(popupBounds.ToDamage(scale)))
        {
            taskbar.VolumePopupRenderer.Draw(pixels, width, height, stride, scale, region, popupLevel, shell.VolumePopupGlass);
        }

        // The cursor: the client's cursor surface when the focused client set
        // one (context shapes — text beam, hand — as the apps intend), hidden
        // when the focused client hid it, else Atomic's own pointer from the
        // cursor theme (or the built-in arrow when no theme loaded). Once a
        // client has named a cursor surface the image is that surface's —
        // never our pointer over the app's intent (content may still be in
        // flight).
        if (!includePointer || !_desktopActive)
        {
            return cost;
        }

        DrawPointer(pixels, width, height, stride, scale, region, Cursor);
        return cost;
    }

    private void DrawPointer(Span<byte> pixels, int width, int height, int stride, int scale,
        in DamageRect region, (int X, int Y) position)
    {
        var (cursorX, cursorY) = position;
        if (Seat?.Drag.Icon is { IsMapped: true, Gone: false } dragIcon && dragIcon.Scene == this)
        {
            dragIcon.BlitAt(pixels, width, height, stride, cursorX * scale, cursorY * scale,
                dragIcon.ContentWidth * scale, dragIcon.ContentHeight * scale, region);
        }
        if (TouchscreenCursorHidden)
        {
            return; // The drag icon, unlike the mouse cursor, represents the object being moved.
        }

        var cursor = Seat?.CurrentCursor() ?? default;
        var factor = Magnified ? MagnifyFactor : 1;

        // A client's cursor is a fixed small bitmap: warping it to three
        // times its size makes its antialiased rim three pixels of mush.
        // While the pointer is enlarged the theme's own large art is drawn
        // instead — for the shake the point is to be found, not to keep the
        // app's shape for one second. A client bitmap with more pixels than
        // the theme's own art is still stretched: it is the better source,
        // and replacing it with less detailed art would lose the pointer
        // rather than find it.
        var client = cursor.Surface is { } clientSurface
            ? (Width: clientSurface.ContentWidth * scale, Height: clientSurface.ContentHeight * scale)
            : default;
        var enlarged = factor > 1 ? Cursors?.Pointer(scale, factor) : null;
        if (Shell?.Spinner is { IsActive: true } spinner)
        {
            if (Cursors?.LaunchAnimation(scale) is { } animation)
            {
                DrawTheme(pixels, width, height, stride, cursorX, cursorY, scale,
                    animation.FrameAt(spinner.AnimationTime), region);
            }
            else
            {
                var viewport = pixels.Slice((region.Y * stride) + (region.X * 4));
                spinner.DrawCursor(viewport, region.W, region.H, stride,
                    (cursorX * scale) - region.X, (cursorY * scale) - region.Y, scale);
            }
        }
        else if (cursor.Hidden)
        {
            // The focused client hid the pointer image (spec: NULL surface).
        }
        else if (enlarged is { } big && client.Width <= big.SourceWidth && client.Height <= big.SourceHeight)
        {
            DrawTheme(pixels, width, height, stride, cursorX, cursorY, scale, big, region);
        }
        else if (cursor.Surface is { } cursorSurface)
        {
            if (cursorSurface is { IsMapped: true, Gone: false })
            {
                // Enlarged, the client's bitmap is stretched about its
                // hotspot: nearest-neighbour, but the shape the app chose is
                // preserved. The box is the same one the damage footprint
                // uses, so the two cannot drift apart.
                var box = ClientCursorBox(
                    cursorSurface.ContentWidth,
                    cursorSurface.ContentHeight,
                    cursor.HotspotX,
                    cursor.HotspotY,
                    scale,
                    factor);
                cursorSurface.BlitAt(
                    pixels, width, height, stride,
                    (cursorX * scale) + box.X,
                    (cursorY * scale) + box.Y,
                    box.Width,
                    box.Height,
                    region);
            }
        }
        else if (Cursors?.Pointer(scale) is { } bitmap)
        {
            DrawTheme(pixels, width, height, stride, cursorX, cursorY, scale, bitmap, region);
        }
        else
        {
            // The arrow draws at the pointer with the buffer's dimensions;
            // handing it a viewport at the region's origin clips it to the
            // damage without it having to know about damage at all.
            var viewport = pixels.Slice((region.Y * stride) + (region.X * 4));
            CursorSprite.Draw(viewport, region.W, region.H, stride, (cursorX * scale) - region.X, (cursorY * scale) - region.Y, scale * factor);
        }

    }

    // Complex shell overlays sample the scene or can cross multiple windows.
    // Use the existing software renderer while they are visible.
    internal bool AllowsGpuWindows => EffectiveOverlay is null && _dashboardOpacity == 0 &&
        (Shell is not { } shell || (!shell.Dashboard.IsOpen && !shell.Settings.IsOpen &&
         !shell.Screenshot.IsSelecting && !shell.Switcher.IsOpen && !shell.Keyboard.IsOpen && !shell.ConfirmDialog.IsOpen && shell.DockMenu is null &&
         !shell.Notifications.HasVisible && shell.VolumePopup.UntilExpiry() is null));

    internal void CollectGpuWindows(int width, int height, List<GpuWindow> windows)
    {
        var scale = Math.Max(1, Scale);
        var screen = DamageRect.For(width, height);
        var shell = Shell;
        var dockOnScreen = shell is not null && (AnimateShell
            ? shell.DockSlideOffset < Atomic.Desktop.Compositor.Shell.BarHeight
            : shell.DockVisible);
        var dock = dockOnScreen
            ? new DamageRect(0, height - Atomic.Desktop.Compositor.Shell.BarHeight * scale,
                width, Atomic.Desktop.Compositor.Shell.BarHeight * scale)
            : default;

        lock (_gate)
        {
            var fullscreenControls = _fullscreenPainted.ToDamage(scale);
            var hover = shell?.LastBarLayout is { } layout
                ? shell.HoverLabel(layout, _cursor, width / scale)?.Bounds.ToDamage(scale) ?? default
                : default;
            var above = new List<DamageRect>();
            var ordered = OrderedSurfaces().ToArray();
            for (var index = ordered.Length - 1; index >= 0; index--)
            {
                var surface = ordered[index];
                if (!surface.IsMapped || surface.IsCursorSurface || surface.Hidden)
                {
                    continue;
                }

                var clip = WindowRect(surface, scale).Intersect(screen);
                var chrome = WindowChrome.Bounds(surface).ToDamage(scale);
                if (!clip.IsEmpty && !clip.Intersects(dock) && !clip.Intersects(hover) && !clip.Intersects(chrome) &&
                    !clip.Intersects(fullscreenControls) && !above.Exists(region => region.Intersects(clip)) &&
                    surface.AcquireOpaqueGpuImage() is { } image)
                {
                    var bounds = new DamageRect(surface.Position.X * scale, surface.Position.Y * scale,
                        surface.Width * scale, surface.Height * scale);
                    windows.Add(new GpuWindow(image, bounds, clip));
                }
                else if (!clip.IsEmpty)
                {
                    // Software surfaces above a GPU window may blend with its pixels.
                    // Keep the ordinary scene renderer in charge of that overlap.
                    above.Add(clip);
                }

                if (!chrome.IsEmpty)
                {
                    above.Add(chrome);
                }
            }
        }

        windows.Reverse();
    }

    internal DamageRect PaintGpuPointer(byte[] scratch, ref byte[] cursorPixels, int width, int height)
    {
        if (!_desktopActive)
        {
            return default;
        }

        var position = Cursor;
        var region = CursorDamage(position, CursorFootprint(Magnified)).Intersect(DamageRect.For(width, height));
        if (region.IsEmpty)
        {
            return default;
        }

        var rowBytes = region.W * 4;
        var stride = width * 4;
        var length = rowBytes * region.H;
        if (cursorPixels.Length < length)
        {
            cursorPixels = GC.AllocateUninitializedArray<byte>(length);
        }

        // Recover premultiplied RGB and alpha from black and white backgrounds.
        // This also handles legacy shell drawing helpers that always write opaque alpha.
        for (var row = 0; row < region.H; row++)
        {
            scratch.AsSpan((region.Y + row) * stride + region.X * 4, rowBytes).Clear();
        }
        DrawPointer(scratch, width, height, stride, Math.Max(1, Scale), region, position);
        for (var row = 0; row < region.H; row++)
        {
            var slice = scratch.AsSpan((region.Y + row) * stride + region.X * 4, rowBytes);
            slice.CopyTo(cursorPixels.AsSpan(row * rowBytes, rowBytes));
            slice.Fill(255);
        }
        DrawPointer(scratch, width, height, stride, Math.Max(1, Scale), region, position);
        for (var row = 0; row < region.H; row++)
        {
            var white = scratch.AsSpan((region.Y + row) * stride + region.X * 4, rowBytes);
            var black = cursorPixels.AsSpan(row * rowBytes, rowBytes);
            for (var pixel = 0; pixel < rowBytes; pixel += 4)
            {
                black[pixel + 3] = (byte)Math.Clamp(255 - white[pixel] + black[pixel], 0, 255);
            }
        }

        return region;
    }

    private RenderCost DrawDashboardDialog(Span<byte> pixels, int width, int height, int stride, int scale,
        in DamageRect region, int process, RenderCost cost)
    {
        Chrome.BlendRoundedRect(pixels, stride, new Rect(0, 0, width / scale, height / scale),
            0, 0x38000000u, scale, region);
        lock (_gate)
        {
            var hover = WindowControlAt(_cursor);
            foreach (var surface in OrderedSurfaces())
            {
                if (!IsDashboardDialog(surface, process) || !surface.IsInputVisible)
                {
                    continue;
                }
                var content = WindowRect(surface, scale).Intersect(region);
                DrawWindow(surface, pixels, width, height, stride, scale, content, region, surface == hover.Surface ? hover.Action : null);
                if (!content.IsEmpty)
                {
                    cost = new RenderCost(cost.BackgroundPixels, cost.SurfacePixels + content.Area, cost.Surfaces + 1);
                }
            }
        }
        return cost;
    }

    private byte[] _glassBackdrop = [];

    private readonly DesktopBackdropBlur _taskbarBackdropBlur = new();

    private RenderCost PrepareTaskbarGlass(FrostedGlass glass, ReadOnlySpan<byte> pixels,
        int width, int height, int stride, int scale, Rect bounds, in DamageRect region, bool desktopIsUncovered)
    {
        var dock = bounds.ToDamage(scale);
        var area = dock.Intersect(region);
        if (area.IsEmpty)
        {
            glass.Prepare(pixels, width, height, stride, 0, area);
            return default;
        }

        // Take the same live desktop sample whether the Dashboard is open or not.
        // Keep the sample relative to the whole panel so partial paints use the same grid and padding.
        var sample = DesktopBackdropBlur.SampleRegion(dock, width, height, scale);
        var backdrop = GlassBackdrop(stride, height);
        var cost = default(RenderCost);
        if (desktopIsUncovered && region.Contains(sample))
        {
            Blitter.Blit(backdrop, width, height, stride, pixels, width, height, stride,
                ShmFormats.Xrgb8888, 0, 0, width, height, sample);
        }
        else
        {
            cost = RenderWindows(backdrop, width, height, stride, scale, sample);
        }

        var slice = backdrop[(sample.Y * stride + sample.X * 4)..];
        _taskbarBackdropBlur.Apply(slice, sample.W, sample.H, stride, scale, slice, stride);
        glass.Prepare(backdrop, width, height, stride, FrostedGlass.BlurRadius * scale, area);
        return cost;
    }

    private RenderCost PrepareGlass(FrostedGlass glass, ReadOnlySpan<byte> pixels,
        int width, int height, int stride, int scale, Rect bounds, in DamageRect region, Dashboard? dashboard = null, int dashboardWeight = 0)
    {
        var radius = FrostedGlass.BlurRadius * scale;
        var area = bounds.ToDamage(scale).Intersect(region);
        var sample = area.Inflate(radius).Intersect(DamageRect.For(width, height));
        var lightAmount = dashboardWeight < 256 ? dashboardWeight : 0;
        if (sample.IsEmpty || region.Contains(sample))
        {
            glass.Prepare(pixels, width, height, stride, radius, area, lightAmount);
            return default;
        }

        // Neighbours outside the damage may still contain the previous frame's
        // shell or cursor. Paint the required slice of the raw scene separately.
        var backdrop = GlassBackdrop(stride, height);
        var cost = dashboardWeight < 256
            ? RenderWindows(backdrop, width, height, stride, scale, sample)
            : new RenderCost(sample.Area, 0, 0);
        if (dashboardWeight > 0 && dashboard is not null)
        {
            if (AnimateShell)
            {
                Blitter.Crossfade(backdrop, stride, _dashboardLayer, width * 4, sample, dashboardWeight);
            }
            else
            {
                dashboard.DrawBackdrop(backdrop, width, height, stride, sample);
            }
        }
        glass.Prepare(backdrop, width, height, stride, radius, area, lightAmount);
        return cost;
    }

    private Span<byte> GlassBackdrop(int stride, int height)
    {
        var length = checked(stride * height);
        if (_glassBackdrop.Length < length)
        {
            _glassBackdrop = GC.AllocateUninitializedArray<byte>(length);
        }
        return _glassBackdrop;
    }

    // Render-loop scratch, reused for each damage region.
    private readonly List<SurfaceHandler> _paintOrder = [];

    private RenderCost RenderWindows(Span<byte> pixels, int width, int height, int stride, int scale, in DamageRect region)
    {
        (SurfaceHandler? Surface, TitleBarAction? Action, Rect Bounds) hover;
        lock (_gate)
        {
            hover = WindowControlAt(_cursor);
            _paintOrder.Clear();
            foreach (var surface in OrderedSurfaces())
            {
                if (!surface.IsCursorSurface && (WindowRect(surface, scale).Intersects(region) ||
                    WindowChrome.Bounds(surface).ToDamage(scale).Intersects(region)))
                {
                    _paintOrder.Add(surface);
                }
            }

            // The highest opaque surface covering the whole region supplies
            // every pixel below it. Locate and paint the cover under its state
            // lock so a concurrent transparency change cannot invalidate it.
            for (var i = _paintOrder.Count - 1; i >= 0; i--)
            {
                var cover = _paintOrder[i];
                if (!WindowRect(cover, scale).Contains(region) || !cover.TryBlitOpaqueCover(pixels, width, height, stride, scale, region))
                {
                    continue;
                }

                var painted = region.Area;
                for (var above = i + 1; above < _paintOrder.Count; above++)
                {
                    var surface = _paintOrder[above];
                    var rect = WindowRect(surface, scale).Intersect(region);
                    DrawWindow(surface, pixels, width, height, stride, scale, rect, region, surface == hover.Surface ? hover.Action : null);
                    painted += rect.Area;
                }

                return new RenderCost(0, painted, _paintOrder.Count - i);
            }
        }

        // Opaque windows hide the desktop: only the rest of the region needs
        // the background painted under it. Repainting a whole-output
        // wallpaper behind a maximised window is most of the memcpy the
        // damage path exists to remove.
        _uncovered.Reset(region);

        // The desktop is skipped under opaque windows, so remember exactly
        // which rectangle each one excluded: a window that turns translucent
        // before the blit pass has to be compensated over that rectangle,
        // not over whatever geometry it has by then (it may have moved).
        // Reused between frames: this is the render hot path.
        _opaqueRects.Clear();
        lock (_gate)
        {
            foreach (var surface in OrderedSurfaces())
            {
                if (IsOpaqueWindow(surface))
                {
                    var rect = WindowRect(surface, scale);
                    _opaqueRects.Add((surface, rect));
                    _uncovered.Subtract(rect);
                    if (_uncovered.Overflowed)
                    {
                        break;
                    }
                }
            }
        }

        long backgroundPixels = 0;
        if (_uncovered.Overflowed)
        {
            backgroundPixels += Background.RenderRegion(pixels, width, height, stride, region, WallpaperSize, FallbackBackground);
        }
        else
        {
            for (var index = 0; index < _uncovered.Count; index++)
            {
                backgroundPixels += Background.RenderRegion(pixels, width, height, stride, _uncovered[index], WallpaperSize, FallbackBackground);
            }
        }

        long surfacePixels = 0;
        var surfaceCount = 0;
        lock (_gate)
        {
            foreach (var surface in OrderedSurfaces())
            {
                // Cursor surfaces are drawn at the pointer, never as windows;
                // minimised windows are off screen until the taskbar asks
                // for them back.
                if (!surface.IsMapped || surface.IsCursorSurface || surface.Hidden)
                {
                    continue;
                }

                var rect = WindowRect(surface, scale).Intersect(region);

                // The desktop was painted on the assumption that opaque
                // windows hide it. A window that was opaque in the pass
                // above and is translucent *now* — it committed a different
                // buffer since — has no desktop under it and must not blend
                // against the frame it is replacing. A window that was never
                // counted opaque already has the desktop under it, even when
                // its whole rect lies over another opaque window: painting
                // the background there would erase that window.
                if (!IsOpaqueWindow(surface) && WasOpaqueUnder(surface, out var wasOpaqueRect))
                {
                    var under = wasOpaqueRect.Intersect(region);
                    if (!under.IsEmpty)
                    {
                        backgroundPixels += Background.RenderRegion(pixels, width, height, stride, under, WallpaperSize, FallbackBackground);
                    }
                }

                DrawWindow(surface, pixels, width, height, stride, scale, rect, region, surface == hover.Surface ? hover.Action : null);
                if (!rect.IsEmpty)
                {
                    surfacePixels += rect.Area;
                    surfaceCount++;
                }
            }
        }

        return new RenderCost(backgroundPixels, surfacePixels, surfaceCount);
    }

    private static void DrawWindow(SurfaceHandler surface, Span<byte> pixels, int width, int height, int stride, int scale,
        in DamageRect content, in DamageRect region, TitleBarAction? hovered)
    {
        if (!content.IsEmpty)
        {
            surface.BlitInto(pixels, width, height, stride, scale, content);
        }

        WindowChrome.Draw(surface, pixels, stride, scale, region, hovered);
    }

    /// <summary>
    /// Draws one of the theme's pointer images at the pointer: native
    /// physical pixels, its own hotspot, clipped to the damage region.
    /// </summary>
    private static void DrawTheme(
        Span<byte> pixels,
        int width,
        int height,
        int stride,
        int cursorX,
        int cursorY,
        int scale,
        CursorBitmap bitmap,
        in DamageRect region) =>
        Blitter.Blit(
            pixels, width, height, stride,
            MemoryMarshal.AsBytes(bitmap.Pixels.AsSpan()),
            bitmap.SourceWidth, bitmap.SourceHeight, bitmap.SourceWidth * 4,
            ShmFormats.Argb8888,
            (cursorX * scale) - bitmap.HotspotX,
            (cursorY * scale) - bitmap.HotspotY,
            bitmap.Width, bitmap.Height,
            region);

    /// <summary>
    /// Whether a region intersects the dock band or another open shell panel.
    /// </summary>
    private bool NeedsChrome(in DamageRect region, int scale, int width, int height, (int X, int Y)? pointer, bool dockOnScreen)
    {
        if (Shell is not { } shell)
        {
            return false;
        }

        var bandTop = ((height / scale) - Atomic.Desktop.Compositor.Shell.BarHeight) * scale;
        if (dockOnScreen && region.Y + region.H > bandTop)
        {
            return true;
        }

        if (shell.Switcher.IsOpen)
        {
            return true;
        }

        if (shell.LastBarLayout is { } dock && shell.HoverLabel(dock, pointer, width / scale) is { } label &&
            region.Intersects(label.Bounds.ToDamage(scale)))
        {
            return true;
        }

        if (shell.DockMenu is { } menu)
        {
            var bounds = menu.Bounds.Scaled(scale);
            if (region.Intersects(new DamageRect(bounds.X, bounds.Y, bounds.W, bounds.H)))
            {
                return true;
            }
        }

        if (shell.FloatingSettings is not { } settings)
        {
            return false;
        }

        // The panel sits over the work area: a region that cannot reach it
        // does not need it redrawn (a video playing behind an open panel must
        // not pay for the panel every frame).
        if (shell.LastBarLayout is not { } layout)
        {
            return true;
        }

        var panel = shell.FloatingSettingsBounds(settings, layout, width / scale, height / scale).Scaled(scale);
        return region.Intersects(new DamageRect(panel.X, panel.Y, panel.W, panel.H));
    }

    /// <summary>Whether the surface is a mapped opaque (xrgb) window: nothing shows through it.</summary>
    /// <summary>The rectangle the desktop pass skipped for this surface, if any.</summary>
    private bool WasOpaqueUnder(SurfaceHandler surface, out DamageRect rect)
    {
        foreach (var (candidate, skipped) in _opaqueRects)
        {
            if (ReferenceEquals(candidate, surface))
            {
                rect = skipped;
                return true;
            }
        }

        rect = default;
        return false;
    }

    private readonly List<(SurfaceHandler Surface, DamageRect Rect)> _opaqueRects = [];

    private static bool IsOpaqueWindow(SurfaceHandler surface) =>
        surface.IsMapped
        && !surface.Gone
        && !surface.IsCursorSurface
        && !surface.Hidden
        && surface.IsOpaqueContent
        && surface.ContentWidth > 0
        && surface.ContentHeight > 0;

    // Constrain client shadows and subsurfaces to the window's content area so
    // they cannot cover the compositor title bar or bleed into a neighboring tile.
    private static Rect? WindowContentClip(SurfaceHandler surface)
    {
        var root = surface.MainSurface;
        if (root.XdgRole?.Toplevel is { HasTitleBar: true } or { CanDock: true, Dock: not WindowDock.None })
        {
            var (x, y, width, height) = root.Visible;
            return new Rect(x, y, width, height);
        }

        return null;
    }

    /// <summary>The physical rectangle a window's content is blitted into.</summary>
    private static DamageRect WindowRect(SurfaceHandler surface, int scale)
    {
        var bounds = new DamageRect(surface.Position.X * scale, surface.Position.Y * scale, surface.Width * scale, surface.Height * scale);
        return WindowContentClip(surface) is { } clip ? bounds.Intersect(clip.ToDamage(scale)) : bounds;
    }

    // Called under the scene lock. Popups and subsurfaces follow their
    // parent, so repaint both the old and new positions of the whole tree.
    internal void ReflowMovedDialog(SurfaceHandler dialog)
    {
        var scale = Math.Max(1, Scale);
        var surfaces = OrderedSurfaces().Where(surface => surface.MainSurface == dialog ||
            surface.MainSurface.XdgRole?.PopupRole?.RootParentSurface == dialog).ToArray();

        MarkDirty(WindowChrome.Bounds(dialog).ToDamage(scale));
        foreach (var surface in surfaces)
            MarkDirty(WindowRect(surface, scale));

        dialog.XdgRole!.Reflow();
        foreach (var surface in surfaces)
        {
            if (surface.XdgRole is { PopupRole: not null } popup)
                popup.Reflow();
            MarkDirty(WindowRect(surface, scale));
        }
        MarkDirty(WindowChrome.Bounds(dialog).ToDamage(scale));
    }

    /// <summary>Fires frame callbacks for the frame just composited.</summary>
    public void CompleteFrame()
    {
        lock (_gate)
        {
            foreach (var surface in OrderedSurfaces())
            {
                // A minimised window gets no frame callbacks: that is the
                // throttle xdg-shell points clients at, and it keeps a hidden
                // video or spinner from redrawing for a screen it is not on.
                // Callbacks queued while hidden are not dropped — they fire
                // on the first frame after the restore, which is the frame
                // the client's new content is actually on screen (a burst of
                // "done" then is harmless: each was one-shot).
                if (surface.IsMapped && !surface.Hidden)
                {
                    surface.CompleteFrame();
                }
            }
        }
    }

    /// <summary>Test seam: the registered surfaces.</summary>
    internal IReadOnlyList<SurfaceHandler> Surfaces
    {
        get
        {
            lock (_gate)
            {
                return _surfaces.ToArray();
            }
        }
    }

    /// <summary>Enables a popup grab, keeping the popup stack in creation order.</summary>
    internal bool TryGrabPopup(XdgPopupHandler popup)
    {
        lock (_gate)
        {
            if (popup.RootParentSurface?.XdgRole?.Toplevel is not { } rootToplevel
                || rootToplevel.Surface.Session != popup.Surface.Session)
            {
                return false;
            }

            if (popup.ParentIsPopup && (popup.Parent is not { } parent || !_popupGrabs.Contains(parent)))
            {
                return false;
            }

            _popupGrabs.Add(popup);
            return true;
        }
    }

    /// <summary>Snapshot of popup grabs in nesting order.</summary>
    internal XdgPopupHandler[] PopupGrabs
    {
        get
        {
            lock (_gate)
            {
                return [.. _popupGrabs];
            }
        }
    }

    /// <summary>The current topmost grabbed popup, if any.</summary>
    internal XdgPopupHandler? TopmostPopupGrab
    {
        get
        {
            lock (_gate)
            {
                return _popupGrabs.Count > 0 ? _popupGrabs[^1] : null;
            }
        }
    }

    /// <summary>Releases a popup grab and any nested grabs above it.</summary>
    internal void ReleasePopupGrab(XdgPopupHandler popup)
    {
        XdgPopupHandler[] descendants;
        lock (_gate)
        {
            var index = _popupGrabs.IndexOf(popup);
            if (index < 0)
            {
                return;
            }

            descendants = _popupGrabs.Skip(index + 1).Reverse().ToArray();
            _popupGrabs.RemoveRange(index, _popupGrabs.Count - index);
        }

        foreach (var descendant in descendants)
        {
            descendant.ParentDismissed();
        }
    }

    /// <summary>Dismisses the current grab stack in reverse nesting order.</summary>
    internal void DismissPopupGrabs()
    {
        while (TopmostPopupGrab is { } popup)
        {
            popup.DismissFromCompositor();
        }
    }

    // Call under the scene gate. HitTest preserves the actual stacking order and popup grabs.
    private (SurfaceHandler? Surface, TitleBarAction? Action, Rect Bounds) WindowControlAt((int X, int Y) point)
    {
        var shell = Shell;
        if (!_desktopActive || shell is { Screenshot.IsSelecting: true } or { Settings.IsOpen: true } or { Switcher.IsOpen: true } or { ConfirmDialog.IsOpen: true } ||
            shell?.DockMenu?.Bounds.Contains(point.X, point.Y) == true || shell is { Dashboard.IsOpen: true, Dashboard.DialogProcess: 0 })
        {
            return default;
        }

        // Avoid building the hit-test stack for motion or painting outside all title bars.
        foreach (var surface in _surfaces)
        {
            if (!surface.IsInputVisible || !WindowChrome.Bounds(surface).Contains(point.X, point.Y))
                continue;

            HitTest(point.X, point.Y, out var owner);
            if (owner is not null && WindowChrome.Hit(owner, point.X, point.Y) is { } action)
                return (owner, action, WindowChrome.ButtonBounds(owner, action));
            break;
        }
        return default;
    }

    /// <summary>The topmost mapped surface at the point, if any.</summary>
    internal SurfaceHandler? HitTest(int x, int y) => HitTest(x, y, out _);

    internal SurfaceHandler? HitTest(int x, int y, out SurfaceHandler? titleBarOwner, int? dashboardDialogProcess = null)
    {
        titleBarOwner = null;
        var dialogProcess = dashboardDialogProcess ?? DashboardDialogProcess;
        lock (_gate)
        {
            var ordered = OrderedSurfaces().ToArray();
            if (_popupGrabs.Count > 0 &&
                (dialogProcess == 0 || IsDashboardDialog(_popupGrabs[^1].Surface, dialogProcess)))
            {
                var popup = _popupGrabs[^1];
                var popupSurface = popup.Surface;
                for (var i = ordered.Length - 1; i >= 0; i--)
                {
                    var surface = ordered[i];
                    if ((dialogProcess != 0 && !IsDashboardDialog(surface, dialogProcess)) ||
                        surface.Session != popupSurface.Session || !surface.IsMapped || surface.Gone || surface.IsCursorSurface
                        || surface.Hidden || !Contains(surface.Visible, x, y) || !AcceptsWindowInput(surface, x, y))
                    {
                        continue;
                    }

                    return surface;
                }

                // An owner-events grab blocks unrelated clients from receiving
                // the press. The caller dismisses the grab on this null hit.
                return null;
            }

            for (var i = ordered.Length - 1; i >= 0; i--)
            {
                var surface = ordered[i];
                if ((dialogProcess != 0 && !IsDashboardDialog(surface, dialogProcess)) ||
                    !surface.IsMapped || surface.IsCursorSurface || surface.Hidden)
                {
                    continue;
                }

                if (WindowChrome.Bounds(surface).Contains(x, y))
                {
                    titleBarOwner = surface;
                    return null;
                }

                if (AcceptsWindowInput(surface, x, y))
                {
                    return surface;
                }
            }

            return null;
        }
    }

    private static bool AcceptsWindowInput(SurfaceHandler surface, int x, int y) =>
        WindowContentClip(surface)?.Contains(x, y) != false && surface.AcceptsInputAt(x, y);

    internal void ActivateTitleBarAction(SurfaceHandler surface, TitleBarAction action, int x, int y)
    {
        lock (_gate)
        {
            if (surface.Scene != this || !surface.IsInputVisible || WindowChrome.Hit(surface, x, y) != action)
            {
                return;
            }

            switch (action)
            {
                case TitleBarAction.Close: surface.XdgRole?.Close(); break;
                case TitleBarAction.Minimize: Minimize(surface); break;
            }
        }
    }

    internal void OpenWindowMenu(SurfaceHandler surface, (int X, int Y) point)
    {
        lock (_gate)
        {
            if (!_desktopActive || Shell is not { DockMenu: null, TaskbarPress: null, Dashboard.IsOpen: false,
                    Settings.IsOpen: false, ConfirmDialog.IsOpen: false, Screenshot.IsSelecting: false, Switcher.IsOpen: false } shell ||
                _popupGrabs.Count > 0 || surface.Scene != this || !surface.IsInputVisible ||
                surface.XdgRole?.Toplevel is not { } toplevel ||
                DockMenu.CreateWindowMenu(point, OutputSize, toplevel) is not { } menu)
            {
                return;
            }

            shell.DockMenu = menu;
            MarkDirty();
        }
    }

    internal bool EnterFullscreen(SurfaceHandler surface)
    {
        lock (_gate)
        {
            if (surface.Scene != this || !surface.IsInputVisible ||
                surface.XdgRole?.Toplevel is not { CanToggleFullscreen: true, IsFullscreen: false } toplevel)
            {
                return false;
            }

            toplevel.SetFullscreen(true);
            DismissDescendantPopups(surface);
            return true;
        }
    }

    /// <summary>Docks the window to the selected half or restores full width.</summary>
    internal bool DockWindow(SurfaceHandler surface, WindowDock side, bool toggle = false)
    {
        lock (_gate)
        {
            if (surface.Scene != this || !surface.IsInputVisible || surface.XdgRole?.Toplevel is not { CanDock: true } toplevel)
            {
                return false;
            }

            var dock = toggle && side == toplevel.Dock ? WindowDock.None : side;
            if (dock != toplevel.Dock)
            {
                toplevel.SetDock(dock);
                DismissDescendantPopups(surface);
            }
            return true;
        }
    }

    /// <summary>The taskbar's windows: every mapped toplevel, oldest first.</summary>
    internal IReadOnlyList<BarTask> TaskWindows()
    {
        var dialogProcess = DashboardDialogProcess;
        lock (_gate)
        {
            var tasks = new List<BarTask>();
            foreach (var surface in _surfaces)
            {
                if (!surface.IsMapped || surface.Gone || surface.IsCursorSurface || IsDashboardDialog(surface, dialogProcess))
                {
                    continue;
                }

                if (surface.XdgRole?.Toplevel is { } toplevel)
                {
                    tasks.Add(new BarTask(
                        Bar.LabelFor(toplevel.Title, toplevel.AppId), toplevel.AppId, surface, surface.Hidden));
                }
            }

            return tasks;
        }
    }

    /// <summary>
    /// Hides a window (xdg_toplevel.set_minimized): no drawing, no hits, and
    /// the keyboard goes to the topmost window still on screen. The surface
    /// stays mapped with its buffer, and its taskbar button stays put — that
    /// is the way back, since xdg-shell gives the client no "unminimize".
    /// </summary>
    internal void Minimize(SurfaceHandler surface)
    {
        lock (_gate)
        {
            if (surface.Hidden || !surface.IsMapped)
            {
                return;
            }

            surface.Hidden = true;
            _damage.MarkFull();
            _dirty = true;
            Monitor.PulseAll(_gate);
        }

        // Snapshot the focus decision and the held keys before the popup
        // teardown: dismissing a grabbed menu moves focus back to this
        // window with an empty key set, and the handover must still carry
        // what the user is holding. Hiding an unfocused window takes no
        // focus with it, so it must not re-target anyone else's keyboard.
        var hadFocus = Seat?.KeyboardFocus is { } focus && IsInWindowBranch(focus, surface);
        var held = Seat?.HeldKeys ?? [];

        // A menu or tooltip belongs to a place on screen the window no longer
        // occupies.
        SurfaceHandler[] windows;
        lock (_gate)
        {
            windows = _surfaces.Where(candidate => candidate == surface ||
                (candidate.XdgRole?.Toplevel is not null && IsInWindowBranch(candidate, surface))).ToArray();
        }
        foreach (var window in windows)
        {
            DismissDescendantPopups(window);
            Seat?.OnSurfaceHidden(window, canSendLeave: true);
        }

        if (hadFocus && TopmostVisible() is { } next)
        {
            Seat?.SetKeyboardFocus(next, held);
        }
    }

    /// <summary>Brings a minimised window back; the caller raises and focuses it.</summary>
    internal void Restore(SurfaceHandler surface)
    {
        lock (_gate)
        {
            for (SurfaceHandler? current = surface; current is not null;
                current = current.XdgRole?.Toplevel?.Parent?.Surface)
            {
                if (current.Hidden)
                {
                    current.Hidden = false;
                    MarkDirty();
                }
            }
        }
    }

    // Called with the target scene locked, so the window cannot unmap or
    // migrate to another output between validation and the focus change.
    internal void Activate(SurfaceHandler surface, SeatState seat, string token)
    {
        var dialog = DashboardDialogProcess;
        if (!seat.TakeActivationToken(token) || !_desktopActive || Seat != seat ||
            surface.Gone || !surface.IsMapped || surface.XdgRole?.Toplevel is null ||
            (dialog != 0 && !IsDashboardDialog(surface, dialog)))
        {
            return;
        }

        var held = seat.HeldKeys;
        DismissPopupGrabs();
        RaiseAndFocus(surface, seat, held);
    }

    internal void RaiseAndFocus(SurfaceHandler surface, SeatState seat, IEnumerable<int> heldKeys)
    {
        lock (_gate)
        {
            Restore(surface);
            Raise(surface);
            seat.SetKeyboardFocus(FrontmostDialog(surface) ?? surface, heldKeys);
        }
    }

    internal bool PresentNotificationWindow(NotificationSource source, SeatState seat, IReadOnlyList<int> heldKeys)
    {
        var appKeys = string.IsNullOrWhiteSpace(source.AppId) ? [] : PinnedMatch.MatchKeysFor(source.AppId, null);
        var other = OtherDesktop ?? this;
        var presented = false;
        WithBoth(this, other, () =>
        {
            var (window, score) = FindNotificationWindow(source.ProcessId, appKeys);
            if (other != this)
            {
                var (remote, remoteScore) = other.FindNotificationWindow(source.ProcessId, appKeys);
                if (remoteScore > score)
                {
                    window = remote;
                }
            }

            if (window is null)
            {
                return;
            }

            if (window.Scene == this)
            {
                RaiseAndFocus(window, seat, heldKeys);
            }
            else
            {
                window.Scene.Restore(window);
                window.Scene.Raise(window);
            }
            presented = true;
        });
        return presented;
    }

    private (SurfaceHandler? Window, int Score) FindNotificationWindow(int processId, string[] appKeys)
    {
        SurfaceHandler? window = null;
        var score = 0;
        for (var index = _surfaces.Count - 1; index >= 0; index--)
        {
            var surface = _surfaces[index];
            if (!surface.IsMapped || surface.Gone || surface.XdgRole?.Toplevel is not { } toplevel ||
                toplevel.AppId == ShellDialog.AppId)
            {
                continue;
            }
            var sameProcess = processId > 0 && surface.Session?.PeerPid == processId;
            var sameApp = PinnedMatch.Matches(toplevel.AppId, appKeys);
            var candidateScore = (sameProcess ? 1 : 0) + (sameApp ? 2 : 0);
            if (candidateScore > score)
            {
                score = candidateScore;
                window = surface;
            }
        }
        return (window, score);
    }

    /// <summary>The topmost window that is on screen and can take the keyboard.</summary>
    internal SurfaceHandler? TopmostVisible()
    {
        lock (_gate)
        {
            return OrderedSurfaces().LastOrDefault(candidate =>
                !candidate.IsCursorSurface && candidate.XdgRole?.Toplevel is not null);
        }
    }

    /// <summary>
    /// Dismisses every popup whose ancestor chain reaches the surface: a
    /// popup may never outlive its parent's place on screen.
    /// </summary>
    internal void DismissDescendantPopups(SurfaceHandler surface)
    {
        List<XdgSurfaceHandler> snapshot;
        lock (_gate)
        {
            snapshot = _surfaces
                .Where(candidate => candidate.XdgRole?.PopupParent is not null)
                .Select(candidate => candidate.XdgRole!)
                .OrderByDescending(role => PopupDepth(role))
                .ToList();
        }

        foreach (var role in snapshot)
        {
            var parent = role.PopupParent;
            while (parent is not null)
            {
                if (parent.Surface == surface)
                {
                    role.DismissPopup();
                    break;
                }

                parent = parent.PopupParent;
            }
        }
    }

    private static int PopupDepth(XdgSurfaceHandler role)
    {
        var depth = 0;
        while (role.PopupParent is { } parent)
        {
            depth++;
            role = parent;
        }

        return depth;
    }

    private static bool Contains((int X, int Y, int W, int H) rect, int x, int y) =>
        x >= rect.X && x < rect.X + rect.W && y >= rect.Y && y < rect.Y + rect.H;

    internal SurfaceHandler? FrontmostDialog(SurfaceHandler surface)
    {
        lock (_gate)
        {
            if (surface.XdgRole?.Toplevel is null)
            {
                return null;
            }

            return OrderedSurfaces().LastOrDefault(candidate => candidate != surface &&
                candidate.XdgRole?.Toplevel is not null && IsInWindowBranch(candidate, surface));
        }
    }

    /// <summary>Raises a window and its attached dialogs as a group.</summary>
    internal void Raise(SurfaceHandler surface)
    {
        lock (_gate)
        {
            for (SurfaceHandler? current = surface.MainSurface; current is not null; current = StackParent(current))
            {
                if (_surfaces.Remove(current))
                {
                    _surfaces.Add(current);
                    MarkDirty();
                }
            }
        }
    }

    /// <summary>Cascade placement for surfaces with no role (raw test clients).</summary>
    private static (int X, int Y) Cascade(int index)
    {
        var offset = (index % 10) * 72;
        return (64 + offset, 64 + offset);
    }
}
