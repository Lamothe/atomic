# Live module reload

Use `dotnet run --project tools/Atomic.Driver -- modules` to compare running builds with the installed files.
For a taskbar-only change, publish with `scripts/deploy.sh --taskbar`, then run
`dotnet run --project tools/Atomic.Driver -- reload taskbar`. Report the result and active build ID. A same-build reload
reinitializes the module with its existing code. For dashboard widgets, publish with `scripts/deploy.sh --dashboard` and
use `reload dashboard` or `reload <widget ID>` with the same driver. **ATOMIC Updater** offers **Reload modules** when live-reloadable changes are the only pending updates.
For window chrome, publish with `scripts/deploy.sh --window-chrome` and use `reload window-chrome` with the same driver.
Changes to shared compositor code take effect on the next ATOMIC login after a full publish.
If `modules` returns an unknown-command error, the running build predates the status command. Older reload-capable
builds accept `reload-taskbar` and return a generic acknowledgement.
