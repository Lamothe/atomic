using Atomic.Desktop.Protocol;
using Atomic.Desktop.Server;

namespace Atomic.Desktop.Compositor;

/// <summary>The shared output advertised by the desktop and its XWayland server.</summary>
internal sealed class OutputState(OutputInfo info)
{
    private readonly object _gate = new();
    private readonly Dictionary<ServerObject, (ClientSession Session, bool XWayland)> _outputs = [];
    private readonly Dictionary<ServerObject, ClientSession> _logicalOutputs = [];
    private OutputInfo _info = info;

    internal void Bind(ClientSession session, ServerObject output, bool xwayland)
    {
        lock (_gate)
        {
            OutputHandler.SendInitial(session, output, xwayland ? XWaylandMode(_info) : _info);
            _outputs.Add(output, (session, xwayland));
        }
    }

    internal void BindLogical(ClientSession session, ServerObject output, ServerObject logical)
    {
        lock (_gate)
        {
            session.SendEvent(logical, "logical_position", WireArgument.Int32(0), WireArgument.Int32(0));
            SendLogicalSize(session, logical, _info);
            if (logical.Version >= 2)
            {
                session.SendEvent(logical, "name", WireArgument.String(_info.Name));
                session.SendEvent(logical, "description", WireArgument.String($"{_info.Make} {_info.Model}"));
            }
            if (logical.Version < 3) session.SendEvent(logical, "done");
            else if (output.Version >= 2) session.SendEvent(output, "done");
            _logicalOutputs.Add(logical, session);
        }
    }

    internal void Unbind(ServerObject resource)
    {
        lock (_gate)
        {
            _outputs.Remove(resource);
            _logicalOutputs.Remove(resource);
        }
    }

    internal void SetScale(OutputScale scale, (int Width, int Height) logicalSize)
    {
        lock (_gate)
        {
            var previous = _info;
            _info = previous with { Scale = scale.RasterScale, LogicalSize = logicalSize };
            var previousXMode = XWaylandMode(previous);
            var xMode = XWaylandMode(_info);
            foreach (var (logical, session) in _logicalOutputs)
            {
                SendLogicalSize(session, logical, _info);
                if (logical.Version < 3) session.TrySendEvent(logical, "done");
            }
            foreach (var (output, (session, xwayland)) in _outputs)
            {
                if (xwayland && (previousXMode.Width != xMode.Width || previousXMode.Height != xMode.Height))
                {
                    session.TrySendEvent(output, "mode", OutputHandler.ModeArguments(xMode));
                }
                if (output.Version < 2) continue;
                if (previous.Scale != _info.Scale)
                {
                    session.TrySendEvent(output, "scale", WireArgument.Int32(_info.Scale));
                }
                session.TrySendEvent(output, "done");
            }
        }
    }

    // The bridge sizes the X root from wl_output.mode, but its X window and
    // pointer coordinates use logical pixels times the integer raster scale.
    // At fractional desktop scales that can exceed the real mode, clipping
    // the X pointer before it reaches the right or bottom of the desktop.
    private static OutputInfo XWaylandMode(OutputInfo info) => info.LogicalSize is { } logical
        ? info with { Width = logical.Width * info.Scale, Height = logical.Height * info.Scale }
        : info;

    private static void SendLogicalSize(ClientSession session, ServerObject target, OutputInfo output)
    {
        var (width, height) = output.LogicalSize ?? (output.Width / output.Scale, output.Height / output.Scale);
        session.TrySendEvent(target, "logical_size", WireArgument.Int32(width), WireArgument.Int32(height));
    }
}
