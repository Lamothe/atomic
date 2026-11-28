using System.Runtime.InteropServices;

namespace Atomic.Desktop.Compositor;

internal sealed unsafe partial class DesktopBus
{
    private const string ScreenSaver = "org.freedesktop.ScreenSaver";
    private const string ScreenSaverPath = "/org/freedesktop/ScreenSaver";
    private const string ScreenSaverXml = """
        <node>
          <interface name="org.freedesktop.ScreenSaver">
            <method name="Inhibit">
              <arg name="application_name" type="s" direction="in"/>
              <arg name="reason_for_inhibit" type="s" direction="in"/>
              <arg name="cookie" type="u" direction="out"/>
            </method>
            <method name="UnInhibit"><arg name="cookie" type="u" direction="in"/></method>
            <method name="GetActive"><arg name="active" type="b" direction="out"/></method>
          </interface>
        </node>
        """;

    private readonly Action<bool> _setIdleInhibited;
    private readonly Func<bool> _isBlanked;
    private readonly BusHandler _ownerChanged;
    private readonly Dictionary<uint, string> _inhibitors = [];
    private uint _nextCookie;

    private bool WatchInhibitorOwners(nint bus)
    {
        const string busService = "org.freedesktop.DBus";
        var result = sd_bus_match_signal(bus, 0, busService, "/org/freedesktop/DBus", busService, "NameOwnerChanged", _ownerChanged, 0);
        if (result < 0)
        {
            Console.Error.WriteLine($"atomic: screensaver inhibition unavailable ({result})");
        }
        return result >= 0;
    }

    private void HandleIdleInhibition(nint message, nint reply, string method)
    {
        var sender = Text(sd_bus_message_get_sender(message));
        if (!sender.StartsWith(':'))
        {
            throw new IOException("Missing D-Bus client name");
        }

        switch (method)
        {
            case "Inhibit":
                Require(sd_bus_message_has_signature(message, "ss"));
                uint cookie;
                do { cookie = ++_nextCookie; }
                while (cookie == 0 || _inhibitors.ContainsKey(cookie));
                Append(reply, cookie);
                _inhibitors.Add(cookie, sender);
                if (_inhibitors.Count == 1)
                {
                    _setIdleInhibited(true);
                }
                break;
            case "UnInhibit":
                Require(sd_bus_message_has_signature(message, "u"));
                var released = ReadUInt(message, (byte)'u');
                if (_inhibitors.GetValueOrDefault(released) == sender)
                {
                    _inhibitors.Remove(released);
                    if (_inhibitors.Count == 0)
                    {
                        _setIdleInhibited(false);
                    }
                }
                break;
            case "GetActive":
                Require(sd_bus_message_has_signature(message, ""));
                var active = _isBlanked() ? 1 : 0;
                Check(sd_bus_message_append_basic(reply, (byte)'b', (nint)(&active)));
                break;
            default:
                throw new IOException("Unknown screensaver method");
        }
    }

    private int OwnerChanged(nint message, nint userData, nint error)
    {
        if (_inhibitors.Count == 0) { return 0; }
        var name = ReadString(message);
        if (!name.StartsWith(':')) { return 0; }
        ReadString(message); // Old owner
        if (ReadString(message).Length != 0) { return 0; }

        foreach (var lease in _inhibitors)
        {
            if (lease.Value == name)
            {
                _inhibitors.Remove(lease.Key);
            }
        }
        if (_inhibitors.Count == 0)
        {
            _setIdleInhibited(false);
        }
        return 0;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int BusHandler(nint message, nint userData, nint error);

    [DllImport(Systemd)] private static extern int sd_bus_match_signal(nint bus, nint slot,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sender, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string iface, [MarshalAs(UnmanagedType.LPUTF8Str)] string member,
        BusHandler callback, nint userData);
    [DllImport(Systemd)] private static extern nint sd_bus_message_get_sender(nint message);
    [DllImport(Systemd)] private static extern int sd_bus_message_has_signature(nint message,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string signature);
}
