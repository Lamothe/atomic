import { MAX_WAV_BYTES, requireAudioSize } from './limits';
import { encodeWav, type Clip } from './model';

export async function mergeClips(clips: readonly Clip[], id: string, assets: Map<string, AudioBuffer>, currentBytes: number): Promise<{
  clip: Clip;
  asset?: { buffer: AudioBuffer; bytes: ArrayBuffer };
}> {
  if (clips.length < 2) throw new Error('Select at least two clips to merge.');
  const ordered = [...clips].sort((a, b) => a.start - b.start);
  const left = ordered[0];
  const start = left.start;
  const duration = Math.max(...ordered.map(clip => clip.start + clip.duration)) - start;
  const sources = ordered.map(clip => {
    const buffer = assets.get(clip.assetId);
    if (!buffer) throw new Error('A recording is missing. Reopen the saved project.');
    return { clip, buffer };
  });

  // Rejoining an unmodified split only needs to restore the original source range.
  const tolerance = 1e-9;
  if (ordered.slice(1).every((clip, index) => {
    const previous = ordered[index];
    return left.assetId === clip.assetId &&
      Math.abs(previous.start + previous.duration - clip.start) < tolerance &&
      Math.abs(previous.offset + previous.duration - clip.offset) < tolerance;
  })) {
    return { clip: { ...left, id, duration } };
  }

  const sampleRate = Math.max(...sources.map(({ buffer }) => buffer.sampleRate));
  const numberOfChannels = Math.max(...sources.map(({ buffer }) => buffer.numberOfChannels));
  const length = Math.max(1, Math.ceil(duration * sampleRate));
  requireAudioSize({ length, numberOfChannels, sampleRate }, currentBytes);
  if (44 + length * numberOfChannels * 4 > MAX_WAV_BYTES) throw new Error('The merged clip would exceed the 128 MiB WAV limit.');

  const context = new OfflineAudioContext(numberOfChannels, length, sampleRate);
  for (const { clip, buffer } of sources) {
    const source = context.createBufferSource();
    source.buffer = buffer;
    source.connect(context.destination);
    source.start(clip.start - start, clip.offset, clip.duration);
  }
  const buffer = await context.startRendering();
  return {
    clip: { id, assetId: crypto.randomUUID(), start, offset: 0, duration },
    asset: { buffer, bytes: encodeWav(buffer, true) },
  };
}
