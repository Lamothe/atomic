"""Dark, centered confirmation and error dialogs for the ATOMIC shell."""

import os
import sys


def show_dialog(heading, body, details=(), confirm_label=None, entry_length=None, initial_text=""):
    import gi

    # Adwaita controls the appearance of this window itself.
    os.environ.pop("GTK_THEME", None)
    gi.require_version("Gtk", "4.0")
    gi.require_version("Adw", "1")
    from gi.repository import Adw, GLib, Gtk, Pango

    GLib.set_prgname("org.atomic.ShellDialog")
    Adw.init()
    Adw.StyleManager.get_default().set_color_scheme(Adw.ColorScheme.FORCE_DARK)

    dialog = Adw.AlertDialog.new(heading, body)
    dialog.set_content_width(420)
    dialog.add_response("close", "_Cancel" if confirm_label else "_Close")
    dialog.set_default_response("close")
    dialog.set_close_response("close")

    if details:
        rows = Gtk.ListBox(selection_mode=Gtk.SelectionMode.NONE)
        rows.add_css_class("boxed-list")
        for detail in details:
            label = Gtk.Label(label=detail, xalign=0, wrap=True, wrap_mode=Pango.WrapMode.WORD_CHAR,
                              selectable=True, margin_top=10, margin_bottom=10, margin_start=14, margin_end=14)
            if confirm_label:
                label.add_css_class("monospace")
            row = Gtk.ListBoxRow(activatable=False, selectable=False)
            row.set_child(label)
            rows.append(row)

        scroll = Gtk.ScrolledWindow(hscrollbar_policy=Gtk.PolicyType.NEVER,
                                   propagate_natural_height=True, max_content_height=192, child=rows)
        dialog.set_extra_child(scroll)

    entry = None
    if entry_length is not None:
        entry = Gtk.Entry(placeholder_text="Section name", max_length=entry_length,
                          activates_default=True, text=initial_text)
        dialog.set_extra_child(entry)
        dialog.set_focus(entry)

    if confirm_label:
        dialog.add_response("confirm", confirm_label)
        appearance = Adw.ResponseAppearance.DESTRUCTIVE if entry is None else Adw.ResponseAppearance.SUGGESTED
        dialog.set_response_appearance("confirm", appearance)
        if entry is not None:
            dialog.set_default_response("confirm")
            dialog.set_response_enabled("confirm", bool(initial_text.strip()))
            entry.connect("changed", lambda field: dialog.set_response_enabled("confirm", bool(field.get_text().strip())))

    response = "close"
    loop = GLib.MainLoop()

    def responded(_, answer):
        nonlocal response
        response = answer
        loop.quit()

    dialog.connect("response", responded)
    dialog.present(None)
    if entry is not None:
        entry.select_region(0, -1)
    loop.run()
    if entry is not None:
        return entry.get_text().strip() if response == "confirm" else None
    return response == "confirm"


if __name__ == "__main__":
    if len(sys.argv) in (3, 4) and sys.argv[1] == "--section-name":
        entry_length = int(sys.argv[2])
        if len(sys.argv) == 4:
            name = show_dialog("Rename App Section", "Enter a new name for this section.", confirm_label="_Rename",
                               entry_length=entry_length, initial_text=sys.argv[3])
        else:
            name = show_dialog("New App Section", "Name the section for this app.", confirm_label="_Create",
                               entry_length=entry_length)
        if name is None:
            sys.exit(2)
        print(name)
        sys.exit(0)
    heading, body, confirm_label = sys.argv[1:]
    sys.exit(0 if show_dialog(heading, body, confirm_label=confirm_label) else 1)
