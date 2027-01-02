# ATOMIC Scheduler

Open **ATOMIC Scheduler** from the Dashboard. Home's **Edit schedule…** and
Manager's **Nightly schedule…** open the same editor directly on the selected
job. Scheduler owns the days, time, pause state and history; the apps own the
actual automation actions and fleet update policy.

Jobs run through `atomic-scheduler.service`, a systemd user service, not the
window or compositor. It starts with the user manager; opening Scheduler also
starts it in an already-running session. This does not enable login, lingering,
or keyring unlocking. Closing any window does not stop the service. Home's D-Bus
trigger rules still require the resident Home app.

Times use the computer's local timezone. Home has a one-minute start window;
Manager keeps its five-minute overnight window. Scheduler records the latest
missed occurrence rather than replaying old jobs, skips nonexistent local times
at a daylight-saving change and runs a repeated local time once. A claimed run
that loses its process is shown as interrupted rather than retried. Run now
requests expire after two minutes if the service can't start them. Manager's Run
now confirmation warns about possible restarts.

Existing Home time rules seed Scheduler once without altering their actions.
Manager's old enabled 4 am marker is backed up and retired when Scheduler adopts
its job. Legacy cron commands are not imported or removed automatically: verify
replacement Home rules first and remove only the matching cron entries to avoid
running the same actions twice. Configuration and history are per computer
under `$XDG_CONFIG_HOME/atomic-scheduler` and `$XDG_STATE_HOME/atomic-scheduler`
(defaults `~/.config` and `~/.local/state`). The UI shows the latest 20 records
for each job.

Run the automated checks with `dotnet run --project tests/Atomic.Scheduler.Tests`.
