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

On an RPM installation, use `/usr/bin/atomic-home` in place of `./bin/atomic-home`.
The CLI subcommands don't require the desktop app or a graphical session. When
updating legacy cron entries, replace the old `smart-home` executable with
`/usr/bin/atomic-home` and use the current job paths under
`~/.config/atomic-home/jobs/`. Check each job before enabling it, and avoid
scheduling the same actions in both cron and the app.

## Automations

Timed automations run through [ATOMIC Scheduler](../Scheduler/README.md), even
with Home quit. D-Bus event automations need Home running, including when its
window is closed to the system tray. Use the tray icon to reopen ATOMIC Home or quit it.
Right-click Home in the ATOMIC Dashboard and select **Start at Login** to launch
it hidden at login without a Taskbar pin. Normal launches and the
tray icon open the window. You can also launch it hidden with
`./bin/atomic-home-desktop --start-hidden` for unattended event automations.

The window refreshes device readings and automation status when opened or focused,
and every 10 minutes while visible. Refreshing does not discard unsaved automation
edits, and polling pauses while the window is hidden.

In **Automations**, add a rule, choose **Time** or **D-Bus signal**, add one or
more actions and save. For timed rules, select **Edit schedule…** to manage
recurrence, run the saved rule on demand or view its history in Scheduler.
Existing timed rules keep their schedules; new rules are paused until you set a
schedule. Actions run in order and a failed action does not prevent the others
from being attempted. For Katana's connection signal use path
`/com/atomic/Katana`, interface `com.atomic.Katana` and member `Connected`.
The app uses `dbus-monitor`; signals received while Home is not running are missed.

Rules are stored in `~/.config/atomic-home/automations.json`. Existing cron jobs
remain in place and are not imported or disabled; remove a corresponding cron entry
when you have configured and verified its replacement to avoid running both.
