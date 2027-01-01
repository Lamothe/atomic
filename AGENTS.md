# ATOMIC agent guidance

For live Desktop module reloads, follow `Desktop/AGENTS.md`.
For RPM building and publishing, follow `packaging/README.md`.

Before building or publishing, check the diff and identify which RPMs are
affected, including shared dependencies. Build and publish only those RPMs
by default. For a change confined to one application, always use `--only`
with that package (for example, `--only atomic-manager`). Do not run an
unscoped build or publisher for a change whose affected RPMs can be staged
and published individually. A full-suite publish gives unrelated RPMs new
versions and offers updates on computers that do not have the changed app.
Use a full-suite release only when explicitly requested or when the affected
RPMs cannot be shipped with a narrower release. Do not publish RPMs for
documentation-only changes.

## Single-application RPM updates

`packaging/publish-rpm.sh --only <target|package>` publishes one
application RPM without rebuilding the whole suite. From a clean
`origin/main` checkout on Mercury, the normal command is:

```bash
~/.local/bin/atomic-publish-rpm --only atomic-files
```

`--only` accepts either the build target (`files`) or the package name
(`atomic-files`). The publisher resolves it through
`Applications/Manager/targets.tsv`, stages only that target, builds and
signs only its RPM, and uploads only that RPM to a new
`atomic-rpms-<version-release>` GitHub release. It then merges that
package's metadata into the published repository, so every other package
keeps pointing at its existing release assets and machines are offered a
normal update for just the selected application. Without `--only`, the
existing full-suite process publishes Desktop and all applications and
replaces the repository metadata.

This path has been tested for every application target other than
Desktop: each one builds singly with a payload identical to its
full-build RPM, and Files was also published live as the pilot.

Do not scope a change to one application merely because it exposed the
problem. If a change touches shared code or shared runtime behaviour,
include all affected RPMs, using `--only` for each when supported. For
example, the Desktop Drive library is used by Files, Browser and Desktop;
an Electron runtime or ABI change affects `atomic-electron` and its
dependent applications. The same caution applies to packaging changes
that alter several RPMs.

See “Publish one application” in `packaging/README.md` for the commands.
