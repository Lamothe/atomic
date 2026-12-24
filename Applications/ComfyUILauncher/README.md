# ATOMIC ComfyUI Launcher

ComfyUI is optional and installed separately. Follow the [ComfyUI installation instructions](https://docs.comfy.org/installation) and configure it to listen locally on port 8188. The ATOMIC installer and launcher do not install or update ComfyUI or its runtime.

The launcher opens an already-running server, starts `~/Projects/ComfyUI/comfyui.sh start` if that wrapper is available, or starts a `comfyui.service` unit from your user session. For an older ATOMIC-managed ComfyUI checkout, keep your models and workflows and configure a user service for that checkout, or start it before using the launcher.
