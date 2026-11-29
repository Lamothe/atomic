"""Confirm and execute a Fedora RPM or Flatpak removal."""

import fcntl
import os
from pathlib import Path
import runpy
import subprocess
import sys

SERVICE = "org.rpm.dnf.v0"
ROOT = "/org/rpm/dnf/v0"


def show_dialog(*args, **kwargs):
    dialog = runpy.run_path(str(Path(__file__).with_name("atomic-dialog.py")))
    return dialog["show_dialog"](*args, **kwargs)


def owning_package(launcher):
    result = subprocess.run(
        ["/usr/bin/rpm", "-qf", "--queryformat", "%{NAME}-%{EPOCHNUM}:%{VERSION}-%{RELEASE}.%{ARCH}\n",
         "--", launcher],
        capture_output=True, text=True, check=False,
    )
    packages = result.stdout.splitlines()
    if result.returncode or len(packages) != 1:
        raise RuntimeError("Could not identify a single installed RPM that owns this launcher.")
    return packages[0]


def confirm(app, description, packages):
    return show_dialog(f"Uninstall {app}?", description, packages, confirm_label="_Uninstall")


def uninstall_rpm(launcher, app):
    from gi.repository import Gio, GLib

    package = owning_package(launcher)
    bus = Gio.bus_get_sync(Gio.BusType.SYSTEM, None)

    def call(path, interface, method, signature, *args, timeout=30000):
        return bus.call_sync(
            SERVICE, path, f"{SERVICE}.{interface}", method, GLib.Variant(signature, args),
            None, Gio.DBusCallFlags.NONE, timeout, None,
        ).unpack()

    (session,) = call(ROOT, "SessionManager", "open_session", "(a{sv})", {
        "load_available_repos": GLib.Variant("b", False),
        "config": GLib.Variant("a{ss}", {"clean_requirements_on_remove": "False"}),
    })
    try:
        call(session, "rpm.Rpm", "remove", "(asa{sv})", [package], {})
        items, result = call(session, "Goal", "resolve", "(a{sv})", {})
        if result != 0:
            (problems,) = call(session, "Goal", "get_transaction_problems_string", "()")
            raise RuntimeError("\n".join(problems) or "DNF could not resolve the removal.")

        removals = []
        for kind, action, _, _, rpm in items:
            if kind != "Package" or action != "Remove":
                raise RuntimeError("DNF proposed changes other than package removal.")
            removals.append(f"{rpm['name']}-{rpm['epoch']}:{rpm['version']}-{rpm['release']}.{rpm['arch']}")
        if package not in removals:
            raise RuntimeError("DNF did not select the app's package for removal.")

        if confirm(app, "DNF will remove these installed packages:", sorted(removals)):
            # Execute the same goal the dialog showed. Fedora's PolicyKit
            # rules decide whether the active user needs to authenticate.
            call(session, "Goal", "do_transaction", "(a{sv})", {
                "comment": GLib.Variant("s", "Remove application from the ATOMIC Dashboard"),
            }, timeout=GLib.MAXINT)
            if Path(launcher).exists():
                raise RuntimeError("DNF finished but the app's launcher is still installed.")
    finally:
        try:
            call(ROOT, "SessionManager", "close_session", "(o)", session)
        except GLib.Error as error:
            print(f"atomic-uninstall: could not close DNF session: {error}", file=sys.stderr)


def uninstall_flatpak(launcher, app):
    import gi

    gi.require_version("Flatpak", "1.0")
    from gi.repository import Flatpak, GLib

    launcher = Path(launcher)
    installation_path = launcher.parents[3].resolve()
    installations = [Flatpak.Installation.new_user(), *Flatpak.get_system_installations()]
    installation = next(
        (item for item in installations if Path(item.get_path().get_path()).resolve() == installation_path),
        None,
    )
    if installation is None:
        raise RuntimeError("This launcher does not belong to a configured Flatpak installation.")

    deployed_launcher = launcher.resolve(strict=True)
    app_root = installation_path / "app" / launcher.stem
    relative = deployed_launcher.relative_to(app_root)
    arch, branch = relative.parts[:2]
    installed = installation.get_installed_ref(Flatpak.RefKind.APP, launcher.stem, arch, branch)
    if not deployed_launcher.is_relative_to(Path(installed.get_deploy_dir()).resolve()):
        raise RuntimeError("The Flatpak launcher does not match the installed app.")

    ref = installed.format_ref()
    scope = "user installation" if installation.get_is_user() else "system installation"
    installation_id = installation.get_id()
    if installation_id and installation_id != "default":
        scope += f" ({installation_id})"
    transaction = Flatpak.Transaction.new_for_installation(installation)
    transaction.set_disable_dependencies(True)
    transaction.set_disable_related(True)
    transaction.add_uninstall(ref)
    declined = False
    unexpected = False

    def ready(resolved):
        nonlocal declined, unexpected
        operations = [(operation.get_operation_type(), operation.get_ref())
                      for operation in resolved.get_operations()]
        if operations != [(Flatpak.TransactionOperationType.UNINSTALL, ref)]:
            unexpected = True
            return False
        declined = not confirm(app, f"Flatpak will remove this app from the {scope}:", [ref])
        return not declined

    transaction.connect("ready-pre-auth", ready)
    try:
        transaction.run()
    except GLib.Error as error:
        if error.matches(Flatpak.Error.quark(), Flatpak.Error.ABORTED):
            if declined:
                return
            if unexpected:
                raise RuntimeError("Flatpak proposed changes beyond removing the selected app.") from error
        raise


def main(launcher, app):
    try:
        with (Path(os.environ["XDG_RUNTIME_DIR"]) / "atomic-uninstall.lock").open("a") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            parent = Path(launcher).parent
            if parent == Path("/usr/share/applications"):
                uninstall_rpm(launcher, app)
            elif parent.parts[-3:] == ("exports", "share", "applications"):
                uninstall_flatpak(launcher, app)
            else:
                raise RuntimeError("This launcher does not belong to a supported installation.")
    except Exception as error:
        message = ("An app removal is already open." if isinstance(error, BlockingIOError) else str(error))
        try:
            show_dialog("Could not uninstall application", app, [message])
        except Exception as dialog_error:
            print(f"atomic-uninstall: {message} ({dialog_error})", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(*sys.argv[1:]))
