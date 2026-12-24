<script setup lang="ts">
/* global AudioBuffer, MediaDeviceInfo, navigator, crypto, PointerEvent, WheelEvent, URL, Blob */
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref, watch, watchEffect } from 'vue';
import ClipWaveform from '../components/ClipWaveform.vue';
import { AudioEngine, type RecordingLatency } from '../modules/studio/engine';
import { defaultEq, defaultMetronome, trimClip, cloneProject, encodeWav, newProject, newTrack, projectDuration, splitClip, type EqSettings, type Clip, type Project, type ProjectSummary, type Track } from '../modules/studio/model';
import { timelineGrid, snapStep, snapPosition, adjacentGridPosition, musicalPosition, type TimelineMode, type SnapResolution } from '../modules/studio/timeline';
import { decodeCapture, peakLabel } from '../modules/studio/native-capture';
import { captureFinished, captureSources, listProjects, openProjectFile, readAsset, readCaptureMixer, readProject, readProjectAudio, setCaptureGain, setCaptureRoute, startCapture, stopCapture, writeProjectFile, type CaptureMixerState, type CaptureSource, type CaptureTake } from '../modules/studio/api';
import { assetIds, clipCount, MAX_CLIPS, MAX_SECONDS, MAX_TRACKS, requireAudioSize, requireClipSpace, requireTrackSpace } from '../modules/studio/limits';
import { applyOperations } from '../modules/studio/commands';
import { clipLanes, nextClipPosition } from '../modules/studio/arrangement';
import { mergeClips } from '../modules/studio/merge';
import { deleteDraft, readDraft, writeDraft } from '../modules/studio/draft';
const project = ref<Project>(newProject());
const metronome = computed(() => project.value.metronome ?? defaultMetronome());
function changeMetronome(field: 'enabled' | 'bpm' | 'beatsPerBar' | 'volume' | 'countInBars', value: boolean | number): void {
  if (busy.value || recording.value || !draftReady) return;
  try { commitOperations([{ type: 'set_metronome', values: { [field]: value } }]); } catch (caught) { error.value = message(caught); }
}
function metronomeValue(event: Event): number { return Number((event.target as HTMLInputElement).value); }
const metronomeDialog = ref<HTMLDialogElement | null>(null);
function showMetronome(): void { if (busy.value || recording.value) return; metronomeDialog.value?.showModal(); }
const hearingClick = ref(false);
function stopClickPreview(): void {
  if (!hearingClick.value) return;
  engine.stopPlayback(); hearingClick.value = false;
}
async function toggleClickPreview(): Promise<void> {
  if (busy.value || recording.value || playing.value) return;
  if (hearingClick.value) { stopClickPreview(); return; }
  await action(async () => {
    await engine.previewMetronome(metronome.value);
    if (!disposed) hearingClick.value = true;
  });
}
const eqDialog = ref<HTMLDialogElement | null>(null);
const eqTarget = ref('master');
const eqSettings = computed(() => eqTarget.value === 'master' ? project.value.masterEq ?? defaultEq() : project.value.tracks.find(track => track.id === eqTarget.value)?.eq ?? defaultEq());
const eqTitle = computed(() => eqTarget.value === 'master' ? 'Master EQ' : `${project.value.tracks.find(track => track.id === eqTarget.value)?.name ?? 'Track'} EQ`);
const eqFields: { key: Exclude<keyof EqSettings, 'enabled'>; label: string; min: number; max: number; step: number; unit: string }[] = [
  { key: 'highPass', label: 'High-pass', min: 20, max: 500, step: 1, unit: 'Hz' },
  { key: 'lowGain', label: 'Low · 200 Hz', min: -12, max: 12, step: 0.5, unit: 'dB' },
  { key: 'midGain', label: 'Mid', min: -12, max: 12, step: 0.5, unit: 'dB' },
  { key: 'midFrequency', label: 'Mid frequency', min: 200, max: 8000, step: 10, unit: 'Hz' },
  { key: 'highGain', label: 'High · 6 kHz', min: -12, max: 12, step: 0.5, unit: 'dB' },
];
const eqPreview = ref<Partial<Record<Exclude<keyof EqSettings, 'enabled'>, number>>>({});
function showEq(target: string): void { if (busy.value || recording.value) return; eqPreview.value = {}; eqTarget.value = target; eqDialog.value?.showModal(); }
function changeEq(field: keyof EqSettings, value: boolean | number): void {
  if (busy.value || recording.value) return;
  eqPreview.value = {};
  try { commitOperations([{ type: 'set_eq', target: eqTarget.value === 'master' ? 'master' : 'track', ...(eqTarget.value === 'master' ? {} : { trackId: eqTarget.value }), values: { [field]: value } }]); } catch (caught) { error.value = message(caught); }
}
function commitOperations(operations: unknown): void {
  const next = applyOperations(project.value, assets, operations);
  if (JSON.stringify(next) === JSON.stringify(project.value)) return;
  cancelDrag(); checkpoint(); project.value = next;
  reconcileSelection(); engine.updateMix(next); engine.updateMetronome(next.metronome);
}
const mixMeter = ref<{ master: number; tracks: Record<string, number> }>({ master: 0, tracks: {} });
const countIn = ref(0);
const legacyDialog = ref<HTMLDialogElement | null>(null);
const fileMenu = ref<HTMLElement | null>(null);
const projectFile = ref<StudioProjectFile | null>(null);
const projectName = computed(() => projectFile.value?.name ?? project.value.name);
async function showLegacyProjects(): Promise<void> {
  if (locked.value) return;
  projects.value = []; projectToOpen.value = ''; error.value = ''; legacyDialog.value?.showModal();
  await action(async () => { projects.value = await listProjects(); });
}
const projects = ref<ProjectSummary[]>([]); const projectToOpen = ref('');
type ProjectChange = { kind: 'new' | 'open' } | { kind: 'legacy'; id: string };
const projectChange = ref<ProjectChange>();
const projectChangeDialog = ref<HTMLDialogElement | null>(null);
const assets = new Map<string, AudioBuffer>(); const localAssets = new Map<string, ArrayBuffer>();
const outputStorageKey = 'atomic-studio.playback-output';
const outputDeviceId = ref('');
try { outputDeviceId.value = localStorage.getItem(outputStorageKey) ?? localStorage.getItem('audio-studio.playback-output') ?? ''; } catch { /* Playback still works without storage. */ }
const engine = new AudioEngine(outputDeviceId.value);
const outputDialog = ref<HTMLDialogElement | null>(null);
const outputDevices = ref<MediaDeviceInfo[]>([]);
const outputError = ref('');
const routingSupported = typeof AudioContext !== 'undefined' && 'setSinkId' in AudioContext.prototype;
function rememberOutput(id: string): void {
  outputDeviceId.value = id;
  try { localStorage.setItem(outputStorageKey, id); } catch { /* Use the selection for this session. */ }
}
engine.onOutputUnavailable = () => {
  rememberOutput('');
  outputError.value = 'The selected output is unavailable. Using System default.';
  status.value = outputError.value;
};
let assetScope: string = crypto.randomUUID();
let draftReady = false;
let discardingDraft = false;
const busy = ref(true); const recording = ref(false); const playing = ref(false); const dirty = ref(false);
const error = ref(''); const status = ref(''); const draftError = ref('');
watchEffect(() => { document.title = `${dirty.value ? '• ' : ''}${projectName.value} — ATOMIC Studio`; });
const inputDialog = ref<HTMLDialogElement | null>(null);
const meterActive = ref(false);
const inputPeak = ref(0);
const hearingInput = ref(false);
const inputMixer = ref<CaptureMixerState>();
const inputMixerError = ref('');
const inputMixerLoading = ref(false);
const pendingInputGains = reactive(new Map<string, number>());
const inputGainWrites = new Map<string, Promise<void>>();
let meterVersion = 0;
const clipDialog = ref<HTMLDialogElement | null>(null);
const removeTrackDialog = ref<HTMLDialogElement | null>(null);
const trackToRemove = ref('');
const removalTarget = computed(() => project.value.tracks.find(track => track.id === trackToRemove.value));
let copiedClip: { clip: Clip; trackId: string } | null = null;
const devices = ref<MediaDeviceInfo[]>([]); const deviceId = ref(''); const inputChannel = ref(0);
const armedTrack = ref(''); const playhead = ref(0); const loop = ref(false);
const captureMode = ref<'web' | 'pipewire'>('web');
const nativeSources = ref<CaptureSource[]>([]);
const nativeSourceName = ref('');
const nativeSource = computed(() => nativeSources.value.find(source => source.name === nativeSourceName.value));
const followsSystemInput = computed(() => captureMode.value === 'web' && !deviceId.value);
const mixerBindings = reactive(new Map<string, string>());
const matchedMixerInput = computed(() => {
  // Chromium gives the renderer opaque device IDs. Only match a label that
  // identifies one device on each side; ambiguous devices need a user choice.
  const label = devices.value.find(device => device.deviceId === deviceId.value)?.label.trim().toLowerCase();
  if (!label || devices.value.filter(device => device.label.trim().toLowerCase() === label).length !== 1) return;
  const matches = inputMixer.value?.inputs.filter(input => input.label.trim().toLowerCase() === label);
  return matches?.length === 1 ? matches[0] : undefined;
});
const mixerInput = computed(() => {
  const inputs = inputMixer.value?.inputs;
  if (followsSystemInput.value) return inputs?.find(input => input.name === inputMixer.value?.defaultSource);
  if (captureMode.value === 'pipewire') return inputs?.find(input => input.name === nativeSourceName.value);
  const bound = mixerBindings.get(deviceId.value);
  return inputs?.find(input => input.name === bound) ?? matchedMixerInput.value;
});
const inputGainPercent = computed(() => {
  const input = mixerInput.value;
  return input ? pendingInputGains.get(input.name) ?? input.percent : null;
});
function chooseMixerInput(event: Event): void {
  const name = (event.target as HTMLSelectElement).value;
  if (name) mixerBindings.set(deviceId.value, name);
  else mixerBindings.delete(deviceId.value);
}
const trackChannels = ref<Record<string, number>>({});
const nativeRoutes = computed(() => project.value.tracks.flatMap(track => {
  const channel = trackChannels.value[track.id];
  return channel >= 0 && channel < (nativeSource.value?.channels.length ?? 0) ? [{ trackId: track.id, channel }] : [];
}));
const lastNativeTake = ref<CaptureTake>();
let nativeSession: { id: string; position: number; routes: { trackId: string; channel: number }[] } | undefined;
let nativePollTimer = 0;
const autoCompensation = ref(true);
const latency = ref<RecordingLatency | null>(null);
const compensation = ref(0); const zoom = ref(32); const selectedClip = ref('');
const selectedClipIds = ref(new Set<string>());
function selectClip(id = ''): void {
  selectedClip.value = id;
  selectedClipIds.value = new Set(id ? [id] : []);
}
function toggleClip(id: string): void {
  if (locked.value || drag) return;
  const ids = selectedClipIds.value;
  if (ids.delete(id)) {
    if (selectedClip.value === id) selectedClip.value = [...ids].at(-1) ?? '';
  } else {
    ids.add(id);
    selectedClip.value = id;
  }
}
function additiveClipSelection(event: MouseEvent): boolean {
  return event.shiftKey || event.ctrlKey || event.metaKey;
}
function clickClip(event: MouseEvent, id: string): void {
  if (additiveClipSelection(event)) toggleClip(id);
  else selectClip(id);
}
const MIN_ZOOM = 8; const MAX_ZOOM = 4000; const ZOOM_FACTOR = 1.2;
const importElement = ref<HTMLInputElement | null>(null);
const undoStack = ref<Project[]>([]); const redoStack = ref<Project[]>([]);
const duration = computed(() => projectDuration(project.value));
const trackLayouts = computed(() => new Map(project.value.tracks.map(track => [track.id, clipLanes(track.clips)])));
function trackHeight(track: Track): string { return `${(trackLayouts.value.get(track.id)?.count ?? 1) * 158}px`; }
function clipInsets(track: Track, clip: Clip): { top: string; bottom: string } {
  const layout = trackLayouts.value.get(track.id); const lane = layout?.lanes.get(clip.id) ?? 0;
  return { top: `${lane * 158 + 4}px`, bottom: `${((layout?.count ?? 1) - lane - 1) * 158 + 4}px` };
}
const studioElement = ref<HTMLElement | null>(null);
const arrangementElement = ref<HTMLElement | null>(null);
const timelineElement = ref<HTMLElement | null>(null);
const timelineScrollbar = ref<HTMLElement | null>(null);
const rulerElement = ref<HTMLElement | null>(null);
const timelineScroll = ref(0);
function scrollTimeline(left: number): void {
  const timeline = timelineElement.value;
  if (!timeline) return;
  if (timeline.scrollLeft !== left) timeline.scrollLeft = left;
  const scroll = timeline.scrollLeft;
  for (const target of [timelineScrollbar.value, rulerElement.value]) {
    if (target && target.scrollLeft !== scroll) target.scrollLeft = scroll;
  }
  timelineScroll.value = scroll;
}
function syncTimelineScroll(event: Event): void {
  scrollTimeline((event.currentTarget as HTMLElement).scrollLeft);
}
const panningTimeline = ref(false);
let timelinePan: { pointerId: number; x: number; target: HTMLElement; listeners: AbortController } | null = null;
function startTimelinePan(event: PointerEvent): void {
  if (event.button !== 1) return;
  event.preventDefault();
  event.stopPropagation();
  if (timelinePan || !timelineElement.value) return;
  const target = event.currentTarget as HTMLElement;
  target.setPointerCapture(event.pointerId);
  const listeners = new AbortController();
  timelinePan = { pointerId: event.pointerId, x: event.clientX, target, listeners };
  const options = { signal: listeners.signal };
  window.addEventListener('pointermove', moveTimelinePan, options);
  window.addEventListener('pointerup', endTimelinePan, options);
  window.addEventListener('pointercancel', endTimelinePan, options);
  window.addEventListener('blur', stopTimelinePan, options);
  panningTimeline.value = true;
}
function moveTimelinePan(event: PointerEvent): void {
  const timeline = timelineElement.value;
  if (!timelinePan || timelinePan.pointerId !== event.pointerId || !timeline) return;
  if (!(event.buttons & 4)) { endTimelinePan(event); return; }
  scrollTimeline(timeline.scrollLeft + timelinePan.x - event.clientX);
  timelinePan.x = event.clientX;
}
function endTimelinePan(event: PointerEvent): void {
  if (timelinePan?.pointerId === event.pointerId) stopTimelinePan();
}
function stopTimelinePan(): void {
  if (!timelinePan) return;
  const { target, pointerId, listeners } = timelinePan;
  timelinePan = null;
  listeners.abort();
  panningTimeline.value = false;
  if (target.hasPointerCapture(pointerId)) target.releasePointerCapture(pointerId);
}
const viewportWidth = ref(0);
let arrangementObserver: ResizeObserver | null = null;
const trackHeaderWidth = computed(() => viewportWidth.value > 0 && viewportWidth.value < 600 ? 160 : 260);
const timelineViewportWidth = computed(() => Math.max(0, viewportWidth.value - trackHeaderWidth.value));
const timelineWidth = computed(() => Math.max(600, timelineViewportWidth.value, (Math.min(MAX_SECONDS, duration.value) + 10) * zoom.value));
watch([timelineWidth, trackHeaderWidth], async () => {
  await nextTick();
  scrollTimeline(timelineElement.value?.scrollLeft ?? 0);
});
const timelineMode = ref<TimelineMode>('bars');
const snapEnabled = ref(true);
const snapResolution = ref<SnapResolution>('auto');
const snapChoice = computed<SnapResolution | 'none'>({
  get: () => snapEnabled.value ? snapResolution.value : 'none',
  set: value => { cancelDrag(); snapEnabled.value = value !== 'none'; if (value !== 'none') snapResolution.value = value; },
});
const grid = computed(() => timelineGrid(metronome.value, zoom.value, timelineWidth.value, timelineMode.value, timelineScroll.value, timelineViewportWidth.value));
const snapSeconds = computed(() => snapStep(snapResolution.value, metronome.value, grid.value.step));
const gridBackground = computed(() => {
  const lines = [...grid.value.lines];
  if (snapEnabled.value && snapResolution.value !== 'auto' && snapSeconds.value * zoom.value >= 4) lines.unshift({ seconds: snapSeconds.value, major: false });
  return lines.reverse().map(line => `repeating-linear-gradient(to right, ${line.major ? '#52605a80' : '#ffffff0b'} 0 1px, transparent 1px ${line.seconds * zoom.value}px)`).join(', ');
});
function positionLabel(seconds: number): string { return timelineMode.value === 'bars' ? musicalPosition(seconds, metronome.value) : time(seconds); }
function snapUiPosition(seconds: number, bypass = false): number { return snapEnabled.value && !bypass ? snapPosition(seconds, snapSeconds.value) : Math.max(0, seconds); }
const locked = computed(() => busy.value || recording.value || playing.value);
// Update scroll after Vue resizes the lanes, keeping the same musical position under the anchor.
// Pending geometry also handles rapid wheel events before the previous render has completed.
let pendingZoomScroll: number | null = null;
let zoomVersion = 0;
async function setZoom(value: number, anchorX?: number): Promise<void> {
  if (busy.value || recording.value || disposed || drag) return;
  const next = Math.min(MAX_ZOOM, Math.max(MIN_ZOOM, value));
  if (!Number.isFinite(next) || next === zoom.value) return;
  const element = timelineElement.value;
  const oldZoom = zoom.value;
  const scroll = pendingZoomScroll ?? element?.scrollLeft ?? 0;
  const header = trackHeaderWidth.value;
  const width = header + (element?.clientWidth ?? 0);
  const playheadX = header + playhead.value * oldZoom - scroll;
  const x = anchorX ?? (playheadX >= header && playheadX <= width ? playheadX : header + Math.max(0, width - header) / 2);
  const position = Math.max(0, (scroll + x - header) / oldZoom);
  const nextScroll = Math.max(0, position * next + header - x);
  const version = ++zoomVersion;
  zoom.value = next;
  pendingZoomScroll = Math.min(nextScroll, Math.max(0, timelineWidth.value + header - width));
  await nextTick();
  if (version !== zoomVersion || disposed) return;
  if (element && element === timelineElement.value) scrollTimeline(pendingZoomScroll ?? 0);
  pendingZoomScroll = null;
}
function wheelZoom(event: WheelEvent): void {
  if (!event.ctrlKey && !event.metaKey) return;
  // Do not replace ordinary scrolling or native wheel adjustments on track controls.
  const element = arrangementElement.value;
  if (!element) return;
  const x = event.clientX - element.getBoundingClientRect().left;
  if (x < trackHeaderWidth.value || x > element.clientWidth) return;
  event.preventDefault();
  if (event.deltaY === 0) return;
  const pixels = event.deltaY * (event.deltaMode === 1 ? 16 : event.deltaMode === 2 ? element.clientHeight : 1);
  const factor = Math.exp(Math.max(-Math.log(ZOOM_FACTOR), Math.min(Math.log(ZOOM_FACTOR), -pixels * 0.002)));
  void setZoom(zoom.value * factor, x);
}

const selection = computed(() => {
  for (const track of project.value.tracks) { const clip = track.clips.find(item => item.id === selectedClip.value); if (clip) return { track, clip }; }
  return null;
});
let disposed = false; let timer: number | undefined; let autosaveTimer: number | undefined;
let draftQueue: Promise<void> = Promise.resolve();
const time = (seconds: number): string => `${Math.floor(seconds / 60).toString().padStart(2, '0')}:${(seconds % 60).toFixed(1).padStart(4, '0')}`;
function message(caught: unknown): string { return caught instanceof Error ? caught.message : String(caught); }
async function action(work: () => Promise<void>): Promise<void> {
  if (busy.value || disposed) return;
  busy.value = true; error.value = '';
  try { await work(); } catch (caught) { error.value = message(caught); } finally { busy.value = false; }
}
function checkpoint(): void {
  undoStack.value.push(cloneProject(project.value)); if (undoStack.value.length > 30) undoStack.value.shift();
  redoStack.value = []; dirty.value = true;
}
function edit(work: () => void): void { if (locked.value) return; checkpoint(); work(); }
function reconcileSelection(): void {
  if (!project.value.tracks.some(track => track.id === armedTrack.value)) armedTrack.value = project.value.tracks[0]?.id ?? '';
  const ids = new Set(project.value.tracks.flatMap(track => track.clips.map(clip => clip.id)));
  selectedClipIds.value = new Set([...selectedClipIds.value].filter(id => ids.has(id)));
  if (!ids.has(selectedClip.value)) selectedClip.value = [...selectedClipIds.value].at(-1) ?? '';
}
function history(redo: boolean): void {
  if (locked.value) return;
  const from = redo ? redoStack : undoStack; const to = redo ? undoStack : redoStack;
  const previous = from.value.pop(); if (!previous) return;
  cancelDrag();
  to.value.push(cloneProject(project.value)); project.value = previous; reconcileSelection(); dirty.value = true; engine.updateMetronome(project.value.metronome);
}
function pruneAssets(): void {
  const keep = assetIds([project.value, ...undoStack.value, ...redoStack.value]);
  if (copiedClip) keep.add(copiedClip.clip.assetId);
  for (const id of assets.keys()) if (!keep.has(id)) assets.delete(id);
  for (const id of localAssets.keys()) if (!keep.has(id)) localAssets.delete(id);
}
function memoryBytes(): number { return [...assets.values()].reduce((sum, buffer) => sum + buffer.length * buffer.numberOfChannels * 4, 0); }
function autosave(): Promise<void> {
  if (!draftReady || discardingDraft) return Promise.resolve();
  pruneAssets();
  const draft = { project: cloneProject(project.value), assets: [...localAssets.entries()], dirty: dirty.value, fileId: projectFile.value?.id, assetScope };
  draftQueue = draftQueue.catch(() => {}).then(() => writeDraft(draft)).then(() => { draftError.value = ''; }).catch(caught => { draftError.value = `Local autosave failed: ${message(caught)}. Use Save project before closing.`; });
  return draftQueue;
}
watch(project, () => {
  engine.updateMix(project.value);
  if (disposed) return;
  window.clearTimeout(autosaveTimer); autosaveTimer = window.setTimeout(() => { void autosave(); }, 500);
}, { deep: true, flush: 'sync' });
async function enumerateAudioDevices(): Promise<void> {
  if (!navigator.mediaDevices?.enumerateDevices) return;
  const listed = await navigator.mediaDevices.enumerateDevices();
  const inputs = listed.filter(device => device.kind === 'audioinput'
    && device.deviceId && device.deviceId !== 'default' && device.deviceId !== 'communications');
  if (disposed) return;
  devices.value = inputs;
  outputDevices.value = listed.filter(device => device.kind === 'audiooutput'
    && device.deviceId && device.deviceId !== 'default' && device.deviceId !== 'communications');
  if (deviceId.value && !inputs.some(device => device.deviceId === deviceId.value)) deviceId.value = '';
}
const devicesChanged = (): void => { void enumerateAudioDevices().catch(() => {}); };
async function showOutputSettings(): Promise<void> {
  if (locked.value) return;
  outputError.value = '';
  outputDialog.value?.showModal();
  try { await enumerateAudioDevices(); }
  catch (caught) { outputError.value = message(caught); }
}
async function changePlaybackOutput(event: Event): Promise<void> {
  const select = event.target as HTMLSelectElement;
  const requested = select.value;
  await action(async () => {
    outputError.value = '';
    try {
      await engine.setOutputDevice(requested);
      rememberOutput(requested);
    } catch (caught) {
      select.value = outputDeviceId.value;
      outputError.value = `Could not select this output. ${message(caught)}`;
    }
  });
}
async function testPlaybackOutput(): Promise<void> {
  await action(async () => {
    outputError.value = '';
    try { await engine.testOutput(); }
    catch (caught) { outputError.value = message(caught); }
  });
}
const microphonePermission = ref<'granted' | 'denied' | 'prompt' | 'unknown'>('unknown');
function stopMeter(): void { meterVersion++; engine.stopInputMeter(); meterActive.value = false; }
async function previewInput(): Promise<void> {
  if (captureMode.value !== 'web' || disposed || recording.value || busy.value) return;
  const version = ++meterVersion; latency.value = null;
  try { await engine.startInputMeter(deviceId.value, inputChannel.value); if (!disposed && version === meterVersion && !recording.value) { meterActive.value = true; microphonePermission.value = 'granted'; } await enumerateAudioDevices(); }
  catch (caught) {
    if (!disposed && version === meterVersion) {
      stopLiveOutput();
      meterActive.value = false;
      error.value = message(caught);
    }
  }
}
async function refreshDevices(): Promise<void> {
  if (!window.isSecureContext || !navigator.mediaDevices) throw new Error('Audio capture is unavailable.');
  const version = ++meterVersion;
  await engine.startInputMeter(deviceId.value, inputChannel.value);
  if (!disposed && version === meterVersion && !recording.value) { meterActive.value = true; microphonePermission.value = 'granted'; }
  await enumerateAudioDevices();
}
function showInputSettings(): void {
  if (locked.value) return;
  inputDialog.value?.showModal();
  void refreshInputMixer();
  if (captureMode.value === 'pipewire') void action(refreshNativeSources);
  else void devicesChanged();
}
async function refreshNativeSources(): Promise<void> {
  nativeSources.value = await captureSources();
  if (!nativeSources.value.some(source => source.name === nativeSourceName.value)) {
    nativeSourceName.value = (nativeSources.value.find(source => /Scarlett/i.test(source.label)) ?? nativeSources.value[0])?.name ?? '';
  }
}
async function refreshInputMixer(): Promise<void> {
  inputMixerLoading.value = true;
  inputMixerError.value = '';
  try {
    await Promise.all(inputGainWrites.values());
    inputMixer.value = await readCaptureMixer();
  }
  catch (caught) {
    inputMixer.value = undefined;
    inputMixerError.value = message(caught);
  } finally { inputMixerLoading.value = false; }
}

async function changeInputRoute(source: string, port: string | null): Promise<void> {
  if (locked.value || inputMixerLoading.value || !source) return;
  inputMixerError.value = '';
  inputMixerLoading.value = true;
  const rebind = hearingInput.value || meterActive.value;
  try {
    await inputGainWrites.get(source);
    await setCaptureRoute(source, port, port === null && followsSystemInput.value);
    await refreshInputMixer();
  } catch (caught) { inputMixerError.value = message(caught); }
  finally { inputMixerLoading.value = false; }

  if (!rebind || disposed) return;
  if (captureMode.value === 'web') void previewInput();
  else if (hearingInput.value) void restartNativeMonitor();
}

function changeInputGain(event: Event): void {
  const slider = event.target as HTMLInputElement;
  const input = mixerInput.value;
  if (!input || locked.value || inputMixerLoading.value) return;
  inputMixerError.value = '';
  pendingInputGains.set(input.name, slider.valueAsNumber);
  if (!inputGainWrites.has(input.name)) {
    inputGainWrites.set(input.name, writeInputGain(input.name));
  }
}

async function writeInputGain(source: string): Promise<void> {
  try {
    // Keep the newest slider position while a mixer write is in flight.
    // Sending writes in order prevents an older value from winning.
    let percent = pendingInputGains.get(source);
    while (!disposed && percent !== undefined) {
      try {
        await setCaptureGain(source, percent);
        const input = inputMixer.value?.inputs.find(input => input.name === source);
        if (input) input.percent = percent;
      } catch (caught) {
        if (pendingInputGains.get(source) === percent) {
          inputMixerError.value = `Could not set capture gain. ${message(caught)}`;
        }
      }
      if (pendingInputGains.get(source) === percent) pendingInputGains.delete(source);
      percent = pendingInputGains.get(source);
    }
  } finally {
    inputGainWrites.delete(source);
  }
}

function stopLiveOutput(): void {
  hearingInput.value = false;
  engine.enableWebMonitor(false);
  engine.stopNativeMonitor();
  if (!recording.value && !inputDialog.value?.open) stopMeter();
}
async function restartNativeMonitor(): Promise<void> {
  try {
    const source = nativeSource.value;
    if (!source) throw new Error('Choose a PipeWire input in Recording input.');
    const channels = source.channels.length > 1 ? [0, 1] : [0];
    await engine.startNativeMonitor(source, channels);
  } catch (caught) {
    stopLiveOutput();
    error.value = message(caught);
  }
}
async function toggleLiveOutput(): Promise<void> {
  if (hearingInput.value) { stopLiveOutput(); return; }
  if (busy.value || inputMixerLoading.value) return;
  if (captureMode.value === 'pipewire') {
    await action(async () => {
      if (!nativeSource.value) await refreshNativeSources();
      hearingInput.value = true;
      await restartNativeMonitor();
    });
    return;
  }
  hearingInput.value = true;
  engine.enableWebMonitor(true);
  if (!recording.value && !meterActive.value) await previewInput();
}
function changeCaptureMode(): void {
  stopLiveOutput();
  stopMeter();
  if (captureMode.value === 'pipewire') void action(refreshNativeSources);
}
watch(nativeSourceName, () => {
  trackChannels.value = {};
  lastNativeTake.value = undefined;
  if (captureMode.value === 'pipewire' && hearingInput.value) void restartNativeMonitor();
});
watch([deviceId, inputChannel], () => {
  if (!recording.value && (hearingInput.value || inputDialog.value?.open || meterActive.value)) void previewInput();
});
async function hydrate(next: Project, fetchAudio: (id: string) => Promise<ArrayBuffer>): Promise<void> {
  if (next.version !== 1 || next.tracks.length > MAX_TRACKS || clipCount(next) > MAX_CLIPS || !Number.isFinite(projectDuration(next)) || projectDuration(next) > MAX_SECONDS) throw new Error('This project exceeds ATOMIC Studio version one limits.');
  const loaded = new Map<string, { buffer: AudioBuffer; bytes: ArrayBuffer }>();
  let allocated = 0;
  for (const id of assetIds([next])) {
    const bytes = await fetchAudio(id);
    const buffer = await engine.decode(bytes);
    requireAudioSize(buffer, allocated);
    allocated += buffer.length * buffer.numberOfChannels * 4;
    loaded.set(id, { bytes, buffer });
  }
  if (disposed) return;
  assets.clear(); localAssets.clear();
  for (const [id, { buffer, bytes }] of loaded) { assets.set(id, buffer); localAssets.set(id, bytes); }
  assetScope = crypto.randomUUID();
  clipDialog.value?.close(); copiedClip = null;
  stopClickPreview();
  cancelDrag(); project.value = next; armedTrack.value = next.tracks[0]?.id ?? ''; selectClip(); playhead.value = 0;
  undoStack.value = []; redoStack.value = [];
  trackChannels.value = {};
}

async function rememberFile(file: StudioProjectFile | null): Promise<void> {
  projectFile.value = file;
  try { await window.atomicStudio.rememberProjectFile(file?.id ?? null); }
  catch (caught) { error.value = `Could not remember the project location: ${message(caught)}`; }
}

async function persistProject(saveAs = false): Promise<boolean> {
  const file = (!saveAs && projectFile.value) || await window.atomicStudio.pickProjectFile('save', projectName.value);
  if (!file) return false;
  const snapshot = cloneProject(project.value);
  snapshot.name = file.name.replace(/[\u0000-\u001f\u007f-\u009f]/g, '_').trim().slice(0, 120).trim() || 'Untitled backing track';
  await writeProjectFile(file, snapshot, localAssets);
  cancelDrag();
  project.value = snapshot;
  dirty.value = false;
  status.value = `Saved ${file.name}`;
  await rememberFile(file);
  await autosave();
  return true;
}

async function save(saveAs = false): Promise<void> {
  if (locked.value) return;
  if (!draftReady) { error.value = 'Choose New or Open after the recovery error before saving.'; return; }
  await action(async () => { await persistProject(saveAs); });
}

async function requestProjectChange(change: ProjectChange): Promise<void> {
  if (locked.value || projectChangeDialog.value?.open) return;
  if (draftReady && !dirty.value) {
    await switchProject(change, false);
    return;
  }
  error.value = '';
  projectChange.value = change;
  projectChangeDialog.value?.showModal();
}

async function switchProject(change: ProjectChange, saveFirst: boolean): Promise<void> {
  await action(async () => {
    if (saveFirst && !await persistProject()) return;
    let file: StudioProjectFile | null = null;
    if (change.kind === 'open') {
      file = await window.atomicStudio.pickProjectFile('open');
      if (!file) { projectChangeDialog.value?.close(); return; }
      const chosen = file;
      await hydrate(await openProjectFile(chosen), id => readProjectAudio(chosen, id));
    } else if (change.kind === 'legacy') {
      await hydrate(await readProject(change.id), readAsset);
    } else {
      await hydrate(newProject(), readAsset);
    }
    draftReady = true;
    dirty.value = false;
    status.value = change.kind === 'new' ? 'New project' : change.kind === 'legacy' ? 'Legacy project opened. Use Save to make a project file.' : `Opened ${file?.name}`;
    await rememberFile(file);
    await autosave();
    projectChangeDialog.value?.close();
    legacyDialog.value?.close();
  });
}

function confirmProjectChange(saveFirst: boolean): void {
  if (projectChange.value && !locked.value && (!saveFirst || draftReady)) {
    void switchProject(projectChange.value, saveFirst);
  }
}

function openLegacy(): void {
  if (projectToOpen.value) void requestProjectChange({ kind: 'legacy', id: projectToOpen.value });
}

function showFileMenu(event: Event): void {
  const menu = fileMenu.value;
  const anchor = event.currentTarget;
  if (locked.value || !menu || !(anchor instanceof HTMLElement) || menu.matches(':popover-open')) return;
  const box = anchor.getBoundingClientRect();
  menu.style.left = `${box.left}px`;
  menu.style.top = `${box.bottom + 6}px`;
  menu.showPopover();
}
function runFileAction(work: () => void): void { fileMenu.value?.hidePopover(); work(); }
function addTrack(): void { if (!draftReady) { error.value = 'Recovery failed. Choose New explicitly or reopen a saved project before editing.'; return; } if (locked.value) return; try { requireTrackSpace(project.value); } catch (caught) { error.value = message(caught); return; } edit(() => { const track = newTrack(project.value.tracks.length + 1); project.value.tracks.push(track); armedTrack.value = track.id; }); }
async function removeTrack(track: Track): Promise<void> {
  if (disposed || !draftReady || locked.value || trackToRemove.value || removeTrackDialog.value?.open || !project.value.tracks.some(item => item.id === track.id)) return;
  cancelDrag(); trackToRemove.value = track.id;
  await nextTick();
  if (disposed || !draftReady || locked.value || trackToRemove.value !== track.id || !removalTarget.value || !removeTrackDialog.value) { trackToRemove.value = ''; return; }
  removeTrackDialog.value.showModal();
}
async function confirmRemoveTrack(): Promise<void> {
  if (disposed || !draftReady || locked.value || !removeTrackDialog.value?.open || !removalTarget.value) return;
  const id = removalTarget.value.id;
  edit(() => { project.value.tracks = project.value.tracks.filter(track => track.id !== id); reconcileSelection(); });
  removeTrackDialog.value.close(); trackToRemove.value = '';
  await nextTick();
  if (!disposed) studioElement.value?.querySelector<HTMLElement>('[aria-label="Add track"]')?.focus();
}
async function importAudio(event: Event): Promise<void> {
  const input = event.target as HTMLInputElement; const file = input.files?.[0]; input.value = '';
  if (!file) return;
  if (!draftReady) { error.value = 'Choose New or Open after the recovery error before importing audio.'; return; }
  await action(async () => {
    requireTrackSpace(project.value); requireClipSpace(project.value);
    if (file.size > 128 * 1024 * 1024) throw new Error('Import is limited to 128 MiB per file.');
    const buffer = await engine.decode(await file.arrayBuffer());
    pruneAssets(); requireAudioSize(buffer, memoryBytes());
    if (playhead.value + buffer.duration > MAX_SECONDS) throw new Error('Clips must fit within the 20-minute timeline. Move the cursor earlier.');
    const bytes = encodeWav(buffer); if (bytes.byteLength > 128 * 1024 * 1024) throw new Error('Decoded recording exceeds the 128 MiB WAV limit.');
    checkpoint(); const track = newTrack(project.value.tracks.length + 1); track.name = file.name.slice(0, 120);
    const id = crypto.randomUUID(); assets.set(id, buffer); localAssets.set(id, bytes);
    track.clips.push({ id: crypto.randomUUID(), assetId: id, start: playhead.value, offset: 0, duration: buffer.duration });
    project.value.tracks.push(track); armedTrack.value = track.id; await autosave();
  });
}
async function play(): Promise<void> {
  stopClickPreview();
  if (duration.value <= playhead.value) playhead.value = 0;
  await action(async () => { await engine.play(project.value, assets, playhead.value, loop.value); playing.value = true; });
}
function pollNativeCapture(id: string): void {
  nativePollTimer = window.setTimeout(async () => {
    if (disposed || nativeSession?.id !== id) return;
    let finished = false;
    try { finished = await captureFinished(id); }
    catch { /* Stop still asks the backend for a result if polling is interrupted. */ }
    if (disposed || nativeSession?.id !== id) return;
    if (finished && !busy.value) void stop();
    else pollNativeCapture(id);
  }, 500);
}
async function recordNative(): Promise<void> {
  const source = nativeSource.value;
  const routes = nativeRoutes.value.slice();
  if (!draftReady || !source || !routes.length) {
    error.value = 'Choose a PipeWire input and assign input channels to tracks.';
    return;
  }
  await action(async () => {
    requireClipSpace(project.value, routes.length);
    pruneAssets();
    const maxFrames = Math.floor(Math.min(600 * 48000, (MAX_SECONDS - playhead.value) * 48000,
      (512 * 1024 * 1024 - memoryBytes()) / (4 * routes.length)));
    if (maxFrames < 48000) throw new Error('Less than one second of recording space remains.');
    const position = playhead.value;
    stopMeter();
    const { id } = await startCapture(source.name, routes.map(route => route.channel), maxFrames);
    nativeSession = { id, position, routes };
    recording.value = true;
    status.value = 'Recording PipeWire inputs';
    pollNativeCapture(id);
  });
}
async function stopNative(session: NonNullable<typeof nativeSession>): Promise<void> {
  window.clearTimeout(nativePollTimer);
  const take = await stopCapture(session.id);
  const results = [];
  let allocated = memoryBytes();
  for (const route of session.routes) {
    const track = project.value.tracks.find(item => item.id === route.trackId);
    const asset = take.assets.find(item => item.channel === route.channel);
    if (!track || !asset) throw new Error('The recording backend returned an incomplete take.');
    const bytes = await readAsset(asset.assetId);
    const buffer = decodeCapture(bytes, take);
    requireAudioSize(buffer, allocated);
    allocated += buffer.length * 4;
    results.push({ track, asset, buffer, bytes });
  }
  checkpoint();
  for (const { track, asset, buffer, bytes } of results) {
    assets.set(asset.assetId, buffer); localAssets.set(asset.assetId, bytes);
    track.clips.push({ id: crypto.randomUUID(), assetId: asset.assetId, start: session.position, offset: 0, duration: take.frames / take.sampleRate });
  }
  await autosave();
  lastNativeTake.value = take;
  status.value = `Recorded ${results.length} PipeWire ${results.length === 1 ? 'track' : 'tracks'}`;
}
async function record(): Promise<void> {
  stopClickPreview();
  if (captureMode.value === 'pipewire') { await recordNative(); return; }
  if (!project.value.tracks.some(track => track.id === armedTrack.value)) { error.value = 'Add a track and arm it for recording first.'; return; }
  await action(async () => {
    requireClipSpace(project.value); pruneAssets();
    const correction = Math.max(-1000, Math.min(1000, Number.isFinite(compensation.value) ? compensation.value : 0));
    const remaining = Math.min(600, MAX_SECONDS - playhead.value + correction / 1000);
    if (remaining < 1) throw new Error('No recording space remains. Remove unused takes or move the cursor earlier.');
    stopMeter();
    await engine.record(project.value, assets, playhead.value, deviceId.value, inputChannel.value, remaining, 512 * 1024 * 1024 - memoryBytes(), autoCompensation.value);
    if (disposed) { await engine.dispose(); return; }
    recording.value = true; playing.value = true; status.value = 'Recording'; devicesChanged();
  });
  if (!recording.value && (hearingInput.value || inputDialog.value?.open)) void previewInput();
}
async function stop(): Promise<void> {
  if (busy.value) return;
  if (hearingClick.value) { stopClickPreview(); return; }
  if (nativeSession) {
    const session = nativeSession;
    await action(async () => {
      try { await stopNative(session); }
      finally { nativeSession = undefined; recording.value = false; }
    });
    return;
  }
  if (recording.value) {
    await action(async () => {
      let take;
      try { take = await engine.finishRecord(compensation.value); }
      finally { recording.value = false; playing.value = false; }
      if (take) {
        const clipDuration = Math.min(take.buffer.duration - take.offset, MAX_SECONDS - take.position);
        if (clipDuration <= 0) throw new Error('This take falls beyond the 20-minute timeline. Move the cursor earlier.');
        requireAudioSize(take.buffer, memoryBytes()); requireClipSpace(project.value);
        const track = project.value.tracks.find(item => item.id === armedTrack.value)!; checkpoint();
        const id = crypto.randomUUID(); assets.set(id, take.buffer); localAssets.set(id, encodeWav(take.buffer));
        track.clips.push({ id: crypto.randomUUID(), assetId: id, start: take.position, offset: take.offset, duration: clipDuration });
        playhead.value = take.position; await autosave(); status.value = 'Take recorded';
      }
    });
    if (hearingInput.value || inputDialog.value?.open) void previewInput();
  } else { playhead.value = engine.currentPosition(); engine.stopPlayback(); playing.value = false; }
}
function seek(event: MouseEvent): void {
  if (locked.value) return;
  const target = event.currentTarget as HTMLElement;
  arrangementElement.value?.focus({ preventScroll: true });
  playhead.value = Math.min(MAX_SECONDS, snapUiPosition((event.clientX - target.getBoundingClientRect().left) / zoom.value, event.altKey));
}
function updateTrack(track: Track, field: 'volume' | 'pan' | 'reverb', event: Event): void {
  const value = Number((event.target as HTMLInputElement).value);
  if (busy.value) return; checkpoint(); track[field] = value;
}
function changeClip(field: 'start' | 'offset' | 'duration', event: Event): void {
  const selected = selection.value; if (!selected) return;
  const value = Number((event.target as HTMLInputElement).value); if (!Number.isFinite(value) || value < 0) return;
  const length = assets.get(selected.clip.assetId)?.duration ?? 0;
  if (length <= 0) return;
  const minimum = Math.min(0.01, selected.clip.duration, length);
  edit(() => {
    if (field === 'start') selected.clip.start = Math.min(value, MAX_SECONDS - selected.clip.duration);
    else if (field === 'offset') { selected.clip.offset = Math.min(value, Math.max(0, length - minimum)); selected.clip.duration = Math.min(selected.clip.duration, length - selected.clip.offset); }
    else selected.clip.duration = Math.min(length - selected.clip.offset, MAX_SECONDS - selected.clip.start, Math.max(minimum, value));
  });
}
const clipMenu = ref<HTMLElement | null>(null);
const contextSplit = ref<{ clipId: string; position: number } | null>(null);
const mergeSelection = computed(() => {
  const selected = selection.value;
  const ids = selectedClipIds.value;
  if (!selected || ids.size < 2) return null;
  const clips = selected.track.clips.filter(clip => ids.has(clip.id));
  return clips.length === ids.size ? { track: selected.track, clips } : null;
});
function canSplit(clip: Clip, position: number): boolean {
  return position > clip.start && position < clip.start + clip.duration;
}
const canDeleteFromMenu = computed(() => {
  const clip = selection.value?.clip;
  return !locked.value && !!clip && contextSplit.value?.clipId === clip.id;
});
const canSplitFromMenu = computed(() => {
  const clip = selection.value?.clip;
  const target = contextSplit.value;
  return canDeleteFromMenu.value && !!clip && !!target && canSplit(clip, target.position);
});
async function showClipMenu(event: MouseEvent, clip: Clip): Promise<void> {
  const menu = clipMenu.value;
  if (locked.value || drag || timelinePan || !menu) return;
  const bounds = (event.currentTarget as HTMLElement).getBoundingClientRect();
  const mouse = event.button === 2;
  if (selectedClipIds.value.has(clip.id)) selectedClip.value = clip.id;
  else selectClip(clip.id);
  contextSplit.value = { clipId: clip.id, position: mouse ? clip.start + (event.clientX - bounds.left) / zoom.value : playhead.value };
  await nextTick();
  if (disposed || locked.value || contextSplit.value?.clipId !== clip.id) return;
  if (!menu.matches(':popover-open')) menu.showPopover();
  const x = mouse ? event.clientX : bounds.left;
  const y = mouse ? event.clientY : bounds.bottom;
  menu.style.left = `${Math.max(0, Math.min(x, window.innerWidth - menu.offsetWidth))}px`;
  menu.style.top = `${Math.max(0, Math.min(y, window.innerHeight - menu.offsetHeight))}px`;
  (menu.querySelector<HTMLButtonElement>('button:not(:disabled)') ?? menu).focus({ preventScroll: true });
}
function splitFromMenu(): void {
  const target = contextSplit.value;
  if (target && canSplitFromMenu.value) split(target.position);
  clipMenu.value?.hidePopover();
}
function deleteFromMenu(): void {
  if (canDeleteFromMenu.value) deleteClip();
  clipMenu.value?.hidePopover();
}
async function mergeFromMenu(): Promise<void> {
  const selected = mergeSelection.value;
  const id = selectedClip.value;
  if (!canDeleteFromMenu.value || !selected) return;
  clipMenu.value?.hidePopover();
  cancelDrag();
  await action(async () => {
    const { clip, asset } = await mergeClips(selected.clips, id, assets, memoryBytes());
    if (disposed) return;
    checkpoint();
    if (asset) {
      assets.set(clip.assetId, asset.buffer);
      localAssets.set(clip.assetId, asset.bytes);
    }
    const mergedIds = new Set(selected.clips.map(item => item.id));
    selected.track.clips = selected.track.clips.flatMap(item => item.id === id ? [clip] : mergedIds.has(item.id) ? [] : [item]);
    selectClip(id);
  });
}
function split(position = playhead.value): void {
  const selected = selection.value;
  if (locked.value || !selected || !canSplit(selected.clip, position)) return;
  try { requireClipSpace(project.value); } catch (caught) { error.value = message(caught); return; }
  const pieces = splitClip(selected.clip, position, crypto.randomUUID());
  edit(() => { selected.track.clips = selected.track.clips.flatMap(clip => clip.id === selected.clip.id ? pieces : [clip]); });
}
function duplicate(): void {
  if (locked.value) return;
  const selected = selection.value; if (!selected) return;
  const start = nextClipPosition(selected.track.clips, selected.clip.start + selected.clip.duration, selected.clip.duration);
  try { requireClipSpace(project.value); if (start + selected.clip.duration > MAX_SECONDS) throw new Error('The duplicate would exceed the 20-minute timeline.'); } catch (caught) { error.value = message(caught); return; }
  edit(() => { const clip = { ...selected.clip, id: crypto.randomUUID(), start }; selected.track.clips.push(clip); selectClip(clip.id); });
}
function openClipEditor(clip: Clip): void { selectClip(clip.id); if (!locked.value) clipDialog.value?.showModal(); }
function clipKeys(event: KeyboardEvent): void {
  const target = event.target as HTMLElement | null;
  if (event.defaultPrevented || locked.value || clipMenu.value?.matches(':popover-open') || clipDialog.value?.open || legacyDialog.value?.open || projectChangeDialog.value?.open || exitDialog.value?.open || fileMenu.value?.matches(':popover-open') || metronomeDialog.value?.open || inputDialog.value?.open || outputDialog.value?.open || eqDialog.value?.open || trackToRemove.value || removeTrackDialog.value?.open) return;
  // Body receives keys after clicking non-focusable timeline areas. Other shell controls keep their own keys.
  if (target && studioElement.value && !studioElement.value.contains(target) && target.tagName !== 'BODY' && target.tagName !== 'HTML') return;
  if ((event.ctrlKey || event.metaKey) && !event.altKey) {
    const key = event.key.toLowerCase();
    if (key === 'o' || key === 'n' || key === 's' || (key === 'e' && event.shiftKey)) {
      event.preventDefault();
      if (event.repeat) return;
      if (target instanceof HTMLInputElement) target.blur();
      if (key === 'o') void requestProjectChange({ kind: 'open' });
      else if (key === 'n') void requestProjectChange({ kind: 'new' });
      else if (key === 's') void save(event.shiftKey);
      else if (duration.value) void exportMix();
      return;
    }
  }
  if (target?.isContentEditable || target?.closest?.('dialog[open], [role="dialog"], [aria-modal="true"], textarea, input:not([type="range"]):not([type="checkbox"]):not([type="radio"]):not([type="button"]):not([type="submit"]):not([type="reset"])')) return;
  const focusedClipId = target?.closest<HTMLElement>('.clip')?.dataset.clipId;
  const editsFocusedClip = ['ArrowLeft', 'ArrowRight', 'Delete', 'Backspace'].includes(event.key) ||
    ((event.ctrlKey || event.metaKey) && ['c', 'x', 'v'].includes(event.key.toLowerCase()));
  if (focusedClipId && editsFocusedClip && focusedClipId !== selectedClip.value) selectClip(focusedClipId);
  if ((event.ctrlKey || event.metaKey) && (event.key.toLowerCase() === 'z' || event.key.toLowerCase() === 'y')) {
    history(event.key.toLowerCase() === 'y' || event.shiftKey); event.preventDefault();
  } else if ((event.ctrlKey || event.metaKey) && ['c', 'x'].includes(event.key.toLowerCase()) && selection.value) {
    copiedClip = { clip: { ...selection.value.clip }, trackId: selection.value.track.id };
    if (event.key.toLowerCase() === 'x') { cancelDrag(); deleteClip(); }
    event.preventDefault();
  } else if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'v' && copiedClip) {
    const selected = selection.value;
    const track = selected?.track ?? project.value.tracks.find(item => item.id === armedTrack.value) ?? project.value.tracks.find(item => item.id === copiedClip?.trackId);
    if (!track || !assets.has(copiedClip.clip.assetId)) return;
    try { requireClipSpace(project.value); } catch (caught) { error.value = message(caught); return; }
    // Append precisely to the selection, even for an off-grid performance.
    // With no selection, use the playhead/grid and skip occupied intervals.
    const requested = selected ? selected.clip.start + selected.clip.duration : snapUiPosition(playhead.value, event.altKey);
    const start = nextClipPosition(track.clips, requested, copiedClip.clip.duration);
    if (start + copiedClip.clip.duration > MAX_SECONDS) { error.value = 'The pasted clip would exceed the 20-minute timeline.'; event.preventDefault(); return; }
    const clip = { ...copiedClip.clip, id: crypto.randomUUID(), start };
    cancelDrag();
    edit(() => { track.clips.push(clip); selectClip(clip.id); playhead.value = clip.start + clip.duration; });
    event.preventDefault();
  } else if (!event.ctrlKey && !event.metaKey && !event.altKey && selection.value &&
      (event.key === 'ArrowLeft' || event.key === 'ArrowRight') &&
      (target === document.body || target === document.documentElement || target === arrangementElement.value || target?.matches('.clip'))) {
    const direction = event.key === 'ArrowLeft' ? -1 : 1;
    nudgeClip(direction * (event.shiftKey ? 10 : 1));
    event.preventDefault();
  } else if ((event.key === 'Delete' || event.key === 'Backspace') && selection.value) { deleteClip(); event.preventDefault(); }
}
function deleteClip(): void { const selected = selection.value; if (selected) edit(() => { selected.track.clips = selected.track.clips.filter(clip => clip.id !== selected.clip.id); reconcileSelection(); clipDialog.value?.close(); }); }
let drag: { clip: Clip; original: Clip; x: number; zoom: number; pointerId: number; target: HTMLElement; mode: 'move' | 'left' | 'right'; snapStep: number; snap: boolean; changed: boolean } | null = null;
function startDrag(event: PointerEvent, clip: Clip, mode: 'move' | 'left' | 'right' = 'move'): void {
  if (event.button !== 0 || timelinePan) return;
  if (additiveClipSelection(event)) {
    event.preventDefault();
    return;
  }
  selectClip(clip.id);
  if (locked.value || drag) return;
  if (mode !== 'move' && !assets.has(clip.assetId)) return;
  drag = { clip, original: { ...clip }, x: event.clientX, zoom: zoom.value, pointerId: event.pointerId, target: event.currentTarget as HTMLElement, mode, snapStep: snapSeconds.value, snap: snapEnabled.value, changed: false };
  drag.target.setPointerCapture(event.pointerId); drag.target.focus?.({ preventScroll: true }); event.preventDefault();
}
function moveDrag(event: PointerEvent): void {
  if (!drag || locked.value || event.pointerId !== drag.pointerId) return;
  if (!drag.changed && Math.abs(event.clientX - drag.x) < 3) return;
  const delta = (event.clientX - drag.x) / drag.zoom;
  const originalEdge = drag.mode === 'right' ? drag.original.start + drag.original.duration : drag.original.start;
  const proposed = originalEdge + delta;
  const position = drag.snap && !event.altKey ? snapPosition(proposed, drag.snapStep) : Math.max(0, proposed);
  const next = drag.mode === 'move'
    ? { ...drag.original, start: Math.min(MAX_SECONDS - drag.original.duration, position) }
    : trimClip(drag.original, drag.mode, position - originalEdge, assets.get(drag.clip.assetId)?.duration ?? 0, MAX_SECONDS);
  if (next.start === drag.clip.start && next.offset === drag.clip.offset && next.duration === drag.clip.duration) return;
  if (!drag.changed) { checkpoint(); drag.changed = true; }
  Object.assign(drag.clip, next);
}
function cancelDrag(): void {
  const active = drag; drag = null;
  if (active?.target.hasPointerCapture?.(active.pointerId)) active.target.releasePointerCapture(active.pointerId);
}
function endDrag(event: PointerEvent): void { if (drag?.pointerId === event.pointerId) drag = null; }
function trimKey(event: KeyboardEvent, clip: Clip, edge: 'left' | 'right'): void {
  if (locked.value || !['ArrowLeft', 'ArrowRight'].includes(event.key)) return;
  event.preventDefault(); event.stopPropagation();
  if (drag) return;
  const direction = event.key === 'ArrowLeft' ? -1 : 1;
  const position = edge === 'left' ? clip.start : clip.start + clip.duration;
  const delta = snapEnabled.value && !event.altKey
    ? adjacentGridPosition(position, snapSeconds.value, direction) - position
    : direction * (event.shiftKey ? 1 : 0.1);
  const next = trimClip(clip, edge, delta, assets.get(clip.assetId)?.duration ?? 0, MAX_SECONDS);
  if (next.start !== clip.start || next.offset !== clip.offset || next.duration !== clip.duration) edit(() => { Object.assign(clip, next); });
}
function nudgeClip(milliseconds: number): void {
  const clip = selection.value?.clip;
  if (locked.value || drag || !clip) return;
  const start = Math.max(0, Math.min(MAX_SECONDS - clip.duration, clip.start + milliseconds / 1000));
  if (start !== clip.start) edit(() => { clip.start = start; });
}
async function exportMix(): Promise<void> {
  await action(async () => {
    const buffer = await engine.export(project.value, assets);
    const blob = new Blob([encodeWav(buffer)], { type: 'audio/wav' });
    const url = URL.createObjectURL(blob);
    const anchor = document.createElement('a'); anchor.href = url; anchor.download = `${projectName.value.replace(/[^\p{L}\p{N} _-]/gu, '_')}.wav`; anchor.click(); window.setTimeout(() => URL.revokeObjectURL(url), 1000);
    status.value = 'WAV ready to save';
  });
}
const exitDialog = ref<HTMLDialogElement | null>(null);
function askToSaveOnExit(): Promise<string> {
  const dialog = exitDialog.value;
  if (!dialog) return Promise.resolve('cancel');
  return new Promise(resolve => {
    dialog.returnValue = 'cancel';
    dialog.showModal();
    dialog.addEventListener('close', () => resolve(dialog.returnValue), { once: true });
  });
}
const persistOnHide = (): void => { void autosave(); };
const removeCloseHandler = window.atomicStudio.onCloseRequest(async () => {
  if (busy.value || recording.value) { error.value = 'Stop recording and wait for the current operation before closing.'; return false; }
  // Commit any pending change in a focused field before checking whether the project is dirty.
  if (document.activeElement instanceof HTMLInputElement) document.activeElement.blur();
  await Promise.all(inputGainWrites.values());
  if (dirty.value) {
    const choice = await askToSaveOnExit();
    if (choice === 'save') {
      let saved = false;
      await action(async () => { saved = await persistProject(); });
      return saved;
    }
    if (choice !== 'discard') return false;
    await action(async () => {
      discardingDraft = true;
      window.clearTimeout(autosaveTimer);
      try {
        await draftQueue;
        await deleteDraft();
      } catch (caught) {
        discardingDraft = false;
        throw new Error(`Could not discard changes: ${message(caught)}`);
      }
    });
    return discardingDraft;
  }

  busy.value = true;
  try {
    window.clearTimeout(autosaveTimer);
    await autosave();
    return !draftError.value;
  } finally { busy.value = false; }
});
onMounted(async () => {
  if (window.ResizeObserver && arrangementElement.value) {
    arrangementObserver = new window.ResizeObserver(entries => { viewportWidth.value = entries[0]?.contentRect.width ?? 0; });
    arrangementObserver.observe(arrangementElement.value);
    viewportWidth.value = arrangementElement.value.clientWidth;
  }
  engine.onMeter = peak => { inputPeak.value = peak; };
  engine.onMonitorEnded = reason => { stopLiveOutput(); error.value = reason; };
  engine.onLatency = value => { latency.value = value; };
  engine.onMixMeter = value => { mixMeter.value = value; };
  engine.onCaptureEnd = () => { if (recording.value) void stop(); };
  window.addEventListener('pagehide', persistOnHide);
  window.addEventListener('keydown', clipKeys);
  navigator.mediaDevices?.addEventListener?.('devicechange', devicesChanged);
  devicesChanged();
  timer = window.setInterval(() => {
    countIn.value = engine.countInRemaining();
    if (!playing.value) return; playhead.value = engine.currentPosition();
    if (!recording.value && !loop.value && playhead.value >= duration.value + 2) { engine.stopPlayback(); playing.value = false; playhead.value = 0; }
  }, 50);
  try {
    const draft = await readDraft();
    if (draft) {
      const restored = draft.fileId ? await window.atomicStudio.restoreProjectFile(draft.fileId).catch(() => null) : null;
      const cached = new Map(draft.assets);
      await hydrate(draft.project, id => cached.has(id) ? Promise.resolve(cached.get(id)!) : restored ? readProjectAudio(restored, id) : readAsset(id));
      assetScope = draft.assetScope ?? assetScope;
      if (draft.fileId && !restored) status.value = 'Choose a file location the next time you save.';
      projectFile.value = restored;
      dirty.value = draft.dirty;
    }
    draftReady = true;
  } catch (caught) { error.value = message(caught); } finally { busy.value = false; }
});
onBeforeUnmount(() => { stopTimelinePan(); removeCloseHandler(); arrangementObserver?.disconnect(); disposed = true; window.clearInterval(timer); window.clearTimeout(nativePollTimer); window.clearTimeout(autosaveTimer); window.removeEventListener('pagehide', persistOnHide); window.removeEventListener('keydown', clipKeys); navigator.mediaDevices?.removeEventListener?.('devicechange', devicesChanged); void autosave(); void engine.dispose(); });
</script>

<template>
  <main ref="studioElement"
        class="atomic-studio"
        :style="{ '--track-header-width': `${trackHeaderWidth}px` }"
  >
    <div class="studio-controls"
         role="region"
         aria-label="Studio controls"
         tabindex="0"
    >
      <div v-if="error || draftError"
           class="error"
           role="alert"
      >
        {{ error }} {{ draftError }}
      </div>

      <div class="workspace-header">
        <div class="studio-toolbar">
          <div class="file-buttons" role="group" aria-label="Project files" @contextmenu.prevent="showFileMenu" @keydown.shift.f10.prevent="showFileMenu">
            <button type="button" class="btn icon-button" aria-label="Open project" title="Open project (Ctrl+O)"
                    :disabled="locked" @click="requestProjectChange({ kind: 'open' })">
              <span class="material-symbols-outlined" aria-hidden="true">folder_open</span>
            </button>
            <button type="button" class="btn icon-button save-project" :class="{ unsaved: dirty }" aria-label="Save project"
                    :title="dirty ? 'Save project — unsaved changes (Ctrl+S)' : 'Save project (Ctrl+S)'"
                    :disabled="locked || !draftReady" @click="save()">
              <span class="material-symbols-outlined" aria-hidden="true">save</span>
            </button>
          </div>
          <div class="playback-controls">
            <div class="transport-buttons"
                 role="group"
                 aria-label="Transport and editing controls"
            >
              <button aria-label="Play"
                      title="Play"
                      class="btn icon-button"
                      :disabled="locked || !duration"
                      @click="play"
              >
                <span class="material-symbols-outlined"
                      aria-hidden="true"
                >play_arrow</span>
              </button>
              <button aria-label="Record"
                      title="Record"
                      class="btn record icon-button"
                      :disabled="locked || (captureMode === 'pipewire' ? !nativeRoutes.length : !armedTrack)"
                      @click="record"
              >
                <span class="material-symbols-outlined"
                      aria-hidden="true"
                >fiber_manual_record</span>
              </button>
              <button aria-label="Stop"
                      title="Stop"
                      class="btn icon-button"
                      :disabled="busy || (!playing && !recording && !hearingClick)"
                      @click="stop"
              >
                <span class="material-symbols-outlined"
                      aria-hidden="true"
                >stop</span>
              </button>
              <button class="btn icon-button"
                      aria-label="Hear live output"
                      :class="{ active: hearingInput }"
                      :aria-pressed="hearingInput"
                      :disabled="!hearingInput && (busy || inputMixerLoading)"
                      title="Hear the selected recording input through Playback output. Use headphones to avoid feedback."
                      @click="toggleLiveOutput"
              >
                <span class="material-symbols-outlined" aria-hidden="true">headphones</span>
              </button>
              <button aria-label="Return to start"
                      title="Return to start"
                      class="btn icon-button"
                      :disabled="locked"
                      @click="playhead = 0"
              >
                <span class="material-symbols-outlined"
                      aria-hidden="true"
                >skip_previous</span>
              </button>
              <button aria-label="Undo"
                      class="btn icon-button"
                      :disabled="locked || !undoStack.length"
                      title="Undo (Ctrl+Z)"
                      aria-keyshortcuts="Control+Z Meta+Z"
                      @click="history(false)"
              >
                <span class="material-symbols-outlined"
                      aria-hidden="true"
                >undo</span>
              </button>
              <button aria-label="Redo"
                      class="btn icon-button"
                      :disabled="locked || !redoStack.length"
                      title="Redo (Ctrl+Shift+Z or Ctrl+Y)"
                      aria-keyshortcuts="Control+Shift+Z Meta+Shift+Z Control+Y"
                      @click="history(true)"
              >
                <span class="material-symbols-outlined"
                      aria-hidden="true"
                >redo</span>
              </button>
              <button class="btn icon-button"
                      :class="{ active: loop }"
                      :aria-pressed="loop"
                      :disabled="locked"
                      aria-label="Loop playback"
                      title="Loop playback"
                      @click="loop = !loop"
              >
                <span class="material-symbols-outlined"
                      aria-hidden="true"
                >repeat</span>
              </button>
              <button aria-label="Master EQ"
                      title="Master EQ"
                      class="btn icon-button"
                      :disabled="busy || recording"
                      @click="showEq('master')"
              >
                <span class="material-symbols-outlined"
                      aria-hidden="true"
                >equalizer</span>
              </button>
            </div>
            <div class="tempo-controls"
                 role="group"
                 aria-label="Tempo and metronome"
            >
              <label class="joined-field"><span class="field-label">BPM</span><input type="number"
                                                                                     min="30"
                                                                                     max="240"
                                                                                     step="1"
                                                                                     aria-label="Tempo (BPM)"
                                                                                     :value="metronome.bpm"
                                                                                     :disabled="busy || recording"
                                                                                     @change="changeMetronome('bpm', metronomeValue($event))"
              /></label>
              <label class="joined-field"><span class="field-label">Beats/bar</span><select class="beats-select"
                                                                                            :value="metronome.beatsPerBar"
                                                                                            aria-label="Beats per bar"
                                                                                            :disabled="busy || recording"
                                                                                            @change="changeMetronome('beatsPerBar', metronomeValue($event))"
              ><option v-for="beats in 12"
                       :key="beats"
                       :value="beats"
              >{{ beats }}</option></select></label>
              <div class="metronome-split">
                <button class="btn icon-button"
                        :class="{ active: metronome.enabled }"
                        :aria-pressed="metronome.enabled"
                        :disabled="busy || recording"
                        aria-label="Metronome click"
                        title="Metronome click"
                        @click="changeMetronome('enabled', !metronome.enabled)"
                >
                  <span class="material-symbols-outlined"
                        aria-hidden="true"
                  >timer</span>
                </button>
                <button class="btn icon-button metronome-preview"
                        :class="{ active: hearingClick }"
                        :aria-pressed="hearingClick"
                        :disabled="busy || recording || playing"
                        aria-label="Listen to metronome"
                        :title="hearingClick ? 'Stop metronome preview' : 'Listen to metronome without playing or recording'"
                        @click="toggleClickPreview"
                >
                  <span class="material-symbols-outlined"
                        aria-hidden="true"
                  >volume_up</span>
                </button>
                <button class="btn icon-button metronome-options"
                        :disabled="busy || recording"
                        aria-label="Metronome options"
                        title="Metronome options (volume, count-in)"
                        aria-haspopup="dialog"
                        @click="showMetronome"
                >
                  <span class="material-symbols-outlined"
                        aria-hidden="true"
                  >expand_more</span>
                </button>
              </div>
            </div>
            <output class="clock"
                    aria-label="Playhead time"
            >{{ time(playhead) }}</output>
            <output v-if="countIn > 0"
                    class="count-in"
                    aria-live="polite"
                    aria-label="Count-in beats remaining"
            >{{ countIn }}</output>
          </div>
          <div class="workspace-toolbar">
            <div class="track-actions">
              <button class="btn icon-button"
                      :disabled="locked || project.tracks.length >= 64"
                      aria-label="Add track"
                      title="Add track"
                      @click="addTrack"
              >
                <span class="material-symbols-outlined"
                      aria-hidden="true"
                >add</span>
              </button>
              <button class="btn icon-button"
                      :disabled="locked || project.tracks.length >= 64"
                      aria-label="Import audio"
                      title="Import audio"
                      @click="importElement?.click()"
              >
                <span class="material-symbols-outlined"
                      aria-hidden="true"
                >folder_open</span>
              </button>
              <input ref="importElement"
                     type="file"
                     hidden
                     accept="audio/*,.wav,.mp3,.flac,.ogg,.m4a"
                     :disabled="locked || project.tracks.length >= 64"
                     @change="importAudio"
              />
              <button class="btn icon-button"
                      :disabled="locked"
                      aria-label="Recording input"
                      title="Recording input"
                      aria-haspopup="dialog"
                      @click="showInputSettings"
              >
                <svg class="audio-jack-icon"
                     viewBox="0 0 24 24"
                     fill="none"
                     stroke="currentColor"
                     stroke-width="1.8"
                     stroke-linecap="round"
                     stroke-linejoin="round"
                     aria-hidden="true"
                     focusable="false"
                >
                  <path d="M10 10V3h4v7M10 6h4M8 10h8v6a2 2 0 0 1-2 2h-4a2 2 0 0 1-2-2zM12 18v1a2 2 0 0 0 2 2h3" />
                </svg>
              </button>
              <button class="btn icon-button"
                      :disabled="locked"
                      aria-label="Playback output"
                      title="Playback output"
                      aria-haspopup="dialog"
                      @click="showOutputSettings"
              >
                <span class="material-symbols-outlined" aria-hidden="true">volume_up</span>
              </button>
            </div>
            <label class="joined-field"><span class="field-label">Snap</span><select v-model="snapChoice"
                                                                                     class="snap-choice"
                                                                                     aria-label="Snap to grid"
                                                                                     :disabled="locked"
                                                                                     title="Snap to grid (hold Alt for free editing)"
            >
              <option value="none">No snap</option>
              <option value="auto">Auto ({{ grid.stepLabel }})</option>
              <option value="bar">Bar</option>
              <option value="beat">Beat</option>
              <option value="half">½ beat</option>
              <option value="quarter">¼ beat</option>
            </select></label>
          </div>
        </div>
        <p class="studio-status" role="status" v-show="status">{{ status }}</p>
        <div class="timeline-navigation">
          <div ref="timelineScrollbar"
               class="timeline-scrollbar"
               tabindex="0"
               role="region"
               aria-label="Scroll timeline horizontally"
               @scroll="syncTimelineScroll"
               @wheel="wheelZoom"
          >
            <div aria-hidden="true"
                 :style="{ width: `${timelineWidth}px`, height: '1px' }"
            />
          </div>
        </div>
        <div class="timeline-heading">
          <div class="track-heading">
            <span>Track / Mix</span>
            <button class="btn timeline-display"
                    :aria-pressed="timelineMode === 'bars'"
                    :disabled="locked"
                    aria-label="Bars and beats timeline"
                    :title="timelineMode === 'bars' ? 'Bars and beats — switch to seconds' : 'Seconds — switch to bars and beats'"
                    @click="timelineMode = timelineMode === 'bars' ? 'time' : 'bars'"
            >
              {{ timelineMode === 'bars' ? 'Bars' : 'Time' }}
            </button>
          </div>
          <div ref="rulerElement"
               class="timeline-ruler-scroll"
               @scroll="syncTimelineScroll"
               :class="{ 'is-panning': panningTimeline }"
               @pointerdown.capture="startTimelinePan"
               @lostpointercapture="endTimelinePan"
               @auxclick.middle.prevent
               @wheel="wheelZoom"
          >
            <div class="ruler-row">
              <div class="ruler"
                   :style="{ width: `${timelineWidth}px`, backgroundImage: gridBackground }"
                   @click="seek"
              >
                <span v-for="tick in grid.ticks"
                      :key="tick.seconds"
                      :class="{ 'bar-tick': tick.major }"
                      :style="{ left: `${tick.seconds * zoom}px` }"
                >{{ tick.label }}</span>
              </div>
            </div>
          </div>
        </div>
      </div>
    </div>
    <section class="workspace"
             aria-label="Arrangement"
             :style="{ '--track-header-width': `${trackHeaderWidth}px` }"
    >
      <div ref="arrangementElement"
           class="arrangement"
           tabindex="0"
           aria-label="Arrangement timeline"
           :style="{ '--track-header-width': `${trackHeaderWidth}px` }"
           @wheel="wheelZoom"
      >
        <div class="track-sidebar">
          <div v-for="(track, index) in project.tracks"
               :key="track.id"
               class="track-row"
               :class="{ 'is-armed': captureMode === 'pipewire' ? nativeRoutes.some(route => route.trackId === track.id) : armedTrack === track.id }"
               :style="{ height: trackHeight(track) }"
          >
            <div class="track-controls">
              <input :value="track.name"
                     :aria-label="`Track ${index + 1} name`"
                     maxlength="120"
                     :disabled="locked"
                     @change="edit(() => { track.name = ($event.target as HTMLInputElement).value; })"
              />
              <div class="track-buttons">
                <label v-if="captureMode === 'web'"
                       class="arm"
                       :class="{ armed: armedTrack === track.id }"
                ><input v-model="armedTrack"
                        type="radio"
                        :value="track.id"
                        :disabled="locked"
                /> Rec</label>
                <button class="btn"
                        :class="{ active: track.mute }"
                        aria-label="Mute track"
                        :aria-pressed="track.mute"
                        :disabled="busy || recording"
                        @click="checkpoint(); track.mute = !track.mute"
                >
                  M
                </button>
                <button class="btn"
                        :class="{ active: track.solo }"
                        aria-label="Solo track"
                        :aria-pressed="track.solo"
                        :disabled="busy || recording"
                        @click="checkpoint(); track.solo = !track.solo"
                >
                  S
                </button>
                <button class="btn"
                        :disabled="locked"
                        aria-label="Remove track"
                        aria-haspopup="dialog"
                        @click="removeTrack(track)"
                >
                  ×
                </button>
              </div>
              <div class="track-eq-meter">
                <button class="btn"
                        :disabled="busy || recording"
                        @click="showEq(track.id)"
                >
                  EQ
                </button><meter min="0"
                                max="1"
                                :value="mixMeter.tracks[track.id] ?? 0"
                                :aria-label="`${track.name} output level`"
                /><span v-if="(mixMeter.tracks[track.id] ?? 0) >= 0.99"
                        class="clipping"
                >Peak</span>
              </div>
              <label>Volume <input :value="track.volume"
                                   type="range"
                                   min="0"
                                   max="2"
                                   step="0.01"
                                   :disabled="busy || recording"
                                   @input="updateTrack(track, 'volume', $event)"
              /></label>
              <label>Pan <input :value="track.pan"
                                type="range"
                                min="-1"
                                max="1"
                                step="0.01"
                                :disabled="busy || recording"
                                @input="updateTrack(track, 'pan', $event)"
              /></label>
              <label>Reverb <input :value="track.reverb"
                                   type="range"
                                   min="0"
                                   max="1"
                                   step="0.01"
                                   :disabled="busy || recording"
                                   @input="updateTrack(track, 'reverb', $event)"
              /></label>
            </div>
          </div>
        </div>
        <div ref="timelineElement"
             class="timeline-scroll"
             @scroll="syncTimelineScroll"
             :class="{ 'is-panning': panningTimeline }"
             @pointerdown.capture="startTimelinePan"
             @lostpointercapture="endTimelinePan"
             @auxclick.middle.prevent
        >
          <div class="arrangement-inner"
               :style="{ width: `${timelineWidth}px` }"
          >
            <div v-for="track in project.tracks"
                 :key="track.id"
                 class="track-row"
                 :style="{ height: trackHeight(track) }"
            >
              <div class="track-lane"
                   @click.self="selectClip()"
                   :style="{ width: `${timelineWidth}px`, backgroundImage: gridBackground }"
              >
                <div v-for="clip in track.clips"
                     :key="clip.id"
                     class="clip"
                     :data-clip-id="clip.id"
                     :class="{ selected: selectedClipIds.has(clip.id) }"
                     :style="{ left: `${clip.start * zoom}px`, width: `${clip.duration * zoom}px`, ...clipInsets(track, clip) }"
                     role="group"
                     tabindex="0"
                     :aria-label="`${track.name} clip at ${time(clip.start)}${(trackLayouts.get(track.id)?.count ?? 1) > 1 ? ', separate clip lanes on track' : ''}${selectedClipIds.has(clip.id) ? ', selected' : ''}`"
                     aria-keyshortcuts="ArrowLeft ArrowRight Shift+ArrowLeft Shift+ArrowRight Space"
                     title="Drag to move. Shift-click or press Space to toggle selection. Hold Alt to bypass snap."
                     @focusin="!selectedClipIds.size && selectClip(clip.id)"
                     @keydown.space.self.prevent="!$event.repeat && toggleClip(clip.id)"
                     @keydown.enter.self.prevent="openClipEditor(clip)"
                     @dblclick="!additiveClipSelection($event) && openClipEditor(clip)"
                     @contextmenu.prevent="showClipMenu($event, clip)"
                     @pointerdown="startDrag($event, clip)"
                     @pointermove="moveDrag"
                     @pointerup="endDrag"
                     @pointercancel="endDrag"
                     @lostpointercapture="endDrag"
                     @click="clickClip($event, clip.id)"
                >
                  <button v-for="edge in (['left', 'right'] as const)"
                          :key="edge"
                          type="button"
                          class="trim-handle"
                          :class="`trim-${edge}`"
                          :disabled="locked || !assets.has(clip.assetId)"
                          :aria-label="edge === 'left' ? 'Trim clip start' : 'Trim clip end'"
                          :title="edge === 'left' ? 'Trim start' : 'Trim end'"
                          @pointerdown.stop="startDrag($event, clip, edge)"
                          @click.stop
                          @dblclick.stop
                          @keydown="trimKey($event, clip, edge)"
                  >
                    <span aria-hidden="true" />
                  </button>
                  <span class="clip-time">{{ positionLabel(clip.start) }} · {{ time(clip.duration) }}</span>
                  <div class="clip-actions"
                       @pointerdown.stop
                       @dblclick.stop
                  >
                    <button type="button"
                            :disabled="locked"
                            aria-label="Edit clip"
                            title="Edit clip"
                            @click.stop="openClipEditor(clip)"
                    >
                      <span class="material-symbols-outlined"
                            aria-hidden="true"
                      >edit</span>
                    </button>
                    <button type="button"
                            :disabled="locked"
                            aria-label="Delete clip"
                            title="Delete clip"
                            @click.stop="selectClip(clip.id); deleteClip()"
                    >
                      <span class="material-symbols-outlined"
                            aria-hidden="true"
                      >close</span>
                    </button>
                  </div>
                  <ClipWaveform :buffer="assets.get(clip.assetId)"
                                :offset="clip.offset"
                                :duration="clip.duration"
                                :width="clip.duration * zoom"
                                :start="clip.start * zoom"
                                :viewport-left="timelineScroll"
                                :viewport-right="timelineScroll + timelineViewportWidth"
                  />
                </div>
                <div class="playhead"
                     :style="{ left: `${playhead * zoom}px` }"
                />
              </div>
            </div>
          </div>
        </div>
        <div v-if="!project.tracks.length"
             class="studio-empty"
        >
          <span class="material-symbols-outlined"
                aria-hidden="true"
          >graphic_eq</span>
          <span>No tracks</span>
          <button class="btn btn-primary"
                  :disabled="locked"
                  @click="addTrack"
          >
            + Add track
          </button>
        </div>
      </div>
    </section>
    <dialog ref="exitDialog" class="project-dialog" aria-labelledby="exit-title" aria-describedby="exit-description">
      <div class="project-dialog-heading">
        <h2 id="exit-title">Save changes before exiting?</h2>
      </div>
      <p id="exit-description">Unsaved changes to “{{ projectName }}” will be lost if you discard them.</p>
      <form method="dialog" class="project-dialog-actions">
        <button class="btn" value="cancel" autofocus>Cancel</button>
        <button class="btn btn-danger" value="discard">Discard Changes</button>
        <button class="btn btn-primary" value="save">Save &amp; Exit</button>
      </form>
    </dialog>
    <div ref="fileMenu" class="clip-context-menu" popover role="group" aria-label="Project file actions" tabindex="-1">
      <button type="button" class="btn" @click="runFileAction(() => requestProjectChange({ kind: 'new' }))">New project <kbd>Ctrl+N</kbd></button>
      <button type="button" class="btn" :disabled="!draftReady" @click="runFileAction(() => save(true))">Save As… <kbd>Ctrl+Shift+S</kbd></button>
      <button type="button" class="btn" :disabled="!duration" @click="runFileAction(exportMix)">Export WAV… <kbd>Ctrl+Shift+E</kbd></button>
      <button type="button" class="btn" @click="runFileAction(showLegacyProjects)">Open from old library…</button>
    </div>
    <div ref="clipMenu" class="clip-context-menu" popover tabindex="-1">
      <button type="button" class="btn" :disabled="!canSplitFromMenu" @click="splitFromMenu">Split track</button>
      <button type="button"
              class="btn"
              :disabled="!canDeleteFromMenu || !mergeSelection"
              :title="selectedClipIds.size < 2 ? 'Select at least two clips' : !mergeSelection ? 'Select clips on the same track' : undefined"
              @click="mergeFromMenu"
      >Merge selected clips</button>
      <button type="button" class="btn btn-danger" :disabled="!canDeleteFromMenu" @click="deleteFromMenu">Delete clip</button>
    </div>
    <dialog ref="metronomeDialog"
            class="project-dialog metronome-dialog"
            aria-labelledby="metronome-title"
    >
      <div class="project-dialog-heading">
        <h2 id="metronome-title">Metronome options</h2><button class="btn"
                                                               aria-label="Close metronome options"
                                                               @click="metronomeDialog?.close()"
        >
          <span class="material-symbols-outlined"
                aria-hidden="true"
          >close</span>
        </button>
      </div>
      <p v-if="error"
         class="error"
         role="alert"
      >
        {{ error }}
      </p>
      <div class="metronome-controls">
        <label class="metronome-row">Count-in <select :value="metronome.countInBars ?? 0"
                                                      :disabled="busy || recording"
                                                      @change="changeMetronome('countInBars', metronomeValue($event))"
        ><option :value="0">Off</option><option :value="1">1 bar</option><option :value="2">2 bars</option></select></label>
        <label class="metronome-row">Volume<input type="range"
                                                  min="0"
                                                  max="1"
                                                  step="0.05"
                                                  :value="metronome.volume"
                                                  aria-label="Metronome volume"
                                                  :disabled="busy || recording"
                                                  @change="changeMetronome('volume', metronomeValue($event))"
        /></label>
      </div>
      <div class="project-dialog-actions">
        <button class="btn btn-primary"
                @click="metronomeDialog?.close()"
        >
          Done
        </button>
      </div>
    </dialog>
    <dialog ref="inputDialog"
            class="project-dialog input-dialog"
            aria-labelledby="input-title"
            @close="!hearingInput && stopMeter()"
    >
      <div class="project-dialog-heading">
        <h2 id="input-title">Recording input</h2>
        <button class="btn"
                aria-label="Close recording input"
                @click="inputDialog?.close()"
        >
          <span class="material-symbols-outlined"
                aria-hidden="true"
          >close</span>
        </button>
      </div>
      <p v-if="error"
         class="error"
         role="alert"
      >
        {{ error }}
      </p>
      <div class="input-controls capture-mode">
        <label>Recording mode
          <select v-model="captureMode" :disabled="locked" @change="changeCaptureMode">
            <option value="web">Single track with overdub</option>
            <option value="pipewire">PipeWire multitrack capture</option>
          </select>
        </label>
      </div>
      <div v-if="captureMode === 'pipewire'" class="input-controls">
        <p>Records the selected inputs together at 48 kHz. Backing playback is paused during capture.</p>
        <button class="btn" :disabled="locked" @click="action(refreshNativeSources)">Refresh PipeWire inputs</button>
        <label>PipeWire input
          <select v-model="nativeSourceName" :disabled="locked || !nativeSources.length">
            <option v-if="!nativeSources.length" value="">No PipeWire inputs found</option>
            <option v-for="source in nativeSources" :key="source.name" :value="source.name">{{ source.label }}</option>
          </select>
        </label>
      </div>
      <div v-else class="input-controls">
        <button class="btn"
                :disabled="locked"
                @click="action(refreshDevices)"
        >
          Test input
        </button>
        <label>Audio input<select v-model="deviceId"
                                  :disabled="locked"
                                  aria-label="Audio input"
        >
          <option value="">System default input</option><option v-for="device in devices"
                                                                :key="device.deviceId"
                                                                :value="device.deviceId"
          >
            {{ device.label || 'Audio input' }}
          </option>
        </select></label>
      </div>
      <div class="input-controls system-input-controls">
        <p v-if="inputMixerLoading && !inputMixer" role="status">Reading system inputs…</p>
        <p v-if="inputMixerError" class="error" role="alert">{{ inputMixerError }}</p>
        <template v-if="inputMixer">
          <label v-if="followsSystemInput">Desktop default device
            <select :value="inputMixer.defaultSource" :disabled="locked || inputMixerLoading"
                    @change="changeInputRoute(($event.target as HTMLSelectElement).value, null)">
              <option v-if="!mixerInput" :value="inputMixer.defaultSource">Select a system input</option>
              <option v-for="input in inputMixer.inputs" :key="input.name" :value="input.name">{{ input.label }}</option>
            </select>
          </label>
          <label v-else-if="captureMode === 'web' && (!matchedMixerInput || mixerBindings.has(deviceId))">System mixer device
            <select :value="mixerInput?.name ?? ''" :disabled="locked || inputMixerLoading" @change="chooseMixerInput">
              <option value="">Select the device for gain and port controls</option>
              <option v-for="input in inputMixer.inputs" :key="input.name" :value="input.name">
                {{ inputMixer.inputs.some(other => other.name !== input.name && other.label === input.label)
                  ? `${input.label} (${input.name})` : input.label }}
              </option>
            </select>
          </label>
          <label v-if="mixerInput?.ports.length">Input port
            <select :value="mixerInput.activePort ?? ''" :disabled="locked || inputMixerLoading"
                    @change="changeInputRoute(mixerInput.name, ($event.target as HTMLSelectElement).value)">
              <option v-if="!mixerInput.activePort" value="" disabled>Select an input port</option>
              <option v-for="port in mixerInput.ports" :key="port.name" :value="port.name">{{ port.label }}</option>
            </select>
          </label>
          <label v-if="inputGainPercent !== null">System capture gain
            <span class="capture-gain">
              <input type="range" min="0" max="100" step="1" :value="inputGainPercent"
                     :disabled="locked || inputMixerLoading" @input="changeInputGain" />
              <output>{{ inputGainPercent }}%</output>
            </span>
          </label>
          <p v-else-if="mixerInput">This source does not expose a system capture level.</p>
        </template>
        <label v-if="meterActive || (captureMode === 'pipewire' && hearingInput)">Input peak
          <span class="capture-gain">
            <meter min="0" max="1" :value="Math.min(inputPeak, 1)"></meter>
            <output>{{ inputPeak > 0 ? (20 * Math.log10(inputPeak)).toFixed(1) + ' dBFS' : 'Silent' }}</output>
          </span>
        </label>
      </div>
      <div v-if="captureMode === 'pipewire'" class="input-controls">
        <p v-if="!project.tracks.length">Add tracks to assign recording inputs.</p>
        <label v-for="(track, index) in project.tracks" :key="track.id">
          {{ track.name }}
          <select :aria-label="`PipeWire input for track ${index + 1}`"
                  :value="trackChannels[track.id] ?? -1" :disabled="locked || !nativeSource"
                  @change="trackChannels[track.id] = Number(($event.target as HTMLSelectElement).value)">
            <option :value="-1">Not armed</option>
            <option v-for="(channel, channelIndex) in nativeSource?.channels ?? []"
                    :key="channelIndex" :value="channelIndex"
                    :disabled="nativeRoutes.some(route => route.trackId !== track.id && route.channel === channelIndex)">
              Input {{ channelIndex + 1 }} ({{ channel }})
            </option>
          </select>
        </label>
        <div v-if="lastNativeTake" class="capture-summary">
          <strong>Last take</strong>
          <p>{{ lastNativeTake.frames.toLocaleString() }} frames per track at {{ lastNativeTake.sampleRate.toLocaleString() }} Hz</p>
          <p v-for="asset in lastNativeTake.assets" :key="asset.channel">
            Input {{ asset.channel + 1 }} peak · {{ peakLabel(asset.peak) }}
          </p>
        </div>
      </div>
      <div v-else class="input-controls">
        <label>Input channels<select v-model.number="inputChannel"
                                     :disabled="locked"
                                     aria-label="Input channels"
        >
          <option :value="0">Mono — input 1</option><option :value="1">Mono — input 2</option><option :value="-1">Stereo — inputs 1 + 2</option>
        </select></label>
        <div class="metronome-row">
          <span id="auto-timing-label">Automatic timing</span>
          <button class="btn"
                  :class="{ active: autoCompensation }"
                  :aria-pressed="autoCompensation"
                  aria-labelledby="auto-timing-label"
                  :disabled="locked"
                  @click="autoCompensation = !autoCompensation"
          >
            {{ autoCompensation ? 'Enabled' : 'Disabled' }}
          </button>
        </div>
        <div v-if="autoCompensation"
             class="metronome-row"
        >
          <span>Estimated correction</span>
          <output>{{ latency ? `${Math.round(latency.total * 1000)} ms${latency.input === null || latency.output === null ? ' (partial)' : ''}` : 'Unavailable' }}</output>
        </div>
        <label>{{ autoCompensation ? 'Fine adjustment (ms)' : 'Timing correction (ms)' }} <input v-model.number="compensation"
                                                                                                 type="number"
                                                                                                 min="-1000"
                                                                                                 max="1000"
                                                                                                 :disabled="locked"
                                                                                                 title="Positive values move new recordings earlier; negative values move them later."
        /></label>
      </div>
      <div class="project-dialog-actions">
        <button class="btn btn-primary"
                @click="inputDialog?.close()"
        >
          Done
        </button>
      </div>
    </dialog>
    <dialog ref="outputDialog" class="project-dialog input-dialog" aria-labelledby="output-title">
      <div class="project-dialog-heading">
        <h2 id="output-title">Playback output</h2>
        <button class="btn" aria-label="Close playback output" @click="outputDialog?.close()">
          <span class="material-symbols-outlined" aria-hidden="true">close</span>
        </button>
      </div>
      <p v-if="outputError" class="error" role="alert">{{ outputError }}</p>
      <div class="input-controls">
        <label>Output device
          <select :value="outputDeviceId" :disabled="locked || !routingSupported" @change="changePlaybackOutput">
            <option value="">System default</option>
            <option v-if="outputDeviceId && !outputDevices.some(device => device.deviceId === outputDeviceId)"
                    :value="outputDeviceId" disabled>Saved output unavailable</option>
            <option v-for="(device, index) in outputDevices" :key="device.deviceId" :value="device.deviceId">
              {{ device.label || `Output ${index + 1}` }}
            </option>
          </select>
        </label>
      </div>
      <div class="project-dialog-actions">
        <button class="btn" :disabled="locked" @click="testPlaybackOutput">Test output</button>
        <button class="btn btn-primary" @click="outputDialog?.close()">Done</button>
      </div>
    </dialog>
    <dialog ref="eqDialog"
            class="project-dialog eq-dialog"
            aria-labelledby="eq-title"
    >
      <div class="project-dialog-heading">
        <h2 id="eq-title">{{ eqTitle }}</h2><button class="btn"
                                                    aria-label="Close EQ"
                                                    @click="eqDialog?.close()"
        >
          <span class="material-symbols-outlined"
                aria-hidden="true"
          >close</span>
        </button>
      </div>
      <p v-if="error"
         class="error"
         role="alert"
      >
        {{ error }}
      </p>
      <div class="metronome-row">
        <span id="eq-enabled-label">EQ</span>
        <button class="btn"
                :class="{ active: eqSettings.enabled }"
                :aria-pressed="eqSettings.enabled"
                aria-labelledby="eq-enabled-label"
                :disabled="busy || recording"
                @click="changeEq('enabled', !eqSettings.enabled)"
        >
          {{ eqSettings.enabled ? 'Enabled' : 'Disabled' }}
        </button>
      </div>
      <div class="eq-faders">
        <div v-for="field in eqFields"
             :key="field.key"
             class="eq-field"
        >
          <label :for="`eq-${field.key}`">{{ field.label }}</label>
          <div class="eq-range">
            <input :id="`eq-${field.key}`"
                   type="range"
                   aria-orientation="vertical"
                   :min="field.min"
                   :max="field.max"
                   :step="field.step"
                   :value="(eqPreview[field.key] ?? eqSettings[field.key])"
                   :aria-valuetext="`${(eqPreview[field.key] ?? eqSettings[field.key])} ${field.unit}`"
                   :disabled="!eqSettings.enabled || busy || recording"
                   @input="eqPreview[field.key] = Number(($event.target as HTMLInputElement).value)"
                   @change="changeEq(field.key, Number(($event.target as HTMLInputElement).value))"
            />
            <div class="eq-range-labels"
                 aria-hidden="true"
            >
              <span>{{ field.max }}</span><span>{{ field.min }}</span>
            </div>
          </div>
          <output :for="`eq-${field.key}`">{{ (eqPreview[field.key] ?? eqSettings[field.key]) }} {{ field.unit }}</output>
        </div>
      </div>
      <div class="project-dialog-actions">
        <button class="btn btn-primary"
                @click="eqDialog?.close()"
        >
          Done
        </button>
      </div>
    </dialog>
    <dialog ref="legacyDialog" class="project-dialog" aria-labelledby="legacy-title" @cancel="busy && $event.preventDefault()">
      <div class="project-dialog-heading"><h2 id="legacy-title">Open from old library</h2></div>
      <p>Open an older project, then use Save to keep it as a project file. The library copy is not changed.</p>
      <p v-if="error" class="error" role="alert">{{ error }}</p>
      <select v-if="projects.length" v-model="projectToOpen" class="project-list" size="6" aria-label="Older projects"
              :disabled="busy" @dblclick="openLegacy" @keydown.enter.prevent="openLegacy">
        <option v-for="item in projects" :key="item.id" :value="item.id">{{ item.name }}</option>
      </select>
      <p v-else-if="!busy" class="projects-empty">No projects in the old library.</p>
      <div class="project-dialog-actions">
        <button class="btn" :disabled="busy" @click="legacyDialog?.close()">Cancel</button>
        <button class="btn btn-primary" :disabled="locked || !projectToOpen" @click="openLegacy">Open</button>
      </div>
    </dialog>
    <dialog ref="projectChangeDialog"
            class="project-dialog project-switch-dialog"
            aria-labelledby="project-switch-title"
            aria-describedby="project-switch-description"
            @cancel="busy && $event.preventDefault()"
    >
      <div class="project-dialog-heading">
        <h2 id="project-switch-title">
          {{ projectChange?.kind === 'new' ? 'Create a new project?' : 'Open another project?' }}
        </h2>
      </div>
      <p id="project-switch-description">
        <template v-if="!draftReady">Continuing replaces the local draft that ATOMIC Studio couldn’t recover.</template>
        <template v-else-if="dirty">Save your changes to “{{ projectName }}” before switching projects?</template>
        <template v-else>Your changes to “{{ projectName }}” are saved.</template>
      </p>
      <p v-if="error" class="error" role="alert">{{ error }}</p>
      <div class="project-dialog-actions">
        <button class="btn" :disabled="busy" autofocus @click="projectChangeDialog?.close()">Cancel</button>
        <button v-if="draftReady && dirty" class="btn btn-danger" :disabled="busy" @click="confirmProjectChange(false)">
          {{ projectChange?.kind === 'new' ? 'Create Without Saving' : 'Open Without Saving' }}
        </button>
        <button class="btn btn-primary" :disabled="busy" @click="confirmProjectChange(draftReady && dirty)">
          {{ projectChange?.kind === 'new' ? (draftReady && dirty ? 'Save & Create' : 'Create Project')
            : (draftReady && dirty ? 'Save & Open' : 'Open Project') }}
        </button>
      </div>
    </dialog>
    <dialog ref="clipDialog"
            class="project-dialog clip-editor"
            aria-labelledby="clip-editor-title"
    >
      <div class="project-dialog-heading">
        <h2 id="clip-editor-title">Edit clip<template v-if="selection"> — {{ selection.track.name }}</template></h2>
        <button class="btn"
                aria-label="Close clip editor"
                @click="clipDialog?.close()"
        >
          <span class="material-symbols-outlined"
                aria-hidden="true"
          >close</span>
        </button>
      </div>
      <p v-if="error"
         class="error"
         role="alert"
      >
        {{ error }}
      </p>
      <template v-if="selection">
        <div class="clip-editor-controls">
          <label>Position (s) <input :value="selection.clip.start"
                                     type="number"
                                     min="0"
                                     step="0.001"
                                     :disabled="locked"
                                     @change="changeClip('start', $event)"
          /></label>
          <label>Source trim (s) <input :value="selection.clip.offset"
                                        type="number"
                                        min="0"
                                        step="0.01"
                                        :disabled="locked"
                                        @change="changeClip('offset', $event)"
          /></label>
          <label>Length (s) <input :value="selection.clip.duration"
                                   type="number"
                                   min="0.01"
                                   step="0.01"
                                   :disabled="locked"
                                   @change="changeClip('duration', $event)"
          /></label>
        </div>
        <div class="clip-editor-actions">
          <button class="btn" :disabled="locked || selection.clip.start <= 0" @click="nudgeClip(-1)">
            Move 1 ms earlier
          </button>
          <button class="btn" :disabled="locked || selection.clip.start + selection.clip.duration >= MAX_SECONDS" @click="nudgeClip(1)">
            Move 1 ms later
          </button>
          <button class="btn"
                  :disabled="locked || playhead <= selection.clip.start || playhead >= selection.clip.start + selection.clip.duration"
                  @click="split()"
          >
            Split at cursor
          </button>
          <button class="btn"
                  :disabled="locked"
                  @click="duplicate"
          >
            Duplicate
          </button>
          <button class="btn btn-danger"
                  :disabled="locked"
                  @click="deleteClip"
          >
            Delete clip
          </button>
        </div>
      </template>
      <div class="project-dialog-actions">
        <button class="btn btn-primary"
                autofocus
                @click="clipDialog?.close()"
        >
          Done
        </button>
      </div>
    </dialog>
    <dialog ref="removeTrackDialog"
            class="project-dialog remove-track-dialog"
            aria-labelledby="remove-track-title"
            aria-describedby="remove-track-description"
            @close="trackToRemove = ''"
    >
      <div class="project-dialog-heading">
        <h2 id="remove-track-title">Remove track?</h2>
        <button class="btn"
                type="button"
                aria-label="Close remove track dialog"
                @click="removeTrackDialog?.close()"
        >
          <span class="material-symbols-outlined"
                aria-hidden="true"
          >close</span>
        </button>
      </div>
      <p id="remove-track-description"
         class="remove-track-description"
      >
        Remove <strong>{{ removalTarget?.name }}</strong> and its clips? You can undo this.
      </p>
      <div class="project-dialog-actions">
        <button class="btn"
                type="button"
                autofocus
                @click="removeTrackDialog?.close()"
        >
          Cancel
        </button>
        <button class="btn btn-danger"
                type="button"
                :disabled="locked || !removalTarget"
                @click="confirmRemoveTrack"
        >
          Remove track
        </button>
      </div>
    </dialog>
  </main>
</template>

<style scoped>
.atomic-studio {
  --studio-accent: #69d5c5;
  --studio-accent-soft: #69d5c51a;
  --studio-border: #ffffff12;
  --studio-panel: #222629;
  --studio-muted: #9ca6aa;
  min-width: 0; width: 100%; padding: 0;
  color: #e8edee;
  color-scheme: dark;
}
/* Carry the shell's top gutter with the dock so scrolling tracks cannot show above it.
   Negative margin preserves the toolbar's original position before scrolling. */
.studio-controls { position: sticky; top: calc(-1 * var(--page-padding, 16px)); z-index: 4; background: var(--bg); padding-top: var(--page-padding, 16px); margin-top: calc(-1 * var(--page-padding, 16px)); }
.studio-controls:focus-visible { outline: 2px solid var(--studio-accent); outline-offset: -2px; }
.atomic-studio .btn { display: inline-flex; justify-content: center; align-items: center; gap: 5px; min-height: 34px; padding: 7px 12px; border: 1px solid #ffffff1c; border-radius: 7px; background: #ffffff04; color: #dce3e5; font-size: 12px; line-height: 1.2; white-space: nowrap; }
.atomic-studio .btn:hover:not(:disabled) { background: #ffffff0c; border-color: #ffffff38; }
.atomic-studio .btn:disabled { opacity: .38; cursor: default; }
.atomic-studio .btn-primary { background: var(--studio-accent); border-color: var(--studio-accent); color: #102c28; font-weight: 700; }
.atomic-studio .btn-primary:hover:not(:disabled) { background: #8de4d7; border-color: #8de4d7; }
.atomic-studio .btn .material-symbols-outlined { font-size: 19px; }
.atomic-studio input:not([type=range]):not([type=checkbox]):not([type=radio]):not([type=file]), .atomic-studio select { min-height: 34px; padding: 7px 10px; border-radius: 7px; border: 1px solid #ffffff1c; color: #e1e8ea; background: #191d20; font-size: 12px; }
.atomic-studio input[type=number] { width: 90px; }
.atomic-studio input:focus-visible, .atomic-studio select:focus-visible, .atomic-studio button:focus-visible, .atomic-studio summary:focus-visible { outline: 2px solid var(--studio-accent); outline-offset: 3px; }
.atomic-studio input[type=checkbox], .atomic-studio input[type=radio] { accent-color: var(--studio-accent); }
.atomic-studio select option { color: #e1e8ea; background: #191d20; }
.studio-status { margin: 0; padding: 2px 12px 6px; color: var(--studio-muted); font-size: 11px; }
.file-buttons { display: flex; gap: 7px; padding-right: 12px; border-right: 1px solid var(--studio-border); }
.save-project { position: relative; }
.save-project.unsaved::after { content: ""; position: absolute; inset: 4px 4px auto auto; width: 5px; height: 5px; border-radius: 50%; background: var(--studio-accent); }
.clip-context-menu kbd { margin-left: auto; font: 10px var(--font-mono); color: var(--studio-muted); }
.studio-toolbar { display: flex; flex-wrap: wrap; align-items: center; gap: 12px; padding: 10px 12px; background: linear-gradient(120deg, #272e31, #222629); }
.system-input-controls { border-top: 1px solid var(--studio-border); padding-top: 14px; }
.capture-gain { display: grid; grid-template-columns: 1fr 7em; gap: 10px; align-items: center; }
.playback-controls, .transport-buttons { display: flex; flex-wrap: wrap; align-items: center; gap: 7px; }
.tempo-controls { display: flex; align-items: center; gap: 8px; margin: 0 4px; }
.joined-field { display: inline-flex; align-items: stretch; border: 1px solid #ffffff1c; border-radius: 7px; background: #ffffff04; }
.joined-field .field-label { display: inline-flex; align-items: center; padding: 0 9px; border-right: 1px solid #ffffff1c; font-size: 10px; letter-spacing: .13em; text-transform: uppercase; color: var(--studio-muted); white-space: nowrap; }
.joined-field:has(:disabled) { opacity: .38; }
/* Mirrors the base input :not() chain so the joined tempo fields can strip the form chrome. */
.atomic-studio .joined-field input[type=number]:not([type=range]):not([type=checkbox]):not([type=radio]):not([type=file]), .atomic-studio .joined-field select { height: 34px; padding: 6px 8px; border: 0; border-radius: 0; background: transparent; color: #dce3e5; letter-spacing: normal; text-transform: none; }
.atomic-studio .joined-field input[type=number] { width: 48px; text-align: center; font-variant-numeric: tabular-nums; appearance: textfield; -moz-appearance: textfield; }
.atomic-studio .joined-field input[type=number]::-webkit-inner-spin-button, .atomic-studio .joined-field input[type=number]::-webkit-outer-spin-button { appearance: none; margin: 0; }
.atomic-studio .joined-field select.beats-select { width: 60px; padding: 6px 24px 6px 8px; }
.metronome-split { display: inline-flex; }
.metronome-split .icon-button:first-child { border-top-right-radius: 0; border-bottom-right-radius: 0; }
.atomic-studio .metronome-split .metronome-preview { margin-left: -1px; border-radius: 0; }
.atomic-studio .metronome-split .metronome-options { width: 22px; padding: 4px 2px; margin-left: -1px; border-top-left-radius: 0; border-bottom-left-radius: 0; }
.metronome-split .metronome-options .material-symbols-outlined { font-size: 16px; }
.atomic-studio .icon-button { width: 36px; height: 36px; padding: 7px; flex-shrink: 0; }
.atomic-studio .btn.active { background: var(--studio-accent-soft); border-color: var(--studio-accent); color: var(--studio-accent); }
.atomic-studio .record { color: #f5a5a5; background: #ee777710; border-color: #ee777738; }
.record-dot { width: 8px; height: 8px; background: currentColor; border-radius: 50%; }
.clock { font-family: var(--font-mono); font-variant-numeric: tabular-nums; color: var(--studio-accent); font-size: 26px; letter-spacing: .025em; margin: 0 4px; min-width: 126px; padding: 6px 10px; border: 1px solid var(--studio-border); border-radius: 7px; background: #151a1c; box-shadow: inset 0 1px 3px #0005; text-align: center; }
.atomic-studio .joined-field select.snap-choice { width: auto; min-width: 155px; padding-right: 28px; }
.clipping { color: #ffadad; font-size: 11px; }
.atomic-studio input[type=range]:not([aria-orientation=vertical]) { appearance: none; height: 4px; background: #454f54; border-radius: 4px; cursor: pointer; accent-color: var(--studio-accent); }
.atomic-studio input[type=range]:not([aria-orientation=vertical])::-webkit-slider-thumb { appearance: none; width: 11px; height: 11px; border-radius: 50%; background: var(--studio-accent); }
.atomic-studio input[type=range]:not([aria-orientation=vertical])::-moz-range-thumb { width: 11px; height: 11px; border: 0; border-radius: 50%; background: var(--studio-accent); }
.atomic-studio .capture-gain input[type=range] {
  height: 24px;
  min-width: 0;
  margin: 0;
  background: linear-gradient(#454f54, #454f54) center / 100% 4px no-repeat;
}
.workspace { min-width: 0; background: var(--studio-panel); border: 1px solid var(--studio-border); border-top: 0; border-radius: 0 0 14px 14px; overflow: clip; }
.workspace-header { background: var(--studio-panel); border: 1px solid var(--studio-border); border-radius: 14px 14px 0 0; overflow: clip; }
.workspace-toolbar { display: flex; align-items: center; flex-wrap: wrap; gap: 12px; margin-left: auto; }
.track-actions { display: flex; gap: 7px; }
.audio-jack-icon { width: 19px; height: 19px; }
.input-controls { display: flex; flex-wrap: wrap; gap: 12px; align-items: center; margin-top: 14px; }
.input-controls label { display: flex; gap: 8px; align-items: center; font-size: 12px; color: var(--studio-muted); }
.arrangement { display: grid; grid-template-columns: var(--track-header-width, 260px) minmax(0, 1fr); min-height: 360px; background: #191e21; }
.track-sidebar { grid-column: 1; grid-row: 1; min-width: 0; background: #22292d; }
.timeline-scroll { grid-column: 2; grid-row: 1; min-width: 0; overflow-x: auto; scrollbar-width: none; }
.is-panning, .is-panning * { cursor: grabbing !important; }
.timeline-scroll::-webkit-scrollbar { display: none; }
.timeline-heading { display: grid; grid-template-columns: var(--track-header-width, 260px) minmax(0, 1fr); border-top: 1px solid var(--studio-border); background: #252c30; }
.timeline-ruler-scroll { min-width: 0; overflow: hidden; }
.timeline-navigation { display: grid; grid-template-columns: var(--track-header-width, 260px) minmax(0, 1fr); padding: 0; border-top: 1px solid #ffffff18; background: #22292d; }
.timeline-navigation::before { content: ''; grid-column: 1; grid-row: 1; border-right: 1px solid #ffffff18; }
.timeline-scrollbar { grid-column: 2; grid-row: 1; min-width: 0; height: 12px; overflow-x: auto; overflow-y: hidden; background: #191e21; scrollbar-width: thin; scrollbar-color: #617773 #191e21; }
.timeline-scrollbar:focus-visible { outline: 2px solid var(--studio-accent); outline-offset: -2px; }
.timeline-scrollbar::-webkit-scrollbar { height: 8px; }
.timeline-scrollbar::-webkit-scrollbar-track { background: #191e21; }
.timeline-scrollbar::-webkit-scrollbar-thumb { background: #617773; border: 2px solid #191e21; border-radius: 6px; }
.arrangement-inner { min-height: 360px; }
.ruler-row, .track-row { display: flex; }
.ruler span.bar-tick { color: #dbe7e5; font-weight: 600; }
.ruler-row { height: 40px; background: #252c30; }
.track-heading, .track-controls { width: var(--track-header-width, 260px); flex-shrink: 0; background: #22292d; padding: 8px 16px; border-right: 1px solid #ffffff18; }
.track-heading { height: 40px; background: #252c30; display: flex; align-items: center; justify-content: space-between; gap: 8px; font-size: 10px; text-transform: uppercase; letter-spacing: .1em; color: var(--studio-muted); }
.atomic-studio .timeline-display { min-height: 24px; padding: 3px 7px; font-size: 10px; letter-spacing: normal; }
.ruler { position: relative; height: 40px; flex-shrink: 0; cursor: crosshair; }
.ruler span { position: absolute; font-family: var(--font-mono); font-size: 10px; color: #a0b0b7; border-left: 1px solid #ffffff12; height: 100%; padding: 11px 8px; }
.track-row { border-top: 1px solid var(--studio-border); height: 158px; }
.track-row.is-armed .track-controls { box-shadow: inset 3px 0 var(--studio-accent); background: #26332f; }
.track-controls > input { width: 100%; min-height: 26px !important; padding: 4px 6px !important; border-color: transparent !important; background: transparent !important; font-weight: 600; }
.track-buttons { display: flex; align-items: center; gap: 6px; margin: 5px 0 9px; }
.atomic-studio .track-buttons .btn { padding: 3px 8px; min-height: 23px; font-size: 10px; }
.arm { display: inline-flex; gap: 4px; align-items: center; font-size: 10px; color: var(--studio-muted); margin-right: auto; }
.arm.armed { color: var(--studio-accent); }
.atomic-studio .active { color: var(--studio-accent); background: var(--studio-accent-soft); border-color: #69d5c54d; }
.track-controls > label { display: grid; grid-template-columns: 48px minmax(0, 1fr); align-items: center; font-size: 10px; color: var(--studio-muted); margin: 4px 0; }
.track-controls input[type=range] { width: 100%; min-width: 0; margin: 0; }
.track-lane { position: relative; flex-shrink: 0; }
.clip { box-sizing: border-box; position: absolute; top: 4px; bottom: 4px; display: flex; flex-direction: column; background: #24504a; box-shadow: inset 0 0 0 1px #4e9e91; container: clip / inline-size; border-radius: 6px; color: #b1f1e4; overflow: hidden; text-align: left; touch-action: none; cursor: grab; padding: 0; }
.clip.selected { box-shadow: inset 0 0 0 2px #91f0dd; }
.clip-time { display: block; flex-shrink: 0; white-space: nowrap; padding: 7px; font-size: 10px; font-family: var(--font-mono); background: #00000012; }
.playhead { position: absolute; inset-block: 0; width: 1px; background: var(--studio-accent); pointer-events: none; z-index: 2; }
.empty, .studio-empty { background: transparent; border: 0; border-radius: 0; margin: 0; padding: 80px 20px; text-align: center; font-size: 13px; color: var(--studio-muted); }
.studio-empty { grid-column: 1 / -1; grid-row: 1; align-self: end; z-index: 1; display: flex; flex-direction: column; align-items: center; gap: 16px; }
.studio-empty > .material-symbols-outlined { font-size: 36px; color: #526761; }
.project-dialog.clip-editor { width: min(460px, calc(100vw - 32px)); }
.clip-editor .project-dialog-heading h2 { flex: 1; min-width: 0; overflow-wrap: anywhere; }
.clip-editor .project-dialog-heading .btn { flex-shrink: 0; }
.clip-editor-controls { display: grid; gap: 16px; }
.clip-editor-controls label { display: grid; grid-template-columns: minmax(0, 1fr) 120px; align-items: center; gap: 12px; color: var(--studio-muted); font-size: 12px; }
.atomic-studio .clip-editor-controls input { width: 100%; min-width: 0; box-sizing: border-box; }
.clip-editor-actions { display: flex; flex-wrap: wrap; gap: 8px; margin-top: 20px; }
.atomic-studio .clip-editor-actions .btn-danger { color: #f5a5a5; border-color: #ee777738; }
.clip-context-menu {
  position: fixed;
  inset: auto;
  margin: 0;
  padding: 5px;
  min-inline-size: 176px;
  border: 1px solid #526761;
  border-radius: 12px;
  background: #202a26;
  box-shadow: 0 6px 18px #0005;
}
.clip-context-menu:popover-open { display: grid; gap: 2px; }
.atomic-studio .clip-context-menu .btn {
  justify-content: flex-start;
  border: 0;
  border-radius: 7px;
  background: transparent;
  text-align: left;
}
.atomic-studio .clip-context-menu .btn:hover:not(:disabled) { background: #ffffff12; }
.atomic-studio .clip-context-menu .btn:focus-visible {
  background: #91f0dd26;
  outline: 2px solid transparent;
  outline-offset: -2px;
}
.clip-actions { position: absolute; top: 3px; right: 3px; display: flex; gap: 2px; }
.clip-actions button { display: grid; place-items: center; width: 24px; height: 24px; border: 0; border-radius: 4px; color: #b1f1e4; background: #142d28; cursor: pointer; }
.clip-actions .material-symbols-outlined { font-size: 16px; }
.clip-actions button:disabled { opacity: .4; }
.clip-time { padding-right: 58px; overflow: hidden; text-overflow: ellipsis; }
@container clip (width < 104px) {
  .clip-actions { display: none; }
  .clip-time { padding-right: 7px; }
}
@container clip (width < 24px) {
  .trim-handle { display: none; }
  .clip-time { visibility: hidden; }
}
.clip:focus-visible { outline: 2px solid var(--studio-accent); outline-offset: 2px; }
@media (max-width: 700px) { .track-controls { padding: 10px 8px; } .track-buttons { gap: 3px; } .atomic-studio .track-buttons .btn { padding: 3px 6px; } .clock { margin: 0 6px; } .input-controls > select { width: 100%; } }
.metronome-controls { display: grid; gap: 16px; }
.metronome-row { display: grid; grid-template-columns: minmax(0, 1fr) 120px; align-items: center; gap: 12px; font-size: 12px; color: var(--studio-muted); }
.metronome-controls .metronome-row > input, .metronome-controls .metronome-row > select, .metronome-controls .metronome-row > button { width: 100%; min-width: 0; box-sizing: border-box; }
.trim-handle { position: absolute; top: 30px; bottom: 0; width: 10px; padding: 0; border: 0; background: transparent; cursor: ew-resize; touch-action: none; z-index: 2; display: grid; place-items: center; }
.trim-left { left: 0; }
.trim-right { right: 0; }
.trim-handle span { width: 3px; height: 24px; border-radius: 2px; background: #b1f1e466; }
.trim-handle:hover, .trim-handle:focus-visible { background: #b1f1e433; outline: none; }
.trim-handle:hover span, .trim-handle:focus-visible span { background: #b1f1e4; }
.trim-handle:disabled { opacity: .3; cursor: default; }
.project-dialog { width: min(520px, calc(100vw - 32px)); max-height: calc(100dvh - 32px); overflow: auto; margin: auto; padding: 20px; border: 1px solid var(--studio-border); border-radius: 12px; background: var(--studio-panel); color: #e8edee; }
.input-dialog .input-controls { display: grid; gap: 16px; }
.capture-mode { margin-bottom: 16px; }
.capture-summary p { margin-top: 4px; }
.input-dialog .input-controls label { display: grid; gap: 8px; color: var(--studio-muted); font-size: 12px; }
.input-dialog .input-controls select, .input-dialog .input-controls input { width: 100%; }
.remove-track-dialog .project-dialog-heading { padding-bottom: 18px; margin-bottom: 20px; border-bottom: 1px solid var(--studio-border); }
.remove-track-dialog .project-dialog-heading .btn { flex-shrink: 0; }
.remove-track-description { margin: 0; line-height: 1.6; overflow-wrap: anywhere; color: var(--studio-muted); }
.remove-track-description strong { color: #e8edee; }
.remove-track-dialog .project-dialog-actions { padding-top: 18px; margin-top: 24px; border-top: 1px solid var(--studio-border); }
.atomic-studio .remove-track-dialog .btn-danger { color: #f5a5a5; border-color: #ee777738; background: #ee777712; }
.project-switch-dialog h2, #project-switch-description { overflow-wrap: anywhere; }
.atomic-studio .project-switch-dialog .btn-danger { color: #f5a5a5; border-color: #ee777738; background: #ee777712; }
.project-dialog::backdrop { background: #0009; }
.project-dialog-heading, .project-dialog-actions { display: flex; align-items: center; gap: 10px; }
.project-dialog-heading { justify-content: space-between; margin-bottom: 14px; }
.project-dialog-heading h2 { margin: 0; font-size: 18px; }
.atomic-studio .project-list { width: 100%; max-width: none; padding: 4px; background: #191e21; border: 1px solid var(--studio-border); }
.project-list option { padding: 10px 12px; border-radius: 4px; }
.project-list option:checked { background: #24504a; color: #b1f1e4; }
.project-dialog-actions { margin-top: 14px; flex-wrap: wrap; }
.project-dialog-actions .btn:last-child { margin-left: auto; }
.eq-dialog .project-dialog-heading, .metronome-dialog .project-dialog-heading, .clip-editor .project-dialog-heading { padding-bottom: 18px; margin-bottom: 20px; border-bottom: 1px solid var(--studio-border); }
.eq-dialog .project-dialog-actions, .metronome-dialog .project-dialog-actions, .clip-editor .project-dialog-actions { padding-top: 18px; margin-top: 24px; border-top: 1px solid var(--studio-border); }

.projects-empty { color: var(--studio-muted); font-size: 12px; }
.track-eq-meter { display: flex; align-items: center; gap: 8px; margin: 5px 0; }
.track-eq-meter meter { flex: 1; min-width: 0; }
.atomic-studio .track-eq-meter .btn { padding: 2px 8px; min-height: 24px; font-size: 10px; }
.eq-faders { display: grid; grid-template-columns: repeat(auto-fit, minmax(80px, 1fr)); gap: 12px; margin-top: 24px; }
.eq-field { display: flex; flex-direction: column; align-items: center; gap: 12px; min-width: 0; font-size: 12px; }
.eq-field > label { min-height: 32px; display: grid; place-items: center; text-align: center; }
.eq-range { display: flex; gap: 6px; justify-content: center; }
.eq-field input[type=range] { writing-mode: vertical-lr; direction: rtl; width: 28px; height: 160px; margin: 0; accent-color: var(--studio-accent); cursor: pointer; }
.eq-range-labels { display: flex; flex-direction: column; justify-content: space-between; color: var(--studio-muted); font-size: 10px; }
.eq-field output { color: var(--studio-accent); font-variant-numeric: tabular-nums; white-space: nowrap; }

.count-in { color: var(--studio-accent); font: 24px var(--font-mono); }
/* Short windows keep the dock reachable without covering the entire editing area.
   Hide its scrollbar so ruler and clip viewport widths continue to match. */
@media (max-height: 700px), (max-width: 700px) {
  .studio-controls { max-height: 50dvh; overflow-y: auto; scrollbar-width: none; }
  .studio-controls::-webkit-scrollbar { display: none; }
}
</style>
