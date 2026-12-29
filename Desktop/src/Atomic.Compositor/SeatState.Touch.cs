using Atomic.Desktop.Protocol;
using Atomic.Desktop.Server;

namespace Atomic.Desktop.Compositor;

internal sealed partial class SeatState
{
    internal readonly record struct TouchPoint(int Slot, int TrackingId, double X, double Y);
    private readonly record struct TouchContact(int Id, TouchPoint Point);

    // Capture the original surface and resources for the interaction. A drag can
    // leave the window, and a newly bound wl_touch must not see an orphan motion/up.
    private sealed record TouchSequence(SurfaceHandler Surface, ClientSession Session, List<ServerObject> Resources)
    {
        public Dictionary<int, TouchContact> Contacts { get; } = [];
    }

    private readonly List<(ClientSession Session, ServerObject Object)> _touches = [];
    private TouchSequence? _touchSequence;
    private int _nextTouchId;

    internal void RegisterTouch(ClientSession session, ServerObject touch)
    {
        lock (_gate)
            _touches.Add((session, touch));
    }

    internal void UnregisterTouch(ServerObject touch)
    {
        lock (_gate)
        {
            _touches.RemoveAll(entry => entry.Object == touch);
            if (_touchSequence is { } sequence && sequence.Resources.Remove(touch) && sequence.Resources.Count == 0)
                _touchSequence = null;
        }
    }

    internal bool BeginTouch(SurfaceHandler surface)
    {
        lock (_gate)
        {
            if (!HasTouchDevice || !surface.IsInputVisible || surface.Session is not { } session)
                return false;
            var resources = Of(_touches, surface).Select(entry => entry.Object).ToList();
            if (resources.Count == 0)
                return false;
            CancelTouch();
            _touchSequence = new(surface, session, resources);
            return true;
        }
    }

    internal void SendTouchFrame(IReadOnlyList<TouchPoint> points, uint time, bool lifted)
    {
        lock (_gate)
        {
            if (_touchSequence is not { } sequence)
                return;
            if (!sequence.Surface.IsInputVisible)
            {
                CancelTouch();
                return;
            }

            var changed = false;
            foreach (var (slot, contact) in sequence.Contacts.ToArray())
            {
                if (points.Any(p => p.Slot == slot && p.TrackingId == contact.Point.TrackingId))
                    continue;
                var serial = sequence.Session.NextSerial();
                RememberInputSerial(sequence.Session, serial);
                Send(sequence, "up", WireArgument.UInt32(serial), WireArgument.UInt32(time), WireArgument.Int32(contact.Id));
                sequence.Contacts.Remove(slot);
                changed = true;
            }

            foreach (var point in points)
            {
                var local = sequence.Surface.LocalTouchCoordinates(point.X, point.Y);
                var x = WireArgument.FixedPoint(Fixed.FromDouble(local.X));
                var y = WireArgument.FixedPoint(Fixed.FromDouble(local.Y));
                if (!sequence.Contacts.TryGetValue(point.Slot, out var contact))
                {
                    var id = unchecked(++_nextTouchId);
                    var serial = sequence.Session.NextSerial();
                    RememberInputSerial(sequence.Session, serial);
                    RememberActivationInput(sequence.Session, sequence.Surface, serial);
                    Send(sequence, "down", WireArgument.UInt32(serial), WireArgument.UInt32(time),
                        WireArgument.Object(sequence.Surface.Id), WireArgument.Int32(id), x, y);
                    sequence.Contacts.Add(point.Slot, new(id, point));
                    changed = true;
                }
                else if (contact.Point != point)
                {
                    Send(sequence, "motion", WireArgument.UInt32(time), WireArgument.Int32(contact.Id), x, y);
                    sequence.Contacts[point.Slot] = contact with { Point = point };
                    changed = true;
                }
            }

            if (changed)
                Send(sequence, "frame");
            if (lifted)
                _touchSequence = null;
        }
    }

    internal void CancelTouch()
    {
        lock (_gate)
        {
            if (_touchSequence is not { } sequence)
                return;
            _touchSequence = null;
            if (sequence.Contacts.Count != 0)
                Send(sequence, "cancel");
        }
    }

    private static void Send(TouchSequence sequence, string name, params WireArgument[] arguments)
    {
        foreach (var touch in sequence.Resources)
            TrySend(sequence.Session, touch, name, arguments);
    }
}
