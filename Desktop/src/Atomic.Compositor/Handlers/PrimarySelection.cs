using Atomic.Desktop.Protocol;
using Atomic.Desktop.Server;
using Atomic.Desktop.Server.Handlers;

namespace Atomic.Desktop.Compositor;

/// <summary>The zwp_primary_selection_device_manager_v1 global (X11 PRIMARY, middle-click paste).</summary>
internal sealed class PrimarySelectionManager(SeatState seat) : IRequestHandler
{
    internal const string Interface = "zwp_primary_selection_device_manager_v1";

    public void HandleRequest(ClientSession session, ServerObject target, DecodedMessage request)
    {
        switch (HandlerSupport.Require(target, request).Name)
        {
            case "create_source":
            {
                var source = new PrimarySelectionSource(seat);
                var obj = HandlerSupport.CreateChild(session, target, "zwp_primary_selection_source_v1", source, request.Arguments[0].AsNewId());
                source.Bind(session, obj);
                break;
            }

            case "get_device":
            {
                var device = new PrimarySelectionDevice(seat);
                var obj = HandlerSupport.CreateChild(session, target, "zwp_primary_selection_device_v1", device, request.Arguments[0].AsNewId());
                device.Bind(session, obj);
                break;
            }

            default:
                StubHandler.Instance.HandleRequest(session, target, request);
                break;
        }
    }
}

/// <summary>
/// One client's primary-selection device. Offers go only to the client with
/// keyboard focus, exactly as for the clipboard; the selection itself lives
/// in <see cref="SeatState.PrimarySelection"/>, materialised the same way.
/// </summary>
internal sealed class PrimarySelectionDevice(SeatState seat) : IRequestHandler, IDisposable
{
    private ServerObject? _device;

    internal void Bind(ClientSession session, ServerObject device)
    {
        _device = device;
        seat.PrimarySelection.AddDevice(session, device);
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
                    seat.PrimarySelection.SetSelection(session, null);
                }
                else if (session.TryGetObject(id, out var obj) && obj.Handler is PrimarySelectionSource source)
                {
                    seat.PrimarySelection.SetSelection(session, source);
                }
                break;
            }

            case "destroy":
                Dispose();
                session.DestroyObject(target);
                break;

            default:
                StubHandler.Instance.HandleRequest(session, target, request);
                break;
        }
    }

    public void Dispose()
    {
        if (_device is { } device)
        {
            seat.PrimarySelection.RemoveDevice(device);
            _device = null;
        }
    }
}

/// <summary>A primary-selection source: the same shape as a clipboard source, minus drag-and-drop.</summary>
internal sealed class PrimarySelectionSource(SeatState seat) : IRequestHandler, IDisposable, ISelectionSource
{
    private ClientSession? _session;
    private ServerObject? _source;
    private ClipboardContent? _content;
    private readonly HashSet<string> _types = new(StringComparer.Ordinal);

    public bool Used => _content is not null;

    internal void Bind(ClientSession session, ServerObject source) => (_session, _source) = (session, source);

    private bool SendSourceEvent(string name, params WireArgument[] arguments)
    {
        return _source is { } source && _session!.TrySendEvent(source, name, arguments);
    }

    public bool SendTransfer(string mime, int fd) =>
        SendSourceEvent("send", WireArgument.String(mime), WireArgument.FileDescriptor(fd));

    public ClipboardContent TakeContent()
    {
        _content = new ClipboardContent([.. _types],
            (mime, fd) => SendTransfer(mime, fd),
            () => SendSourceEvent("cancelled"));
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
            seat.PrimarySelection.RemoveSource(content);
        }
    }
}
