"""Resolve Flatpak app updates and abort before authentication or installation."""

import sys

import gi

gi.require_version("Flatpak", "1.0")
from gi.repository import Flatpak, GLib


def updates(installation):
    transaction = Flatpak.Transaction.new_for_installation(installation)
    transaction.set_no_interaction(True)
    transaction.set_disable_dependencies(True)
    transaction.set_disable_related(True)
    for ref in installation.list_installed_refs():
        if ref.get_kind() == Flatpak.RefKind.APP:
            transaction.add_update(ref.format_ref(), None, None)

    resolved = None

    def ready(preview):
        nonlocal resolved
        resolved = [operation.get_ref().split("/")[1] for operation in preview.get_operations()
                    if operation.get_operation_type() == Flatpak.TransactionOperationType.UPDATE
                    and operation.get_ref().startswith("app/")]
        return False  # Never authenticate, download, or deploy a transaction.

    transaction.connect("ready-pre-auth", ready)
    try:
        transaction.run()
    except GLib.Error as error:
        if resolved is None or not error.matches(Flatpak.Error.quark(), Flatpak.Error.ABORTED):
            raise
    if resolved is None:
        raise RuntimeError("Flatpak did not resolve the update preview")
    return resolved


def main():
    installations = [Flatpak.Installation.new_user(), *Flatpak.get_system_installations()]
    for app in sorted({app for installation in installations for app in updates(installation)}):
        print(app)


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        print(f"atomic-flatpak-updates: {error}", file=sys.stderr)
        sys.exit(1)
