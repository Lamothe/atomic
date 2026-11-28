# ATOMIC

This repository is the canonical source for the ATOMIC Desktop Environment and its applications. Each project has its own build and run instructions.

| Project | Source | Purpose |
| --- | --- | --- |
| [ATOMIC Desktop](Desktop/README.md) | `Desktop/` | Wayland desktop environment and compositor |
| [Audio Studio](Applications/AudioStudio/README.md) | `Applications/AudioStudio/` | Audio recording and editing |
| [Home Theatre](Applications/HomeTheatre/README.md) | `Applications/HomeTheatre/` | Movie and TV playback |
| [Centre Stage](Applications/CentreStage/README.md) | `Applications/CentreStage/` | 3D model viewing and rendering |
| [ComfyUI Launcher](Applications/ComfyUILauncher/README.md) | `Applications/ComfyUILauncher/` | Starts ComfyUI and opens it in a browser |
| [Smart Home](Applications/SmartHome/README.md) | `Applications/SmartHome/` | IKEA Dirigera controls and automation |
| [Katana](Applications/Katana/README.md) | `Applications/Katana/` | BOSS Katana Artist editor and preset library |

The ATOMIC desktop launcher expects the checkout at `~/Projects/atomic`. Desktop builds and tests use `Desktop/Atomic.slnx`.

First-party .NET namespaces use `Atomic.Desktop` for the desktop and `Atomic.<App>` for each application, with subnamespaces such as `Atomic.Desktop.Compositor` and `Atomic.Katana.Core`.
