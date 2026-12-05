using Atomic.Desktop.Protocol;
using Atomic.Desktop.Server;

namespace Atomic.Desktop.Compositor;

internal sealed class XdgActivationHandler(SeatState seat) : IRequestHandler
{
    internal const string Interface = "xdg_activation_v1";

    public void HandleRequest(ClientSession session, ServerObject target, DecodedMessage request)
    {
        switch (HandlerSupport.Require(target, request).Name)
        {
            case "destroy":
                session.DestroyObject(target);
                break;
            case "get_activation_token":
                HandlerSupport.CreateChild(session, target, "xdg_activation_token_v1",
                    new TokenRequest(seat), request.Arguments[0].AsNewId());
                break;
            case "activate":
                var surface = ResolveSurface(session, target, request.Arguments[1].AsObject());
                var token = request.Arguments[0].AsString();
                surface.WithScene(scene => scene.Activate(surface, seat, token));
                break;
        }
    }

    private static SurfaceHandler ResolveSurface(ClientSession session, ServerObject target, uint id)
    {
        if (session.TryGetObject(id, out var surface) && surface.Handler is SurfaceHandler handler)
        {
            return handler;
        }

        throw new ProtocolErrorException(target.Id, ClientSession.ErrorInvalidObject, $"invalid activation surface {id}");
    }

    private sealed class TokenRequest(SeatState seat) : IRequestHandler
    {
        private bool _committed;
        private uint _serial;
        private ServerObject? _seatObject;
        private SurfaceHandler? _source;

        public void HandleRequest(ClientSession session, ServerObject target, DecodedMessage request)
        {
            var method = HandlerSupport.Require(target, request).Name;
            if (method == "destroy")
            {
                session.DestroyObject(target);
                return;
            }
            if (_committed)
            {
                throw new ProtocolErrorException(target.Id, 0, "activation token already committed");
            }

            switch (method)
            {
                case "set_serial":
                    _serial = request.Arguments[0].AsUInt32();
                    var id = request.Arguments[1].AsObject();
                    if (!session.TryGetObject(id, out var boundSeat) || boundSeat.Handler is not SeatHandler)
                    {
                        throw new ProtocolErrorException(target.Id, ClientSession.ErrorInvalidObject, $"invalid activation seat {id}");
                    }
                    _seatObject = boundSeat;
                    break;
                case "set_surface":
                    _source = ResolveSurface(session, target, request.Arguments[0].AsObject());
                    break;
                case "set_app_id":
                    // This is a launch metadata hint, not proof of a window's identity.
                    break;
                case "commit":
                    _committed = true;
                    var serial = _seatObject is not null && session.TryGetObject(_seatObject.Id, out var bound)
                        && bound == _seatObject ? _serial : 0;
                    session.SendEvent(target, "done", WireArgument.String(seat.IssueActivationToken(session, serial, _source)));
                    break;
            }
        }
    }
}
