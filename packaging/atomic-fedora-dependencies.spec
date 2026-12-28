# ATOMIC's Fedora system dependencies as a single metapackage.
#
# Installing this package marks the dependency graph as required, so
# `dnf autoremove` keeps the packages ATOMIC needs even though no
# installed ATOMIC package depends on them (for example vte291-gtk4).
#
# Bump Version (or Release) whenever Requires changes, so machines with
# the repository enabled receive the new list via `dnf upgrade`.
#
# Keep this list in sync with fedora_packages in ../install.sh, except
# for the RPM Fusion requirements below: install.sh installs those
# separately so it can swap Fedora's ffmpeg-free for the RPM Fusion
# ffmpeg.
#
# RPM Fusion is guaranteed in two parts, neither of which assumes
# anything about the machine's prior state:
#
# 1. rpmfusion-free-release and rpmfusion-nonfree-release are hard
#    Requirements, and this repository publishes vendored copies of
#    them (packaging/vendor/, re-signed with the ATOMIC key). dnf can
#    therefore always resolve them from the ATOMIC repository in the
#    same transaction as this package, on a fresh machine, an older
#    atomic.repo, or a machine from which RPM Fusion was removed.
#    Installing them enables the RPM Fusion repositories.
#    packaging/atomic.repo also enables those repositories directly
#    (with the hosted RPM-GPG-KEY-rpmfusion-*-fedora-$releasever keys)
#    for machines set up from the documentation. When targeting a new
#    Fedora release, host the matching key files and replace the
#    vendored packages with that release's builds.
#
# 2. The RPM Fusion ffmpeg cannot be a hard Requirement: on a machine
#    where RPM Fusion is not yet enabled at solver time it does not
#    resolve in the same transaction, and where Fedora's ffmpeg-free
#    is installed it needs an explicit swap. Instead this package
#    ships atomic-rpmfusion-ffmpeg.service, enabled unconditionally.
#    It runs after every atomic-fedora-dependencies transaction
#    (%posttrans) and at every boot: if ffmpeg already provides the
#    libx264 encoder it exits quietly, otherwise it installs/swaps in
#    the RPM Fusion ffmpeg exactly as install.sh does, retrying on
#    failure. Removing RPM Fusion or ffmpeg therefore self-heals at
#    the next boot or ATOMIC update; `systemctl mask
#    atomic-rpmfusion-ffmpeg.service` opts out. Until it succeeds,
#    ATOMIC Videos may lack H.264 encoding; progress is in the journal
#    (`journalctl -u atomic-rpmfusion-ffmpeg`).
Name:           atomic-fedora-dependencies
Version:        1.0
Release:        6%{?dist}
Summary:        Fedora packages required by ATOMIC
License:        Proprietary
BuildArch:      noarch
URL:            https://github.com/Lamothe/atomic
Requires: dotnet-sdk-10.0
Requires: nodejs24
Requires: nodejs24-npm
Requires: git-core
Requires: curl
Requires: ca-certificates
Requires: cpio
Requires: unzip
Requires: greetd
Requires: dbus-tools
Requires: PackageKit
Requires: gtk3
Requires: gtk4
Requires: libadwaita
Requires: vte291-gtk4
Requires: adwaita-mono-fonts
Requires: gvfs
Requires: gvfs-smb
Requires: gvfs-fuse
Requires: libnotify
Requires: mesa-dri-drivers
Requires: mesa-libEGL
Requires: libglvnd-gles
Requires: mesa-libgbm
Requires: at-spi2-core
Requires: atk
Requires: cups-libs
Requires: alsa-lib
Requires: libXrandr
Requires: libXcomposite
Requires: libXdamage
Requires: nss
Requires: google-noto-sans-fonts
Requires: google-noto-sans-mono-fonts
Requires: adwaita-icon-theme
Requires: xorg-x11-server-Xwayland
Requires: xwayland-satellite
Requires: pipewire
Requires: pipewire-pulseaudio
Requires: pipewire-utils
Requires: wireplumber
Requires: pulseaudio-utils
Requires: xdg-desktop-portal-gtk
Requires: gnome-keyring
Requires: gnome-keyring-pam
Requires: lxqt-policykit
Requires: qt6-qtwayland
Requires: zenity
Requires: CuraEngine
Requires: desktop-file-utils
Requires: rpmfusion-free-release
Requires: rpmfusion-nonfree-release
Requires: systemd

%description
Metapackage declaring the Fedora packages ATOMIC requires. Install it
from the ATOMIC package repository to protect those packages from
`dnf autoremove` and to receive dependency-list updates with
`dnf upgrade`.

%install
mkdir -p %{buildroot}%{_datadir}/atomic-fedora-dependencies
cat > %{buildroot}%{_datadir}/atomic-fedora-dependencies/dependencies.txt <<'LIST'
dotnet-sdk-10.0 nodejs24 nodejs24-npm git-core curl ca-certificates cpio unzip
greetd dbus-tools PackageKit gtk3 gtk4 libadwaita vte291-gtk4 adwaita-mono-fonts
gvfs gvfs-smb gvfs-fuse libnotify mesa-dri-drivers mesa-libEGL libglvnd-gles mesa-libgbm
at-spi2-core atk cups-libs alsa-lib libXrandr libXcomposite libXdamage nss
google-noto-sans-fonts google-noto-sans-mono-fonts adwaita-icon-theme
xorg-x11-server-Xwayland xwayland-satellite
pipewire pipewire-pulseaudio pipewire-utils wireplumber pulseaudio-utils
xdg-desktop-portal-gtk gnome-keyring gnome-keyring-pam lxqt-policykit qt6-qtwayland zenity
CuraEngine desktop-file-utils
rpmfusion-free-release rpmfusion-nonfree-release
LIST

# RPM Fusion FFmpeg setup service (see the header comment). The
# script mirrors the RPM Fusion step in install.sh.
mkdir -p %{buildroot}/usr/libexec/atomic %{buildroot}/usr/lib/systemd/system
cat > %{buildroot}/usr/libexec/atomic/atomic-rpmfusion-ffmpeg <<'SCRIPT'
#!/usr/bin/env bash
if ffmpeg -hide_banner -h encoder=libx264 2>/dev/null | grep -q '^Encoder libx264 '; then
    exit 0
fi
printf 'atomic-rpmfusion-ffmpeg: installing RPM Fusion packages and FFmpeg\n'
for fusion in free nonfree; do
    if ! rpm -q "rpmfusion-$fusion-release" >/dev/null; then
        dnf install -y --setopt=install_weak_deps=False "rpmfusion-$fusion-release" || exit 1
    fi
done
if rpm -q ffmpeg-free >/dev/null; then
    dnf swap -y --setopt=install_weak_deps=False ffmpeg-free ffmpeg --allowerasing || exit 1
else
    dnf install -y --setopt=install_weak_deps=False ffmpeg --allowerasing || exit 1
fi
dnf -y mark user rpmfusion-free-release rpmfusion-nonfree-release ffmpeg || true
# Installed-but-broken FFmpeg (for example libraries removed outside
# dnf, so `dnf install ffmpeg` is a no-op): install whatever provides
# the shared libraries ldd reports missing, then fall through to the
# final probe.
for lib in $(ldd "$(command -v ffmpeg)" 2>/dev/null | awk '/not found/{print $1}'); do
    dnf install -y --setopt=install_weak_deps=False "$lib" \
        || dnf install -y --setopt=install_weak_deps=False "*/$lib" || true
    # If the provider was already installed in the rpmdb, the install
    # above is a no-op and the missing file stays missing; reinstall
    # the provider to put it back.
    provider="$(dnf repoquery --latest-limit 1 --queryformat '%%{name}' --whatprovides "$lib()(64bit)" 2>/dev/null | head -n 1)"
    if [ -z "$provider" ]; then
        provider="$(dnf repoquery --latest-limit 1 --queryformat '%%{name}' --whatprovides "$lib" 2>/dev/null | head -n 1)"
    fi
    if [ -n "$provider" ]; then
        dnf -y reinstall --setopt=install_weak_deps=False "$provider" || true
    fi
done
if ffmpeg -hide_banner -h encoder=libx264 2>/dev/null | grep -q '^Encoder libx264 '; then
    printf 'atomic-rpmfusion-ffmpeg: FFmpeg now provides libx264\n'
    exit 0
fi
printf 'atomic-rpmfusion-ffmpeg: FFmpeg still lacks libx264\n' >&2
exit 1
SCRIPT
chmod 755 %{buildroot}/usr/libexec/atomic/atomic-rpmfusion-ffmpeg
cat > %{buildroot}/usr/lib/systemd/system/atomic-rpmfusion-ffmpeg.service <<'UNIT'
[Unit]
Description=Ensure RPM Fusion FFmpeg (libx264) for ATOMIC
After=network-online.target
Wants=network-online.target

[Service]
Type=oneshot
ExecStart=/usr/libexec/atomic/atomic-rpmfusion-ffmpeg
Restart=on-failure
RestartSec=60
RemainAfterExit=yes

[Install]
WantedBy=multi-user.target
UNIT

%post
if command -v systemctl >/dev/null; then
    systemctl enable atomic-rpmfusion-ffmpeg.service >/dev/null 2>&1 || true
fi

%posttrans
# Satisfy the FFmpeg requirement immediately after live transactions;
# --no-block because the service's own dnf run must wait for this
# transaction to finish. In offline (PackageKit) transactions this
# does nothing and the enabled unit runs at boot instead.
if command -v systemctl >/dev/null && [ -d /run/systemd/system ]; then
    systemctl start --no-block atomic-rpmfusion-ffmpeg.service >/dev/null 2>&1 || true
fi

%postun
if [ "$1" -eq 0 ] && command -v systemctl >/dev/null; then
    systemctl disable atomic-rpmfusion-ffmpeg.service >/dev/null 2>&1 || true
fi

%files
%{_datadir}/atomic-fedora-dependencies/dependencies.txt
/usr/libexec/atomic/atomic-rpmfusion-ffmpeg
/usr/lib/systemd/system/atomic-rpmfusion-ffmpeg.service

%changelog
* Mon Dec 28 2026 Michael Lamothe - 1.0-6
- Setup service: when FFmpeg is installed but cannot start because
  shared libraries are missing, install the packages providing them
  instead of retrying a no-op `dnf install ffmpeg` forever.

* Mon Dec 28 2026 Michael Lamothe - 1.0-5
- Guarantee the RPM Fusion FFmpeg with the atomic-rpmfusion-ffmpeg
  service instead of a hard Requires. The service is enabled
  unconditionally, runs after installation and at every boot, and
  installs/swaps in the RPM Fusion FFmpeg whenever ffmpeg lacks
  libx264, without assuming RPM Fusion or a current atomic.repo is
  already present. rpmfusion-*-release remain hard Requirements,
  resolved from the vendored copies published in this repository.

* Mon Dec 28 2026 Michael Lamothe - 1.0-4
- Publish vendored rpmfusion-free-release and rpmfusion-nonfree-release
  packages in the ATOMIC repository so the RPM Fusion requirements
  resolve even with an older atomic.repo. Refreshing atomic.repo is
  still required on machines that lack the RPM Fusion ffmpeg.

* Mon Dec 28 2026 Michael Lamothe - 1.0-3
- Require rpmfusion-free-release, rpmfusion-nonfree-release and ffmpeg,
  so installing atomic-desktop on a fresh system also installs RPM
  Fusion Free and Nonfree and the RPM Fusion ffmpeg. atomic.repo now
  enables the RPM Fusion repositories so they resolve in one transaction.

* Sat Dec 26 2026 Michael Lamothe - 1.0-2
- Declare every prerequisite with Requires so dnf autoremove retains them.

* Sat Dec 26 2026 Michael Lamothe - 1.0-1
- Initial release: ATOMIC Fedora prerequisites formerly installed by install.sh.
