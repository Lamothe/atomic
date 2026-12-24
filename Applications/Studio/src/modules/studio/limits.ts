import type { Project } from './model';
export const MAX_TRACKS = 64;
export const MAX_CLIPS = 1024;
export const MAX_SECONDS = 1200;
export const MAX_WAV_BYTES = 128 * 1024 * 1024;
export const MAX_PROJECT_BYTES = 512 * 1024 * 1024;
export const clipCount = (project: Project): number => project.tracks.reduce((count, track) => count + track.clips.length, 0);
export function requireClipSpace(project: Project, extra = 1): void {
  if (clipCount(project) + extra > MAX_CLIPS) throw new Error('Version one supports up to 1,024 clips per project. Remove some clips first.');
}
export function requireTrackSpace(project: Project): void {
  if (project.tracks.length >= MAX_TRACKS) throw new Error('Version one supports up to 64 tracks. Remove a track first.');
}
export function requireAudioSize(buffer: Pick<AudioBuffer, 'length' | 'numberOfChannels' | 'sampleRate'>, currentBytes = 0): void {
  const wavBytes = 44 + buffer.length * buffer.numberOfChannels * 2;
  if (buffer.length / buffer.sampleRate > MAX_SECONDS || wavBytes > MAX_WAV_BYTES) throw new Error('Audio must be no longer than 20 minutes and its decoded WAV no larger than 128 MiB.');
  if (currentBytes + buffer.length * buffer.numberOfChannels * 4 > MAX_PROJECT_BYTES) throw new Error('This project has reached the 512 MiB decoded audio memory limit. Remove unused takes or start a new project.');
}
export const assetIds = (projects: readonly Project[]): Set<string> => new Set(projects.flatMap(project => project.tracks.flatMap(track => track.clips.map(clip => clip.assetId))));
