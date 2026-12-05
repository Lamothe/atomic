<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref } from 'vue';
import type { createKatanaApi } from './client';
import ParameterControl from './ParameterControl.vue';
import GuitarTuner from './GuitarTuner.vue';
import { effectTabLabel, effectEnabled, isOnOffParameter, parameterVisible, parameterWriteDisabled } from './effectParameters';
import type { DeviceState, ParameterDefinition, PresetSummary } from './types';
import { ParameterWriteQueue } from './writeQueue';
import { ConnectionMonitor } from './connectionMonitor';

const props = defineProps<{ api: ReturnType<typeof createKatanaApi> }>();
const api = props.api;
const panelSlot = 0;

const parameters = ref<ParameterDefinition[]>([]);
const device = ref<DeviceState>({ connected: false, identity: null, values: {}, patchName: null, slot: null });
const presets = ref<PresetSummary[]>([]);
const initialising = ref(true);
const usbAudioDialog = ref<HTMLDialogElement | null>(null);
const usbAudioOpen = ref(false);
const action = ref('');
const connectingAction = 'Connecting to amp…';
const error = ref('');
const notice = ref('');
const needsRefresh = ref(false);
const writing = ref(false);
const pendingValues = ref<Record<string, number>>({});
const selectedGroup = ref('');
const previewEffectTypes = ref<Record<string, number>>({});
const harmonyVoice = ref(0);
const presetName = ref('');
const saveDialog = ref<HTMLDialogElement | null>(null);
const saveError = ref('');
const editingId = ref<string | null>(null);
const renameName = ref('');

const queue = new ParameterWriteQueue(
  api.setPanelParameter,
  (response) => { device.value = response; },
  (failure) => {
    monitor.invalidate();
    error.value = `${message(failure)} Writes stopped. Refresh the amp before editing or saving again.`;
    needsRefresh.value = true;
  },
  () => {
    writing.value = queue.busy;
    pendingValues.value = queue.pendingValues;
  },
);

const busy = computed(() => initialising.value || writing.value || !!action.value);
const canEdit = computed(() => device.value.connected && !initialising.value && !action.value && !needsRefresh.value);
const canCapture = computed(() => canEdit.value && !busy.value);
const values = computed(() => ({ ...device.value.values, ...pendingValues.value }));
const groups = computed(() => [...new Set(parameters.value.map(parameter => parameter.group))]);
const amplifierGroup = computed(() => groups.value.find(group => /amp|preamp/i.test(group)) ?? groups.value[0]);
const controlGroups = computed(() => amplifierGroup.value
  ? [amplifierGroup.value, ...groups.value.filter(group => group !== amplifierGroup.value)] : []);
const tabs = computed(() => [...controlGroups.value, 'Tuner']);
const activeGroup = computed(() => tabs.value.includes(selectedGroup.value) ? selectedGroup.value : amplifierGroup.value ?? 'Tuner');
const tunerActive = computed(() => activeGroup.value === 'Tuner');
const effectTypeIds = computed(() => new Set(parameters.value.map(parameter => parameter.dependsOn)));
const effectType = computed(() => parameters.value.find(parameter => parameter.group === activeGroup.value
  && effectTypeIds.value.has(parameter.id)));
const controlValues = computed(() => device.value.connected ? values.value : previewEffectTypes.value);
const groupParameters = computed(() => parameters.value.filter(parameter => parameter.group === activeGroup.value && parameterVisible(parameter, controlValues.value)));
const effectEnableParameter = computed(() => groupParameters.value.find(parameter => parameter.label === 'Enabled' && isOnOffParameter(parameter)));
const harmonyNote = /HarmonistVoice([12])UserNote\d+$/;
const hasUserHarmony = computed(() => groupParameters.value.some(parameter => harmonyNote.test(parameter.id)));
const controlParameters = computed(() => groupParameters.value.filter(parameter => {
  if (parameter === effectEnableParameter.value) return false;
  const noteVoice = Number(parameter.id.match(harmonyNote)?.[1] ?? 0);
  return noteVoice === (hasUserHarmony.value ? harmonyVoice.value : 0);
}));
const compactControls = computed(() => hasUserHarmony.value || controlParameters.value.length > 8);
function controlLabel(parameter: ParameterDefinition): string | undefined {
  if (parameter.id === 'harmonistKey') return 'Harmonist key';
  if (!compactControls.value) return undefined;
  return parameter.label.match(/(\S+) \(User harmony\)$/)?.[1]
    ?? parameter.label.replace(' (2 Voices only)', '');
}

function parameterRows(items: ParameterDefinition[]): ParameterDefinition[][] {
  return [items.filter(parameter => !!parameter.options?.length), items.filter(parameter => !parameter.options?.length)]
    .filter(row => row.length > 0);
}
function selectGroup(group: string): void {
  selectedGroup.value = group;
  harmonyVoice.value = 0;
}

function navigateGroups(event: KeyboardEvent, index: number): void {
  const count = tabs.value.length;
  const offsets: Partial<Record<string, number>> = { ArrowLeft: -1, ArrowRight: 1, Home: -index, End: count - 1 - index };
  const offset = offsets[event.key];
  if (offset === undefined) return;
  event.preventDefault();
  const nextIndex = (index + offset + count) % count;
  const group = tabs.value[nextIndex];
  if (!group) return;
  selectGroup(group);
  (event.currentTarget as HTMLElement).parentElement?.querySelectorAll<HTMLElement>('[role="tab"]')[nextIndex]?.focus();
}

const effectDetailsUnavailable = computed(() => {
  const selector = effectType.value;
  return !!selector && (selector.id === 'modType' || selector.id === 'fxType')
    && controlValues.value[selector.id] !== undefined
    && !groupParameters.value.some(parameter => parameter.dependsOn === selector.id);
});
const sortedPresets = computed(() => [...presets.value].sort((a, b) => a.name.localeCompare(b.name, 'en-AU')));

let disposed = false;
const pointerActive = ref(false);
const keyboardActive = ref(false);
const interacting = computed(() => pointerActive.value || keyboardActive.value);
function beginInteraction() { pointerActive.value = true; monitor.invalidate(); }
function endInteraction() { pointerActive.value = false; }
function beginKeyboardInteraction() { keyboardActive.value = true; monitor.invalidate(); }
function endKeyboardInteraction() { keyboardActive.value = false; }
function cancelInteraction() { endInteraction(); endKeyboardInteraction(); }

const monitor = new ConnectionMonitor(
  api.monitor,
  () => disposed || document.hidden || interacting.value || busy.value || needsRefresh.value || !device.value.connected,
  (failure) => {
    device.value = { connected: false, identity: null, values: {}, patchName: null, slot: null };
    notice.value = '';
    error.value = failure
      ? `Connection check failed: ${message(failure)} Reconnect when the editor and amp are available.`
      : '';
  },
  state => {
    if (state.slot !== null && state.slot !== panelSlot) {
      void perform('Selecting Panel…', async () => { device.value = await usePanel(state); });
      return;
    }
    device.value = state;
  },
);
const connectionAbort = new AbortController();
let heartbeat: ReturnType<typeof setInterval> | undefined;

function message(failure: unknown): string {
  return failure instanceof Error ? failure.message : 'An unexpected error occurred.';
}

async function perform(label: string, operation: () => Promise<void>, clearError = true): Promise<void> {
  if (busy.value) return;
  monitor.invalidate();
  action.value = label;
  if (clearError) error.value = '';
  notice.value = '';
  try { await operation(); }
  catch (failure) { error.value = message(failure); }
  finally { action.value = ''; }
}

async function usePanel(state: DeviceState): Promise<DeviceState> {
  if (!state.connected || state.slot === panelSlot) return state;
  try {
    return await api.selectPanel(connectionAbort.signal);
  } catch (failure) {
    needsRefresh.value = true;
    throw failure;
  }
}

async function load(): Promise<void> {
  const results = await Promise.allSettled([
    api.parameters().then(definitions => { parameters.value = definitions; }),
    api.device().then(async current => { device.value = await usePanel(current); }),
    api.presets().then(library => { presets.value = library; }),
  ]);
  const failure = results.find(result => result.status === 'rejected');
  if (failure) error.value = message(failure.reason);
  initialising.value = false;
  if (!disposed && !device.value.connected) void connect(true);
}

async function connect(atStartup = false): Promise<void> {
  if (device.value.connected) return;
  await perform(connectingAction, async () => {
    device.value = { ...device.value, connected: false };
    const current = await api.connect(connectionAbort.signal).catch(failure => {
      if (!atStartup) throw failure;
      return null;
    });
    if (!current) return;
    connectionAbort.signal.throwIfAborted();
    device.value = await usePanel(current);
    needsRefresh.value = false;
    // Also recover metadata/library if the initial load failed.
    parameters.value = await api.parameters();
    presets.value = await api.presets();
    error.value = '';
    if (!device.value.connected && !atStartup) notice.value = 'No amp connected.';
  }, !atStartup);
}

function openUsbAudio(): void {
  if (busy.value) return;
  usbAudioDialog.value?.showModal();
  usbAudioOpen.value = !!usbAudioDialog.value?.open;
}

function closeUsbAudio(): void {
  usbAudioDialog.value?.close();
  usbAudioOpen.value = false;
}

function setUsbAudioLevel(output: 'processed' | 'dry', event: Event): void {
  if (!canCapture.value || !device.value.usbAudioLevels?.available) return;
  const percent = Number((event.target as HTMLInputElement).value);
  void perform('Updating USB recording level…', async () => {
    try { device.value = await api.setUsbAudioLevel(output, percent); }
    catch (failure) { needsRefresh.value = true; throw failure; }
  });
}

function refresh(): void {
  if (!device.value.connected) return;
  void perform('Refreshing amp and library…', async () => {
    const [current, definitions, library] = await Promise.all([api.device(), api.parameters(), api.presets()]);
    device.value = await usePanel(current);
    parameters.value = definitions;
    presets.value = library;
    needsRefresh.value = false;
  });
}

function dismissFeedback(): void {
  error.value = '';
  notice.value = '';
}

function changeParameter(id: string, value: number): void {
  if (!device.value.connected && id === effectType.value?.id) {
    previewEffectTypes.value[id] = value;
    harmonyVoice.value = 0;
    return;
  }
  const parameter = parameters.value.find(item => item.id === id);
  if (!canEdit.value || !parameter || !parameterVisible(parameter, values.value)
    || parameterWriteDisabled(parameter, parameters.value, pendingValues.value, writing.value)) return;
  error.value = '';
  monitor.invalidate();
  queue.enqueue(id, value);
}

function openSaveDialog(): void {
  if (!canCapture.value) return;
  presetName.value = '';
  saveError.value = '';
  saveDialog.value?.showModal();
}

function savePreset(): void {
  const name = presetName.value.trim();
  if (!canCapture.value || !name) return;
  saveError.value = '';
  void perform('Capturing app preset…', async () => {
    try {
      const preset = await api.savePreset(name);
      presets.value.push(preset);
      saveDialog.value?.close();
      notice.value = `“${preset.name}” saved in the app library.`;
    } catch (failure) {
      saveError.value = message(failure);
    }
  });
}

function startRename(preset: PresetSummary): void {
  if (busy.value) return;
  editingId.value = preset.id;
  renameName.value = preset.name;
  void nextTick(() => {
    const input = document.getElementById(`rename-${preset.id}`) as HTMLInputElement | null;
    input?.focus();
    input?.select();
  });
}

function finishRename(id: string): void {
  editingId.value = null;
  void nextTick(() => document.getElementById(`edit-${id}`)?.focus());
}

async function renamePreset(): Promise<void> {
  const id = editingId.value;
  const name = renameName.value.trim();
  if (!id || !name) return;
  let renamed = false;
  await perform('Renaming preset…', async () => {
    const updated = await api.renamePreset(id, name);
    presets.value = presets.value.map(preset => preset.id === id ? updated : preset);
    renamed = true;
    notice.value = 'Preset renamed.';
  });
  if (renamed) finishRename(id);
}

function deletePreset(preset: PresetSummary): void {
  if (busy.value || !window.confirm(`Delete “${preset.name}” from the app library? This cannot be undone.`)) return;
  void perform('Deleting preset…', async () => {
    await api.deletePreset(preset.id);
    presets.value = presets.value.filter(item => item.id !== preset.id);
    if (editingId.value === preset.id) editingId.value = null;
    notice.value = 'Preset deleted from the app library.';
  });
}

function applyPreset(preset: PresetSummary): void {
  if (!canCapture.value) return;
  void perform('Applying preset…', async () => {
    try {
      device.value = await api.applyPreset(preset.id, panelSlot);
      notice.value = `“${preset.name}” applied.`;
    } catch (failure) {
      needsRefresh.value = true;
      throw failure;
    }
  });
}

onMounted(() => {
  window.addEventListener('pointerup', endInteraction);
  window.addEventListener('pointercancel', endInteraction);
  window.addEventListener('keyup', endKeyboardInteraction);
  window.addEventListener('blur', cancelInteraction);
  void load();
  heartbeat = setInterval(() => { void monitor.check(); }, 2000);
});
onUnmounted(() => {
  disposed = true;
  queue.dispose();
  window.removeEventListener('pointerup', endInteraction);
  window.removeEventListener('pointercancel', endInteraction);
  window.removeEventListener('keyup', endKeyboardInteraction);
  window.removeEventListener('blur', cancelInteraction);
  closeUsbAudio();
  connectionAbort.abort();
  clearInterval(heartbeat);
  monitor.invalidate();
});
</script>

<template>
  <div class="katana-editor"
       @pointerdown.capture="beginInteraction"
       @pointerup.capture="endInteraction"
       @pointercancel.capture="endInteraction"
       @keydown.capture="beginKeyboardInteraction"
       @keyup.capture="endKeyboardInteraction"
  >
    <dialog ref="saveDialog" class="save-dialog" aria-labelledby="save-heading"
            @cancel.prevent="!busy && saveDialog?.close()"
    >
      <form @submit.prevent="savePreset">
        <h3 id="save-heading">Save preset</h3>
        <label for="preset-name">Name</label>
        <input id="preset-name" v-model="presetName" type="text" maxlength="80"
               autocomplete="off" :disabled="busy" autofocus
        />
        <p v-if="saveError" role="alert">{{ saveError }}</p>
        <div class="save-dialog-actions">
          <button type="button" :disabled="busy" @click="saveDialog?.close()">Cancel</button>
          <button type="submit" class="primary" :disabled="!canCapture || !presetName.trim()">Save</button>
        </div>
      </form>
    </dialog>
    <dialog ref="usbAudioDialog"
            class="usb-audio-dialog"
            aria-labelledby="usb-audio-heading"
            aria-describedby="usb-audio-description"
            @cancel.prevent="closeUsbAudio"
    >
      <div class="card-heading">
        <h3 id="usb-audio-heading">USB Audio</h3>
        <button type="button"
                class="quiet"
                autofocus
                @click="closeUsbAudio"
        >
          Close
        </button>
      </div>
      <p id="usb-audio-description"
         class="muted"
      >
        Amp-wide recording levels, separate from your patches. 100% is the normal level.
      </p>
      <div class="usb-levels controls-grid">
        <div v-for="output in (['processed', 'dry'] as const)"
             :key="output"
             class="parameter fader-parameter usb-level"
        >
          <div class="parameter-heading">
            <label :for="`usb-${output}-level`">{{ output === 'processed' ? 'Processed recording' : 'Dry recording' }}</label>
          </div>
          <div class="vertical-range">
            <input :id="`usb-${output}-level`"
                   type="range"
                   min="0"
                   max="200"
                   step="2"
                   :value="device.usbAudioLevels?.[output === 'processed' ? 'processedPercent' : 'dryPercent'] ?? 0"
                   :disabled="!canCapture || !device.usbAudioLevels?.available"
                   :aria-label="output === 'processed' ? 'Processed USB recording level' : 'Dry USB recording level'"
                   aria-orientation="vertical"
                   @change="setUsbAudioLevel(output, $event)"
            />
            <div class="range-labels"
                 aria-hidden="true"
            >
              <span>200%</span><span>0%</span>
            </div>
          </div>
          <output :for="`usb-${output}-level`"
                  :class="{ 'usb-muted': device.usbAudioLevels?.[output === 'processed' ? 'processedPercent' : 'dryPercent'] === 0 }"
          >{{ device.usbAudioLevels?.available ? `${device.usbAudioLevels[output === 'processed' ? 'processedPercent' : 'dryPercent']}%` : 'Unavailable' }}<span v-if="device.usbAudioLevels?.available && device.usbAudioLevels[output === 'processed' ? 'processedPercent' : 'dryPercent'] === 0"> · Muted</span></output>
        </div>
      </div>
      <p v-if="!device.connected"
         class="muted"
      >
        Amp offline
      </p>
      <div v-if="error || notice"
           class="katana-toast katana-dialog-toast"
           :class="{ 'katana-toast-error': !!error }"
      >
        <p :role="error ? 'alert' : 'status'">{{ error || notice }}</p>
        <button type="button"
                aria-label="Dismiss notification"
                @click="dismissFeedback"
        >
          ×
        </button>
      </div>
    </dialog>
    <Teleport to="body">
      <div v-if="!usbAudioOpen && (error || notice)"
           class="katana-toast"
           :class="{ 'katana-toast-error': !!error }"
      >
        <p :role="error ? 'alert' : 'status'">{{ error || notice }}</p>
        <button type="button"
                aria-label="Dismiss notification"
                @click="dismissFeedback"
        >
          ×
        </button>
      </div>
    </Teleport>
    <div class="app-shell">
      <header class="topbar">
        <div class="brand">
          <span class="brand-mark"
                aria-hidden="true"
          ><span class="brand-glyph">刀</span></span><div><h1>ATOMIC Katana</h1><p>ARTIST · LOCAL EDITOR</p></div>
        </div>
        <div class="connection-actions">
          <span class="connection"
                role="status"
                :class="{ connected: device.connected }"
          ><span aria-hidden="true" />{{ device.connected ? 'Amp online' : action === connectingAction ? 'Connecting…' : 'Amp offline' }}</span>
          <button type="button"
                  class="quiet"
                  aria-haspopup="dialog"
                  :disabled="busy"
                  @click="openUsbAudio"
          >
            USB Audio
          </button>
          <button v-if="device.connected"
                  type="button"
                  class="quiet"
                  :disabled="busy"
                  @click="refresh"
          >
            Refresh
          </button>
          <button v-else
                  type="button"
                  class="primary"
                  :disabled="busy"
                  @click="connect()"
          >
            Connect to Amp
          </button>
        </div>
      </header>

      <main>
        <div class="workspace">
          <aside class="card library"
                 aria-label="Saved presets"
          >
            <p v-if="!presets.length"
               class="empty"
            >
              {{ initialising ? 'Loading presets…' : 'No app presets yet.' }}
            </p>
            <ul v-else
                class="preset-list"
                aria-label="Saved presets"
                tabindex="0"
            >
              <li v-for="preset in sortedPresets"
                  :key="preset.id"
                  class="preset-row"
              >
                <template v-if="editingId !== preset.id">
                  <button type="button"
                          class="preset-open"
                          :disabled="!canCapture"
                          :aria-label="`Apply ${preset.name}`"
                          @click="applyPreset(preset)"
                  >
                    <span class="preset-name" :title="preset.name">{{ preset.name }}</span>
                  </button>
                  <button :id="`edit-${preset.id}`"
                          type="button"
                          class="quiet preset-icon"
                          :disabled="busy"
                          :aria-label="`Edit ${preset.name}`"
                          title="Edit preset"
                          @click="startRename(preset)"
                  >
                    <svg viewBox="0 0 24 24" aria-hidden="true" focusable="false">
                      <path d="m13.5 6.5 4 4M4 20l4.5-1 11-11a2.8 2.8 0 0 0-4-4L4.5 15.5 4 20Z" />
                    </svg>
                  </button>
                  <button type="button"
                          class="quiet danger preset-icon"
                          :disabled="busy"
                          :aria-label="`Delete ${preset.name}`"
                          title="Delete preset"
                          @click="deletePreset(preset)"
                  >
                    <svg viewBox="0 0 24 24" aria-hidden="true" focusable="false">
                      <path d="M4 7h16M9 7V4h6v3m-9 0 1 13h10l1-13m-8 4v5m4-5v5" />
                    </svg>
                  </button>
                </template>
                <form v-else
                      class="rename-form"
                      @submit.prevent="renamePreset"
                      @keydown.esc.prevent="finishRename(preset.id)"
                >
                  <input :id="`rename-${preset.id}`"
                         v-model="renameName"
                         :aria-label="`Name for ${preset.name}`"
                         type="text"
                         maxlength="80"
                         :disabled="busy"
                  />
                  <button type="submit"
                          class="quiet preset-icon"
                          :disabled="busy || !renameName.trim()"
                          aria-label="Save name"
                          title="Save name"
                  >
                    <svg viewBox="0 0 24 24" aria-hidden="true" focusable="false">
                      <path d="m5 12 4 4L19 6" />
                    </svg>
                  </button>
                  <button type="button"
                          class="quiet preset-icon"
                          :disabled="busy"
                          aria-label="Cancel editing"
                          title="Cancel editing"
                          @click="finishRename(preset.id)"
                  >
                    <svg viewBox="0 0 24 24" aria-hidden="true" focusable="false">
                      <path d="m6 6 12 12M18 6 6 18" />
                    </svg>
                  </button>
                </form>
              </li>
            </ul>
          </aside>

          <section class="card tone-editor"
                   aria-label="Amp, effects and tuner"
          >
            <div class="tone-toolbar">
              <div class="effect-tabs"
                   role="tablist"
                   aria-label="Amp, effects and tuner"
              >
                <button v-for="(group, index) in tabs"
                        :id="`tone-tab-${index}`"
                        :key="group"
                        type="button"
                        role="tab"
                        :class="{ enabled: effectEnabled(group, parameters, values) }"
                        :aria-selected="activeGroup === group"
                        :tabindex="activeGroup === group ? 0 : -1"
                        :aria-controls="group === 'Tuner' ? 'tuner-panel' : 'tone-panel'"
                        :aria-label="group === amplifierGroup ? 'Amp' : effectTabLabel(group, parameters, values)"
                        @click="selectGroup(group)"
                        @keydown="navigateGroups($event, index)"
                >
                  {{ group === amplifierGroup ? 'Amp' : group }}
                </button>
              </div>
              <ParameterControl v-if="effectEnableParameter"
                                :parameter="effectEnableParameter"
                                :value="values[effectEnableParameter.id]"
                                :disabled="!canEdit"
                                inline
                                @change="changeParameter"
              />
              <button v-if="!tunerActive"
                      type="button"
                      class="primary save-preset"
                      aria-haspopup="dialog"
                      :disabled="!canCapture"
                      @click="openSaveDialog"
              >
                Save
              </button>
            </div>
            <p v-if="!controlGroups.length"
               class="empty"
            >
              {{ initialising ? 'Loading controls…' : 'Unable to load controls. Connect or refresh to try again.' }}
            </p>
            <div v-if="!tunerActive && controlGroups.length"
                 id="tone-panel"
                 role="tabpanel"
                 :aria-labelledby="`tone-tab-${tabs.indexOf(activeGroup)}`"
            >
              <div v-if="hasUserHarmony"
                   class="harmony-views"
                   role="group"
                   aria-label="Harmonist controls"
              >
                <button v-for="(label, voice) in ['Main', 'Voice 1 notes', 'Voice 2 notes']"
                        :key="label"
                        type="button"
                        :aria-pressed="harmonyVoice === voice"
                        @click="harmonyVoice = voice"
                >
                  {{ label }}
                </button>
              </div>
              <div class="control-rows">
                <div v-for="(row, index) in parameterRows(controlParameters)"
                     :key="index"
                     class="controls-grid"
                     :class="{ 'option-controls': row.some(parameter => parameter.options?.length) }"
                >
                  <ParameterControl v-for="parameter in row"
                                    :key="parameter.id"
                                    :parameter="parameter"
                                    :value="controlValues[parameter.id]"
                                    :preview="!device.connected && parameter === effectType"
                                    :disabled="device.connected
                                      ? !canEdit || parameterWriteDisabled(parameter, parameters, pendingValues, writing)
                                      : parameter !== effectType"
                                    :compact="compactControls"
                                    :short-label="controlLabel(parameter)"
                                    @change="changeParameter"
                  />
                </div>
              </div>
              <p v-if="effectDetailsUnavailable"
                 class="muted compact"
               >
                 Detailed controls are unavailable for this effect.
               </p>
             </div>
            <div v-if="tunerActive"
                 id="tuner-panel"
                 role="tabpanel"
                 :aria-labelledby="`tone-tab-${tabs.indexOf('Tuner')}`"
            >
              <GuitarTuner />
            </div>
          </section>
        </div>
      </main>
    </div>
  </div>
</template>

<style src="./glyph.css"></style>
<style src="./style.css"></style>
