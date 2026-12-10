export interface Clip { id: string; assetId: string; start: number; offset: number; duration: number }
export interface EqSettings { enabled: boolean; highPass: number; lowGain: number; midGain: number; midFrequency: number; highGain: number }
export function defaultEq(): EqSettings { return { enabled: true, highPass: 20, lowGain: 0, midGain: 0, midFrequency: 1000, highGain: 0 }; }
export interface Track { id: string; name: string; volume: number; pan: number; reverb: number; mute: boolean; solo: boolean; clips: Clip[]; eq?: EqSettings }
export interface MetronomeSettings { enabled: boolean; bpm: number; beatsPerBar: number; volume: number; countInBars?: number }
export function defaultMetronome(): MetronomeSettings { return { enabled: false, bpm: 100, beatsPerBar: 4, volume: 0.3, countInBars: 0 }; }
export interface Project { version: 1; id: string; name: string; tracks: Track[]; metronome?: MetronomeSettings; masterEq?: EqSettings }
export interface ProjectSummary { id: string; name: string; updatedAt: string }
export const newProject = (): Project => ({ version: 1, id: crypto.randomUUID(), name: 'Untitled backing track', tracks: [], metronome: defaultMetronome(), masterEq: defaultEq() });
export const newTrack = (number: number): Track => ({ id: crypto.randomUUID(), name: `Track ${number}`, volume: 1, pan: 0, reverb: 0, mute: false, solo: false, clips: [], eq: defaultEq() });
export const projectDuration = (project: Project): number => Math.max(0, ...project.tracks.flatMap(track => track.clips.map(clip => clip.start + clip.duration)));
export const audible = (track: Track, tracks: readonly Track[]): boolean => !track.mute && (!tracks.some(item => item.solo) || track.solo);
export const cloneProject = (project: Project): Project => JSON.parse(JSON.stringify(project)) as Project;
export function trimClip(clip: Clip, edge: 'left' | 'right', delta: number, sourceDuration: number, timelineLimit: number): Clip {
  if (!Number.isFinite(delta) || !Number.isFinite(sourceDuration) || sourceDuration <= 0) return { ...clip };
  const minimum = Math.min(0.01, clip.duration);
  if (edge === 'left') {
    const shift = Math.min(clip.duration - minimum, Math.max(-clip.offset, -clip.start, delta));
    return { ...clip, start: clip.start + shift, offset: clip.offset + shift, duration: clip.duration - shift };
  }
  return { ...clip, duration: Math.max(minimum, Math.min(sourceDuration - clip.offset, timelineLimit - clip.start, clip.duration + delta)) };
}
export const splitClip = (clip: Clip, position: number, id: string): Clip[] => {
  const length = position - clip.start;
  if (length <= 0 || length >= clip.duration) return [clip];
  return [{ ...clip, duration: length }, { ...clip, id, start: position, offset: clip.offset + length, duration: clip.duration - length }];
};
/** Interleaved WAV. Float encoding preserves peaks above full scale in merged clips. */
export function encodeWav(buffer: Pick<AudioBuffer, 'numberOfChannels' | 'length' | 'sampleRate' | 'getChannelData'>, float = false): ArrayBuffer {
  const channels = buffer.numberOfChannels;
  const sampleBytes = float ? 4 : 2;
  const size = buffer.length * channels * sampleBytes;
  const bytes = new ArrayBuffer(44 + size);
  const view = new DataView(bytes);
  const text = (offset: number, value: string): void => { for (let i = 0; i < value.length; i++) view.setUint8(offset + i, value.charCodeAt(i)); };
  text(0, 'RIFF'); view.setUint32(4, 36 + size, true); text(8, 'WAVE'); text(12, 'fmt ');
  view.setUint32(16, 16, true); view.setUint16(20, float ? 3 : 1, true); view.setUint16(22, channels, true);
  view.setUint32(24, buffer.sampleRate, true); view.setUint32(28, buffer.sampleRate * channels * sampleBytes, true);
  view.setUint16(32, channels * sampleBytes, true); view.setUint16(34, sampleBytes * 8, true); text(36, 'data'); view.setUint32(40, size, true);
  const data = Array.from({ length: channels }, (_, i) => buffer.getChannelData(i));
  for (let frame = 0; frame < buffer.length; frame++) for (let channel = 0; channel < channels; channel++) {
    const offset = 44 + (frame * channels + channel) * sampleBytes;
    const sample = data[channel][frame];
    if (float) view.setFloat32(offset, sample, true);
    else {
      const value = Math.max(-1, Math.min(1, sample));
      view.setInt16(offset, Math.round(value * (value < 0 ? 32768 : 32767)), true);
    }
  }
  return bytes;
}
