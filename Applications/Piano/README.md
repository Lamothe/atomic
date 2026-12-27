# ATOMIC Piano

ATOMIC Piano is a native .NET 10 and GTK 4 app for practising piano notes by ear and by position. It is part of the ATOMIC Suite.

## Practise

1. Choose an exercise. Click or tap the on-screen keys to play the sampled piano, or select **Start listening** to use a microphone. To play an on-screen chord, touch the keys together on a multi-touch screen. You can drag across the keys to play successive notes. No microphone is needed for on-screen play.
   - Playing an on-screen key stops microphone listening so the app cannot count its own sound twice. Select **Start listening** again to return to your piano. The app uses the system audio input and output. A digital piano can use its speakers and a nearby microphone, or connect through an audio interface.
2. The brighter bars at the line show which keys to play. Green is right hand, blue is left hand and purple means the hand is not known. Bars at the same height are a chord: strike the keys together. Drag anywhere in the note roll up or down to find a passage. Notes sound as they pass the strike line when you drag at less than twice the original tempo (or the steady practice tempo for presets and typed sequences); faster drags stay silent. Release to practise from that step or use **Play** to hear the piece from there. You can also click or tap a bar to hear just that note. Seeking and auditioning pause microphone listening if it is active. Correct notes are shown in cyan and wrong notes in rose. On a correct attempt, the next bars slide down to the keyboard. The exercise waits for you; there is no metronome or timing score.
3. Select the green **Play** button to hear the selected exercise or MIDI section. **Stop** returns to the same place in practice. Playback temporarily sets aside microphone listening; select **Start listening** to use it again.
4. **Stop listening** keeps your place. The restart button returns to the start of the exercise.

**First five notes** starts at middle C (C4). **Twinkle, Twinkle (two-note harmony)** is the exercise previously mislabelled **Chopsticks (one hand)**. Its upper notes are the **Twinkle, Twinkle** melody, not *Chopsticks*. You can listen to a rendition of the actual *Chopsticks* waltz under **Synthesized/MIDI** on [IMSLP](https://imslp.org/wiki/The_Celebrated_Chop_Waltz_(Allen,_Euphemia)#Performances).

For your own exercise, choose **Custom sequence**, enter note names such as `C4 D4 F#4 Bb4`, and select **Use notes**. Join notes played together with `+`, optionally in brackets, e.g. `[C4+E4+G4]`. The keyboard spans A0 to C8; an exercise step can contain up to four notes.

### Import a MIDI song

Select **Import MIDI…** and choose a `.mid` or `.midi` file. Pick **All piano parts** when offered, or choose a specific track and MIDI channel. Explicit track names such as `Main droite`, `Main gauche`, `Right Hand` and `Left Hand` determine the colours; Piano does not guess from pitch or track order. The preview shows the first few steps of the selection. Keep the default range for the whole part, or set the first and last steps to practise just that section. Select **Practise** to load it. **Imported MIDI** in the exercise list returns to the most recent import for this session; the app does not modify the source file or copy it into a library.

Standard MIDI formats 0 and 1 are supported. The falling bars use MIDI timing and note lengths as a guide, but the exercise still waits for you. The playback preview uses the timing of the selected MIDI notes; preset and typed exercises play at a steady practice tempo. Percussion and notes outside A0–C8 aren't playable. Where an imported chord contains more than four notes, use on-screen multi-touch or choose a smaller part: the microphone detector supports up to four simultaneous notes. Live MIDI keyboard input is separate and is not yet supported.

Play one note or chord at a time. Release the keys before the next strike and avoid the sustain pedal. A very quiet note in a chord, octave pairs whose harmonics overlap, and notes struck while the last chord is still ringing are harder to distinguish. Detection assumes standard tuning (A4 = 440 Hz). Use a quiet room and place the microphone near the piano. Audio is processed locally in memory; the app does not record it to files or send it anywhere.

## Build and test

On Fedora, use the .NET 10 SDK, GTK 4, libadwaita, PipeWire with the PulseAudio compatibility service, and `pulseaudio-utils` (`parec` and `pacat`). The Suite installer already provisions these packages.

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

To stage just Piano, run `scripts/build-suite.sh /path/to/stage piano`. The launcher is `release/bin/atomic-piano` in the staging tree. The full installer and ATOMIC Updater register **ATOMIC Piano** in the application menu.
