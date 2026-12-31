# ATOMIC agent guidance

For live Desktop module reloads, follow `Desktop/AGENTS.md`.
For RPM building and publishing, follow `packaging/README.md`.

## Single-application RPM updates

`packaging/publish-rpm.sh --only <target|package>` publishes one
application RPM without rebuilding the whole suite. Use it only when the
change is confined to that application, including its private or internal
code and assets.

Do not use `--only` merely because one application exposed the problem.
If a change touches shared code or shared runtime behaviour, publish the
full suite, or publish every affected application with `--only`. For
example, the Desktop Drive library is used by Files, Browser and Desktop;
an Electron runtime or ABI change affects `atomic-electron` and its
dependent applications. The same caution applies to packaging changes
that alter several RPMs.

See “Publish one application” in `packaging/README.md` for the commands.
