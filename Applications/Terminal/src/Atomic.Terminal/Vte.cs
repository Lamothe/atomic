using System.Runtime.InteropServices;

namespace Atomic.Terminal;

// GirCore provides the GTK widget and signal infrastructure. VTE's GTK 4 ABI
// is small enough here to bind directly; VTE owns the PTY and VT emulation.
internal static unsafe partial class Vte
{
    internal const string Library = "libvte-2.91-gtk4.so.0";
    private const string Libc = "libc.so.6";
    internal const uint SearchPath = 1 << 2; // G_SPAWN_SEARCH_PATH
    internal const uint Multiline = 0x400, Utf = 0x80000, Caseless = 8; // PCRE2

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Colour(float Red, float Green, float Blue, float Alpha)
    {
        internal static Colour FromRgb(uint rgb) => new((rgb >> 16) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, 1);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Error { public uint Domain; public int Code; public nint Message; }

    internal static string ErrorMessage(nint error) => Marshal.PtrToStringUTF8(Marshal.PtrToStructure<Error>(error).Message) ?? "Unknown error";

    internal delegate void SpawnCallback(nint terminal, int pid, nint error, nint data);
    internal delegate void TerminalSignal(nint terminal, nint data);
    internal delegate void ChildSignal(nint terminal, int status, nint data);
    internal delegate void DestroySignal(nint data, nint closure);

    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_signal_connect_data", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nuint ConnectBell(nint terminal, string signal, TerminalSignal callback, nint data, DestroySignal destroy, int flags);
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_signal_connect_data", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nuint ConnectChild(nint terminal, string signal, ChildSignal callback, nint data, DestroySignal destroy, int flags);

    [LibraryImport(Library)] internal static partial nint vte_terminal_new();
    [LibraryImport(Library)] internal static partial nint vte_get_user_shell();
    [LibraryImport(Library)] internal static partial void vte_terminal_set_font(nint terminal, nint font);
    [LibraryImport(Library)] internal static partial void vte_terminal_set_colors(nint terminal, in Colour foreground, in Colour background, Colour* palette, nuint count);
    [LibraryImport(Library)] internal static partial void vte_terminal_set_scrollback_lines(nint terminal, nint lines);
    [LibraryImport(Library)] internal static partial void vte_terminal_set_audible_bell(nint terminal, int enabled);
    [LibraryImport(Library)] internal static partial void vte_terminal_set_bold_is_bright(nint terminal, int enabled);
    [LibraryImport(Library)] internal static partial void vte_terminal_set_allow_hyperlink(nint terminal, int enabled);
    [LibraryImport(Library)] internal static partial void vte_terminal_set_scroll_on_keystroke(nint terminal, int enabled);
    [LibraryImport(Library)] internal static partial void vte_terminal_set_scroll_on_output(nint terminal, int enabled);
    [LibraryImport(Library)] internal static partial void vte_terminal_set_backspace_binding(nint terminal, int binding);
    [LibraryImport(Library)] internal static partial void vte_terminal_set_delete_binding(nint terminal, int binding);
    [LibraryImport(Library)] internal static partial void vte_terminal_set_context_menu_model(nint terminal, nint menu);
    [LibraryImport(Library)] internal static partial nint vte_terminal_get_char_width(nint terminal);
    [LibraryImport(Library)] internal static partial nint vte_terminal_get_char_height(nint terminal);
    [LibraryImport(Library)] internal static partial nint vte_terminal_get_window_title(nint terminal);
    [LibraryImport(Library)] internal static partial int vte_terminal_get_has_selection(nint terminal);
    [LibraryImport(Library)] internal static partial void vte_terminal_copy_clipboard_format(nint terminal, int format);
    [LibraryImport(Library)] internal static partial void vte_terminal_paste_clipboard(nint terminal);
    [LibraryImport(Library)] internal static partial void vte_terminal_select_all(nint terminal);
    [LibraryImport(Library)] internal static partial void vte_terminal_reset(nint terminal, int clearTabs, int clearHistory);
    [LibraryImport(Library)] internal static partial void vte_terminal_set_font_scale(nint terminal, double scale);
    [LibraryImport(Library)] internal static partial nint vte_terminal_get_pty(nint terminal);
    [LibraryImport(Library)] internal static partial int vte_pty_get_fd(nint pty);
    [LibraryImport(Libc)] internal static partial int tcgetpgrp(int fd);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void vte_terminal_spawn_async(nint terminal, uint ptyFlags, string directory,
        nint argv, nint env, uint spawnFlags, nint setup, nint setupData, nint setupDestroy,
        int timeout, nint cancellable, SpawnCallback callback, nint data);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint vte_regex_new_for_search(string pattern, nint length, uint flags, out nint error);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint vte_regex_new_for_match(string pattern, nint length, uint flags, out nint error);
    [LibraryImport(Library)] internal static partial nint vte_regex_unref(nint regex);
    [LibraryImport(Library)] internal static partial void vte_terminal_search_set_regex(nint terminal, nint regex, uint flags);
    [LibraryImport(Library)] internal static partial void vte_terminal_search_set_wrap_around(nint terminal, int enabled);
    [LibraryImport(Library)] internal static partial int vte_terminal_search_find_next(nint terminal);
    [LibraryImport(Library)] internal static partial int vte_terminal_search_find_previous(nint terminal);
    [LibraryImport(Library)] internal static partial int vte_terminal_match_add_regex(nint terminal, nint regex, uint flags);
    [LibraryImport(Library)] internal static partial nint vte_terminal_check_hyperlink_at(nint terminal, double x, double y);
    [LibraryImport(Library)] internal static partial nint vte_terminal_check_match_at(nint terminal, double x, double y, out int tag);
    [LibraryImport("libglib-2.0.so.0")] internal static partial void g_free(nint memory);
    [LibraryImport("libglib-2.0.so.0")] internal static partial void g_error_free(nint error);
}
