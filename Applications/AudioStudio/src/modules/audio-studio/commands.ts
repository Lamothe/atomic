import { cloneProject, defaultEq, defaultMetronome, newTrack, splitClip, trimClip, type Clip, type EqSettings, type MetronomeSettings, type Project, type Track } from './model';
import { MAX_SECONDS, MAX_TRACKS, requireAudioSize, requireClipSpace, requireTrackSpace } from './limits';

type TrackValues = Partial<Pick<Track, 'name' | 'volume' | 'pan' | 'reverb' | 'mute' | 'solo'>>;
type Operation =
  | { type: 'rename_project' | 'add_track'; name: string }
  | { type: 'remove_track'; trackId: string }
  | { type: 'set_track'; trackId: string; values: TrackValues }
  | { type: 'set_eq'; target: 'master' | 'track'; trackId?: string; values: Partial<EqSettings> }
  | { type: 'set_metronome'; values: Partial<MetronomeSettings> }
  | { type: 'move_clip' | 'duplicate_clip'; clipId: string; startSeconds: number; trackId?: string }
  | { type: 'trim_clip'; clipId: string; edge: 'left' | 'right'; deltaSeconds: number }
  | { type: 'split_clip'; clipId: string; positionSeconds: number }
  | { type: 'remove_clip'; clipId: string };

// JSON descriptors are deliberately data, rather than executable instructions.
export const operationHelp = {
  batch: { minItems: 1, maxItems: 64, atomic: true, unknownFields: 'rejected', times: 'seconds', ids: 'Use current state IDs. New tracks/clips receive generated IDs.' },
  operations: [
    { type: 'rename_project', name: 'string, 1–120 non-control characters' },
    { type: 'add_track', name: 'string, 1–80 non-control characters' },
    { type: 'remove_track', trackId: 'existing track ID; also removes its clips' },
    { type: 'set_track', trackId: 'existing track ID', values: { name: 'optional string, 1–80 characters', volume: 'optional number 0–2', pan: 'optional number −1–1', reverb: 'optional number 0–1', mute: 'optional boolean', solo: 'optional boolean' } },
    { type: 'set_eq', target: 'master or track', trackId: 'required only for track; forbidden for master', values: { enabled: 'optional boolean', highPass: 'optional Hz 20–500', lowGain: 'optional dB −12–12', midGain: 'optional dB −12–12', midFrequency: 'optional Hz 200–8000', highGain: 'optional dB −12–12' } },
    { type: 'set_metronome', values: { enabled: 'optional boolean', bpm: 'optional number 30–240', beatsPerBar: 'optional integer 1–12', volume: 'optional number 0–1', countInBars: 'optional integer 0–2' } },
    { type: 'move_clip', clipId: 'existing clip ID', startSeconds: 'number 0–1200, clip end must be ≤1200', trackId: 'optional existing destination track ID' },
    { type: 'trim_clip', clipId: 'existing clip ID', edge: 'left or right', deltaSeconds: 'finite signed seconds; clamped to source/timeline bounds and minimum clip length' },
    { type: 'split_clip', clipId: 'existing clip ID', positionSeconds: 'number 0–1200; boundaries/outside clip leave it unchanged' },
    { type: 'duplicate_clip', clipId: 'existing clip ID', startSeconds: 'number 0–1200, clip end must be ≤1200', trackId: 'optional existing destination track ID' },
    { type: 'remove_clip', clipId: 'existing clip ID' },
  ],
} as const;

function object(value: unknown, allowed: readonly string[], required: readonly string[] = []): Record<string, unknown> {
  if (value === null || typeof value !== 'object' || Array.isArray(value)) throw new Error('Expected a JSON object.');
  const prototype: unknown = Object.getPrototypeOf(value);
  if (prototype !== null && Object.getPrototypeOf(prototype) !== null) throw new Error('Expected a plain JSON object.');
  for (const key of Reflect.ownKeys(value)) {
    if (typeof key !== 'string' || !allowed.includes(key)) throw new Error(`Unexpected field: ${String(key)}.`);
    const descriptor = Object.getOwnPropertyDescriptor(value, key);
    if (!descriptor || !('value' in descriptor)) throw new Error('JSON fields cannot be accessors.');
  }
  for (const key of required) if (!Object.hasOwn(value, key)) throw new Error(`Missing field: ${key}.`);
  return value as Record<string, unknown>;
}
function text(value: unknown, max = 120): string {
  if (typeof value !== 'string' || !value.trim() || value.length > max || [...value].some(char => char.charCodeAt(0) < 32 || (char.charCodeAt(0) >= 127 && char.charCodeAt(0) <= 159))) throw new Error(`Expected 1–${max} non-control characters.`);
  return value;
}
function number(value: unknown, min = -Number.MAX_VALUE, max = Number.MAX_VALUE, integer = false): number {
  if (typeof value !== 'number' || !Number.isFinite(value) || value < min || value > max || (integer && !Number.isInteger(value))) throw new Error(`Expected ${integer ? 'an integer' : 'a finite number'} between ${min} and ${max}.`);
  return value;
}
function boolean(value: unknown): boolean {
  if (typeof value !== 'boolean') throw new Error('Expected a boolean.');
  return value;
}
function eqPatch(value: unknown): Partial<EqSettings> {
  const raw = object(value, ['enabled', 'highPass', 'lowGain', 'midGain', 'midFrequency', 'highGain']);
  const result: Partial<EqSettings> = {};
  if (Object.hasOwn(raw, 'enabled')) result.enabled = boolean(raw.enabled);
  if (Object.hasOwn(raw, 'highPass')) result.highPass = number(raw.highPass, 20, 500);
  if (Object.hasOwn(raw, 'midFrequency')) result.midFrequency = number(raw.midFrequency, 200, 8000);
  for (const key of ['lowGain', 'midGain', 'highGain'] as const) if (Object.hasOwn(raw, key)) result[key] = number(raw[key], -12, 12);
  return result;
}
function trackPatch(value: unknown): TrackValues {
  const raw = object(value, ['name', 'volume', 'pan', 'reverb', 'mute', 'solo']);
  const result: TrackValues = {};
  if (Object.hasOwn(raw, 'name')) result.name = text(raw.name, 80);
  if (Object.hasOwn(raw, 'volume')) result.volume = number(raw.volume, 0, 2);
  if (Object.hasOwn(raw, 'pan')) result.pan = number(raw.pan, -1, 1);
  if (Object.hasOwn(raw, 'reverb')) result.reverb = number(raw.reverb, 0, 1);
  for (const key of ['mute', 'solo'] as const) if (Object.hasOwn(raw, key)) result[key] = boolean(raw[key]);
  return result;
}
function metronomePatch(value: unknown): Partial<MetronomeSettings> {
  const raw = object(value, ['enabled', 'bpm', 'beatsPerBar', 'volume', 'countInBars']);
  const result: Partial<MetronomeSettings> = {};
  if (Object.hasOwn(raw, 'enabled')) result.enabled = boolean(raw.enabled);
  if (Object.hasOwn(raw, 'bpm')) result.bpm = number(raw.bpm, 30, 240);
  if (Object.hasOwn(raw, 'beatsPerBar')) result.beatsPerBar = number(raw.beatsPerBar, 1, 12, true);
  if (Object.hasOwn(raw, 'volume')) result.volume = number(raw.volume, 0, 1);
  if (Object.hasOwn(raw, 'countInBars')) result.countInBars = number(raw.countInBars, 0, 2, true);
  return result;
}
function parseOperation(value: unknown): Operation {
  const header = object(value, ['type', 'name', 'trackId', 'values', 'target', 'clipId', 'startSeconds', 'edge', 'deltaSeconds', 'positionSeconds'], ['type']);
  const type = header.type;
  switch (type) {
    case 'rename_project': case 'add_track': {
      const raw = object(value, ['type', 'name'], ['type', 'name']);
      return { type, name: text(raw.name, type === 'add_track' ? 80 : 120) };
    }
    case 'remove_track': {
      const raw = object(value, ['type', 'trackId'], ['type', 'trackId']);
      return { type, trackId: text(raw.trackId) };
    }
    case 'set_track': {
      const raw = object(value, ['type', 'trackId', 'values'], ['type', 'trackId', 'values']);
      return { type, trackId: text(raw.trackId), values: trackPatch(raw.values) };
    }
    case 'set_eq': {
      const raw = object(value, ['type', 'target', 'trackId', 'values'], ['type', 'target', 'values']);
      if (raw.target !== 'master' && raw.target !== 'track') throw new Error('EQ target must be master or track.');
      if (raw.target === 'master' && Object.hasOwn(raw, 'trackId')) throw new Error('Master EQ does not accept trackId.');
      return raw.target === 'track' ? { type, target: raw.target, trackId: text(raw.trackId), values: eqPatch(raw.values) } : { type, target: raw.target, values: eqPatch(raw.values) };
    }
    case 'set_metronome': {
      const raw = object(value, ['type', 'values'], ['type', 'values']);
      return { type, values: metronomePatch(raw.values) };
    }
    case 'move_clip': case 'duplicate_clip': {
      const raw = object(value, ['type', 'clipId', 'startSeconds', 'trackId'], ['type', 'clipId', 'startSeconds']);
      return { type, clipId: text(raw.clipId), startSeconds: number(raw.startSeconds, 0, MAX_SECONDS), ...(Object.hasOwn(raw, 'trackId') ? { trackId: text(raw.trackId) } : {}) };
    }
    case 'trim_clip': {
      const raw = object(value, ['type', 'clipId', 'edge', 'deltaSeconds'], ['type', 'clipId', 'edge', 'deltaSeconds']);
      if (raw.edge !== 'left' && raw.edge !== 'right') throw new Error('Trim edge must be left or right.');
      return { type, clipId: text(raw.clipId), edge: raw.edge, deltaSeconds: number(raw.deltaSeconds) };
    }
    case 'split_clip': {
      const raw = object(value, ['type', 'clipId', 'positionSeconds'], ['type', 'clipId', 'positionSeconds']);
      return { type, clipId: text(raw.clipId), positionSeconds: number(raw.positionSeconds, 0, MAX_SECONDS) };
    }
    case 'remove_clip': {
      const raw = object(value, ['type', 'clipId'], ['type', 'clipId']);
      return { type, clipId: text(raw.clipId) };
    }
    default: throw new Error('Unknown operation type.');
  }
}
function findTrack(project: Project, id: string): Track {
  const track = project.tracks.find(item => item.id === id);
  if (!track) throw new Error(`Unknown track: ${id}.`);
  return track;
}
function findClip(project: Project, id: string): { track: Track; clip: Clip; index: number } {
  for (const track of project.tracks) {
    const index = track.clips.findIndex(clip => clip.id === id);
    if (index >= 0) return { track, clip: track.clips[index]!, index };
  }
  throw new Error(`Unknown clip: ${id}.`);
}
function validateFinal(project: Project, assets: Map<string, AudioBuffer>): void {
  text(project.name);
  if (project.tracks.length > MAX_TRACKS) throw new Error('A project supports at most 64 tracks.');
  requireClipSpace(project, 0);
  if (project.masterEq != null) eqPatch(project.masterEq);
  if (project.metronome != null) metronomePatch(project.metronome);
  const tracks = new Set<string>(); const clips = new Set<string>(); const checkedAssets = new Set<string>();
  let decodedBytes = 0;
  for (const track of project.tracks) {
    text(track.id); text(track.name); number(track.volume, 0, 2); number(track.pan, -1, 1); number(track.reverb, 0, 1); boolean(track.mute); boolean(track.solo);
    if (tracks.has(track.id)) throw new Error('Duplicate track ID.');
    tracks.add(track.id);
    if (track.eq != null) eqPatch(track.eq);
    for (const clip of track.clips) {
      text(clip.id); text(clip.assetId); number(clip.start, 0, MAX_SECONDS); number(clip.offset, 0, MAX_SECONDS); number(clip.duration, Number.MIN_VALUE, MAX_SECONDS);
      if (clips.has(clip.id)) throw new Error('Duplicate clip ID.');
      clips.add(clip.id);
      const buffer = assets.get(clip.assetId);
      if (!buffer) throw new Error(`Unavailable audio asset: ${clip.assetId}.`);
      if (!checkedAssets.has(clip.assetId)) {
        number(buffer.sampleRate, 1); number(buffer.length, 1, Number.MAX_SAFE_INTEGER, true); number(buffer.numberOfChannels, 1, Number.MAX_SAFE_INTEGER, true);
        requireAudioSize(buffer, decodedBytes); decodedBytes += buffer.length * buffer.numberOfChannels * 4; checkedAssets.add(clip.assetId);
      }
      if (clip.start + clip.duration > MAX_SECONDS || clip.offset + clip.duration > buffer.length / buffer.sampleRate + 1 / buffer.sampleRate) throw new Error('Clip exceeds timeline or source bounds.');
    }
  }
}
/** Validates the entire request before applying it to a clone. Callers own undo/persistence. */
export function applyOperations(project: Project, assets: Map<string, AudioBuffer>, operations: unknown): Project {
  if (!Array.isArray(operations) || operations.length < 1 || operations.length > 64) throw new Error('Expected 1–64 operations.');
  const parsed = Array.from(operations, parseOperation);
  const result = cloneProject(project);
  for (const operation of parsed) {
    switch (operation.type) {
      case 'rename_project': result.name = operation.name; break;
      case 'add_track': {
        requireTrackSpace(result); const track = newTrack(result.tracks.length + 1); track.name = operation.name; result.tracks.push(track); break;
      }
      case 'remove_track': { const track = findTrack(result, operation.trackId); result.tracks.splice(result.tracks.indexOf(track), 1); break; }
      case 'set_track': Object.assign(findTrack(result, operation.trackId), operation.values); break;
      case 'set_eq': {
        if (operation.target === 'master') result.masterEq = { ...defaultEq(), ...result.masterEq, ...operation.values };
        else { const track = findTrack(result, operation.trackId!); track.eq = { ...defaultEq(), ...track.eq, ...operation.values }; }
        break;
      }
      case 'set_metronome': result.metronome = { ...defaultMetronome(), ...result.metronome, ...operation.values }; break;
      case 'move_clip': case 'duplicate_clip': {
        const { track, clip, index } = findClip(result, operation.clipId);
        const destination = operation.trackId === undefined ? track : findTrack(result, operation.trackId);
        if (operation.type === 'duplicate_clip') { requireClipSpace(result); destination.clips.push({ ...clip, id: crypto.randomUUID(), start: operation.startSeconds }); }
        else if (destination === track) track.clips[index] = { ...clip, start: operation.startSeconds };
        else { track.clips.splice(index, 1); destination.clips.push({ ...clip, start: operation.startSeconds }); }
        break;
      }
      case 'trim_clip': {
        const { track, clip, index } = findClip(result, operation.clipId); const buffer = assets.get(clip.assetId);
        if (!buffer) throw new Error(`Unavailable audio asset: ${clip.assetId}.`);
        track.clips[index] = trimClip(clip, operation.edge, operation.deltaSeconds, buffer.length / buffer.sampleRate, MAX_SECONDS); break;
      }
      case 'split_clip': {
        const { track, clip, index } = findClip(result, operation.clipId);
        if (operation.positionSeconds > clip.start && operation.positionSeconds < clip.start + clip.duration) {
          requireClipSpace(result); track.clips.splice(index, 1, ...splitClip(clip, operation.positionSeconds, crypto.randomUUID()));
        }
        break;
      }
      case 'remove_clip': { const { track, index } = findClip(result, operation.clipId); track.clips.splice(index, 1); break; }
    }
  }
  validateFinal(result, assets);
  return result;
}
