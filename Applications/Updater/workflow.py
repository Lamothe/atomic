"""Fetch, build and publish ATOMIC releases for the current account."""

import argparse
from contextlib import contextmanager
import fcntl
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

from release_status import InstalledBuild, describe_update

ASSETS = Path(__file__).resolve().parent
ORIGIN = "git@github.com:Lamothe/atomic.git"
BRANCH = "main"
SUITE_PREFIX = "/usr/local/lib/atomic-suite/current"
TARGETS = {
    key: (name, None if launcher == "-" else launcher)
    for key, name, launcher in (
        line.split("\t") for line in (ASSETS / "targets.tsv").read_text().splitlines()
    )
}


def xdg(name, fallback):
    return Path(os.environ.get(name) or Path.home() / fallback)


def user_data():
    return xdg("XDG_DATA_HOME", ".local/share")


def install_root():
    return user_data() / "atomic/updater"


def revision_for(target):
    release = install_root() / "current" / target
    if target == "updater" and (release / ".updater-bundled").is_file():
        return "bundled"
    path = release / ".revision"
    if not release.exists():
        path = Path(SUITE_PREFIX) / ".revision"
    return path.read_text().strip() if path.is_file() else None


def installed_builds():
    for key, (name, _) in TARGETS.items():
        revision = revision_for(key)
        if key == "updater" and revision in (None, "bundled"):
            continue
        receipt = install_root() / "current" / key / ".source-revision"
        source = receipt.read_text().strip() if receipt.is_file() else revision
        yield key, (name, InstalledBuild(revision, source))


def log(message):
    print(message, flush=True)


def run(*args, env=None, stdout=None):
    subprocess.run(args, env=env, stdout=stdout, check=True, stdin=subprocess.DEVNULL)


@contextmanager
def locked():
    base = install_root()
    base.mkdir(mode=0o700, parents=True, exist_ok=True)
    with (base / "update.lock").open("a") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise RuntimeError("An ATOMIC update is already in progress.") from None
        yield


def fetch(remote, branch, report=log):
    state = xdg("XDG_CACHE_HOME", ".cache") / "atomic/updater"
    state.mkdir(mode=0o700, parents=True, exist_ok=True)
    cache = state / "repo.git"
    if not (cache / "HEAD").is_file():
        run("git", "init", "--quiet", "--bare", cache)

    env = dict(os.environ, GIT_TERMINAL_PROMPT="0")
    if "GIT_SSH_COMMAND" not in env:
        env["GIT_SSH_COMMAND"] = "ssh -o BatchMode=yes -o ConnectTimeout=15"
    run("git", "check-ref-format", f"refs/heads/{branch}")
    history = ["--unshallow"] if (cache / "shallow").is_file() else []
    report(f"Fetching {branch} from {remote}")
    run("git", "-C", cache, "fetch", "--no-tags", *history, "--", remote,
        f"+refs/heads/{branch}:refs/atomic/upstream", env=env)
    commit = subprocess.check_output(
        ["git", "-C", cache, "rev-parse", "FETCH_HEAD"], text=True
    ).strip()
    summary = subprocess.check_output(
        ["git", "-C", cache, "log", "-1", "--format=%h %s", commit], text=True
    ).strip()
    report(f"Upstream: {summary}")
    return cache, commit


def build(cache, commit, selected, scratch):
    source = scratch / "source"
    source.mkdir()
    archive = scratch / "source.tar"
    run("git", "-C", cache, "archive", "--format=tar", f"--output={archive}", commit)
    run("tar", "-xf", archive, "-C", source)
    archive.unlink()

    recipe = ASSETS / "build-suite.sh"
    if not recipe.exists():
        recipe = ASSETS.parents[1] / "scripts/build-suite.sh"
    upstream_recipe = source / "scripts/build-suite.sh"
    # The manifest first shipped with the selective build interface.
    if (source / "Applications/Updater/targets.tsv").is_file():
        version = subprocess.check_output(
            [upstream_recipe, "--selective-targets-version"], text=True
        ).strip()
        if version != "1":
            raise RuntimeError("This revision needs a newer version of ATOMIC Updater.")
        recipe = upstream_recipe
    log("Selected: " + ", ".join(TARGETS[key][0] for key in selected))
    tree = scratch / "tree"
    env = dict(os.environ, ATOMIC_BUILD_SOURCE=str(source), ATOMIC_UPDATER_ASSETS=str(ASSETS),
               DOTNET_CLI_TELEMETRY_OPTOUT="1")
    run(recipe, tree, *selected, env=env)
    if "updater" in selected and not (source / "Applications/Updater/release_status.py").is_file():
        # Older source snapshots can build the suite using the installed Updater.
        run(ASSETS / "stage.sh", tree)
        (tree / "release/.updater-bundled").touch()
    return tree


def desktop_compatibility():
    system_session = Path(SUITE_PREFIX) / "session/Atomic.Compositor"
    wrapper = Path("/usr/local/bin/atomic-session")
    if system_session.is_file() and (
        not wrapper.is_file() or "/atomic/updater/current/desktop/session" not in wrapper.read_text()
    ):
        raise RuntimeError("This system-wide ATOMIC install needs a one-time upgrade with "
                           "the suite installer before it can load per-user Desktop builds.")

    # Existing VT and legacy login launchers look here for the user build.
    desktop = Path.home() / "Projects/atomic/Desktop"
    if (desktop / "scripts/atomic-dev.sh").is_file():
        return desktop / "build/atomic"
    if not system_session.is_file():
        raise RuntimeError("Install the ATOMIC login session first, or keep the standard "
                           "Desktop checkout at ~/Projects/atomic/Desktop for VT launches.")
    return None


def install_legacy_desktop(source, destination):
    if destination is None:
        return
    destination.parent.mkdir(parents=True, exist_ok=True)
    previous = Path(tempfile.mkdtemp(prefix=".atomic-before-update-", dir=destination.parent))
    try:
        run("cp", "-a", "--reflink=auto", f"{source}/.", previous)
        if destination.exists() or destination.is_symlink():
            run("mv", "--exchange", "--no-copy", "-T", previous, destination)
            log(f"Previous desktop build: {previous}")
        else:
            previous.rename(destination)
    except (OSError, subprocess.CalledProcessError):
        shutil.rmtree(previous)
        raise


def migrate_videos_settings():
    checkout = Path.home() / "Projects/atomic/Applications/HomeTheatre"
    config = Path(os.environ.get("HOME_THEATRE_CONFIG_DIR") or
                  xdg("XDG_CONFIG_HOME", ".config") / "atomic/home-theatre")
    for file in ("settings.local.json", "history.local.json", "history.mercury.local.json"):
        src = checkout / file
        dst = config / file
        if src.is_file() and not dst.exists() and not dst.is_symlink():
            config.mkdir(mode=0o700, parents=True, exist_ok=True)
            with tempfile.TemporaryDirectory(prefix=".atomic-videos-", dir=config) as scratch:
                copy = Path(scratch) / file
                shutil.copyfile(src, copy)
                copy.chmod(0o600)
                try:
                    os.link(copy, dst)
                except FileExistsError:
                    pass


def replace_link(path, destination):
    # Rename a sibling symlink so every reader sees either a complete old
    # destination or a complete new one.
    with tempfile.TemporaryDirectory(prefix=".atomic-link-", dir=path.parent) as scratch:
        link = Path(scratch) / "link"
        link.symlink_to(destination)
        link.replace(path)


def desktop_exec_path(path):
    value = str(path).replace("\\", "\\\\")
    for character in ('"', "`", "$"):
        value = value.replace(character, "\\" + character)
    return '"' + value.replace("\\", "\\\\").replace("%", "%%") + '"'


def launcher_text(entry, key, launcher):
    active = install_root() / "current" / key
    old_command = f"{SUITE_PREFIX}/bin/{launcher}"
    new_command = active / "bin" / launcher
    lines = []
    for line in entry.read_text().splitlines():
        if line.startswith(f"Exec={old_command}"):
            line = f"Exec={desktop_exec_path(new_command)}" + line[len(f"Exec={old_command}"):]
        elif line == f"TryExec={old_command}":
            line = f"TryExec={new_command}"
        elif line.startswith(f"Icon={SUITE_PREFIX}/"):
            line = f"Icon={active}/{line[len(f'Icon={SUITE_PREFIX}/'):]}"
        lines.append(line)
    return "\n".join(lines) + "\n"


def keep_files_icon(tree, active):
    relative = Path("Applications/Files/atomic-files.png")
    icon = tree / "release" / relative
    if icon.is_file():
        return

    entry = tree / "system/applications/local.atomic.Files.desktop"
    desktop = entry.read_text()
    generic = "\nIcon=system-file-manager\n"
    if generic not in desktop:
        return

    for release in (active / "files", user_data() / "atomic/files-app/current"):
        previous = release / relative
        if previous.is_file():
            shutil.copyfile(previous, icon)
            entry.write_text(desktop.replace(generic, f"\nIcon={SUITE_PREFIX}/{relative}\n", 1))
            break


def _in_tree(path, tree):
    try:
        return Path(path).resolve().is_relative_to(tree.resolve())
    except (OSError, RuntimeError):
        return False


def releases_in_use(releases):
    """Releases with a live process still holding files inside them."""
    in_use = set()
    for proc in Path("/proc").glob("[0-9]*"):
        for entry in (proc / "exe", proc / "cwd", *proc.glob("fd/*")):
            try:
                target = os.readlink(entry)
            except OSError:
                continue
            if _in_tree(target, releases):
                in_use.add(Path(target).resolve().relative_to(releases.resolve()).parts[0])
    return in_use


def prune_old_releases(base, keep_sets=2):
    """Drop superseded sets and releases after a successful publish.

    The current set and the previous one are retained for rollback and for
    apps already running from the previous build. Older sets and any release
    no retained set points at are removed, unless a running process still
    holds files inside the release.
    """
    releases = base / "releases"
    sets = base / "sets"
    if not releases.is_dir() or not sets.is_dir():
        return
    ordered = sorted(
        (entry for entry in sets.iterdir() if entry.is_dir()),
        key=lambda entry: entry.stat().st_mtime_ns, reverse=True)
    kept_sets = ordered[:keep_sets]
    kept = set()
    for entry in kept_sets:
        for link in entry.iterdir():
            if link.is_symlink():
                target = Path(os.readlink(link))
                if target.parent == releases and target.name:
                    kept.add(target.name)
    kept |= releases_in_use(releases)
    for entry in ordered[keep_sets:]:
        shutil.rmtree(entry, ignore_errors=True)
    for entry in releases.iterdir():
        if entry.is_dir() and entry.name not in kept:
            shutil.rmtree(entry, ignore_errors=True)
            log(f"Removed superseded release: {entry.name}")


def publish(tree, selected, commit, legacy_desktop=None):
    base = install_root()
    active = base / "current"
    releases = base / "releases"
    sets = base / "sets"
    menu = user_data() / "applications"
    for folder in (releases, sets, menu):
        folder.mkdir(parents=True, exist_ok=True)

    for key in selected:
        _, launcher = TARGETS[key]
        if launcher:
            path = tree / "release/bin" / launcher
            if not path.is_file() or not os.access(path, os.X_OK):
                raise RuntimeError(f"Build did not produce {launcher}.")
        elif not (tree / "release/session/libcoreclr.so").is_file() or not os.access(
            tree / "release/session/Atomic.Compositor", os.X_OK
        ):
            raise RuntimeError("Build did not produce a complete ATOMIC Desktop.")

    if "files" in selected:
        keep_files_icon(tree, active)

    with tempfile.TemporaryDirectory(prefix=".atomic-menu-", dir=menu) as scratch:
        entries = Path(scratch)
        for key in selected:
            _, launcher = TARGETS[key]
            if launcher:
                filename = f"{launcher}.desktop"
                entry = tree / "system/applications" / filename
                destination = entries / filename
                destination.write_text(launcher_text(entry, key, launcher))
                run("desktop-file-validate", destination)

        release = Path(tempfile.mkdtemp(prefix="build-", dir=releases))
        routes = Path(tempfile.mkdtemp(prefix="set-", dir=sets))
        published = False
        try:
            (tree / "release/.revision").write_text(commit + "\n")
            (tree / "release").replace(release)
            if active.is_dir():
                for link in active.iterdir():
                    if link.is_symlink() and link.name not in selected:
                        (routes / link.name).symlink_to(link.readlink())
            for key in selected:
                (routes / key).symlink_to(release)
            if "videos" in selected:
                migrate_videos_settings()
            if "desktop" in selected:
                install_legacy_desktop(release / "session", legacy_desktop)
            replace_link(active, routes)
            published = True
            try:
                prune_old_releases(base)
            except OSError as error:
                log(f"Old releases retained: {error}")
            log("Builds published.")
            for entry in entries.iterdir():
                entry.replace(menu / entry.name)
            # Older desktop shortcuts for Files and Browser use these paths.
            for key, legacy in (
                ("files", user_data() / "atomic/files-app/current"),
                ("browser", user_data() / "atomic-browser/current"),
            ):
                if key in selected and legacy.is_symlink():
                    replace_link(legacy, active / key)
            if any(TARGETS[key][1] for key in selected):
                database = shutil.which("update-desktop-database")
                if database:
                    subprocess.run([database, menu], check=False)
        finally:
            if not published:
                shutil.rmtree(routes)
                shutil.rmtree(release)


def main(argv=None):
    parser = argparse.ArgumentParser(description="Build and publish ATOMIC updates for your account.")
    parser.add_argument("--remote", default=ORIGIN)
    parser.add_argument("--branch", default=BRANCH)
    actions = parser.add_subparsers(dest="action", required=True)
    check = actions.add_parser("check", help="Check for suite updates and show commit messages")
    check.add_argument("--json", action="store_true", help="Print update status as JSON")
    update = actions.add_parser("update", help="Fetch, build and publish selected targets")
    update.add_argument("targets", nargs="*", metavar="TARGET")
    update.add_argument("--all", action="store_true", help="Select all targets")
    update.add_argument("--revision", help="Build only if this is still the latest upstream revision")
    actions.add_parser("list", help="List target IDs and installed revisions")
    actions.add_parser("install-launcher", help="Install this copy of Updater")
    args = parser.parse_args(argv)

    if args.action == "list":
        for key, (name, _) in TARGETS.items():
            log(f"{key:<12} {name:<25} {revision_for(key) or '—'}")
        return 0
    if os.geteuid() == 0:
        parser.error("Run Updater as the account that uses ATOMIC.")

    try:
        with locked():
            if args.action == "check":
                def report(message):
                    print(message, file=sys.stderr, flush=True)

                cache, commit = fetch(args.remote, args.branch, report if args.json else log)
                info = describe_update(cache, commit, dict(installed_builds()))
                if args.json:
                    log(json.dumps(info))
                else:
                    log({
                        "current": "ATOMIC is up to date.",
                        "available": "An ATOMIC update is available.",
                        "untracked": "The current installation could not be compared with upstream.",
                    }[info["state"]])
                    for change in info["commits"]:
                        components = ", ".join(change["components"])
                        suffix = f" · {components}" if components else ""
                        log(f"  {change['subject']}{suffix}")
                    if info["untracked"]:
                        log("No comparable source revision for " + ", ".join(info["untracked"]))
                    if info["local"]:
                        log("This update replaces local builds of " + ", ".join(info["local"]))
                return 0

            with tempfile.TemporaryDirectory(prefix=".atomic-update-", dir=install_root()) as staging:
                scratch = Path(staging)
                if args.action == "install-launcher":
                    tree = scratch / "tree"
                    run(ASSETS / "stage.sh", tree)
                    publish(tree, ("updater",), "bundled")
                    log("ATOMIC Updater is available in your application menu.")
                    return 0

                if args.all == bool(args.targets):
                    parser.error("Select target IDs or use --all.")
                unknown = set(args.targets) - TARGETS.keys()
                if unknown:
                    parser.error("Unknown targets: " + ", ".join(sorted(unknown)))
                selected = tuple(TARGETS if args.all else dict.fromkeys(args.targets))
                legacy_desktop = desktop_compatibility() if "desktop" in selected else None
                cache, commit = fetch(args.remote, args.branch)
                if args.revision and args.revision != commit:
                    raise RuntimeError("The upstream version changed. Check for updates before building.")
                tree = build(cache, commit, selected, scratch)
                log("Publishing to your account")
                publish(tree, selected, commit, legacy_desktop)
            if "desktop" in selected:
                log("Sign out of ATOMIC Desktop and back in to load the new desktop build.")
            if any(TARGETS[key][1] for key in selected):
                log("Reopen any updated apps that are running.")
        return 0
    except (OSError, RuntimeError, subprocess.CalledProcessError) as error:
        if args.action == "check" and args.json:
            print(f"Update check failed: {error}", file=sys.stderr, flush=True)
        else:
            log(f"Update failed: {error}")
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
