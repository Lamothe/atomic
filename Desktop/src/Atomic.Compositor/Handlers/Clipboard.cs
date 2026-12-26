using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Atomic.Desktop.Protocol;
using Atomic.Desktop.Server;
using Atomic.Desktop.Server.Handlers;

namespace Atomic.Desktop.Compositor;

/// <summary>A source that can own a selection, in either selection protocol.</summary>
internal interface ISelectionSource
{
    bool Used { get; }

    ClipboardContent TakeContent();

    /// <summary>Asks this source to write one representation to <paramref name="fd"/>.</summary>
    bool SendTransfer(string mime, int fd);
}

/// <summary>
/// One seat's Wayland selection (the clipboard, or the primary selection),
/// including compositor-owned PNG captures for the clipboard.
/// Client-owned selections are materialised eagerly (see <see cref="Materialise"/>):
/// the compositor asks the source for every offered representation while it is
/// still alive and then serves pastes from its own copies, so a copied selection
/// survives the source client exiting. Without that, wl_data_device is purely
/// on-demand and the selection dies with the source.
/// </summary>
internal sealed class Clipboard
{
    private readonly object _gate = new();
    private readonly List<(ClientSession Session, ServerObject Object)> _devices = [];
    private ClientSession? _focused;
    private ClipboardContent? _content;
    private long _generation;
    private readonly string _offerInterface;
    private readonly bool _notifyPreviousOfNull;

    internal Clipboard(string offerInterface = "wl_data_offer", bool notifyPreviousOfNull = false)
    {
        _offerInterface = offerInterface;
        _notifyPreviousOfNull = notifyPreviousOfNull;
    }

    /// <summary>The current selection content, or null when there is none.</summary>
    internal ClipboardContent? CurrentContent
    {
        get
        {
            lock (_gate)
            {
                return _content;
            }
        }
    }

    internal void Focus(ClientSession? session)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_focused, session))
            {
                return;
            }

            var previous = _focused;
            _focused = session;
            _generation++;
            if (_notifyPreviousOfNull && previous is not null)
            {
                // The primary selection protocol requires the previously
                // focused client to be told its offer is no longer valid.
                foreach (var (oldSession, device) in _devices)
                {
                    if (oldSession == previous)
                    {
                        oldSession.TrySendEvent(device, "selection", WireArgument.Object(0));
                    }
                }
            }

            NotifyFocused();
        }
    }

    internal void AddDevice(ClientSession session, ServerObject device)
    {
        lock (_gate)
        {
            _devices.Add((session, device));
            if (session == _focused)
            {
                SendSelection(session, device);
            }
        }
    }

    internal void RemoveDevice(ServerObject device)
    {
        lock (_gate)
        {
            _devices.RemoveAll(item => ReferenceEquals(item.Object, device));
        }
    }

    internal void CopyPng(byte[] png)
    {
        lock (_gate)
        {
            Replace(new ClipboardContent(["image/png"], (_, fd) => WriteImage(png, fd)));
        }
    }

    internal void SetSelection(ClientSession session, ISelectionSource? source)
    {
        lock (_gate)
        {
            if (session != _focused || (source is not null && source.Used))
            {
                return;
            }

            var content = source?.TakeContent();
            Replace(content);
            if (source is not null && content is not null)
            {
                // Take our own copy now, while the source is certainly alive.
                // Waiting for the source to go away would be too late: by the
                // time its disconnect is noticed it can no longer answer a
                // transfer request, and data already written to our pipes is
                // all that could still be recovered.
                _ = Task.Run(() => Materialise(source, content));
            }
        }
    }

    internal void RemoveSource(ClipboardContent content)
    {
        lock (_gate)
        {
            if (ReferenceEquals(content, _content))
            {
                // The source is gone. Representations we materialised stay
                // pasteable; the rest can never be served again, so they come
                // off the offer (and the selection is empty if none survived).
                if (!content.SourceGone())
                {
                    _content = null;
                }

                _generation++;
                NotifyFocused();
            }
            else
            {
                // A drag source, or a selection already replaced: just stop
                // ever asking it for data again.
                content.MarkSourceDead();
            }
        }
    }

    private void Replace(ClipboardContent? content)
    {
        _content?.CancelSource();
        _content = content;
        _generation++;
        NotifyFocused();
    }

    private void NotifyFocused()
    {
        foreach (var (session, device) in _devices)
        {
            if (session == _focused)
            {
                SendSelection(session, device);
            }
        }
    }

    private void SendSelection(ClientSession session, ServerObject device)
    {
        if (_content is not { } content)
        {
            session.TrySendEvent(device, "selection", WireArgument.Object(0));
            return;
        }

        var handler = new ClipboardOffer(this, content, _generation);
        var type = session.Protocol.FindInterface(_offerInterface)!;
        if (session.CreateServerObject(type, device.Version, handler) is not { } offer)
        {
            return;
        }

        if (!session.TrySendEvent(device, "data_offer", WireArgument.NewId(offer.Id)))
        {
            session.Retire(offer);
            return;
        }

        foreach (var mime in content.Types)
        {
            session.TrySendEvent(offer, "offer", WireArgument.String(mime));
        }

        session.TrySendEvent(device, "selection", WireArgument.Object(offer.Id));
    }

    internal void Receive(ClientSession session, ClipboardContent content, long generation, string mime, int fd)
    {
        lock (_gate)
        {
            if (session == _focused && generation == _generation &&
                ReferenceEquals(content, _content) && content.Types.Contains(mime, StringComparer.Ordinal))
            {
                content.Send(mime, fd);
            }
        }
    }

    private static readonly SemaphoreSlim ImageTransfers = new(4);

    private static void WriteImage(byte[] image, int fd)
    {
        if (!ImageTransfers.Wait(0))
        {
            return;
        }

        Transfer(image, fd, ImageTransfers);
    }

    /// <summary>Writes a materialised representation to a paste recipient.</summary>
    internal static void WriteBytes(byte[] data, int fd)
    {
        // Unlike a screenshot capture, a paste that is silently dropped reads
        // as "nothing copied", so materialised data is never turned away.
        Transfer(data, fd, null);
    }

    private static void Transfer(byte[] data, int fd, SemaphoreSlim? gate)
    {
        SafeFileHandle copy;
        try
        {
            // The session closes message descriptors once dispatch returns,
            // so the write has to happen on a duplicate.
            copy = ShmNative.Duplicate(fd);
        }
        catch (ShmValidationException)
        {
            gate?.Release();
            return;
        }

        _ = Task.Run(() =>
        {
            using (copy)
            {
                try
                {
                    using var stream = new FileStream(copy, FileAccess.Write);
                    stream.Write(data);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // The recipient can close or supply an unusable descriptor.
                }
                finally
                {
                    gate?.Release();
                }
            }
        });
    }

    // Materialisation bounds. Copies are normally text (kilobytes); the caps
    // only exist so a client offering an enormous or endless representation
    // cannot exhaust compositor memory, and so a source that never answers a
    // transfer cannot pin the materialisation task forever.
    private const int MaxMaterialisedBytes = 128 * 1024 * 1024;
    private const int MaxRepresentationBytes = 64 * 1024 * 1024;
    private static readonly TimeSpan TransferIdleTimeout = TimeSpan.FromSeconds(5);

    private bool IsCurrent(ClipboardContent content)
    {
        lock (_gate)
        {
            return ReferenceEquals(_content, content);
        }
    }

    /// <summary>
    /// Asks <paramref name="source"/> for each offered representation, one at a
    /// time, and installs the bytes it writes into <paramref name="content"/>.
    /// Runs on a thread-pool thread; the source is sent an ordinary
    /// wl_data_source.send naming a fresh pipe, exactly as for a paste, and
    /// fills it (closing its end when done, which is our EOF). Representations
    /// are requested most-useful first so that hitting a size cap keeps the
    /// ones a paste is actually likely to pick.
    /// </summary>
    private void Materialise(ISelectionSource source, ClipboardContent content)
    {
        try
        {
            MaterialiseCore(source, content);
        }
        finally
        {
            // If the source went away while a transfer was in flight, data
            // can land after it was pruned from the offer. Recompute the
            // offer from everything that eventually arrived, once.
            lock (_gate)
            {
                if (ReferenceEquals(_content, content) && content.SourceIsGone)
                {
                    var before = content.Types;
                    if (!content.SourceGone())
                    {
                        _content = null;
                    }

                    if (!ReferenceEquals(_content, content) || !ReferenceEquals(before, content.Types))
                    {
                        _generation++;
                        NotifyFocused();
                    }
                }
            }
        }
    }

    private void MaterialiseCore(ISelectionSource source, ClipboardContent content)
    {
        var failures = 0;
        long total = 0;
        foreach (var mime in MaterialiseOrder(content.Types))
        {
            if (!IsCurrent(content) || total >= MaxMaterialisedBytes)
            {
                return;
            }

            var data = RequestTransfer(source, mime, content, out var oversized);
            if (oversized)
            {
                return;
            }

            if (data is null)
            {
                // A client that cannot serve one representation may simply
                // not implement that target; two failures in a row almost
                // certainly mean it will not serve any of them, so stop
                // asking. Whatever was installed so far still survives it.
                if (++failures >= 2)
                {
                    return;
                }

                continue;
            }

            failures = 0;
            if (total + data.Length > MaxMaterialisedBytes)
            {
                return;
            }

            total += data.Length;
            content.Install(mime, data);
        }
    }

    private byte[]? RequestTransfer(ISelectionSource source, string mime, ClipboardContent content, out bool oversized)
    {
        oversized = false;
        var descriptors = new int[2];
        unsafe
        {
            fixed (int* pointer = descriptors)
            {
                if (ClipboardNative.pipe2(pointer, ClipboardNative.ClockCloseExec) < 0)
                {
                    return null;
                }
            }
        }

        using var read = new SafeFileHandle((IntPtr)descriptors[0], ownsHandle: true);
        using var write = new SafeFileHandle((IntPtr)descriptors[1], ownsHandle: true);
        var sent = source.SendTransfer(mime, descriptors[1]);
        // Our end of the contract is done once sendmsg has handed the
        // descriptor over; EOF now happens when the source closes its copy
        // (including by exiting), which is exactly the lifetime we need.
        write.Dispose();
        if (!sent || read.IsInvalid)
        {
            return null;
        }

        using var data = new MemoryStream();
        var buffer = new byte[16384];
        var deadline = Environment.TickCount64 + (long)TransferIdleTimeout.TotalMilliseconds;
        while (true)
        {
            if (!IsCurrent(content))
            {
                return null; // superseded by a newer copy; nobody wants this data
            }

            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
            {
                return null; // the source never answered (or stopped mid-answer)
            }

            var pollFds = new[] { new ClipboardPollFd { Fd = descriptors[0], Events = ClipboardNative.PollIn } };
            int ready;
            unsafe
            {
                fixed (ClipboardPollFd* pointer = pollFds)
                {
                    ready = ClipboardNative.poll(pointer, 1, (int)Math.Min(remaining, 200));
                }
            }

            if (ready < 0)
            {
                if (Marshal.GetLastPInvokeError() == ClipboardNative.Interrupted)
                {
                    continue;
                }

                return null;
            }

            if (ready == 0 ||
                (pollFds[0].Revents & (ClipboardNative.PollIn | ClipboardNative.PollErr |
                                    ClipboardNative.PollHup | ClipboardNative.PollNval)) == 0)
            {
                continue;
            }

            var readNow = ClipboardNative.read(descriptors[0], buffer, (nuint)buffer.Length);
            if (readNow > 0)
            {
                if (data.Length + readNow > MaxRepresentationBytes)
                {
                    oversized = true;
                    return null;
                }

                data.Write(buffer, 0, (int)readNow);
                deadline = Environment.TickCount64 + (long)TransferIdleTimeout.TotalMilliseconds;
                continue;
            }

            if (readNow == 0)
            {
                break; // EOF: everything the source had to say has been said
            }

            if (Marshal.GetLastPInvokeError() == ClipboardNative.Interrupted)
            {
                continue;
            }

            return null;
        }

        // Zero bytes means the source closed the pipe without serving anything
        // (or died trying), not a genuinely empty representation worth
        // shadowing the live source with.
        return data.Length == 0 ? null : data.ToArray();
    }

    private static string[] MaterialiseOrder(string[] types)
    {
        return [.. types
            .Select((type, index) => (type, index))
            .OrderBy(step => MaterialisePriority(step.type))
            .ThenBy(step => step.index)
            .Select(step => step.type)];
    }

    private static int MaterialisePriority(string mime) => mime switch
    {
        "text/uri-list" => 0,
        "UTF8_STRING" or "STRING" or "TEXT" => 1,
        _ when mime.StartsWith("text/plain", StringComparison.Ordinal) => 1,
        _ when mime.StartsWith("text/", StringComparison.Ordinal) => 2,
        "image/png" => 3,
        _ when mime.StartsWith("image/", StringComparison.Ordinal) => 4,
        _ => 5,
    };
}

/// <summary>
/// One selection's data. While the source lives, <see cref="Send"/> forwards to
/// it; representations the compositor has materialised are served from memory
/// instead, which is what lets the selection outlive the source.
/// </summary>
internal sealed class ClipboardContent(string[] types, Action<string, int> send, Action? cancel = null)
{
    private readonly object _sync = new();
    private readonly Dictionary<string, byte[]> _materialised = new(StringComparer.Ordinal);
    private Action<string, int>? _liveSend = send;
    private Action? _cancel = cancel;
    private bool _sourceGone;

    internal string[] Types { get; private set; } = types;

    /// <summary>Every type originally offered, including any since pruned.</summary>
    private string[] OriginalTypes { get; } = types;

    internal bool SourceIsGone
    {
        get
        {
            lock (_sync)
            {
                return _sourceGone;
            }
        }
    }

    internal int MaterialisedCount
    {
        get
        {
            lock (_sync)
            {
                return _materialised.Count;
            }
        }
    }

    internal void Send(string mime, int fd)
    {
        byte[]? data;
        Action<string, int>? live;
        lock (_sync)
        {
            _materialised.TryGetValue(mime, out data);
            live = _liveSend;
        }

        if (data is not null)
        {
            Clipboard.WriteBytes(data, fd);
        }
        else
        {
            live?.Invoke(mime, fd);
        }
    }

    /// <summary>Takes ownership of one representation's bytes.</summary>
    internal void Install(string mime, byte[] data)
    {
        lock (_sync)
        {
            if (OriginalTypes.Contains(mime, StringComparer.Ordinal))
            {
                _materialised[mime] = data;
            }
        }
    }

    /// <summary>Tells the source its selection was replaced, once.</summary>
    internal void CancelSource()
    {
        Action? cancel;
        lock (_sync)
        {
            cancel = _cancel;
            _cancel = null;
        }

        cancel?.Invoke();
    }

    /// <summary>The source will never be asked for data again, but the live offer stays as it is.</summary>
    internal void MarkSourceDead()
    {
        lock (_sync)
        {
            _liveSend = null;
            _cancel = null;
            _sourceGone = true;
        }
    }

    /// <summary>
    /// The source is gone: drop every representation that was not materialised.
    /// True when something materialised remains to offer.
    /// </summary>
    internal bool SourceGone()
    {
        lock (_sync)
        {
            _liveSend = null;
            _cancel = null;
            _sourceGone = true;
            if (_materialised.Count == 0)
            {
                return false;
            }

            // From the original offer, so a representation that finished
            // materialising after the source died still rejoins the offer.
            Types = [.. OriginalTypes.Where(_materialised.ContainsKey)];
            return Types.Length > 0;
        }
    }
}

/// <summary>The pipe and polling calls materialising a selection needs.</summary>
internal static partial class ClipboardNative
{
    private const string Library = "libc";

    internal const int ClockCloseExec = 0x80000; // O_CLOEXEC
    internal const int Interrupted = 4; // EINTR
    internal const short PollIn = 0x1;
    internal const short PollErr = 0x8;
    internal const short PollHup = 0x10;
    internal const short PollNval = 0x20;

    [LibraryImport(Library, SetLastError = true)]
    internal static unsafe partial int pipe2(int* descriptors, int flags);

    [LibraryImport(Library, SetLastError = true)]
    internal static partial nint read(int descriptor, byte[] buffer, nuint count);

    [LibraryImport(Library, SetLastError = true)]
    internal static unsafe partial int poll(ClipboardPollFd* descriptors, nuint count, int timeoutMilliseconds);
}

[StructLayout(LayoutKind.Sequential)]
internal struct ClipboardPollFd
{
    internal int Fd;
    internal short Events;
    internal short Revents;
}

internal sealed class ClipboardManager(SeatState seat) : IRequestHandler
{
    public void HandleRequest(ClientSession session, ServerObject target, DecodedMessage request)
    {
        switch (HandlerSupport.Require(target, request).Name)
        {
            case "create_data_source":
            {
                var source = new ClipboardSource(seat);
                var obj = HandlerSupport.CreateChild(session, target, "wl_data_source", source, request.Arguments[0].AsNewId());
                source.Bind(session, obj);
                break;
            }

            case "get_data_device":
            {
                var device = new ClipboardDevice(seat);
                var obj = HandlerSupport.CreateChild(session, target, "wl_data_device", device, request.Arguments[0].AsNewId());
                device.Bind(session, obj);
                break;
            }

            default:
                StubHandler.Instance.HandleRequest(session, target, request);
                break;
        }
    }
}

internal sealed class ClipboardDevice(SeatState seat) : IRequestHandler, IDisposable
{
    private ServerObject? _device;

    internal void Bind(ClientSession session, ServerObject device)
    {
        _device = device;
        seat.Clipboard.AddDevice(session, device);
        seat.Drag.AddDevice(session, device);
    }

    public void HandleRequest(ClientSession session, ServerObject target, DecodedMessage request)
    {
        switch (HandlerSupport.Require(target, request).Name)
        {
            case "set_selection":
            {
                if (!seat.IsValidInputSerial(session, request.Arguments[1].AsUInt32()))
                {
                    break;
                }

                var id = request.Arguments[0].AsObject();
                if (id == 0)
                {
                    seat.Clipboard.SetSelection(session, null);
                }
                else if (session.TryGetObject(id, out var obj) && obj.Handler is ClipboardSource source)
                {
                    if (source.HasDragActions)
                    {
                        throw new ProtocolErrorException(target.Id, 1, "a drag source cannot be used for clipboard selection");
                    }
                    seat.Clipboard.SetSelection(session, source);
                }
                break;
            }

            case "start_drag":
            {
                var sourceId = request.Arguments[0].AsObject();
                var source = sourceId == 0 ? null : ObjectHandler<ClipboardSource>(session, target, sourceId);
                var origin = ObjectHandler<SurfaceHandler>(session, target, request.Arguments[1].AsObject());
                var iconId = request.Arguments[2].AsObject();
                var icon = iconId == 0 ? null : ObjectHandler<SurfaceHandler>(session, target, iconId);
                seat.TryStartDrag(session, target, origin, source, icon, request.Arguments[3].AsUInt32());
                break;
            }

            case "release":
                Dispose();
                session.DestroyObject(target);
                break;

            default:
                StubHandler.Instance.HandleRequest(session, target, request);
                break;
        }
    }

    private static T ObjectHandler<T>(ClientSession session, ServerObject device, uint id) where T : class =>
        session.TryGetObject(id, out var obj) && obj.Handler is T handler
            ? handler
            : throw new ProtocolErrorException(device.Id, ClientSession.ErrorInvalidObject, $"invalid data device object {id}");

    public void Dispose()
    {
        if (_device is { } device)
        {
            seat.Clipboard.RemoveDevice(device);
            seat.Drag.RemoveDevice(device);
            _device = null;
        }
    }
}

internal sealed class ClipboardSource(SeatState seat) : IRequestHandler, IDisposable, ISelectionSource
{
    private ClientSession? _session;
    private ServerObject? _source;
    private ClipboardContent? _content;
    private readonly HashSet<string> _types = new(StringComparer.Ordinal);
    private uint? _dragActions;

    public bool Used => _content is not null;
    internal bool HasDragActions => _dragActions.HasValue;
    internal uint DragActions => _dragActions ?? DragAndDrop.Copy;

    internal void Bind(ClientSession session, ServerObject source) => (_session, _source) = (session, source);

    internal bool SendSourceEvent(string name, uint version, params WireArgument[] arguments)
    {
        return _source is { } source && source.Version >= version &&
            _session!.TrySendEvent(source, name, arguments);
    }

    public bool SendTransfer(string mime, int fd) =>
        SendSourceEvent("send", 1, WireArgument.String(mime), WireArgument.FileDescriptor(fd));

    public ClipboardContent TakeContent()
    {
        _content = new ClipboardContent([.. _types],
            (mime, fd) => SendSourceEvent("send", 1, WireArgument.String(mime), WireArgument.FileDescriptor(fd)),
            () => SendSourceEvent("cancelled", 1));
        return _content;
    }

    public void HandleRequest(ClientSession session, ServerObject target, DecodedMessage request)
    {
        switch (HandlerSupport.Require(target, request).Name)
        {
            case "offer":
                if (!Used && _types.Count < 128)
                {
                    _types.Add(request.Arguments[0].AsString());
                }
                break;

            case "destroy":
                Dispose();
                session.DestroyObject(target);
                break;

            case "set_actions":
                var actions = request.Arguments[0].AsUInt32();
                if ((actions & ~DragAndDrop.AllActions) != 0)
                {
                    throw new ProtocolErrorException(target.Id, 0, "invalid drag action mask");
                }
                if (Used || HasDragActions)
                {
                    throw new ProtocolErrorException(target.Id, 1, "drag actions can only be set on an unused source");
                }
                _dragActions = actions;
                break;

            default:
                StubHandler.Instance.HandleRequest(session, target, request);
                break;
        }
    }

    public void Dispose()
    {
        _source = null;
        if (_content is { } content)
        {
            seat.Drag.SourceDestroyed(this);
            seat.Clipboard.RemoveSource(content);
        }
    }
}

internal sealed class ClipboardOffer(Clipboard clipboard, ClipboardContent content, long generation) : IRequestHandler
{
    public void HandleRequest(ClientSession session, ServerObject target, DecodedMessage request)
    {
        if (HandlerSupport.Require(target, request).Name == "receive")
        {
            clipboard.Receive(session, content, generation,
                request.Arguments[0].AsString(), request.Arguments[1].AsFileDescriptor());
        }
        else
        {
            StubHandler.Instance.HandleRequest(session, target, request);
        }
    }
}
