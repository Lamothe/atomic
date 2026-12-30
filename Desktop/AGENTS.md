# Live module reload

Use `dotnet run --project tools/Atomic.Driver -- modules` to compare running builds with the installed files.
For a taskbar-only change, publish with `scripts/deploy.sh --taskbar`, then run
`dotnet run --project tools/Atomic.Driver -- reload taskbar`. Report the result and active build ID. A same-build reload
reinitialises the module with its existing code. For dashboard widgets, publish with `scripts/deploy.sh --dashboard` and
use `reload dashboard` or `reload <widget ID>` with the same driver.
For window chrome, publish with `scripts/deploy.sh --window-chrome` and use `reload window-chrome` with the same driver.

On the main **ATOMIC Updater** screen, **Update** reloads eligible modules after a live RPM install.
**Reload modules** appears when newer modules can be loaded into the running session and there are no actionable
RPM updates. If the running compositor is from a superseded RPM release, sign out and back in instead.
Changes to shared compositor code also take effect on the next ATOMIC login.
Once running a compositor with Drive supervision, subsequent RPM updates switch
only the Drive worker automatically after in-flight requests finish. Files or
Browser processes from a superseded release may still need to be reopened.
If `modules` returns an unknown-command error, the running build predates the status command. Older reload-capable
builds accept `reload-taskbar` and return a generic acknowledgement.
