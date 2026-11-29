"""Dark, centered confirmation and error dialogs for the ATOMIC shell."""

import os
import sys


def show_dialog(heading, body, details=(), confirm_label=None):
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

    if confirm_label:
        dialog.add_response("confirm", confirm_label)
        dialog.set_response_appearance("confirm", Adw.ResponseAppearance.DESTRUCTIVE)

    response = "close"
    loop = GLib.MainLoop()

    def responded(_, answer):
        nonlocal response
        response = answer
        loop.quit()

    dialog.connect("response", responded)
    dialog.present(None)
    loop.run()
    return response == "confirm"


if __name__ == "__main__":
    heading, body, confirm_label = sys.argv[1:]
    sys.exit(0 if show_dialog(heading, body, confirm_label=confirm_label) else 1)
