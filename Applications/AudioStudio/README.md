# ATOMIC Studio

ATOMIC Studio is a standalone desktop recorder and editor. It runs locally with Electron, Vue, and a .NET 10 backend. The project has its own local library and works offline after setup.

## Run from source

Install Node.js 24 and the .NET 10 SDK. From this folder, run:

```sh
npm ci
npm run setup:electron
npm start
```

`npm run build` type-checks and builds the renderer and compiles the backend. Once built, `npm exec -- electron .` launches the existing build.

## Recording and storage

Add and arm a track, select an input under **Recording input**, and press **Record**. Single-track mode supports overdubbing. Both recording modes use the same editor, mixer, and WAV export. **Projects** opens the local library. **Save** writes the project and its WAV assets, and the app keeps an autosaved draft of the current project.

The Electron main process starts and stops the .NET backend. It keeps the loopback API private to the app and gives the renderer a stable origin for draft recovery. The library lives under `library` in Electron’s application data directory, usually `~/.config/Audio Studio/library` on Fedora.

Use **Playback output** beside **Recording input** to choose where ATOMIC Studio plays. **System default** follows the desktop audio setting. Audio Studio remembers an explicit selection, and **Test output** plays a short tone on it without starting the transport.

On Linux, **Recording input** can select the system input, change its port (for example, **Line In**), and adjust **System capture gain**. Choose the device under **Audio input** (single track) or **PipeWire input** (multitrack). If Audio Studio cannot match a single-track input to its system mixer device, choose that device in the **System mixer device** list. These controls use `pactl` with the system’s PulseAudio-compatible audio server. When testing a line input, start with low source volume and bring it up while checking the input peak.

Use the **headphones button** in the toolbar to listen through the selected playback output, including during recording. Use headphones when monitoring a microphone. Single-track monitoring follows the selected input channels. PipeWire monitoring plays the first stereo pair, or the single channel of a mono device, while track assignments still control which channels are recorded.

Use the **speaker button** in the metronome button group to listen without playing or recording, including in an empty project. Adjust BPM, beats per bar, and metronome volume while listening. Press the speaker button again or the transport **Stop** button to end the click; starting playback or recording also ends this preview.

## Test PipeWire multitrack capture

On Linux, the .NET recorder uses PipeWire’s `pw-dump` and `pw-record` commands. On the ATOMIC taskbar, open **ATOMIC Studio**. Reopen the app if it was already running before the update.

1. Add two tracks. Open **Recording input** and select **PipeWire multitrack capture**.
2. Select **Scarlett 18i8 3rd Gen Multichannel**. Assign **Input 1 (AUX0)** to the first track and **Input 2 (AUX1)** to the second. These are stream channel labels. Use different signals on the two jacks to verify the physical mapping.
3. Close the dialog, press **Record**, and play both signals. Press **Stop**. Two mono clips should appear at the same timeline position.
4. Reopen **Recording input** to check **Last take** for the shared 48 kHz frame count and each input’s peak. Solo each track to listen to the channel mapping, then **Save**.

PipeWire mode captures without backing playback or a click. It writes one PCM16 WAV per armed track and adds the batch as a single undoable edit. Start in **Single track with overdub** when you want the existing Web Audio overdub workflow. Native playback and Scarlett loopback calibration are separate from this capture test.
