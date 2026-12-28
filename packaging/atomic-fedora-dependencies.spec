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
# for the RPM Fusion and ffmpeg requirements below: install.sh installs
# those separately so it can swap Fedora's ffmpeg-free for the RPM
# Fusion ffmpeg.
#
# RPM Fusion Free and Nonfree are required so that installing
# atomic-desktop also installs them. packaging/atomic.repo enables the
# RPM Fusion repositories, using the hosted keys in
# RPM-GPG-KEY-rpmfusion-{free,nonfree}-fedora-$releasever, before dnf
# starts the transaction. That ordering matters: without those repo
# sections a fresh system cannot resolve rpmfusion-*-release in the
# same transaction (no enabled repository provides it, and Fedora's
# ffmpeg-free does not provide ffmpeg). When targeting a new Fedora
# release, host the matching RPM-GPG-KEY-rpmfusion-*-fedora-<release>
# files from that release's rpmfusion-*-release packages.
#
# The same repository also publishes vendored copies of
# rpmfusion-*-release (packaging/vendor/, re-signed with the ATOMIC
# key). Those cover machines whose atomic.repo is older than the RPM
# Fusion sections, or from which RPM Fusion was removed: dnf can
# always resolve the *-release packages from here. The ffmpeg
# requirement still needs RPM Fusion enabled (current atomic.repo or
# an existing RPM Fusion install) on a machine that does not already
# have the RPM Fusion ffmpeg.
Name:           atomic-fedora-dependencies
Version:        1.0
Release:        4%{?dist}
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
Requires: ffmpeg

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
rpmfusion-free-release rpmfusion-nonfree-release ffmpeg
LIST

%files
%{_datadir}/atomic-fedora-dependencies/dependencies.txt

%changelog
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
