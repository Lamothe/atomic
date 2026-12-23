using Atomic.Desktop.Protocol;
using Atomic.Desktop.Server;

namespace Atomic.Desktop.Compositor;

/// <summary>Reports the logical workspace separately from the physical mode.</summary>
internal sealed class XdgOutputManager(OutputState state) : IRequestHandler
{
    internal const string Interface = "zxdg_output_manager_v1";

    public void HandleRequest(ClientSession session, ServerObject target, DecodedMessage request)
    {
        if (HandlerSupport.Require(target, request).Name == "destroy")
        {
            session.DestroyObject(target);
            return;
        }

        var outputId = request.Arguments[1].AsObject();
        if (!session.TryGetObject(outputId, out var resource) || resource.Handler is not OutputHandler)
        {
            throw new ProtocolErrorException(target.Id, ClientSession.ErrorInvalidObject, $"invalid output {outputId}");
        }

        var handler = new XdgOutput(state);
        var child = HandlerSupport.CreateChild(session, target, "zxdg_output_v1", handler, request.Arguments[0].AsNewId());
        handler.Bind(session, resource, child);
    }

    private sealed class XdgOutput(OutputState state) : IRequestHandler, IDisposable
    {
        private ServerObject? _bound;

        internal void Bind(ClientSession session, ServerObject output, ServerObject logical)
        {
            _bound = logical;
            state.BindLogical(session, output, logical);
        }

        public void HandleRequest(ClientSession session, ServerObject target, DecodedMessage request)
        {
            HandlerSupport.Require(target, request);
            Dispose();
            session.DestroyObject(target);
        }

        public void Dispose()
        {
            if (_bound is { } bound) state.Unbind(bound);
        }
    }
}
