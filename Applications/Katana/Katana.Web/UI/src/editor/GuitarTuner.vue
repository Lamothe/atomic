<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, shallowRef } from 'vue';
import { closestNote, createPitchDetector } from './pitch';

const inputs = shallowRef<MediaDeviceInfo[]>([]);
const inputId = ref('');
const state = ref<'idle' | 'starting' | 'listening'>('idle');
const reading = ref<ReturnType<typeof closestNote> | null>(null);
const error = ref('');
const media = navigator.mediaDevices;
const supported = !!media?.getUserMedia && typeof AudioContext !== 'undefined';

const cents = computed(() => reading.value?.cents ?? 0);
const inTune = computed(() => !!reading.value && Math.abs(cents.value) <= 3);
const guidance = computed(() => {
  if (!reading.value) {
    if (state.value === 'listening') return 'Play one string at a time.';
    if (state.value === 'starting') return 'Opening audio input…';
    return 'Start listening to tune.';
  }
  if (inTune.value) return 'In tune';
  return cents.value < 0 ? 'Flat — raise pitch' : 'Sharp — lower pitch';
});

let stream: MediaStream | undefined;
let context: AudioContext | undefined;
let frame = 0;
let generation = 0;

async function refreshInputs(): Promise<void> {
  if (!supported) return;
  try {
    const devices = await media.enumerateDevices();
    inputs.value = devices.filter(device => device.kind === 'audioinput'
      && device.deviceId && device.deviceId !== 'default' && device.label);
    if (!inputs.value.some(device => device.deviceId === inputId.value)) inputId.value = '';
  } catch {
    // The system default input can still work when the device list is unavailable.
  }
}

function stop(): void {
  generation++;
  cancelAnimationFrame(frame);
  stream?.getTracks().forEach(track => track.stop());
  stream = undefined;
  if (context) void context.close().catch(() => {});
  context = undefined;
  reading.value = null;
  state.value = 'idle';
}

async function start(): Promise<void> {
  error.value = '';
  state.value = 'starting';
  const attempt = ++generation;
  try {
    const capture = await media.getUserMedia({
      audio: {
        ...(inputId.value ? { deviceId: { exact: inputId.value } } : {}),
        echoCancellation: false,
        autoGainControl: false,
        noiseSuppression: false,
      },
    });
    if (attempt !== generation) {
      capture.getTracks().forEach(track => track.stop());
      return;
    }
    stream = capture;
    const [track] = capture.getAudioTracks();
    if (!track) throw new Error('No audio track was returned');
    track.addEventListener('ended', () => {
      if (attempt !== generation) return;
      stop();
      error.value = 'The audio input disconnected. Choose an input and start listening again.';
      void refreshInputs();
    });

    const audio = new AudioContext();
    context = audio;
    const analyser = audio.createAnalyser();
    // Keep about 85 ms or more of samples for low guitar notes at any sample rate.
    analyser.fftSize = 2 ** Math.ceil(Math.log2(audio.sampleRate * 0.085));
    audio.createMediaStreamSource(capture).connect(analyser);
    const samples = new Float32Array(analyser.fftSize);
    const detect = createPitchDetector(audio.sampleRate, samples.length);
    await audio.resume();
    if (attempt !== generation) return;
    state.value = 'listening';
    void refreshInputs();

    let lastSample = -Infinity;
    const listen = (now: number): void => {
      if (now - lastSample >= 65) {
        lastSample = now;
        analyser.getFloatTimeDomainData(samples);
        const frequency = track.muted ? null : detect(samples);
        reading.value = frequency === null ? null : closestNote(frequency);
      }
      frame = requestAnimationFrame(listen);
    };
    frame = requestAnimationFrame(listen);
  } catch (failure) {
    if (attempt !== generation) return;
    stop();
    const name = failure instanceof Error ? failure.name : '';
    if (name === 'NotAllowedError') {
      error.value = 'Audio input access was denied. Allow microphone access and try again.';
    } else if (name === 'NotFoundError' || name === 'OverconstrainedError') {
      error.value = 'No matching audio input. Connect an input or choose a different one.';
      void refreshInputs();
    } else {
      error.value = 'Could not open the audio input. Check that it is connected and available.';
    }
  }
}

function changeInput(event: Event): void {
  inputId.value = (event.target as HTMLSelectElement).value;
  if (state.value === 'idle') return;
  stop();
  void start();
}

onMounted(() => {
  media?.addEventListener('devicechange', refreshInputs);
  void refreshInputs();
});
onUnmounted(() => {
  media?.removeEventListener('devicechange', refreshInputs);
  stop();
});
</script>

<template>
  <div class="guitar-tuner" :class="{ 'in-tune': inTune }">
    <header>
      <h2>Chromatic tuner</h2>
      <p class="muted">Use a microphone or select the Katana’s dry USB input if available.</p>
    </header>

    <div class="tuner-readout" role="status">
      <div class="tuner-note">
        {{ reading?.name ?? '—' }}<span v-if="reading">{{ reading.octave }}</span>
      </div>
      <p class="tuner-guidance">{{ guidance }}</p>
    </div>

    <div class="tuner-meter">
      <svg viewBox="0 0 320 36" aria-hidden="true" focusable="false">
        <rect x="10" y="20" width="300" height="4" rx="2" class="tuner-track" />
        <rect x="151" y="20" width="18" height="4" class="tuner-target" />
        <path d="M10 24v7 M40 24v4 M70 24v4 M100 24v4 M130 24v4 M160 24v9
                 M190 24v4 M220 24v4 M250 24v4 M280 24v4 M310 24v7" class="tuner-ticks" />
        <circle v-if="reading" :cx="160 + cents * 3" cy="22" r="6" class="tuner-marker" />
      </svg>
      <div class="tuner-scale muted" aria-hidden="true">
        <span>Flat</span><span>In tune</span><span>Sharp</span>
      </div>
    </div>
    <p class="tuner-cents muted">
      {{ reading ? `${cents > 0 ? '+' : ''}${cents} cents` : 'A4 = 440 Hz' }}
    </p>

    <div v-if="supported" class="tuner-input">
      <label v-if="inputs.length">
        Audio input
        <select :value="inputId" :disabled="state === 'starting'" @change="changeInput">
          <option value="">System default</option>
          <option v-for="input in inputs" :key="input.deviceId" :value="input.deviceId">{{ input.label }}</option>
        </select>
      </label>
      <button type="button" :class="{ primary: state === 'idle' }" @click="state === 'idle' ? start() : stop()">
        {{ state === 'idle' ? 'Start listening' : state === 'starting' ? 'Cancel' : 'Stop listening' }}
      </button>
    </div>
    <p v-else class="muted">Audio input is unavailable here. Open the Katana desktop app or local browser editor.</p>
    <p v-if="error" class="tuner-error" role="alert">{{ error }}</p>
  </div>
</template>

<style scoped>
.guitar-tuner { display: grid; justify-items: center; text-align: center; padding: 12px 0; }
.guitar-tuner h2 { margin: 0 0 6px; font-size: 1.125rem; }
.guitar-tuner p { margin: 0; }
.guitar-tuner header p, .tuner-cents, .tuner-scale, .tuner-input label { font-size: .82rem; }
.tuner-readout { margin: 12px 0 2px; }
.tuner-note { font-size: 3.5rem; font-weight: 600; line-height: 1.1; }
.tuner-note span { font-size: 1.5rem; margin-left: .15em; }
.tuner-guidance { font-weight: 600; }
.tuner-meter { width: min(100%, 400px); }
.tuner-meter svg { display: block; width: 100%; }
.tuner-track { fill: var(--border); }
.tuner-target { fill: #79bf91; }
.tuner-ticks { stroke: var(--muted); }
.tuner-marker { fill: var(--accent); stroke: #1e2024; stroke-width: 2; }
.in-tune .tuner-marker { fill: #79bf91; }
.in-tune .tuner-guidance { color: #79bf91; }
.tuner-scale { display: flex; justify-content: space-between; padding: 0 3%; }
.tuner-cents { padding: 8px 0 12px; font-variant-numeric: tabular-nums; }
.tuner-input { display: flex; flex-wrap: wrap; align-items: center; justify-content: center; gap: 8px 12px; width: 100%; }
.tuner-input label { display: flex; align-items: center; gap: 8px; min-width: 0; }
.tuner-input select { min-width: 0; max-width: 240px; }
.guitar-tuner .tuner-error { margin-top: 8px; color: #ffaaa2; }
</style>
