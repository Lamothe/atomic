# ATOMIC ComfyUI Launcher

The launcher starts the local ComfyUI service and opens it in a browser. It uses the existing ComfyUI installation at `~/Projects/ComfyUI` and opens `http://127.0.0.1:8188/` when the service is ready.

Run `./launch.sh` to check for updates before starting. Use `./launch.sh --skip-update` to start the installed version directly. The desktop entry exposes both options.

The launcher keeps its log at `${XDG_STATE_HOME:-$HOME/.local/state}/comfyui-launcher/launch.log`.
