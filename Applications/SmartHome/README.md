# Smart Home

Smart Home controls an IKEA Dirigera hub from a local Electron app or a standalone .NET command. The desktop app starts a private loopback backend and shuts it down when the window closes. The CLI talks to Dirigera directly.

## Build and run

Requires .NET 10 and Node.js.

```sh
npm ci --prefix SmartHome/UI
npm ci --prefix SmartHome.Desktop
npm --prefix SmartHome.Desktop run setup:electron
npm --prefix SmartHome.Desktop run build
./bin/smart-home-desktop
```

Configuration lives in `~/.config/smart-home/settings.json`. Set `Dirigera.Ip` to the hub address. The app uses the existing pairing token at `~/.config/atomic/dirigera-token.json` by default. Set `Dirigera.StorePath` to share a different token file across the CLI and desktop app. If the hub has no saved pairing, use the pairing controls in the desktop app.

## Commands and schedules

```sh
./bin/smart-home list
./bin/smart-home on 'Table Light'
./bin/smart-home dim 'Table Light' 25
./bin/smart-home off 'Table Light'
./bin/smart-home check ~/.config/smart-home/jobs/bedtime.json
./bin/smart-home run ~/.config/smart-home/jobs/bedtime.json
```

Prefer device IDs from `list` where names overlap. Each job file contains an array of objects with `deviceName`, `action` and optional `brightness`. `check` resolves targets without changing device state. `run` applies absolute settings and returns a nonzero status if any action fails.

The migrated cron lines are in `~/.config/smart-home/crontab`. Add them to the existing crontab without replacing unrelated jobs, then disable the corresponding Atomic rules to avoid duplicate runs. The job files include the disabled Wakeup Lights rule, which has no schedule.
