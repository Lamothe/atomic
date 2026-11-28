import type { Clip } from './model';

const tolerance = 1e-8;

/** Find a free interval without overwriting, moving or shortening existing audio. */
export function nextClipPosition(clips: readonly Clip[], position: number, duration: number): number {
  let start = Math.max(0, position);
  for (const clip of [...clips].sort((a, b) => a.start - b.start)) {
    const end = clip.start + clip.duration;
    if (end <= start + tolerance) continue;
    if (clip.start >= start + duration - tolerance) break;
    start = end;
  }
  return start;
}

/** Separate clips only when they overlap in time. */
export function clipLanes(clips: readonly Clip[]): { lanes: Map<string, number>; count: number } {
  const ends: number[] = [];
  const lanes = new Map<string, number>();
  for (const clip of [...clips].sort((a, b) => a.start - b.start || a.id.localeCompare(b.id))) {
    let lane = ends.findIndex(end => end <= clip.start + tolerance);
    if (lane < 0) lane = ends.length;
    ends[lane] = clip.start + clip.duration;
    lanes.set(clip.id, lane);
  }
  return { lanes, count: Math.max(1, ends.length) };
}
