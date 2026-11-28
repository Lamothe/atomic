<script setup lang="ts">
/* global HTMLSelectElement */
import { computed, onBeforeUnmount, onMounted, ref } from 'vue';
import { PowerControl } from '../modules/power/client';
import { createPowerApi } from '../modules/power/api';
const props = defineProps<{ associationKey: string; label: string; blocked?: boolean; begin?: () => boolean; end?: () => void }>();
const version = ref(0); const persistenceError = ref('');
const control = new PowerControl(createPowerApi(), () => { version.value++; });
const state = computed(() => { void version.value; return { devices: control.devices, selectedId: control.selectedId, selected: control.selected, busy: control.busy, fresh: control.fresh, error: control.error }; });
const canSwitch = computed(() => !props.blocked && !state.value.busy && state.value.fresh && state.value.selected?.isReachable && state.value.selected.isOn !== null);
const powerLabel = computed(() => {
  if (state.value.busy) return 'Updating…';
  if (!state.value.fresh) return 'Unavailable';
  if (!state.value.selected) return 'No device';
  if (!state.value.selected.isReachable) return 'Unreachable';
  return state.value.selected.isOn === null ? 'Unknown' : state.value.selected.isOn ? 'On' : 'Off';
});
let interval: number | undefined; let disposed = false;
function select(event: Event): void {
  const id = (event.target as HTMLSelectElement).value; control.select(id);
  try { if (id) localStorage.setItem(props.associationKey, id); else localStorage.removeItem(props.associationKey); persistenceError.value = ''; }
  catch { persistenceError.value = 'Device selection could not be saved'; }
}
async function switchPower(): Promise<void> {
  const device = state.value.selected;
  if (!canSwitch.value || !device) return;
  if (device.isOn && !window.confirm(`Switch off ${props.label.toLowerCase()} (${device.name})?`)) return;
  if (props.begin && !props.begin()) return;
  try { await control.setPower(!device.isOn); } finally { props.end?.(); }
}
onMounted(async () => {
  try { control.select(localStorage.getItem(props.associationKey) ?? ''); }
  catch { persistenceError.value = 'Device selection could not be loaded'; }
  await control.refresh();
  if (!disposed) interval = window.setInterval(() => { void control.refresh(); }, 15000);
});
onBeforeUnmount(() => { disposed = true; window.clearInterval(interval); control.dispose(); });
</script>

<template>
  <div class="device-power">
    <label>{{ label }}
      <select :value="state.selectedId"
              :disabled="state.busy"
              :aria-label="`${label} device`"
              @change="select"
      >
        <option value="">No power device</option>
        <option v-if="state.selectedId && !state.selected"
                :value="state.selectedId"
        >Unavailable device</option>
        <option v-for="device in state.devices"
                :key="device.id"
                :value="device.id"
        >{{ device.name }}</option>
      </select>
    </label>
    <button class="power-switch"
            :class="{ on: state.fresh && state.selected?.isOn }"
            :disabled="!canSwitch"
            :aria-label="`${label}: ${powerLabel}`"
            :aria-pressed="state.fresh && state.selected?.isOn === true"
            @click="switchPower"
    >
      <span class="material-symbols-outlined"
            aria-hidden="true"
      >power_settings_new</span>{{ powerLabel }}
    </button>
    <button class="refresh-power"
            :disabled="state.busy"
            :aria-label="`Refresh ${label.toLowerCase()}`"
            @click="control.refresh"
    >
      <span class="material-symbols-outlined"
            aria-hidden="true"
      >refresh</span>
    </button>
    <span v-if="state.error || persistenceError"
          class="power-error"
          role="alert"
    >{{ state.error || persistenceError }}</span>
  </div>
</template>

<style scoped>
.device-power { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; padding-right: 14px; border-right: 1px solid var(--border); }
label { display: flex; align-items: center; gap: 8px; font-size: 12px; color: var(--text-muted); }
select { width: 160px; padding: 7px; background: var(--surface-input); color: var(--text); border: 1px solid var(--border); border-radius: var(--radius-sm); }
button { display: inline-flex; align-items: center; gap: 4px; padding: 7px 9px; border: 1px solid var(--border); border-radius: var(--radius-sm); background: var(--bg-raised); color: var(--text); cursor: pointer; }
button:disabled { opacity: .5; cursor: default; }
button.on { border-color: var(--status-success); color: var(--status-success); }
.material-symbols-outlined { font-size: 18px; }
.power-error { flex-basis: 100%; color: var(--status-danger); font-size: 12px; }
@media (max-width: 700px) { .device-power { border-right: none; padding-right: 0; } }
</style>
