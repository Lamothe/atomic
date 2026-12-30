# ATOMIC Desktop suite as a single signed RPM.
#
# The payload is a staged suite tree produced by scripts/build-suite.sh:
#   <stage>/release/   suite payload (bin/, Applications/, electron/, ...)
#   <stage>/system/    generated .desktop files and session helpers
# packaging/build-rpm.sh supplies the stage, boot splash source and version.
#
# First step scope: the RPM installs alongside the existing Updater
# installs (system-wide under /usr/lib/atomic-suite) and does not yet
# replace them. Per-application capability files are installed under
# /usr/share/atomic/capabilities/ for the Desktop vault gatekeeper
# (see vault-design.md).
Name:           atomic-desktop
Version:        %{atomic_version}
Release:        1%{?dist}
Summary:        ATOMIC Desktop and applications
License:        Proprietary
URL:            https://github.com/Lamothe/atomic
BuildArch:      x86_64
Requires:       atomic-fedora-dependencies
# Declared here as well as in atomic-fedora-dependencies so that
# installing atomic-desktop directly always brings in RPM Fusion Free
# and Nonfree. The ATOMIC repository publishes vendored
# rpmfusion-*-release packages so these resolve in the same
# transaction on any machine with the ATOMIC repository enabled. The
# RPM Fusion FFmpeg is guaranteed by atomic-rpmfusion-ffmpeg.service
# from atomic-fedora-dependencies, not by a hard Requires here (see
# atomic-fedora-dependencies.spec).
Requires:       rpmfusion-free-release
Requires:       rpmfusion-nonfree-release
# Fedora Server may only have the text Plymouth renderer. Install what
# Register needs without changing which splash is selected.
Requires:       plymouth-graphics-libs
Requires:       plymouth-plugin-script >= 26.134.222
Requires:       plymouth-plugin-label
Requires:       plymouth-scripts
Requires:       fontconfig
Requires:       libsecret
Requires:       aspnetcore-runtime-10.0
Requires:       openssh-clients
Requires:       sudo
# Files uses the registered GStreamer thumbnailer, including on Fedora Server.
Requires:       gnome-desktop4
Requires:       gst-thumbnailers
Requires:       gstreamer1-plugin-libav

%description
ATOMIC Desktop environment and application suite, installed system-wide
from the ATOMIC package repository.

%install
stage="%{atomic_stage}"
payload="%{buildroot}/usr/lib/atomic-suite/releases/%{name}-%{version}-%{release}"

mkdir -p "$payload" \
    "%{buildroot}/usr/lib/atomic-suite" \
    "%{buildroot}/usr/share/applications" \
    "%{buildroot}/usr/share/wayland-sessions" \
    "%{buildroot}/usr/share/atomic/capabilities" \
    "%{buildroot}/usr/bin"

cp -a "$stage/release/." "$payload/"

# The dracut snippet is a template: do not rebuild any initramfs or
# add any host boot configuration during an RPM transaction.
register="%{atomic_boot_splash}/atomic-register"
theme_dir="%{buildroot}%{_datadir}/plymouth/themes/atomic-register"
install -d "$theme_dir"
install -m 644 "$register/atomic-register.plymouth" "$register/atomic-register.script" "$register/hold.png" "$theme_dir/"
for index in $(seq 0 34); do
    install -m 644 "$register/frame-$index.png" "$theme_dir/"
done
install -Dm644 "%{atomic_boot_splash}/55-atomic-register.conf" \
    "%{buildroot}%{_datadir}/atomic/boot-splash/55-atomic-register.conf"

# Browser's bundled extract-zip ships prebuilt native modules for every
# platform; rpm's ELF scanner turns the foreign ones (aarch64, armhf,
# musl, ...) into unsatisfiable requirements. Keep only linux-x64-gnu.
find "$payload/Applications/Browser/node_modules/@electron-internal/extract-zip" \
    -maxdepth 1 -name 'index.*.node' ! -name 'index.linux-x64-gnu.node' -delete 2>/dev/null || true
ln -s "releases/%{name}-%{version}-%{release}" "%{buildroot}/usr/lib/atomic-suite/current"
# Owned by RPM but only published by the completed transaction scriptlet.
install -m 644 /dev/null "%{buildroot}/usr/lib/atomic-suite/drive-release"

# System helpers staged by build_desktop (not under release/).
mkdir -p "$payload/system"
for helper in atomic-askpass atomic-login-pin atomic-web-browser; do
    if [ -f "$stage/system/$helper" ]; then
        install -m 755 "$stage/system/$helper" "$payload/system/$helper"
    fi
done

# Application launchers: point the generated desktop files at the RPM
# install root (/usr/lib/... instead of /usr/local/lib/...).
for desktop in "$stage"/system/applications/*.desktop; do
    [ -e "$desktop" ] || continue
    sed 's|/usr/local/lib/atomic-suite/current|/usr/lib/atomic-suite/current|g' \
        "$desktop" > "%{buildroot}/usr/share/applications/$(basename "$desktop")"
done

# Wayland session entry, generating a minimal one for staged trees
# built without the desktop target.
if [ -f "$stage/system/atomic.desktop" ]; then
    sed -e 's|/usr/local/lib/atomic-suite/current|/usr/lib/atomic-suite/current|g' \
        -e 's|/usr/local/bin/atomic-session|/usr/bin/atomic-session|g' \
        "$stage/system/atomic.desktop" \
        > "%{buildroot}/usr/share/wayland-sessions/atomic.desktop"
else
    cat > "%{buildroot}/usr/share/wayland-sessions/atomic.desktop" <<'SESSION'
[Desktop Entry]
Name=ATOMIC
Comment=ATOMIC Desktop session
Exec=/usr/bin/atomic-session
TryExec=/usr/bin/atomic-session
Type=Application
SESSION
fi

# Session wrappers (system RPM session; the per-user Updater session
# override in install-system.sh does not apply here).
for launcher in atomic-session atomic-greeter; do
    cat > "%{buildroot}/usr/bin/$launcher" <<WRAPPER
#!/usr/bin/env bash
set -euo pipefail
export ATOMIC_COMPOSITOR_PATH="/usr/lib/atomic-suite/current/session/Atomic.Compositor"
exec "/usr/lib/atomic-suite/current/session/$launcher" "\$@"
WRAPPER
    chmod 755 "%{buildroot}/usr/bin/$launcher"
done

# Per-application vault capabilities. Written only for applications
# actually present in this build; empty means no vault access.
write_capabilities() {
    app="$1"
    [ -f "%{buildroot}/usr/share/applications/$app.desktop" ] || return 0
    shift
    printf '%s\n' "$@" > "%{buildroot}/usr/share/atomic/capabilities/$app.capabilities"
}
write_capabilities atomic-browser vault.logins.read vault.logins.write
write_capabilities atomic-terminal vault.secrets.rpm-signing-passphrase.read
for desktop in "%{buildroot}/usr/share/applications"/atomic-*.desktop; do
    [ -e "$desktop" ] || continue
    app="$(basename "$desktop" .desktop)"
    [ -f "%{buildroot}/usr/share/atomic/capabilities/$app.capabilities" ] || \
        write_capabilities "$app" "# no vault access"
done

%files
%dir /usr/lib/atomic-suite
/usr/lib/atomic-suite/current
/usr/lib/atomic-suite/releases
%ghost /usr/lib/atomic-suite/drive-release
/usr/share/applications/
/usr/share/wayland-sessions/
/usr/share/atomic/capabilities/
%{_datadir}/atomic/boot-splash/
%{_datadir}/plymouth/themes/atomic-register/
/usr/bin/atomic-session
/usr/bin/atomic-greeter

%post
update-desktop-database /usr/share/applications 2>/dev/null || :

%posttrans
# A running session must not restart its Drive worker from a partial payload.
# Publish a completed release atomically, after the RPM transaction has installed it.
root=/usr/lib/atomic-suite
release=%{name}-%{version}-%{release}
if [ "$(readlink "$root/current")" = "releases/$release" ] &&
   [ -x "$root/releases/$release/session/drive/Atomic.Drive.Service" ]; then
    if marker=$(mktemp "$root/.drive-release.XXXXXXXX"); then
        if printf '%s\n' "$release" > "$marker" && chmod 644 "$marker"; then
            mv -fT -- "$marker" "$root/drive-release"
        fi
        rm -f -- "$marker"
    fi
fi

%postun
update-desktop-database /usr/share/applications 2>/dev/null || :

%changelog
* Sat Dec 26 2026 Michael Lamothe - %{atomic_version}-1
- Initial release: ATOMIC suite staged by build-suite.sh, installed
  system-wide alongside Updater installs, with per-application vault
  capability files.
