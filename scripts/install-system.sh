#!/usr/bin/env bash
set -euo pipefail
umask 022

[[ $EUID == 0 && $# == 3 ]] || { printf 'Run the repository installer as your normal user.\n' >&2; exit 2; }
tree="$1"
seat_user="$2"
enable_greeter="$3"
[[ $(id -u "$seat_user") != 0 ]]
test -x "$tree/release/session/Atomic.Compositor"
test -x "$tree/release/electron/electron"
test -x "$tree/release/bin/atomic-slicer"
test -x "$tree/release/pin/atomic-pin"

base=/usr/local/lib/atomic-suite
mkdir -p "$base/releases"
exec 9>"$base/install.lock"
flock 9
next="$(mktemp -d "$base/releases/build-XXXXXXXX")"
registration="$(mktemp -d "$base/.registration-XXXXXXXX")"
published=0
cleanup() {
    rm -rf -- "$registration"
    if (( !published )); then rm -rf -- "$next"; fi
}
trap cleanup EXIT

cp -a --no-preserve=ownership,context,xattr "$tree/release/." "$next/"
# The build may copy assets from a private checkout. Seat users need to
# read the installed payload and traverse its directories regardless.
chmod -R go=rX -- "$next"
chmod 755 "$next"

install -d /usr/local/bin /usr/local/share/applications /usr/share/wayland-sessions /etc/atomic
for launcher in atomic-session atomic-greeter; do
    cat > "$registration/$launcher" <<WRAPPER
#!/usr/bin/env bash
set -euo pipefail
root="\$(readlink -f $base/current)"
export ATOMIC_COMPOSITOR_PATH="\$root/session/Atomic.Compositor"
WRAPPER
    if [[ "$launcher" == atomic-session ]]; then
        cat >> "$registration/$launcher" <<'WRAPPER'
user_release="${XDG_DATA_HOME:-$HOME/.local/share}/atomic/updater/current/desktop/session"
if [[ -x "$user_release/Atomic.Compositor" && -f "$user_release/libcoreclr.so" ]]; then
    export ATOMIC_COMPOSITOR_PATH="$(cd -- "$user_release" && pwd -P)/Atomic.Compositor"
fi
WRAPPER
    fi
    printf 'exec "$root/session/%s" "$@"\n' "$launcher" >> "$registration/$launcher"
done
cat > "$registration/atomic-driver" <<'WRAPPER'
#!/usr/bin/env bash
exec /usr/local/lib/atomic-suite/current/driver/atomic-driver "$@"
WRAPPER
cat > "$registration/atomic-pin" <<'WRAPPER'
#!/usr/bin/env bash
exec /usr/local/lib/atomic-suite/current/pin/atomic-pin "$@"
WRAPPER

install -d /var/cache/atomic
if [[ ! -e /var/cache/atomic/login-wallpaper.jpg ]]; then
    install -m 644 -o "$seat_user" /dev/null /var/cache/atomic/login-wallpaper.jpg
fi

if ! id atomic-greeter >/dev/null 2>&1; then
    useradd --system --user-group --no-create-home --home-dir /run/atomic-greeter \
        --shell /usr/sbin/nologin --groups video,input,render atomic-greeter
fi
usermod -aG input "$seat_user"
printf '%s\n' 'd /run/atomic-greeter 0700 atomic-greeter atomic-greeter -' > "$registration/atomic-greeter.conf"
install -Dm644 "$registration/atomic-greeter.conf" /etc/tmpfiles.d/atomic-greeter.conf
systemd-tmpfiles --create /etc/tmpfiles.d/atomic-greeter.conf

cat > "$registration/greetd.toml" <<'CONFIG'
[terminal]
vt = 1

[default_session]
command = "/usr/local/bin/atomic-greeter"
user = "atomic-greeter"
CONFIG
install -m 644 "$registration/greetd.toml" /etc/atomic/greetd.toml

# Every launcher resolves the same release link, which changes only after copying succeeds.
ln -s "releases/${next##*/}" "$registration/current"
mv -Tf -- "$registration/current" "$base/current"
published=1
install -m 755 "$registration/"{atomic-session,atomic-greeter,atomic-driver,atomic-pin} "$tree/system/"{atomic-askpass,atomic-login-pin,atomic-web-browser} /usr/local/bin/
install -Dm644 "$tree/system/atomic-lock.pam" /usr/lib/pam.d/atomic-lock
install -Dm644 "$tree/system/atomic-desktop.pam" /usr/lib/pam.d/atomic-desktop
sed 's|/usr/bin/atomic-session|/usr/local/bin/atomic-session|' "$tree/system/atomic-desktop@.service" > "$registration/atomic-desktop@.service"
install -Dm644 "$registration/atomic-desktop@.service" /usr/local/lib/systemd/system/atomic-desktop@.service
install -m 644 "$tree/system/atomic.desktop" /usr/share/wayland-sessions/atomic.desktop
install -d /usr/local/share/icons
cp -a --no-preserve=ownership "$tree/system/icons/Atomic-Orbit" /usr/local/share/icons/
install -m 644 "$tree/system/applications/"*.desktop /usr/local/share/applications/

if [[ -f "$next/Applications/Scheduler/desktop/atomic-scheduler.service" ]]; then
    install -Dm644 "$next/Applications/Scheduler/desktop/atomic-scheduler.service" /usr/local/lib/systemd/user/atomic-scheduler.service
    install -d /usr/local/lib/systemd/user/default.target.wants
    ln -sfn ../atomic-scheduler.service /usr/local/lib/systemd/user/default.target.wants/atomic-scheduler.service
fi

# Remove old suite-generated launchers when installing over a source build.
for legacy_id in centrestage atomic-image-viewer; do
    legacy_launcher="/usr/local/share/applications/$legacy_id.desktop"
    if [[ -f "$legacy_launcher" ]] &&
        grep -Fxq "Exec=/usr/local/lib/atomic-suite/current/bin/$legacy_id %F" "$legacy_launcher"; then
        rm -- "$legacy_launcher"
    fi
done
update-desktop-database /usr/local/share/applications

if (( enable_greeter )); then
    cat > "$registration/atomic.conf" <<'CONFIG'
[Service]
ExecStart=
ExecStart=/usr/bin/greetd --config /etc/atomic/greetd.toml
CONFIG
    install -Dm644 "$registration/atomic.conf" /etc/systemd/system/greetd.service.d/atomic.conf
    systemctl daemon-reload
    systemctl enable --force greetd.service
    systemctl set-default graphical.target
    printf '\nATOMIC is installed. Reboot to use the ATOMIC greeter.\n'
else
    printf '\nATOMIC is installed. Use --enable-greeter to configure graphical login on the next boot.\n'
fi
