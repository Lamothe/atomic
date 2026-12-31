# ATOMIC agent guidance

For live Desktop module reloads, follow `Desktop/AGENTS.md`.
For RPM building and publishing, follow `packaging/README.md`.

## Single-application RPM updates

`packaging/publish-rpm.sh --only <target|package>` publishes one
application RPM without rebuilding the whole suite. From a clean
`origin/main` checkout on Mercury, the normal command is:

```bash
~/.local/bin/atomic-publish-rpm --only atomic-files
```

`--only` accepts either the build target (`files`) or the package name
(`atomic-files`). The publisher resolves it through
`Applications/Updater/targets.tsv`, stages only that target, builds and
signs only its RPM, and uploads only that RPM to a new
`atomic-rpms-<version-release>` GitHub release. It then merges that
package's metadata into the published repository, so every other package
keeps pointing at its existing release assets and machines are offered a
normal update for just the selected application. Without `--only`, the
existing full-suite process publishes Desktop and all applications and
replaces the repository metadata.

This path has been tested for every application target other than
Desktop: each one builds singly with a payload identical to its
full-build RPM, and Files was also published live as the pilot. Use
`--only` only when the change is confined to that application, including
its private or internal code and assets.

Do not use `--only` merely because one application exposed the problem.
If a change touches shared code or shared runtime behaviour, publish the
full suite, or publish every affected application with `--only`. For
example, the Desktop Drive library is used by Files, Browser and Desktop;
an Electron runtime or ABI change affects `atomic-electron` and its
dependent applications. The same caution applies to packaging changes
that alter several RPMs.

See “Publish one application” in `packaging/README.md` for the commands.
