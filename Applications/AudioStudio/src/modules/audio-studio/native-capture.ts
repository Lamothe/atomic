import type { CaptureTake } from './api';

// The capture service writes a canonical mono PCM16 WAV. Preserve its exact
// device frame count when creating an AudioBuffer for the timeline.
export function decodeCapture(bytes: ArrayBuffer, take: CaptureTake): AudioBuffer {
  const header = new DataView(bytes);
  if (bytes.byteLength !== 44 + take.frames * 2
      || header.getUint32(0) !== 0x52494646
      || header.getUint16(22, true) !== 1
      || header.getUint32(24, true) !== take.sampleRate
      || header.getUint16(34, true) !== 16
      || header.getUint32(36) !== 0x64617461) {
    throw new Error('The recording backend returned an invalid WAV.');
  }

  const audio = new AudioBuffer({ length: take.frames, sampleRate: take.sampleRate, numberOfChannels: 1 });
  const samples = audio.getChannelData(0);
  for (let frame = 0; frame < samples.length; frame++) {
    samples[frame] = header.getInt16(44 + frame * 2, true) / 32768;
  }
  return audio;
}

export function peakLabel(peak: number): string {
  return peak === 0 ? 'Silent' : `${(20 * Math.log10(peak / 32768)).toFixed(1)} dBFS`;
}
