import type { MetronomeSettings } from './model';

export type TimelineMode = 'bars' | 'time';
export type SnapResolution = 'auto' | 'bar' | 'beat' | 'half' | 'quarter';
export interface TimelineTick { seconds: number; label: string; major: boolean }
export interface TimelineGrid {
  step: number;
  stepLabel: string;
  lines: { seconds: number; major: boolean }[];
  ticks: TimelineTick[];
}
const subdivisions = [0.25, 0.5, 1] as const;
const tolerance = 1e-8;

export function musicalPosition(seconds: number, tempo: Pick<MetronomeSettings, 'bpm' | 'beatsPerBar'>): string {
  const beat = Math.floor(Math.max(0, seconds) * tempo.bpm / 60 + tolerance);
  return `${Math.floor(beat / tempo.beatsPerBar) + 1}.${beat % tempo.beatsPerBar + 1}`;
}

/** Geometry stays in seconds. A tempo change never changes the source or clip positions. */
export function timelineGrid(tempo: Pick<MetronomeSettings, 'bpm' | 'beatsPerBar'>, pixelsPerSecond: number, width: number, mode: TimelineMode, scrollLeft = 0, viewportWidth = width): TimelineGrid {
  const beat = 60 / tempo.bpm;
  const bar = beat * tempo.beatsPerBar;
  let step = subdivisions.map(value => beat * value).find(value => value * pixelsPerSecond >= 12) ?? bar;
  if (step === bar && beat * pixelsPerSecond >= 12) step = beat;
  while (step * pixelsPerSecond < 12) step *= 2;
  let barLine = bar;
  while (barLine * pixelsPerSecond < 12) barLine *= 2;
  const lines = [{ seconds: step, major: false }, { seconds: barLine, major: true }];
  if (beat * pixelsPerSecond >= 12 && beat > step) lines.splice(1, 0, { seconds: beat, major: false });

  let labelStep = beat * pixelsPerSecond >= 64 ? beat : bar;
  while (labelStep * pixelsPerSecond < 64) labelStep *= 2;
  if (mode === 'time') {
    labelStep = [0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10, 30, 60, 120].find(value => value * pixelsPerSecond >= 64) ?? 120;
  }
  const labelWidth = labelStep * pixelsPerSecond;
  const firstTick = Math.max(0, Math.floor(scrollLeft / labelWidth) - 1);
  const lastTick = Math.min(Math.ceil(width / labelWidth), Math.ceil((scrollLeft + viewportWidth) / labelWidth) + 1, firstTick + 2048);
  const ticks = Array.from({ length: lastTick - firstTick }, (_, index) => {
    const seconds = (firstTick + index) * labelStep;
    const barStart = Math.abs(seconds / bar - Math.round(seconds / bar)) < tolerance;
    return {
      seconds,
      label: mode === 'bars' ? (barStart ? String(Math.round(seconds / bar) + 1) : musicalPosition(seconds, tempo)) : formatSeconds(seconds, labelStep < 0.1 ? 2 : 1),
      major: mode === 'time' || barStart,
    };
  });
  return { step, stepLabel: stepName(step / beat, tempo.beatsPerBar), lines, ticks };
}

function stepName(beats: number, beatsPerBar: number): string {
  if (beats === 0.25) return '¼ beat';
  if (beats === 0.5) return '½ beat';
  if (beats === 1) return '1 beat';
  const bars = beats / beatsPerBar;
  return `${Math.round(bars)} ${Math.round(bars) === 1 ? 'bar' : 'bars'}`;
}
function formatSeconds(seconds: number, decimals: number): string {
  const scale = 10 ** decimals;
  const units = Math.round(seconds * scale);
  return `${Math.floor(units / (60 * scale)).toString().padStart(2, '0')}:${((units % (60 * scale)) / scale).toFixed(decimals).padStart(3 + decimals, '0')}`;
}
export function snapStep(resolution: SnapResolution, tempo: Pick<MetronomeSettings, 'bpm' | 'beatsPerBar'>, automatic: number): number {
  const beat = 60 / tempo.bpm;
  return resolution === 'auto' ? automatic : beat * ({ bar: tempo.beatsPerBar, beat: 1, half: 0.5, quarter: 0.25 }[resolution]);
}
export function snapPosition(seconds: number, step: number): number {
  return Math.max(0, Math.round(seconds / step) * step);
}
/** Keyboard edits advance to a boundary, including for originally off-grid recordings. */
export function adjacentGridPosition(seconds: number, step: number, direction: -1 | 1): number {
  const index = seconds / step;
  return Math.max(0, (direction === 1 ? Math.floor(index + tolerance) + 1 : Math.ceil(index - tolerance) - 1) * step);
}
