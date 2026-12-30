# ATOMIC Home

ATOMIC Home controls an IKEA Dirigera hub from a local Electron app or a standalone .NET command. The desktop app starts a private loopback backend and shuts it down when the app quits. The CLI talks to Dirigera directly.

## Build and run

Requires .NET 10 and Node.js.

```sh
npm ci --prefix Atomic.Home/UI
npm ci --prefix Atomic.Home.Desktop
npm --prefix Atomic.Home.Desktop run setup:electron
npm --prefix Atomic.Home.Desktop run build
./bin/atomic-home-desktop
```

Configuration lives in `~/.config/atomic-home/settings.json`. Set `Dirigera.Ip` to the hub address. The app uses the existing pairing token at `~/.config/atomic/dirigera-token.json` by default. Set `Dirigera.StorePath` to share a different token file across the CLI and desktop app. If the hub has no saved pairing, use the pairing controls in the desktop app.

## Commands and schedules

```sh
./bin/atomic-home list
./bin/atomic-home on 'Table Light'
./bin/atomic-home dim 'Table Light' 25
./bin/atomic-home off 'Table Light'
./bin/atomic-home check ~/.config/atomic-home/jobs/bedtime.json
./bin/atomic-home run ~/.config/atomic-home/jobs/bedtime.json
```

Prefer device IDs from `list` where names overlap. Each job file contains an array of objects with `deviceName`, `action` and optional `brightness`. `check` resolves targets without changing device state. `run` applies absolute settings and returns a nonzero status if any action fails.

The migrated cron lines are in `~/.config/atomic-home/crontab`. Add them to the existing crontab without replacing unrelated jobs, then disable the corresponding Atomic rules to avoid duplicate runs. The job files include the disabled Wakeup Lights rule, which has no schedule.

## Automations

The desktop app can run automations while it is open, including when its window is
closed to the system tray. Use the tray icon to reopen ATOMIC Home or quit it. Your
existing start-at-login setting launches it hidden at login. Normal launches and the
tray icon open the window. You can also launch it hidden with
`./bin/atomic-home-desktop --start-hidden`; automations do not run when
ATOMIC Home is quit or the user session is unavailable.

The window refreshes device readings and automation status when opened or focused,
and every 10 minutes while visible. Refreshing does not discard unsaved automation
edits, and polling pauses while the window is hidden.

In **Automations**, add a rule, choose a local time and weekdays or a D-Bus signal,
then add one or more actions and save. For Katana's connection signal use path
`/com/atomic/Katana`, interface `com.atomic.Katana`, and member `Connected` (the
D-Bus form defaults to these values). Signals are matched on the session bus by
these three fields; any process on that bus can emit a matching signal. The app
uses `dbus-monitor`, which must be installed. Signals received while ATOMIC Home is
not running are missed. A scheduled rule is checked during its scheduled minute;
missed times are not replayed. Times use the computer's local timezone. Clock
changes and restarting within the scheduled minute can cause a run to be missed or
repeated. Actions are executed in order, and a failed action does not prevent the
remaining actions from being attempted. The editor shows the most recent result
since startup.

Rules are stored in `~/.config/atomic-home/automations.json`. Existing cron jobs
remain in place and are not imported or disabled; remove a corresponding cron entry
when you have configured and verified its replacement to avoid running both.
