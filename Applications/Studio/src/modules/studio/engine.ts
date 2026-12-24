import { streamMonitor, type CaptureSource } from './api';
import captureUrl from './capture-worklet.js?url&no-inline';
import { audible, defaultEq, projectDuration, type EqSettings, type Project, type Track, type MetronomeSettings } from './model';
interface EqNodes { input: BiquadFilterNode; low: BiquadFilterNode; mid: BiquadFilterNode; high: BiquadFilterNode }
interface StereoMeter { analysers: readonly [AnalyserNode, AnalyserNode] }
interface MixNodes { eq: EqNodes; volume: GainNode; wet: GainNode; pan: StereoPannerNode; meter?: StereoMeter }
export interface MixMeter { master: number; tracks: Record<string, number> }
interface CaptureMessage { type: 'chunk' | 'ended' | 'meter'; channels?: Float32Array[]; peak?: number; frame?: number }
// DynamicsCompressorNode has a specified 6 ms lookahead, independent of attack.
const MIX_DELAY = 0.006;
export interface RecordingLatency { input: number | null; output: number | null; processing: number; total: number }
function reportedLatency(value: unknown): number | null { return typeof value === 'number' && Number.isFinite(value) && value >= 0 && value <= 2 ? value : null; }
function recordingLatency(context: AudioContext, stream: MediaStream): RecordingLatency {
  // These are disjoint output stages. Do not add a getOutputTimestamp estimate as well.
  const settings: (MediaTrackSettings & { latency?: unknown }) | undefined = stream.getAudioTracks()[0]?.getSettings();
  const input = reportedLatency(settings?.latency);
  const base = reportedLatency(context.baseLatency); const device = reportedLatency(context.outputLatency);
  const output = base !== null && device !== null ? base + device : null;
  return { input, output, processing: MIX_DELAY, total: (input ?? 0) + (base ?? 0) + (device ?? 0) + MIX_DELAY };
}
export interface RecordedTake { buffer: AudioBuffer; position: number; offset: number }
const MAX_SECONDS = 600;
function impulse(context: BaseAudioContext): AudioBuffer {
  const buffer = context.createBuffer(2, Math.ceil(context.sampleRate * 1.8), context.sampleRate);
  let seed = 12345;
  for (let channel = 0; channel < 2; channel++) {
    const data = buffer.getChannelData(channel);
    for (let i = 0; i < data.length; i++) { seed = (seed * 1664525 + 1013904223) >>> 0; data[i] = (seed / 2147483648 - 1) * Math.pow(1 - i / data.length, 3); }
  }
  return buffer;
}
function applyEq(nodes: EqNodes, settings?: EqSettings): void {
  const eq = settings ?? defaultEq();
  const clamp = (value: number, minimum: number, maximum: number, fallback: number): number => Number.isFinite(value) ? Math.max(minimum, Math.min(maximum, value)) : fallback;
  const enabled = eq.enabled !== false;
  const highPass = clamp(eq.highPass, 20, 500, 20);
  // A zero-frequency highpass is neutral, preserving legacy mixes without phase shifts.
  nodes.input.type = 'highpass';
  nodes.input.frequency.value = enabled && highPass > 20 ? highPass : 0; nodes.input.Q.value = Math.SQRT1_2;
  nodes.low.gain.value = enabled ? clamp(eq.lowGain, -12, 12, 0) : 0;
  nodes.mid.gain.value = enabled ? clamp(eq.midGain, -12, 12, 0) : 0;
  nodes.mid.frequency.value = clamp(eq.midFrequency, 200, 8000, 1000);
  nodes.high.gain.value = enabled ? clamp(eq.highGain, -12, 12, 0) : 0;
}
function equaliser(context: BaseAudioContext, settings?: EqSettings): EqNodes {
  const input = context.createBiquadFilter(); const low = context.createBiquadFilter();
  const mid = context.createBiquadFilter(); const high = context.createBiquadFilter();
  low.type = 'lowshelf'; low.frequency.value = 200;
  mid.type = 'peaking'; mid.Q.value = 1;
  high.type = 'highshelf'; high.frequency.value = 6000;
  input.connect(low); low.connect(mid); mid.connect(high);
  const nodes = { input, low, mid, high }; applyEq(nodes, settings); return nodes;
}
function stereoMeter(context: BaseAudioContext, source: AudioNode, nodes: AudioNode[]): StereoMeter {
  const splitter = context.createChannelSplitter(2);
  const analysers: readonly [AnalyserNode, AnalyserNode] = [context.createAnalyser(), context.createAnalyser()];
  source.connect(splitter);
  analysers.forEach((analyser, channel) => { analyser.fftSize = 2048; splitter.connect(analyser, channel); });
  nodes.push(splitter, ...analysers);
  return { analysers };
}
function mixer(context: BaseAudioContext, project: Project, meters = false): { tracks: Map<string, MixNodes>; output: DynamicsCompressorNode; masterEq: EqNodes; meter?: StereoMeter; nodes: AudioNode[] } {
  const output = context.createDynamicsCompressor();
  output.threshold.value = -3; output.knee.value = 0; output.ratio.value = 20; output.attack.value = 0.003; output.release.value = 0.15;
  output.connect(context.destination);
  const masterEq = equaliser(context, project.masterEq); masterEq.high.connect(output);
  const nodes: AudioNode[] = [output, ...Object.values(masterEq)];
  const meter = meters ? stereoMeter(context, output, nodes) : undefined;
  const reverb = context.createConvolver(); reverb.buffer = impulse(context); reverb.connect(masterEq.input); nodes.push(reverb);
  const tracks = new Map<string, MixNodes>();
  for (const track of project.tracks) {
    const eq = equaliser(context, track.eq);
    const volume = context.createGain(); const pan = context.createStereoPanner(); const wet = context.createGain();
    eq.high.connect(volume); volume.connect(pan); pan.connect(masterEq.input); pan.connect(wet); wet.connect(reverb);
    const meter = meters ? stereoMeter(context, pan, nodes) : undefined;
    const mixNodes = { eq, volume, wet, pan, meter }; applyMix(mixNodes, track, project.tracks); tracks.set(track.id, mixNodes);
    nodes.push(...Object.values(eq), volume, pan, wet);
  }
  return { tracks, output, masterEq, meter, nodes };
}
function applyMix(nodes: MixNodes, track: Track, tracks: Track[]): void {
  applyEq(nodes.eq, track.eq);
  nodes.volume.gain.value = audible(track, tracks) ? track.volume : 0;
  nodes.pan.pan.value = track.pan; nodes.wet.gain.value = track.reverb;
}
function schedule(context: BaseAudioContext, project: Project, assets: Map<string, AudioBuffer>, tracks: Map<string, MixNodes>, position: number, when: number): AudioBufferSourceNode[] {
  for (const track of project.tracks) for (const clip of track.clips) if (!assets.has(clip.assetId)) throw new Error('A recording is missing. Reopen the saved project.');
  const sources: AudioBufferSourceNode[] = [];
  for (const track of project.tracks) for (const clip of track.clips) {
    const buffer = assets.get(clip.assetId);
    if (!buffer) throw new Error('A recording is missing. Reopen the saved project.');
    const skip = Math.max(0, position - clip.start);
    const duration = Math.min(clip.duration - skip, buffer.duration - clip.offset - skip);
    if (duration <= 0) continue;
    const source = context.createBufferSource(); source.buffer = buffer;
    source.connect(tracks.get(track.id)!.eq.input);
    // Tiny boundary fades suppress clicks; edits never alter source recordings.
    const fade = context.createGain(); source.disconnect(); source.connect(fade); fade.connect(tracks.get(track.id)!.eq.input);
    const start = when + Math.max(0, clip.start - position);
    const ramp = Math.min(0.005, duration / 2);
    fade.gain.setValueAtTime(0, start); fade.gain.linearRampToValueAtTime(1, start + ramp);
    fade.gain.setValueAtTime(1, start + duration - ramp); fade.gain.linearRampToValueAtTime(0, start + duration);
    source.start(start, clip.offset + skip, duration); source.onended = () => { source.disconnect(); fade.disconnect(); source.buffer = null; }; sources.push(source);
  }
  return sources;
}
type RoutedAudioContext = AudioContext & { setSinkId?: (deviceId: string) => Promise<void> };

export class AudioEngine {
  private context: RoutedAudioContext | null = null;
  private outputSetup: Promise<void> = Promise.resolve();
  onOutputUnavailable: () => void = () => {};

  constructor(private outputDevice = '') {}

  async setOutputDevice(deviceId: string): Promise<void> {
    await this.outputSetup;
    if (this.context?.setSinkId) await this.context.setSinkId(deviceId);
    else if (deviceId && this.context) throw new Error('Playback output selection is unavailable.');
    this.outputDevice = deviceId;
  }

  async testOutput(): Promise<void> {
    const context = await this.ready();
    const tone = context.createOscillator();
    const gain = context.createGain();
    const start = context.currentTime;
    tone.frequency.value = 440;
    gain.gain.setValueAtTime(0, start);
    gain.gain.linearRampToValueAtTime(0.08, start + 0.03);
    gain.gain.setValueAtTime(0.08, start + 0.27);
    gain.gain.linearRampToValueAtTime(0, start + 0.35);
    tone.connect(gain).connect(context.destination);
    return new Promise(resolve => {
      tone.onended = () => { tone.disconnect(); gain.disconnect(); resolve(); };
      tone.start(start);
      tone.stop(start + 0.35);
    });
  }
  private webMonitorEnabled = false;
  private webMonitor: { source: MediaStreamAudioSourceNode; gain: GainNode; splitter?: ChannelSplitterNode } | null = null;
  private nativeMonitor: AbortController | null = null;
  private nativeMonitorBuffers = new Set<AudioBufferSourceNode>();
  onMonitorEnded: (message: string) => void = () => {};

  enableWebMonitor(enabled: boolean): void {
    this.webMonitorEnabled = enabled;
    const gain = this.webMonitor?.gain.gain;
    if (gain && this.context) gain.setTargetAtTime(enabled ? 0.25 : 0, this.context.currentTime, 0.005);
  }

  private connectWebMonitor(source: MediaStreamAudioSourceNode, channel: number, context: AudioContext): void {
    const gain = context.createGain();
    gain.gain.value = this.webMonitorEnabled ? 0.25 : 0;
    gain.connect(context.destination);
    if (channel === -1) {
      source.connect(gain);
      this.webMonitor = { source, gain };
    } else {
      const splitter = context.createChannelSplitter(2);
      source.connect(splitter);
      splitter.connect(gain, channel);
      this.webMonitor = { source, gain, splitter };
    }
  }

  private releaseWebMonitor(source: MediaStreamAudioSourceNode | null): void {
    if (!this.webMonitor || this.webMonitor.source !== source) return;
    this.webMonitor.splitter?.disconnect();
    this.webMonitor.gain.disconnect();
    this.webMonitor = null;
  }

  stopNativeMonitor(): void {
    if (this.nativeMonitor) this.onMeter(0);
    this.nativeMonitor?.abort();
    this.nativeMonitor = null;
    for (const node of this.nativeMonitorBuffers) {
      node.onended = null;
      node.stop();
      node.disconnect();
    }
    this.nativeMonitorBuffers.clear();
  }

  async startNativeMonitor(source: CaptureSource, channels: number[]): Promise<void> {
    this.stopNativeMonitor();
    const controller = new AbortController();
    this.nativeMonitor = controller;
    try {
      const context = await this.ready();
      const stream = await streamMonitor(source.name, context.sampleRate, controller.signal);
      if (!controller.signal.aborted) void this.playNativeMonitor(context, stream, controller, source.channels.length, channels);
    } catch (error) {
      if (controller.signal.aborted) return;
      this.stopNativeMonitor();
      throw error;
    }
  }

  private async playNativeMonitor(context: AudioContext, stream: ReadableStream<Uint8Array>, controller: AbortController,
    inputChannels: number, channels: number[]): Promise<void> {
    const reader = stream.getReader();
    const stride = inputChannels * 2;
    const rate = context.sampleRate;
    const blockBytes = Math.round(rate * 0.02) * stride;
    const gain = context.createGain();
    gain.gain.value = 0.25;
    gain.connect(context.destination);
    let pending = new Uint8Array(0);
    let nextTime = 0;

    try {
      while (!controller.signal.aborted) {
        const { value, done } = await reader.read();
        if (controller.signal.aborted) return;
        if (done) throw new Error('Live output stopped because the PipeWire stream ended.');

        const bytes = new Uint8Array(pending.length + value.length);
        bytes.set(pending);
        bytes.set(value, pending.length);
        const complete = bytes.length - bytes.length % blockBytes;
        pending = bytes.slice(complete);
        if (complete === 0) continue;

        // Skip stale blocks after stalls so the monitor stays close to real time.
        const start = Math.max(0, complete - 3 * blockBytes);
        const now = context.currentTime;
        if (nextTime < now) nextTime = now + 0.04;
        const frames = (complete - start) / stride;
        if (nextTime + frames / rate > now + 0.15) continue;

        const data = new DataView(bytes.buffer);
        const audio = context.createBuffer(channels.length, frames, rate);
        let peak = 0;
        channels.forEach((channel, index) => {
          const samples = audio.getChannelData(index);
          for (let frame = 0; frame < frames; frame++) {
            samples[frame] = data.getInt16(start + frame * stride + channel * 2, true) / 32768;
            peak = Math.max(peak, Math.abs(samples[frame]));
          }
        });
        this.onMeter(peak);
        const node = context.createBufferSource();
        node.buffer = audio;
        node.connect(gain);
        this.nativeMonitorBuffers.add(node);
        node.onended = () => { node.disconnect(); this.nativeMonitorBuffers.delete(node); };
        node.start(nextTime);
        nextTime += audio.duration;
      }
    } catch (error) {
      if (this.nativeMonitor === controller) {
        this.stopNativeMonitor();
        this.onMonitorEnded(error instanceof Error ? error.message : String(error));
      }
    } finally {
      gain.disconnect();
      await reader.cancel().catch(() => {});
      reader.releaseLock();
    }
  }

  private previewStream: MediaStream | null = null;
  private previewInput: MediaStreamAudioSourceNode | null = null;
  private previewCapture: AudioWorkletNode | null = null;
  private previewVersion = 0;
  private disposed = false;
  private sources: AudioBufferSourceNode[] = [];
  private mix: ReturnType<typeof mixer> | null = null;
  private capture: AudioWorkletNode | null = null;
  private input: MediaStreamAudioSourceNode | null = null;
  private stream: MediaStream | null = null;
  private chunks: Float32Array[][] = [];
  private ended: (() => void) | null = null;
  private captureEnded: Promise<void> | null = null;
  private captureError: Error | null = null;
  private origin = 0;
  private firstFrame: number | null = null;
  private recordingFrameLimit = 0;
  private position = 0;
  private active = false;
  private metronomeTimer: number | null = null;
  private metronomePreview = false;
  private mixMeterTimer: number | null = null;
  private countInStart = 0;
  private countInBeats = 0;
  private countInPeriod = 0;
  private countInSettings: MetronomeSettings | null = null;
  private clicks = new Set<AudioBufferSourceNode>();
  private clickDelay: DelayNode | null = null;
  private automaticCorrection = 0;
  private playbackLoop = false;
  private playbackEnd = 0;
  private recordingPlayback = false;
  private loopTimer: number | null = null;
  private onInputEnded: (() => void) | null = null;
  onLatency: (latency: RecordingLatency) => void = () => {};
  onMeter: (peak: number) => void = () => {};
  onMixMeter: (meter: MixMeter) => void = () => {};
  onCaptureEnd: () => void = () => {};
  async ready(): Promise<AudioContext> {
    if (!this.context) {
      const context: RoutedAudioContext = new AudioContext({ latencyHint: 'interactive' });
      this.context = context;
      if (this.outputDevice) {
        this.outputSetup = (async () => {
          try {
            if (!context.setSinkId) throw new Error('Playback output selection is unavailable.');
            await context.setSinkId(this.outputDevice);
          } catch {
            this.outputDevice = '';
            this.onOutputUnavailable();
          }
        })();
      }
    }
    // Resume while the initiating gesture is still active.
    const context = this.context;
    await Promise.all([context.resume(), this.outputSetup]);
    return context;
  }
  stopInputMeter(): void {
    this.previewVersion++;
    if (this.previewCapture) { this.previewCapture.port.onmessage = null; this.previewCapture.onprocessorerror = null; this.previewCapture.port.postMessage('stop'); }
    this.releaseWebMonitor(this.previewInput);
    this.previewInput?.disconnect(); this.previewCapture?.disconnect();
    this.previewStream?.getTracks().forEach(track => track.stop());
    this.previewStream = null; this.previewInput = null; this.previewCapture = null;
    this.onMeter(0);
  }
  async startInputMeter(deviceId: string, channel: number): Promise<void> {
    this.stopInputMeter();
    if (this.disposed || this.capture) return;
    const version = this.previewVersion;
    let stream: MediaStream | null = null;
    let input: MediaStreamAudioSourceNode | null = null;
    let capture: AudioWorkletNode | null = null;
    try {
      const context = await this.ready();
      if (version !== this.previewVersion || this.disposed) return;
      stream = await navigator.mediaDevices.getUserMedia({ audio: { deviceId: deviceId ? { exact: deviceId } : undefined, channelCount: { ideal: 2 }, echoCancellation: false, noiseSuppression: false, autoGainControl: false }, video: false });
      if (version !== this.previewVersion || this.disposed) { stream.getTracks().forEach(track => track.stop()); return; }
      if (channel === 1 && stream.getAudioTracks()[0]?.getSettings().channelCount === 1) throw new Error('This browser input exposes only one channel. Select input 1.');
      this.previewStream = stream;
      this.onLatency(recordingLatency(context, stream));
      await context.audioWorklet.addModule(captureUrl);
      if (version !== this.previewVersion || this.disposed) { stream.getTracks().forEach(track => track.stop()); return; }
      capture = new AudioWorkletNode(context, 'atomic-audio-capture', { numberOfInputs: 1, numberOfOutputs: 1, outputChannelCount: [1], channelCount: 2, channelCountMode: 'explicit', processorOptions: { channel, meterOnly: true, startFrame: 0, maxFrames: Number.MAX_SAFE_INTEGER } });
      capture.port.onmessage = (event: MessageEvent<CaptureMessage>) => { if (event.data.type === 'meter') this.onMeter(event.data.peak ?? 0); };
      const previewEnded = () => {
        if (version !== this.previewVersion) return;
        this.stopInputMeter();
        if (this.webMonitorEnabled) this.onMonitorEnded('Live output stopped because the audio input became unavailable.');
      };
      capture.onprocessorerror = previewEnded;
      stream.getAudioTracks().forEach(track => track.addEventListener('ended', previewEnded, { once: true }));
      input = context.createMediaStreamSource(stream); input.connect(capture); capture.connect(context.destination);
      this.previewStream = stream; this.previewInput = input; this.previewCapture = capture;
      this.connectWebMonitor(input, channel, context);
    } catch (error) {
      if (capture) { capture.port.onmessage = null; capture.onprocessorerror = null; capture.port.postMessage('stop'); }
      input?.disconnect(); capture?.disconnect(); stream?.getTracks().forEach(track => track.stop());
      if (version === this.previewVersion && !this.disposed) { this.stopInputMeter(); throw error; }
    }
  }
  async decode(bytes: ArrayBuffer): Promise<AudioBuffer> { return (await this.ready()).decodeAudioData(bytes.slice(0)); }
  currentPosition(): number { return this.active && this.context ? this.position + Math.max(0, this.context.currentTime - this.origin) : this.position; }
  countInRemaining(): number { return this.active && this.context && this.countInBeats > 0 ? Math.max(0, Math.min(this.countInBeats, Math.ceil((this.origin - this.context.currentTime) / this.countInPeriod - 1e-8))) : 0; }
  private startMixMeters(): void {
    const data = new Float32Array(2048);
    // Snapshot peaks, sampled roughly every 50 ms; not continuous clip detection.
    const peak = (meter?: StereoMeter): number => {
      let value = 0;
      for (const analyser of meter?.analysers ?? []) {
        analyser.getFloatTimeDomainData(data);
        for (const sample of data) value = Math.max(value, Math.abs(sample));
      }
      return value;
    };
    this.mixMeterTimer = window.setInterval(() => {
      if (!this.mix) return;
      const tracks: Record<string, number> = {};
      this.mix.tracks.forEach((nodes, id) => { tracks[id] = peak(nodes.meter); });
      this.onMixMeter({ master: peak(this.mix.meter), tracks });
    }, 50);
  }
  updateMix(project: Project): void { if (this.mix) applyEq(this.mix.masterEq, project.masterEq); for (const track of project.tracks) { const nodes = this.mix?.tracks.get(track.id); if (nodes) applyMix(nodes, track, project.tracks); } }
  private stopMetronome(): void {
    if (this.metronomeTimer !== null) window.clearInterval(this.metronomeTimer);
    this.metronomeTimer = null;
    for (const click of this.clicks) { try { click.stop(); } catch { /* Already ended. */ } click.disconnect(); click.buffer = null; }
    this.clicks.clear();
    this.clickDelay?.disconnect(); this.clickDelay = null;
  }
  updateMetronome(settings?: MetronomeSettings): void {
    if (this.countInSettings && this.countInRemaining() > 0) return;
    if (this.metronomePreview && settings) settings = { ...settings, enabled: true };
    this.stopMetronome();
    const context = this.context;
    const countdown = this.countInBeats > 0 && context !== null && context.currentTime < this.origin;
    if (!this.active || !context || !settings || (!settings.enabled && !countdown)) return;
    if (!Number.isFinite(settings.bpm) || settings.bpm < 30 || settings.bpm > 240 || !Number.isInteger(settings.beatsPerBar) || settings.beatsPerBar < 1 || settings.beatsPerBar > 12 || !Number.isFinite(settings.volume) || settings.volume < 0 || settings.volume > 1) return;
    const period = 60 / settings.bpm;
    const origin = this.origin;
    const position = this.position;
    const length = this.playbackLoop ? this.playbackEnd - position : 0;
    const makeClick = (frequency: number): AudioBuffer => {
      const buffer = context.createBuffer(1, Math.ceil(context.sampleRate * 0.04), context.sampleRate);
      const data = buffer.getChannelData(0);
      for (let i = 0; i < data.length; i++) data[i] = Math.sin(2 * Math.PI * frequency * i / context.sampleRate) * Math.exp(-i / (context.sampleRate * 0.007)) * settings.volume;
      return buffer;
    };
    // Match the master limiter's lookahead without letting clicks affect its gain
    // reduction, meters, reverb, EQ or exports.
    this.clickDelay = context.createDelay(MIX_DELAY); this.clickDelay.delayTime.value = MIX_DELAY;
    this.clickDelay.connect(context.destination);
    const accent = makeClick(1600); const regular = makeClick(1000);
    let countCursor = 0;
    const playClick = (when: number, accented: boolean): void => {
      const click = context.createBufferSource(); click.buffer = accented ? accent : regular;
      click.connect(this.clickDelay!); this.clicks.add(click);
      click.onended = () => { click.disconnect(); click.buffer = null; this.clicks.delete(click); };
      click.start(Math.max(context.currentTime, when));
    };
    let cursor = Math.max(origin, context.currentTime);
    const tick = (): void => {
      const horizon = context.currentTime + 0.1;
      while (countdown && countCursor < this.countInBeats) {
        const when = this.countInStart + countCursor * period;
        if (when > horizon) break;
        if (when >= context.currentTime - 1e-8) playClick(when, countCursor % settings.beatsPerBar === 0);
        countCursor++;
      }
      if (!settings.enabled) return;
      cursor = Math.max(cursor, context.currentTime);
      let scheduled = 0; let iterations = 0;
      while (cursor <= horizon && scheduled < 8 && iterations++ < 16) {
        const cycle = length > 0 ? Math.max(0, Math.floor((cursor - origin) / length + 1e-8)) : 0;
        const cycleOrigin = origin + cycle * length;
        const beat = Math.ceil((position + Math.max(0, cursor - cycleOrigin)) / period - 1e-8);
        const beatPosition = beat * period;
        if (!this.recordingPlayback && beatPosition >= this.playbackEnd) {
          if (length > 0) {
            const firstBeatPosition = Math.ceil(position / period - 1e-8) * period;
            if (firstBeatPosition >= this.playbackEnd) break;
            cursor = cycleOrigin + length + firstBeatPosition - position; continue;
          }
          break;
        }
        const when = cycleOrigin + beatPosition - position;
        if (length > 0 && beatPosition >= this.playbackEnd) break;
        if (when > horizon) break;
        playClick(when, beat % settings.beatsPerBar === 0);
        // Coalesce rapid repetitions at tiny loop boundaries rather than creating
        // thousands of overlapping clicks in one scheduler tick.
        cursor = when + 0.04; scheduled++;
      }
    };
    tick(); this.metronomeTimer = window.setInterval(tick, 25);
  }
  async previewMetronome(settings: MetronomeSettings): Promise<void> {
    this.stopPlayback();
    const context = await this.ready();
    if (this.disposed) return;
    this.position = 0; this.origin = context.currentTime + 0.05; this.active = true;
    this.metronomePreview = true; this.playbackEnd = Infinity; this.playbackLoop = false; this.recordingPlayback = false;
    this.updateMetronome(settings);
  }
  async play(project: Project, assets: Map<string, AudioBuffer>, position: number, loop: boolean, recording = false): Promise<void> {
    this.stopPlayback(); const context = await this.ready();
    this.position = position; this.origin = context.currentTime + 0.25; this.active = true;
    const settings = project.metronome;
    if (recording && settings && Number.isInteger(settings.countInBars) && settings.countInBars! > 0 && settings.countInBars! <= 2 && Number.isFinite(settings.bpm) && settings.bpm >= 30 && settings.bpm <= 240 && Number.isInteger(settings.beatsPerBar) && settings.beatsPerBar >= 1 && settings.beatsPerBar <= 12) {
      this.countInSettings = { ...settings }; this.countInBeats = settings.countInBars! * settings.beatsPerBar;
      this.countInPeriod = 60 / settings.bpm; this.countInStart = this.origin;
      this.origin += this.countInBeats * this.countInPeriod;
    }
    try { this.mix = mixer(context, project, true); this.sources = schedule(context, project, assets, this.mix.tracks, position, this.origin); } catch (error) { this.stopPlayback(); throw error; }
    const duration = projectDuration(project);
    this.playbackEnd = duration; this.playbackLoop = loop && duration > position; this.recordingPlayback = recording;
    // Set up the snapshot before locking updates during the countdown.
    const snapshot = this.countInSettings; this.countInSettings = null;
    this.updateMetronome(snapshot ?? project.metronome); this.countInSettings = snapshot;
    this.startMixMeters();
    if (loop && duration > position) {
      let boundary = this.origin + duration - position;
      this.loopTimer = window.setInterval(() => {
        if (context.currentTime + 0.25 >= boundary) {
          this.sources = this.sources.filter(source => { if (source.buffer === null) return false; return true; });
          this.sources.push(...schedule(context, project, assets, this.mix!.tracks, position, boundary));
          boundary += duration - position;
        }
        if (context.currentTime >= this.origin + duration - position) this.origin += duration - position;
      }, 30);
    }
  }
  async record(project: Project, assets: Map<string, AudioBuffer>, position: number, deviceId: string, channel: number, maxSeconds = MAX_SECONDS, availableBytes = 512 * 1024 * 1024, automatic = true): Promise<void> {
    this.stopInputMeter();
    if (!navigator.mediaDevices?.getUserMedia) throw new Error('Recording requires HTTPS or localhost and microphone permission.');
    const context = await this.ready();
    try {
      this.stream = await navigator.mediaDevices.getUserMedia({ audio: { deviceId: deviceId ? { exact: deviceId } : undefined, channelCount: { ideal: 2 }, echoCancellation: false, noiseSuppression: false, autoGainControl: false }, video: false });
      const availableChannels = this.stream.getAudioTracks()[0]?.getSettings().channelCount;
      if (channel === 1 && availableChannels === 1) throw new Error('This browser input exposes only one channel. Select input 1.');
      this.recordingFrameLimit = Math.floor(Math.min(MAX_SECONDS * context.sampleRate, maxSeconds * context.sampleRate, (128 * 1024 * 1024 - 44) / ((channel === -1 ? 2 : 1) * 2), availableBytes / ((channel === -1 ? 2 : 1) * 4)));
      if (this.recordingFrameLimit < context.sampleRate * 0.01) throw new Error('No recording capacity remains.');
      await context.audioWorklet.addModule(captureUrl);
      await this.play(project, assets, position, false, true);
      const latency = recordingLatency(context, this.stream);
      this.onLatency(latency); this.automaticCorrection = automatic ? latency.total : 0;
      this.chunks = []; this.firstFrame = null; this.captureError = null; this.captureEnded = new Promise(resolve => { this.ended = resolve; });
      this.capture = new AudioWorkletNode(context, 'atomic-audio-capture', { numberOfInputs: 1, numberOfOutputs: 1, outputChannelCount: [1], channelCount: 2, channelCountMode: 'explicit', processorOptions: { channel, startFrame: Math.ceil(this.origin * context.sampleRate), maxFrames: this.recordingFrameLimit } });
      this.capture.onprocessorerror = () => { this.captureError = new Error('The browser audio recorder failed. The incomplete take was discarded; existing tracks are unchanged.'); this.ended?.(); this.onCaptureEnd(); };
      this.capture.port.onmessage = (event: MessageEvent<CaptureMessage>) => {
        if (event.data.type === 'chunk' && event.data.channels) { this.chunks.push(event.data.channels); if (this.firstFrame === null) this.firstFrame = event.data.frame ?? Math.ceil(this.origin * context.sampleRate); }
        if (event.data.type === 'meter') this.onMeter(event.data.peak ?? 0);
        if (event.data.type === 'ended') { this.ended?.(); this.onCaptureEnd(); }
      };
      this.input = context.createMediaStreamSource(this.stream); this.input.connect(this.capture); this.capture.connect(context.destination);
      this.connectWebMonitor(this.input, channel, context);
      this.onInputEnded = () => this.onCaptureEnd();
      this.stream.getAudioTracks().forEach(track => track.addEventListener('ended', this.onInputEnded!));
    } catch (error) { this.releaseInput(); this.stopPlayback(); throw error; }
  }
  async finishRecord(compensationMs: number): Promise<RecordedTake | null> {
    if (!this.capture || !this.context) return null;
    let timeout: number | undefined;
    const origin = this.origin; const startPosition = this.position;
    try {
      this.capture.port.postMessage('stop');
      await Promise.race([
        (async () => { await this.context!.resume(); await this.captureEnded; })(),
        new Promise<never>((_, reject) => { timeout = window.setTimeout(() => reject(new Error('Audio capture did not stop cleanly. The incomplete take was discarded.')), 3000); }),
      ]);
      if (this.captureError) throw this.captureError;
    } catch (error) { this.chunks = []; throw error; }
    finally { window.clearTimeout(timeout); this.releaseInput(); this.stopPlayback(); }
    // The last partial chunk (and its firstFrame) arrives with the stop flush.
    // Main-thread message latency must never determine the take's placement.
    const position = startPosition + (this.firstFrame === null ? 0 : Math.max(0, this.firstFrame / this.context.sampleRate - origin));
    const length = this.chunks.reduce((total, channels) => total + channels[0].length, 0);
    if (!length) return null;
    if (length > this.recordingFrameLimit) { this.chunks = []; throw new Error('The recording exceeded its capacity limit.'); }
    const buffer = this.context.createBuffer(this.chunks[0].length, length, this.context.sampleRate);
    for (let channel = 0; channel < buffer.numberOfChannels; channel++) { let offset = 0; for (const chunk of this.chunks) { buffer.getChannelData(channel).set(chunk[channel], offset); offset += chunk[channel].length; } }
    this.chunks = [];
    // Correct the input/output round trip once; positive manual residual moves earlier.
    const corrected = position - this.automaticCorrection - Math.max(-1000, Math.min(1000, Number.isFinite(compensationMs) ? compensationMs : 0)) / 1000;
    const offset = Math.max(0, -corrected);
    if (offset >= buffer.duration) return null;
    return { buffer, position: Math.max(0, corrected), offset };
  }
  private releaseInput(): void {
    if (this.capture) { this.capture.port.postMessage('stop'); this.capture.port.onmessage = null; this.capture.onprocessorerror = null; }
    this.releaseWebMonitor(this.input);
    this.input?.disconnect(); this.capture?.disconnect();
    this.stream?.getTracks().forEach(track => { if (this.onInputEnded) track.removeEventListener('ended', this.onInputEnded); track.stop(); });
    this.input = null; this.capture = null; this.stream = null; this.onInputEnded = null;
  }
  stopPlayback(): void {
    if (this.countInRemaining() > 0 && this.capture) { this.releaseInput(); this.chunks = []; }
    this.stopMetronome();
    this.countInSettings = null; this.countInBeats = 0; this.countInPeriod = 0; this.metronomePreview = false;
    if (this.mixMeterTimer !== null) window.clearInterval(this.mixMeterTimer); this.mixMeterTimer = null;
    this.onMixMeter({ master: 0, tracks: {} });
    if (this.loopTimer !== null) window.clearInterval(this.loopTimer); this.loopTimer = null;
    this.sources.forEach(source => { try { source.stop(); source.disconnect(); } catch { /* Already finished. */ } }); this.sources = [];
    this.mix?.nodes.forEach(node => node.disconnect()); this.mix = null; this.active = false;
  }
  async export(project: Project, assets: Map<string, AudioBuffer>): Promise<AudioBuffer> {
    const seconds = projectDuration(project);
    if (seconds <= 0) throw new Error('Record or import some audio first.');
    if (seconds > 1200) throw new Error('Version one exports are limited to 20 minutes.');
    const context = new OfflineAudioContext(2, Math.ceil((seconds + 2) * 48000), 48000);
    const mix = mixer(context, project); schedule(context, project, assets, mix.tracks, 0, 0);
    return context.startRendering();
  }
  async dispose(): Promise<void> { this.disposed = true; this.stopNativeMonitor(); this.stopInputMeter(); this.onCaptureEnd = () => {}; this.releaseInput(); this.stopPlayback(); await this.context?.close(); this.context = null; }
}
