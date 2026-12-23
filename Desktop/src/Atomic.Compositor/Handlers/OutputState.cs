using Atomic.Desktop.Protocol;
using Atomic.Desktop.Server;

namespace Atomic.Desktop.Compositor;

/// <summary>The shared output advertised by the desktop and its XWayland server.</summary>
internal sealed class OutputState(OutputInfo info)
{
    private readonly object _gate = new();
    private readonly Dictionary<ServerObject, ClientSession> _outputs = [];
    private readonly Dictionary<ServerObject, ClientSession> _logicalOutputs = [];
    private OutputInfo _info = info;

    internal void Bind(ClientSession session, ServerObject output)
    {
        lock (_gate)
        {
            OutputHandler.SendInitial(session, output, _info);
            _outputs.Add(output, session);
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
            foreach (var (logical, session) in _logicalOutputs)
            {
                SendLogicalSize(session, logical, _info);
                if (logical.Version < 3) session.TrySendEvent(logical, "done");
            }
            foreach (var (output, session) in _outputs)
            {
                if (output.Version < 2) continue;
                if (previous.Scale != _info.Scale)
                {
                    session.TrySendEvent(output, "scale", WireArgument.Int32(_info.Scale));
                }
                session.TrySendEvent(output, "done");
            }
        }
    }

    private static void SendLogicalSize(ClientSession session, ServerObject target, OutputInfo output)
    {
        var (width, height) = output.LogicalSize ?? (output.Width / output.Scale, output.Height / output.Scale);
        session.TrySendEvent(target, "logical_size", WireArgument.Int32(width), WireArgument.Int32(height));
    }
}
