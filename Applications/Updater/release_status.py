"""Compare the published suite with upstream and read its commit messages."""

from dataclasses import dataclass
import re
import subprocess


@dataclass(frozen=True)
class InstalledBuild:
    revision: str | None
    source: str | None


APP_SOURCES = {
    "desktop": ("Desktop/",),
    "files": ("Applications/Files/", "Applications/Shared/WindowChrome/GtkWindowChrome.cs"),
    "terminal": ("Applications/Terminal/", "Applications/Shared/WindowChrome/GtkWindowChrome.cs"),
    "netflix": ("Applications/Netflix/",),
    "browser": ("Applications/Browser/", "Applications/Shared/WindowChrome/controls.cjs",
                "Applications/Shared/WindowChrome/window.css"),
    "downloader": ("Applications/Downloader/",),
    "studio": ("Applications/AudioStudio/",),
    "piano": ("Applications/Piano/", "Applications/Shared/WindowChrome/GtkWindowChrome.cs"),
    "videos": ("Applications/HomeTheatre/",),
    "slicer": ("Applications/Slicer/", "scripts/install-slicer-profile.sh"),
    "viewer": ("Applications/CentreStage/", "Applications/Shared/WindowChrome/GtkWindowChrome.cs"),
    "comfyui": ("Applications/ComfyUILauncher/", "scripts/install-comfyui.sh"),
    "home": ("Applications/SmartHome/",),
    "katana": ("Applications/Katana/",),
    "updater": ("Applications/Updater/",),
}
ELECTRON_TARGETS = {"downloader", "studio", "videos", "slicer", "home", "katana"}
ELECTRON_SOURCES = (
    "Applications/Shared/profile.mjs",
    "Applications/Shared/WindowChrome/controls.cjs",
    "Applications/Shared/WindowChrome/window.css",
    "Applications/Shared/WindowChrome/window.mjs",
    "Applications/Slicer/package-lock.json",
)
SUITE_SOURCES = ("scripts/build-suite.sh",)


def git_output(cache, *args):
    return subprocess.check_output(
        ["git", "-C", cache, *args], text=True, errors="replace",
    )


def is_ancestor(cache, revision, latest):
    if not revision or not re.fullmatch(r"[a-f0-9]{40}|[a-f0-9]{64}", revision):
        return False
    return subprocess.run(
        ["git", "-C", cache, "merge-base", "--is-ancestor", revision, latest],
        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
    ).returncode == 0


def read_commits(cache, baseline, latest, paths=()):
    fields = git_output(
        cache, "log", "-z", "--format=%H%x00%s%x00%b", f"{baseline}..{latest}", "--", *paths,
    ).split("\0")[:-1]
    for revision, subject, body in zip(fields[::3], fields[1::3], fields[2::3]):
        yield revision, {
            "subject": subject or "Untitled commit",
            "body": body.strip(),
            "components": [],
        }


def describe_update(cache, latest, installed):
    revisions = {build.revision for _, build in installed.values()}
    sources = {build.source for _, build in installed.values()}
    known = {source for source in sources if is_ancestor(cache, source, latest)}
    untracked = [name for name, build in installed.values() if build.source not in known]
    local = [
        name for name, build in installed.values()
        if build.revision and build.revision != build.source
    ]
    commits = {}
    if len(revisions) == 1 and len(known) == 1 and not untracked and not local:
        baseline = next(iter(known))
        commits.update(read_commits(cache, baseline, latest))
    else:
        for target, (name, build) in installed.items():
            if build.source not in known or build.source == latest:
                continue
            paths = APP_SOURCES[target] + SUITE_SOURCES
            if target in ELECTRON_TARGETS:
                paths += ELECTRON_SOURCES
            for revision, info in read_commits(cache, build.source, latest, paths):
                commits.setdefault(revision, info)["components"].append(name)

    if commits:
        state = "available"
    elif untracked or local:
        state = "untracked"
    else:
        state = "current"
    order = git_output(cache, "rev-list", "--topo-order", latest).splitlines() if commits else []
    return {
        "revision": latest,
        "state": state,
        "untracked": untracked,
        "local": local,
        "commits": [commits[revision] for revision in order if revision in commits],
    }
