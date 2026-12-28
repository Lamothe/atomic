using Atomic.Desktop.Input;

namespace Atomic.Desktop.Compositor;

/// <summary>
/// Combines the legacy pointer stream with independent contacts on a direct evdev device.
/// Tracks slots separately from trackpads and reports only complete SYN_REPORT frames.
/// </summary>
internal sealed class TouchscreenPointer(TouchscreenAxes axes)
{
    private struct Slot
    {
        public int X;
        public int Y;
        public bool Active;
        public int TrackingId;
    }

    private int _x = axes.X.Value;
    private int _y = axes.Y.Value;
    private bool _contact;
    private bool _pressed;
    private bool _moved;

    private readonly TouchscreenSlots? _multitouch = axes.Multitouch;
    private readonly Slot[]? _slots = axes.Multitouch?.Positions.Select(position => new Slot { X = position.X, Y = position.Y }).ToArray();
    private int _selectedSlot = axes.Multitouch?.Selected ?? 0;
    private bool _slotsMoved;
    private bool _contactsChanged;

    internal readonly record struct Contact(int Slot, int TrackingId, double X, double Y);

    internal readonly record struct Frame(double X, double Y, bool? Pressed,
        bool MultipleContacts, (double X, double Y)? Centre, bool ContactsChanged, IReadOnlyList<Contact> Contacts);

    internal Frame? Process(InputEvent input)
    {
        switch (input)
        {
            case { Type: InputConstants.EventAbsolute, Code: InputConstants.AbsoluteX }:
                _x = input.Value;
                _moved = true;
                break;
            case { Type: InputConstants.EventAbsolute, Code: InputConstants.AbsoluteY }:
                _y = input.Value;
                _moved = true;
                break;
            case { Type: InputConstants.EventAbsolute } when _slots is { } slots:
                ReadSlot(slots, input.Code, input.Value);
                break;
            case { Type: InputConstants.EventKey, Code: InputConstants.ButtonTouch }:
                _contact = input.Value == InputConstants.KeyPressed;
                break;
            case { Type: InputConstants.EventSyn, Code: InputConstants.SynReport }:
                return FinishFrame();
        }

        return null;
    }

    private void ReadSlot(Slot[] slots, ushort code, int value)
    {
        if (code == InputConstants.AbsMtSlot)
        {
            _selectedSlot = value;
        }
        else if ((uint)_selectedSlot < (uint)slots.Length)
        {
            ref var slot = ref slots[_selectedSlot];
            switch (code)
            {
                case InputConstants.AbsMtTrackingId:
                    slot.Active = value >= 0;
                    slot.TrackingId = value;
                    _contactsChanged = true;
                    break;
                case InputConstants.AbsMtPositionX:
                    slot.X = value;
                    _slotsMoved = true;
                    break;
                case InputConstants.AbsMtPositionY:
                    slot.Y = value;
                    _slotsMoved = true;
                    break;
            }
        }
    }

    private Frame? FinishFrame()
    {
        // Apply all coordinates and contacts before routing, irrespective of event order.
        var pressed = _contact != _pressed ? _contact : (bool?)null;
        var contactsChanged = _contactsChanged;
        var report = pressed is not null || (_contact && (_moved || _slotsMoved || contactsChanged));
        _pressed = _contact;
        _moved = _slotsMoved = _contactsChanged = false;

        if (!report)
            return null;

        var contacts = new List<Contact>();
        (double X, double Y)? centre = null;
        if (_slots is { } slots && _multitouch is { } mt)
        {
            if (!_contact && (pressed == false || contactsChanged))
            {
                // No BTN_TOUCH means no fresh gesture, including after an interrupted stream.
                foreach (ref var slot in slots.AsSpan())
                {
                    slot.Active = false;
                }
            }
            else if (_contact)
            {
                double x = 0, y = 0;
                for (var i = 0; i < slots.Length; i++)
                {
                    var slot = slots[i];
                    if (!slot.Active)
                        continue;
                    var point = new Contact(i, slot.TrackingId, mt.X.Normalise(slot.X), mt.Y.Normalise(slot.Y));
                    contacts.Add(point);
                    x += point.X;
                    y += point.Y;
                }
                if (contacts.Count == 2)
                {
                    centre = (x / 2, y / 2);
                }
            }
        }
        var multiple = contacts.Count >= 2;
        var legacyX = axes.X.Normalise(_x);
        var legacyY = axes.Y.Normalise(_y);
        if (_contact && _slots is null)
            contacts.Add(new(0, 0, legacyX, legacyY));
        return new Frame(legacyX, legacyY, pressed, multiple, centre, contactsChanged, contacts);
    }
}
