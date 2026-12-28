using Atomic.Desktop.Protocol;
using Atomic.Desktop.Server;

namespace Atomic.Desktop.Compositor;

/// <summary>The client's native Wayland touchscreen device.</summary>
internal sealed class TouchHandler(SeatState seat) : IRequestHandler, IDisposable
{
    private ServerObject? _self;

    internal void Bind(ClientSession session, ServerObject self)
    {
        _self = self;
        seat.RegisterTouch(session, self);
    }

    public void HandleRequest(ClientSession session, ServerObject target, DecodedMessage request)
    {
        var description = HandlerSupport.Require(target, request);
        if (description.Name != "release")
            throw new ProtocolErrorException(target.Id, ClientSession.ErrorInvalidMethod, $"unhandled request '{description.Name}'");

        Dispose();
        session.DestroyObject(target);
    }

    public void Dispose()
    {
        if (_self is not { } self)
            return;
        seat.UnregisterTouch(self);
        _self = null;
    }
}
