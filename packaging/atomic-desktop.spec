# A single source and staged build produce Desktop and optional app RPMs.
%global atomic_root /usr/lib/atomic-suite
%global atomic_caps %{_datadir}/atomic/capabilities
%global desktop_payload %{atomic_root}/releases/%{name}-%{version}-%{release}
%global ffmpeg_unit atomic-videos-ffmpeg.service
# Bundled libraries are private. In particular Electron must not provide
# Fedora's Vulkan loader, and its adjacent libffmpeg is not a system dep.
%global __provides_exclude_from ^%{atomic_root}/
%global __requires_exclude ^libffmpeg[.]so[(]
# atomic_only (passed by packaging/build-rpm.sh --only) limits the build to
# one package, for a single-package release. Unset builds the full
# Desktop + applications set from one staged suite.

Name:           atomic-desktop
Version:        %{atomic_version}
Release:        1%{?dist}
Summary:        ATOMIC Wayland desktop environment
License:        Proprietary
URL:            https://github.com/Lamothe/atomic
BuildArch:      x86_64
# Replaced by per-package runtime requirements when opting into the split repo.
Obsoletes:      atomic-fedora-dependencies < 1.1
Requires:       aspnetcore-runtime-10.0
Requires:       greetd
Requires:       pam
Requires:       /usr/bin/setpriv
Requires:       systemd
Requires:       dbus-tools
Requires:       gtk4
Requires:       fontconfig
Requires:       mesa-dri-drivers
Requires:       mesa-libEGL
Requires:       libglvnd-gles
Requires:       mesa-libgbm
Requires:       google-noto-sans-fonts
Requires:       google-noto-sans-mono-fonts
Requires:       adwaita-icon-theme
Requires:       xorg-x11-server-Xwayland
Requires:       xwayland-satellite
Requires:       pipewire
Requires:       pipewire-pulseaudio
Requires:       pipewire-utils
Requires:       wireplumber
Requires:       pulseaudio-utils
Requires:       xdg-desktop-portal-gtk
Requires:       gnome-keyring
Requires:       gnome-keyring-pam
Requires:       libsecret
Requires:       lxqt-policykit
Requires:       qt6-qtwayland
Requires:       zenity
Requires:       desktop-file-utils
Requires:       xdg-utils
Requires:       curl
Requires:       openssh-clients
Requires:       sudo
Requires:       plymouth-graphics-libs
Requires:       plymouth-plugin-script >= 26.134.222
Requires:       plymouth-plugin-label
Requires:       plymouth-scripts

%description
ATOMIC compositor, shell modules, on-screen keyboard, greeter and session
services. ATOMIC applications are packaged separately.

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-electron"
%package -n atomic-electron
Summary:        Shared Electron runtime for ATOMIC applications
Provides:       atomic-electron-abi = %{atomic_electron_version}
Requires:       gtk3
Requires:       libnotify
Requires:       mesa-dri-drivers
%description -n atomic-electron
The pinned Electron runtime used by compatible ATOMIC applications.
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-files"
%package -n atomic-files
Summary:        ATOMIC file manager
Requires:       dotnet-runtime-10.0
Requires:       gtk4
Requires:       libadwaita
Requires:       gvfs
Requires:       gvfs-smb
Requires:       gvfs-fuse
Requires:       gnome-desktop4
Requires:       gst-thumbnailers
Requires:       gstreamer1-plugin-libav
Requires:       adwaita-icon-theme
%description -n atomic-files
Browse local files, network shares and Google Drive on ATOMIC Desktop.
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-terminal"
%package -n atomic-terminal
Summary:        ATOMIC terminal emulator
Requires:       dotnet-runtime-10.0
Requires:       gtk4
Requires:       libadwaita
Requires:       vte291-gtk4
Requires:       adwaita-mono-fonts
%description -n atomic-terminal
Native GTK terminal emulator with tabs and ATOMIC window controls.
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-browser"
%package -n atomic-browser
Summary:        ATOMIC web browser
Requires:       atomic-electron-abi = %{atomic_electron_version}
Requires:       dotnet-runtime-10.0
Requires:       libsecret
%description -n atomic-browser
Chromium-based browser with tracking protection, site customisation and
optional ATOMIC Desktop integration.
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-downloader"
%package -n atomic-downloader
Summary:        ATOMIC BitTorrent client
Requires:       atomic-electron-abi = %{atomic_electron_version}
Requires:       aspnetcore-runtime-10.0
%description -n atomic-downloader
Manage BitTorrent downloads and transfers.
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-studio"
%package -n atomic-studio
Summary:        ATOMIC audio recorder and editor
Requires:       atomic-electron-abi = %{atomic_electron_version}
Requires:       aspnetcore-runtime-10.0
Requires:       pipewire-utils
Requires:       pulseaudio-utils
%description -n atomic-studio
Record and edit audio.
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-piano"
%package -n atomic-piano
Summary:        ATOMIC piano practice
Requires:       dotnet-runtime-10.0
Requires:       gtk4
Requires:       libadwaita
Requires:       pulseaudio-utils
%description -n atomic-piano
Practise piano notes with live microphone feedback.
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-videos"
%package -n atomic-videos
Summary:        ATOMIC video library and player
Requires:       aspnetcore-runtime-10.0
Requires:       gtk3
Requires:       libnotify
Requires:       mesa-dri-drivers
Requires:       rpmfusion-free-release
Requires:       systemd
Requires:       dnf5
%description -n atomic-videos
Play local films and television, with dedicated streaming views. Includes
its own pinned runtime and provisions FFmpeg with libx264.
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-slicer"
%package -n atomic-slicer
Summary:        ATOMIC 3D printing slicer
Requires:       atomic-electron-abi = %{atomic_electron_version}
Requires:       CuraEngine
%description -n atomic-slicer
Lay out STL models and export G-code for the Creality Ender-5 Pro.
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-images"
%package -n atomic-images
Summary:        ATOMIC image and screenshot tools
Requires:       dotnet-runtime-10.0
Requires:       gtk4
Requires:       libadwaita
%description -n atomic-images
View, annotate and redact images, and capture screenshots on ATOMIC Desktop.
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-3d-viewer"
%package -n atomic-3d-viewer
Summary:        ATOMIC 3D model viewer
Requires:       dotnet-runtime-10.0
Requires:       gtk4
Requires:       libadwaita
Requires:       mesa-dri-drivers
Requires:       zenity
%description -n atomic-3d-viewer
View and render 3D models.
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-comfyui-launcher"
%package -n atomic-comfyui-launcher
Summary:        ATOMIC ComfyUI launcher
Requires:       xdg-utils
%description -n atomic-comfyui-launcher
Start a separately managed ComfyUI installation and open it in a browser.
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-home"
%package -n atomic-home
Summary:        ATOMIC smart home controls
Requires:       atomic-scheduler
Requires:       atomic-electron-abi = %{atomic_electron_version}
Requires:       aspnetcore-runtime-10.0
%description -n atomic-home
Control IKEA Dirigera devices and manage home automations.
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-katana"
%package -n atomic-katana
Summary:        ATOMIC Katana amplifier editor
Requires:       atomic-electron-abi = %{atomic_electron_version}
Requires:       aspnetcore-runtime-10.0
Requires:       alsa-lib
%description -n atomic-katana
Edit BOSS Katana Artist settings and manage presets.
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-manager"
%package -n atomic-manager
Requires:       atomic-scheduler
Summary:        ATOMIC computer and RPM package manager
Provides:       atomic-updater = %{version}-%{release}
Obsoletes:      atomic-updater <= %{version}-%{release}
Requires:       dotnet-runtime-10.0
Requires:       gtk4
Requires:       libadwaita
Requires:       PackageKit
Requires:       dnf5
Requires:       dnf5-plugins
Requires:       openssh-clients
Requires:       sudo
%description -n atomic-manager
Manage Fedora and ATOMIC RPM updates locally or across a fleet over SSH.
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-scheduler"
%package -n atomic-scheduler
Summary:        ATOMIC schedule editor and user service
Requires:       dotnet-runtime-10.0
Requires:       gtk4
Requires:       libadwaita
Requires:       systemd
%description -n atomic-scheduler
Edit recurring ATOMIC jobs and view their run history.
%endif

%install
stage="%{atomic_stage}"
source_dir="%{atomic_packaging}"
%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-desktop"
payload="%{buildroot}%{desktop_payload}"
mkdir -p "$payload/system" "%{buildroot}/usr/bin" "%{buildroot}%{_datadir}/wayland-sessions"
for directory in session driver pin; do
    cp -a "$stage/release/$directory" "$payload/"
done
for helper in atomic-askpass atomic-login-pin atomic-web-browser; do
    install -m 755 "$stage/system/$helper" "$payload/system/$helper"
done
ln -s "releases/%{name}-%{version}-%{release}" "%{buildroot}%{atomic_root}/current"
# Owned by RPM but published only by the completed transaction scriptlet.
install -m 644 /dev/null "%{buildroot}%{atomic_root}/drive-release"

install -Dm644 "$stage/system/atomic-lock.pam" "%{buildroot}%{_prefix}/lib/pam.d/atomic-lock"
install -Dm644 "$stage/system/atomic-desktop.pam" "%{buildroot}%{_prefix}/lib/pam.d/atomic-desktop"
install -Dm644 "$stage/system/atomic-desktop@.service" "%{buildroot}%{_unitdir}/atomic-desktop@.service"

# Do not select the greeter, boot target or Plymouth theme in an RPM transaction.
sed -e 's|/usr/local/lib/atomic-suite/current|%{atomic_root}/current|g' \
    -e 's|/usr/local/bin/atomic-session|/usr/bin/atomic-session|g' \
    "$stage/system/atomic.desktop" > "%{buildroot}%{_datadir}/wayland-sessions/atomic.desktop"
for launcher in atomic-session atomic-greeter; do
    cat > "%{buildroot}/usr/bin/$launcher" <<WRAPPER
#!/usr/bin/bash
set -euo pipefail
export ATOMIC_COMPOSITOR_PATH="%{atomic_root}/current/session/Atomic.Compositor"
exec "%{atomic_root}/current/session/$launcher" "\$@"
WRAPPER
    chmod 755 "%{buildroot}/usr/bin/$launcher"
done

install -d "%{buildroot}%{_datadir}/icons"
cp -a "$stage/system/icons/Atomic-Orbit" "%{buildroot}%{_datadir}/icons/"

register="%{atomic_boot_splash}/atomic-register"
theme_dir="%{buildroot}%{_datadir}/plymouth/themes/atomic-register"
install -d "$theme_dir"
install -m 644 "$register/atomic-register.plymouth" "$register/atomic-register.script" "$register/hold.png" "$theme_dir/"
for index in $(seq 0 34); do
    install -m 644 "$register/frame-$index.png" "$theme_dir/"
done
install -Dm644 "%{atomic_boot_splash}/55-atomic-register.conf" \
    "%{buildroot}%{_datadir}/atomic/boot-splash/55-atomic-register.conf"
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-electron"
cp -a "$stage/release/electron" "%{buildroot}%{atomic_root}/electron"
%endif
bash "$source_dir/install-app-payloads.sh" "$stage" "%{buildroot}" "%{?atomic_only}"
%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-scheduler"
install -d "%{buildroot}%{_userunitdir}/default.target.wants"
sed 's|/usr/local/lib/atomic-suite/current/bin/atomic-scheduler|/usr/bin/atomic-scheduler|' \
    "$stage/release/Applications/Scheduler/desktop/atomic-scheduler.service" \
    > "%{buildroot}%{_userunitdir}/atomic-scheduler.service"
ln -s ../atomic-scheduler.service "%{buildroot}%{_userunitdir}/default.target.wants/atomic-scheduler.service"
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-videos"
install -Dm755 "$source_dir/atomic-videos-ffmpeg" "%{buildroot}%{_libexecdir}/atomic/atomic-videos-ffmpeg"
install -Dm644 "$source_dir/%{ffmpeg_unit}" "%{buildroot}%{_unitdir}/%{ffmpeg_unit}"
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-desktop"
%posttrans
# Publish only a completed Desktop release for the running Drive supervisor.
root=%{atomic_root}
release=%{name}-%{version}-%{release}
if [ "$(readlink "$root/current")" = "releases/$release" ] &&
   [ -x "$root/releases/$release/session/drive/Atomic.Drive.Service" ]; then
    if marker=$(mktemp "$root/.drive-release.XXXXXXXX"); then
        if printf '%%s\n' "$release" > "$marker" && chmod 644 "$marker"; then
            mv -fT -- "$marker" "$root/drive-release"
        fi
        rm -f -- "$marker"
    fi
fi
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-videos"
%post -n atomic-videos
# Preserve the old service's opt-out when migrating from the monolith.
if [ "$(readlink /etc/systemd/system/atomic-rpmfusion-ffmpeg.service)" = /dev/null ]; then
    systemctl mask %{ffmpeg_unit} >/dev/null 2>&1 || :
else
    systemctl enable %{ffmpeg_unit} >/dev/null 2>&1 || :
fi

%posttrans -n atomic-videos
# The service's DNF command waits for this transaction to finish. For
# offline updates the enabled unit runs at the next normal boot instead.
if [ -d /run/systemd/system ]; then
    systemctl start --no-block %{ffmpeg_unit} >/dev/null 2>&1 || :
fi

%preun -n atomic-videos
if [ "$1" -eq 0 ]; then
    systemctl --no-reload disable --now %{ffmpeg_unit} >/dev/null 2>&1 || :
fi
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-desktop"
%files
%dir %{atomic_root}
%dir %{atomic_root}/releases
%dir %{_datadir}/atomic
%{desktop_payload}/
%{atomic_root}/current
%ghost %{atomic_root}/drive-release
%{_datadir}/wayland-sessions/atomic.desktop
%{_datadir}/atomic/boot-splash/
%{_datadir}/plymouth/themes/atomic-register/
%{_datadir}/icons/Atomic-Orbit/
/usr/bin/atomic-session
/usr/bin/atomic-greeter
%{_prefix}/lib/pam.d/atomic-lock
%{_prefix}/lib/pam.d/atomic-desktop
%{_unitdir}/atomic-desktop@.service
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-electron"
%files -n atomic-electron
%dir %{atomic_root}
%{atomic_root}/electron/
%endif

%define app_files() %{expand:
%dir %{atomic_root}
%dir %{atomic_root}/apps
%dir %{_datadir}/atomic
%dir %{atomic_caps}
%{atomic_root}/apps/%{1}/
/usr/bin/%{1}
%{_datadir}/applications/%{1}.desktop
%{atomic_caps}/%{1}.capabilities
}

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-files"
%files -n atomic-files
%app_files atomic-files
%{_datadir}/applications/atomic-google-drive.desktop
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-terminal"
%files -n atomic-terminal
%app_files atomic-terminal
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-browser"
%files -n atomic-browser
%app_files atomic-browser
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-downloader"
%files -n atomic-downloader
%app_files atomic-downloader
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-studio"
%files -n atomic-studio
%app_files atomic-studio
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-piano"
%files -n atomic-piano
%app_files atomic-piano
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-videos"
%files -n atomic-videos
%app_files atomic-videos
%dir %{_libexecdir}/atomic
%{_libexecdir}/atomic/atomic-videos-ffmpeg
%{_unitdir}/%{ffmpeg_unit}
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-slicer"
%files -n atomic-slicer
%app_files atomic-slicer
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-images"
%files -n atomic-images
%app_files atomic-images
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-3d-viewer"
%files -n atomic-3d-viewer
%app_files atomic-3d-viewer
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-comfyui-launcher"
%files -n atomic-comfyui-launcher
%app_files atomic-comfyui-launcher
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-home"
%files -n atomic-home
%app_files atomic-home
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-katana"
%files -n atomic-katana
%app_files atomic-katana
%endif

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-manager"
%files -n atomic-manager
%app_files atomic-manager
%endif

%changelog
* Thu Dec 31 2026 Michael Lamothe - %{atomic_version}-1
- Package the Desktop and each optional application separately.

%if "%{?atomic_only}" == "" || "%{?atomic_only}" == "atomic-scheduler"
%files -n atomic-scheduler
%app_files atomic-scheduler
%{_userunitdir}/atomic-scheduler.service
%{_userunitdir}/default.target.wants/atomic-scheduler.service
%endif
