using Atomic.Desktop.Protocol;
using Atomic.Desktop.Server;

namespace Atomic.Desktop.Compositor;

internal sealed class XdgDecorationManager : IRequestHandler
{
    internal const string Interface = "zxdg_decoration_manager_v1";

    public void HandleRequest(ClientSession session, ServerObject target, DecodedMessage request)
    {
        if (HandlerSupport.Require(target, request).Name == "destroy")
        {
            session.DestroyObject(target);
            return;
        }

        var id = request.Arguments[1].AsObject();
        if (!session.TryGetObject(id, out var window) || window.Handler is not XdgToplevelHandler toplevel)
        {
            throw new ProtocolErrorException(target.Id, ClientSession.ErrorInvalidObject, $"invalid decoration toplevel {id}");
        }

        var decoration = new XdgDecoration(toplevel);
        var resource = HandlerSupport.CreateChild(session, target, "zxdg_toplevel_decoration_v1", decoration, request.Arguments[0].AsNewId());
        decoration.Bind(session, resource);
        toplevel.AddDecoration(decoration, resource);
    }
}

internal sealed class XdgDecoration(XdgToplevelHandler toplevel) : IRequestHandler
{
    private const uint ClientSide = 1;
    private const uint ServerSide = 2;
    private ClientSession _session = null!;
    private ServerObject _resource = null!;
    private uint _preference = ServerSide;
    private uint _configuredMode;

    internal bool WantsServerSide => _preference == ServerSide;

    internal void Bind(ClientSession session, ServerObject resource)
    {
        _session = session;
        _resource = resource;
    }

    internal void Configure()
    {
        if (_configuredMode != _preference)
        {
            _session.SendEvent(_resource, "configure", WireArgument.UInt32(_preference));
            _configuredMode = _preference;
        }
    }

    internal void Reset() => _configuredMode = 0;

    public void HandleRequest(ClientSession session, ServerObject target, DecodedMessage request)
    {
        var method = HandlerSupport.Require(target, request).Name;
        if (method == "destroy")
        {
            toplevel.RemoveDecoration();
            session.DestroyObject(target);
            return;
        }

        var mode = method == "unset_mode" ? ServerSide : request.Arguments[0].AsUInt32();
        if (mode is not (ClientSide or ServerSide))
        {
            throw new ProtocolErrorException(target.Id, 3, $"invalid decoration mode {mode}");
        }

        toplevel.SetDecorationPreference(() => _preference = mode);
    }
}
