"""GTK application for the ATOMIC build and publish workflow."""

import queue
import subprocess
import sys
import threading

from workflow import ASSETS, TARGETS, main, revision_for


def launch():
    import gi

    gi.require_version("Adw", "1")
    gi.require_version("Gtk", "4.0")
    gi.require_version("Gdk", "4.0")
    from gi.repository import Adw, Gdk, Gio, GLib, Gtk

    class UpdaterWindow(Adw.ApplicationWindow):
        def __init__(self, app):
            super().__init__(application=app, title="ATOMIC Updater")
            self.set_default_size(660, 760)
            self.set_size_request(440, 420)
            self.checks = {}
            self.versions = {}
            self.busy = False
            self.events = queue.SimpleQueue()
            self.connect("close-request", lambda _: self.busy)

            bar = Adw.HeaderBar()
            bar.set_title_widget(Adw.WindowTitle(title="ATOMIC Updater"))
            self.check_button = Gtk.Button(label="Check for Updates")
            self.check_button.connect("clicked", lambda _: self.start("check"))
            bar.pack_end(self.check_button)
            self.activity_button = Gtk.ToggleButton(icon_name="utilities-terminal-symbolic",
                                                     tooltip_text="View activity")
            self.activity_button.connect("toggled", self.toggle_activity)
            bar.pack_start(self.activity_button)

            self.stack = Gtk.Stack(transition_type=Gtk.StackTransitionType.CROSSFADE, vexpand=True)
            self.stack.add_named(self.targets_page(), "targets")
            self.stack.add_named(self.activity_page(), "activity")

            self.status = Gtk.Label(label="Choose the apps to update.", xalign=0, wrap=True,
                                    hexpand=True)
            self.status.add_css_class("body")
            self.spinner = Gtk.Spinner()
            self.spinner.set_visible(False)
            self.update_button = Gtk.Button(label="Update Selected", valign=Gtk.Align.CENTER)
            self.update_button.add_css_class("suggested-action")
            self.update_button.connect("clicked", lambda _: self.start("update"))
            footer = Gtk.Box(spacing=12, margin_top=14, margin_bottom=14,
                             margin_start=20, margin_end=20)
            footer.append(self.spinner)
            footer.append(self.status)
            footer.append(self.update_button)

            content = Gtk.Box(orientation=Gtk.Orientation.VERTICAL)
            for widget in (bar, self.stack, Gtk.Separator(), footer):
                content.append(widget)
            self.set_content(content)
            self.refresh_versions()
            self.refresh_selection()

        def targets_page(self):
            columns = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=22, margin_top=24,
                              margin_bottom=24, margin_start=26, margin_end=26)
            source = Adw.PreferencesGroup(title="Source")
            repo = Adw.ActionRow(title="Lamothe/atomic", subtitle="Branch: main")
            repo.add_prefix(Gtk.Image.new_from_icon_name("folder-remote-symbolic"))
            self.upstream = Gtk.Label(valign=Gtk.Align.CENTER)
            self.upstream.add_css_class("dim-label")
            repo.add_suffix(self.upstream)
            source.add(repo)
            columns.append(source)

            targets = Adw.PreferencesGroup(
                title="Update targets",
                description="Build from the latest revision and publish to your account.",
            )
            self.select_all = Gtk.Button(label="Select All", valign=Gtk.Align.CENTER)
            self.select_all.add_css_class("flat")
            self.select_all.connect("clicked", self.toggle_all)
            targets.set_header_suffix(self.select_all)
            for key, (name, _) in TARGETS.items():
                row = Adw.ActionRow(title=name)
                row.add_css_class("update-target")
                check = Gtk.CheckButton(valign=Gtk.Align.CENTER)
                check.update_property([Gtk.AccessibleProperty.LABEL], [name])
                check.connect("toggled", lambda _: self.refresh_selection())
                row.add_prefix(check)
                row.set_activatable_widget(check)
                version = Gtk.Label(valign=Gtk.Align.CENTER)
                version.add_css_class("dim-label")
                row.add_suffix(version)
                self.checks[key] = check
                self.versions[key] = version
                targets.add(row)
            columns.append(targets)

            clamp = Adw.Clamp(maximum_size=660, tightening_threshold=540, child=columns)
            return Gtk.ScrolledWindow(child=clamp, hscrollbar_policy=Gtk.PolicyType.NEVER)

        def activity_page(self):
            self.output = Gtk.TextView(editable=False, cursor_visible=False, monospace=True,
                                       wrap_mode=Gtk.WrapMode.WORD_CHAR, left_margin=16,
                                       right_margin=16, top_margin=16, bottom_margin=16)
            self.output.set_tooltip_text("Output from Git and the ATOMIC build")
            return Gtk.ScrolledWindow(child=self.output, hexpand=True, vexpand=True)

        def selected(self):
            return [key for key, check in self.checks.items() if check.get_active()]

        def refresh_selection(self):
            count = len(self.selected())
            self.select_all.set_label("Clear Selection" if count == len(TARGETS) else "Select All")
            self.update_button.set_sensitive(not self.busy and count > 0)
            self.update_button.set_label("Update All" if count == len(TARGETS) else "Update Selected")

        def refresh_versions(self):
            for key, label in self.versions.items():
                revision = revision_for(key)
                label.set_label(
                    "Bundled" if revision == "bundled" else
                    f"Published · {revision[:8]}" if revision else ""
                )

        def toggle_all(self, _):
            state = len(self.selected()) < len(TARGETS)
            for check in self.checks.values():
                check.set_active(state)

        def toggle_activity(self, button):
            show = button.get_active()
            self.stack.set_visible_child_name("activity" if show else "targets")
            button.set_tooltip_text("View update targets" if show else "View activity")

        def start(self, action):
            selection = self.selected()
            self.busy = True
            self.check_button.set_sensitive(False)
            self.select_all.set_sensitive(False)
            for check in self.checks.values():
                check.set_sensitive(False)
            self.refresh_selection()
            self.spinner.set_visible(True)
            self.spinner.start()
            self.output.get_buffer().set_text("")
            if action == "check":
                self.status.set_label("Checking the ATOMIC repository…")
            else:
                self.status.set_label("Updating all targets…" if len(selection) == len(TARGETS)
                                      else f"Updating {len(selection)} selected…")
                self.activity_button.set_active(True)

            command = [sys.executable, "-B", "-u", str(ASSETS / "workflow.py"), action]
            if action == "update":
                command.extend(selection)
            worker = threading.Thread(target=self.run_workflow, args=(command,), daemon=True)
            worker.start()
            GLib.timeout_add(100, self.poll, action, selection)

        def run_workflow(self, command):
            try:
                with subprocess.Popen(command, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                      stderr=subprocess.STDOUT, text=True, errors="replace") as job:
                    for line in job.stdout:
                        self.events.put(("line", line))
                    self.events.put(("done", job.wait()))
            except OSError as error:
                self.events.put(("line", f"{error}\n"))
                self.events.put(("done", 1))

        def poll(self, action, selection):
            buffer = self.output.get_buffer()
            lines = []
            result = None
            for _ in range(500):
                try:
                    kind, value = self.events.get_nowait()
                except queue.Empty:
                    break
                if kind == "done":
                    result = value
                    break
                lines.append(value)
                if value.startswith("Upstream: "):
                    description = value.removeprefix("Upstream: ").strip()
                    self.upstream.set_label(f"Latest · {description.split(maxsplit=1)[0]}")
                    self.upstream.set_tooltip_text(description)
            if lines:
                buffer.insert(buffer.get_end_iter(), "".join(lines))
                mark = buffer.get_insert()
                buffer.place_cursor(buffer.get_end_iter())
                self.output.scroll_mark_onscreen(mark)

            if result is None:
                return GLib.SOURCE_CONTINUE

            self.busy = False
            self.spinner.stop()
            self.spinner.set_visible(False)
            self.check_button.set_sensitive(True)
            self.select_all.set_sensitive(True)
            for check in self.checks.values():
                check.set_sensitive(True)
            self.refresh_selection()
            self.refresh_versions()
            if result != 0:
                self.status.set_label("Check failed. See activity for details." if action == "check"
                                      else "Update failed. See activity for details.")
                self.activity_button.set_active(True)
            elif action == "check":
                self.status.set_label("Latest source found. Choose the apps to update.")
            elif "desktop" in selection:
                self.status.set_label("Published. Sign out and back in to update ATOMIC Desktop.")
            else:
                self.status.set_label("Published. Reopen updated apps to use the new builds.")
            return GLib.SOURCE_REMOVE

    app = Adw.Application(application_id="local.atomic.Updater",
                          flags=Gio.ApplicationFlags.DEFAULT_FLAGS)

    def activate(application):
        window = application.get_active_window() or UpdaterWindow(application)
        window.present()

    def load_style(_):
        style = Gtk.CssProvider()
        style.load_from_string("""
            .update-target > box.header {
                min-height: 35px;
                padding-top: 0;
                padding-bottom: 0;
            }
        """)
        Gtk.StyleContext.add_provider_for_display(
            Gdk.Display.get_default(), style, Gtk.STYLE_PROVIDER_PRIORITY_APPLICATION
        )

    GLib.set_application_name("ATOMIC Updater")
    app.connect("startup", load_style)
    app.connect("activate", activate)
    return app.run([sys.argv[0]])


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]) if len(sys.argv) > 1 else launch())
