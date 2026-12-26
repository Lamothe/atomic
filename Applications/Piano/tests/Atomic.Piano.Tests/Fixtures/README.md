# Recorded key strikes

These are excerpts of isolated notes and a key release from **Salamander Grand
Piano v3**, recorded by **Alexander Holm**, licensed under [CC BY 3.0
Unported](https://creativecommons.org/licenses/by/3.0/). Source: the [FLAC SFZ
remap](https://github.com/sfzinstruments/SalamanderGrandPiano/tree/3382bf9496bba2486f5ab0de55a264d1dfc38404/Samples)
([original distribution](https://archive.org/details/SalamanderGrandPianoV3)).
`v6`, `v11` and `v15` are different recorded strike velocities; `rel41` is a
recorded key release. Each fixture is the first 460 ms of the left microphone
channel (or the whole release if shorter), converted to 16-bit PCM without
retuning, compression or normalisation. To reproduce a fixture:

```sh
ffmpeg -i C4v11.flac -t 0.46 -af 'pan=mono|c0=c0' -c:a pcm_s16le -fflags +bitexact C4v11.wav
```

The app does not ship these samples. Tests mix and stagger them to simulate
key presses, and feed exactly the same 48 kHz mono PCM as live capture.
