if [[ $(uname -sm) != 'Linux x86_64' ]]; then
  printf '%s\n' 'ATOMIC Videos protected playback currently requires Linux x86-64.' >&2
  exit 1
fi
cache="${XDG_CACHE_HOME:-$HOME/.cache}/atomic/browser-widevine"
runtime="$cache/v46.0.0-alpha.15+wvcus-linux-x64"
runtime_url='https://github.com/castlabs/electron-releases/releases/download/v46.0.0-alpha.15%2Bwvcus/electron-v46.0.0-alpha.15%2Bwvcus-linux-x64.zip'
runtime_sha256='03e6dbcc2108914e3ab963494f9b4a5d85208a227236f0414d4c25ed9f4d3fa8'
