# ATOMIC Piano

ATOMIC Piano is a native .NET 10 and GTK 4 app for practising piano notes by ear and by position. It is part of the ATOMIC Suite.

## Open and practise

1. Put `.mid` or `.midi` songs in `~/Documents/Piano`, then select **Open** to browse in the main window. Select **Back to piano** to return without changing songs. Search by title or composer, preview with the button beside each song, and select the row to practise. Previewing in the library does not open the song. Piano uses the playable piano parts if present, otherwise its melodic parts. The on-screen keyboard is playable even before you open a file.
2. Play the brighter notes at the strike line. Green is right hand, blue is left hand and purple means the hand is unknown. Names such as `Main droite`, `Main gauche`, `Right Hand` and `Left Hand` determine the colours. Play a chord's notes together, using a USB MIDI piano, the system microphone, or a multi-touch screen. **Start listening** uses a connected MIDI instrument if available, otherwise the microphone. The exercise waits for you.
3. Drag the note roll up or down to find a passage; slow drags sound notes crossing the strike line. Tap a bar to hear one note. If you seek while listening, Piano keeps the input connected and asks you to strike the selected notes afresh. It mutes its own scrub sounds while using the microphone. Select **Play** to hear the piece from the chosen step. Songs and library previews play through a connected USB MIDI piano if it supports output; otherwise they use the computer’s sampled piano. The on-screen keys and scrub previews still use system sound. The roll moves at a steady speed: quicker notes are closer together and rests leave a gap. Use the dropdown attached to **Play** to select **Full**, **Half** or **Quarter** speed. **Stop** keeps the current step so you can practise or play from there. Playback and auditioning pause the microphone so the app doesn't count its own notes. To revisit the start, drag the roll back or reopen the file.

4. Tap or drag the bar navigator on the right to move through the song, or select **Bar** and enter a number to jump to the first playable notes at or after that bar. Bar 1 sits near the keys, with later bars higher up, just like the upcoming notes. The marker follows playback and practice. Bar numbers follow the MIDI time signatures (4/4 if none is specified); files with SMPTE timing do not show the bar navigator.

### MIDI files and metadata

ATOMIC Piano shows the title and composer when available. The app uses the embedded sequence name if there is no explicit title, or **Untitled song** if neither is available. It does not show filenames. It does not infer a composer or query a catalogue when opening a file.

Standard MIDI formats 0 and 1 are supported. An `FF 03` event can name the sequence; MIDI has no standard composer field. ATOMIC Piano also reads generic `FF 01` text events such as `Title: Für Elise`, `Composer: Ludwig van Beethoven` and `Source: https://…`, and `FF 02` copyright events. It opens the source file read-only. A connected USB MIDI instrument does not need microphone access.

Play one note or chord at a time. Release the keys before the next strike and avoid the sustain pedal. A very quiet note in a chord, octave pairs whose harmonics overlap, and notes struck while the last chord is still ringing are harder to distinguish. Detection assumes standard tuning (A4 = 440 Hz). Use a quiet room and place the microphone near the piano. Audio is processed locally in memory; the app does not record it to files or send it anywhere.

## Build and test

On Fedora, use the .NET 10 SDK, GTK 4, libadwaita, PipeWire with the PulseAudio compatibility service, and `pulseaudio-utils` (`parec`) and the PulseAudio client library (`libpulse-simple`). The Suite installer already provisions these packages.

From the repository root:

```sh
dotnet run --project Applications/Piano/src/Atomic.Piano
dotnet test Applications/Piano/tests/Atomic.Piano.Tests
```

To run just the recorded key-strike harness:

```sh
dotnet test Applications/Piano/tests/Atomic.Piano.Tests --filter FullyQualifiedName~RecordedAudioTests
```

The harness feeds actual grand piano [key samples](tests/Atomic.Piano.Tests/Fixtures/README.md) through the same PCM analyser as the microphone. It checks exact attempts for single keys at different strike strengths, noise and key releases, staggered two-note and four-note chords, and release/restrike behaviour. It also checks that wrong notes do not advance the exercise. The tests need no audio devices or additional software.

The [on-screen piano samples](src/Atomic.Piano/Instrument/README.md) are from Alexander Holm’s Salamander Grand Piano v3 (CC BY 3.0).

To stage just Piano, run `scripts/build-suite.sh /path/to/stage piano`. The launcher is `release/bin/atomic-piano` in the staging tree. The full installer and ATOMIC Manager register **ATOMIC Piano** in the application menu.
