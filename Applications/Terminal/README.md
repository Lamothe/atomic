# ATOMIC Terminal

ATOMIC Terminal is a native .NET 10 app for Fedora, using GTK 4, libadwaita and VTE (the terminal engine used by Ptyxis). Its fixed defaults match the Ptyxis setup on Mercury: the GNOME dark terminal palette, Adwaita Mono 11, a block cursor, 10,000 lines of scrollback and a visual rather than audible bell. There is no preferences editor.

- Use **Ctrl+Shift+T** for a new tab, **Ctrl+Shift+N** for a new window and **Ctrl+Shift+F** to find text in the current terminal. New shells start in the active shell's local working directory.
- Use **Main Menu → Keyboard Shortcuts** or **Ctrl+?** for the read-only shortcut list. Shell shortcuts such as **Ctrl+C** still go to the shell. The terminal uses **Ctrl+Shift+C** and **Ctrl+Shift+V** for the clipboard.
- The app asks before closing tabs with running commands. When you close the last window, it remembers the window size and its shell tabs. A regular launch opens fresh shells in those directories; running commands and scrollback are never restored. State is stored under `${XDG_STATE_HOME:-$HOME/.local/state}/atomic/terminal/`.

## Build and run

On Fedora, install `dotnet-sdk-10.0`, `gtk4`, `libadwaita`, `vte291-gtk4` and `adwaita-mono-fonts`. The full suite installer installs these packages automatically. For an existing installation using ATOMIC Updater, install the VTE and font packages if they are missing.

From the repository root:

```sh
dotnet run --project Applications/Terminal/src/Atomic.Terminal
dotnet test Applications/Terminal/tests/Atomic.Terminal.Tests
scripts/build-suite.sh /path/to/stage terminal
```

Run `Applications/Terminal/tests/smoke.sh /path/to/stage/release/bin/local.atomic.Terminal` for a PTY and launcher smoke test with `xvfb-run` and `dbus-run-session`.

The staged launcher is `release/bin/local.atomic.Terminal`. Use `--working-directory DIR` to start in a particular folder, `--tab` to open in the active window, or `-- COMMAND ARGUMENTS` to run a command directly instead of starting your shell.
