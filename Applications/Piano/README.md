# ATOMIC Piano

ATOMIC Piano is a native .NET 10 and GTK 4 app for learning piano notes by ear and by position. It is part of the ATOMIC Suite.

## Practise

1. Choose an exercise. **First five notes** starts at middle C (C4). **Chopsticks (one hand)** plays the melody with a harmony note a third below, two notes at a time. For your own piece, choose **Custom sequence**, enter note names such as `C4 D4 F#4 Bb4`, and select **Use notes**. Join notes played together with `+`, optionally in brackets — for example `[C4+E4+G4]` — up to four notes at a time. Notes must be in the A0–C8 range; spaces and commas are accepted.
2. Choose a microphone or audio interface and select **Start listening**. If you just plugged one in, refresh the microphone list. A digital piano also works through its speakers and a microphone, or through an audio interface.
3. Play the blue note or chord — strike all of its notes together. The app marks recognised correct notes green and moves on. It marks wrong notes red without advancing, and names any missing notes. The full keyboard shows notes outside the zoomed view, including wrong octaves. There is no metronome, tempo requirement or timing score.
4. Use **Stop listening** to pause without losing your place, or **Restart** to go back to the first note.

Play one note or chord at a time and avoid the sustain pedal. For repeated notes or chords, release and strike the keys again. Use a quiet room, place the microphone near the piano, and adjust **Sensitivity** if quiet notes are missed or other sounds are being detected. Detection is tuned for one-hand chords of up to four notes; wide two-hand chords may be less reliable. MIDI input is not supported. Pitch detection assumes standard tuning (A4 = 440 Hz). Audio is processed locally in memory; the app does not record it to files or send it anywhere.

## Build and run

On Fedora, use the .NET 10 SDK, GTK 4, libadwaita, PipeWire with the PulseAudio compatibility service, and `pulseaudio-utils` (`pactl` and `parec`). The Suite installer already provisions these packages.

From the repository root:

```sh
dotnet run --project Applications/Piano/src/Atomic.Piano
dotnet test Applications/Piano/tests/Atomic.Piano.Tests
```

To stage just Piano, run `scripts/build-suite.sh /path/to/stage piano`. The launcher is `release/bin/atomic-piano` in the staging tree. The full installer and ATOMIC Updater register **ATOMIC Piano** in the application menu.
