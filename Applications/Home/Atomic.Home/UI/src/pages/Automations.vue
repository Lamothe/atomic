<template>
  <section class="automations">
    <div class="heading"><h2>Automations</h2></div>
    <p v-if="error || loadError" class="error" role="alert">{{ error || loadError }}</p>
    <p v-else-if="notice" role="status">{{ notice }}</p>
    <p v-if="!rules.length">No automations yet.</p>
    <article v-for="(rule, index) in rules" :key="rule.id">
      <button class="automation-heading" type="button" :aria-expanded="expanded.has(rule.id)" @click="toggle(rule.id)">
        <span class="chevron" aria-hidden="true">{{ expanded.has(rule.id) ? 'expand_more' : 'chevron_right' }}</span>
        <span class="automation-name">{{ rule.name.trim() || 'New automation' }}</span>
        <span v-if="!rule.enabled" class="automation-disabled">Disabled</span>
      </button>
      <div v-if="expanded.has(rule.id)" class="automation-content">
      <div class="row"><input v-model="rule.name" aria-label="Automation name" placeholder="Automation name"><label><input type="checkbox" v-model="rule.enabled"> Enabled</label></div>
      <div class="row"><label>Trigger <select v-model="rule.trigger"><option value="time">Time</option><option value="dbus">D-Bus signal</option></select></label>
        <button v-if="rule.trigger === 'time'" class="btn" :disabled="saving" @click="editSchedule(rule.id)">Edit schedule…</button>
      </div>
      <div v-if="rule.trigger === 'dbus'" class="row"><label>Object path <input v-model="rule.path" placeholder="/com/atomic/Katana"></label><label>Interface <input v-model="rule.interface" placeholder="com.atomic.Katana"></label><label>Member <input v-model="rule.member" placeholder="Connected"></label></div>
      <h3>Actions</h3>
      <div v-for="(action, ai) in rule.actions" :key="ai" class="row">
        <select v-model="action.kind" aria-label="Action" @change="action.deviceId = ''; action.brightness = action.kind === 'dim' ? 50 : null; action.kelvin = 2700; action.color = '#ffffff'"><option value="on">Turn on</option><option value="off">Turn off</option><option value="dim">Set brightness</option><option value="temperature">Set colour temperature</option><option value="color">Set colour</option><option value="outletOn">Turn outlet on</option><option value="outletOff">Turn outlet off</option><option value="toggleOutlet">Toggle outlet</option></select>
        <select v-model="action.deviceId" aria-label="Device"><option value="">Select a device</option><option v-for="device in devicesFor(action.kind)" :key="device.id" :value="device.id">{{ device.name }} ({{ device.roomName || 'Other' }})</option><option v-if="action.deviceId && !devicesFor(action.kind).some(d => d.id === action.deviceId)" :value="action.deviceId">{{ action.deviceId }}</option></select>
        <label v-if="action.kind === 'on' || action.kind === 'dim'">Brightness % <input type="number" min="1" max="100" v-model.number="action.brightness" :placeholder="action.kind === 'on' ? 'Optional' : ''"></label>
        <label v-if="action.kind === 'temperature'">Kelvin <input type="number" min="2200" max="4000" v-model.number="action.kelvin"></label><label v-if="action.kind === 'color'">Colour <input type="color" v-model="action.color"></label>
        <button class="btn" @click="rule.actions.splice(ai, 1)">Remove action</button>
      </div>
      <div class="row"><button class="btn add-button" @click="rule.actions.push({ deviceId: '', kind: 'on', brightness: null })">Add action</button></div>
      <p v-if="status[rule.id]">Last run: {{ status[rule.id] }}</p>
      <div class="row remove-controls"><button type="button" class="btn remove-button" @click="remove(index)">Remove automation</button></div>
      </div>
    </article>
    <div class="row automation-controls"><button type="button" class="btn add-button" @click="add">Add automation</button><button type="button" class="btn save-button" :disabled="saving" @click="save">Save all changes</button></div>
  </section>
</template>
<script setup lang="ts">
import { ref, watch } from 'vue';
import { apiGet, apiPost, apiPut } from '../services/api';
import type { DeviceDto } from '../services/home';
import { useVisibleRefresh } from '../services/visibleRefresh';
const props = defineProps<{ devices: DeviceDto[] }>();
type Action = { deviceId: string; kind: string; brightness: number | null; kelvin?: number | null; color?: string | null; message?: string | null };
type Rule = { id: string; name: string; enabled: boolean; trigger: string; time: string | null; days: number[] | null; path: string; interface: string; member: string; actions: Action[] };
const expanded = ref(new Set<string>());
const rules = ref<Rule[]>([]);
const status = ref<Record<string, string>>({});
const error = ref('');
const loadError = ref('');
const notice = ref('');
const saving = ref(false);
let edited = false;
let revision = 0;
const devicesFor = (kind: string) => props.devices.filter(d => (['toggleOutlet', 'outletOn', 'outletOff'].includes(kind) ? ['outlet', 'plug'] : ['light', 'bulb']).includes(d.deviceType.toLowerCase()));
useVisibleRefresh(async signal => {
  const requestedRevision = revision;
  try {
    const data = await apiGet<{rules: Rule[]; status: Record<string, string>}>('automations', signal);
    if (signal.aborted) return;
    status.value = data.status;
    // Last-run status is safe to update even while there are unsaved edits.
    if (!saving.value && !edited && requestedRevision === revision &&
        JSON.stringify(data.rules) !== JSON.stringify(rules.value)) {
      rules.value = data.rules;
      edited = false;
    }
    loadError.value = '';
  } catch (e) {
    if (!signal.aborted) loadError.value = e instanceof Error ? e.message : String(e);
  }
});

async function save() {
  if (saving.value) return;
  saving.value = true;
  const savedRevision = revision;
  error.value = ''; notice.value = '';
  try {
    const payload = rules.value.map(rule => ({ ...rule, actions: rule.actions.map(action => ({ ...action, brightness: action.brightness === ('' as unknown) ? null : action.brightness })) }));
    await apiPut('automations', payload);
    if (revision === savedRevision) {
      rules.value = payload;
      edited = false;
      notice.value = 'Automations saved.';
    }
  } catch (e) {
    error.value = e instanceof Error ? e.message : String(e);
  } finally {
    saving.value = false;
  }
}
async function editSchedule(id: string) {
  error.value = '';
  if (edited) { error.value = 'Save your automation changes before editing its schedule.'; return; }
  try { await apiPost(`automations/${id}/schedule`); }
  catch (e) { error.value = e instanceof Error ? e.message : String(e); }
}
function toggle(id: string) { if (expanded.value.has(id)) expanded.value.delete(id); else expanded.value.add(id); }
function add() { const id = crypto.randomUUID(); expanded.value.add(id); rules.value.push({ id, name: '', enabled: true, trigger: 'time', time: null, days: null, path: '/com/atomic/Katana', interface: 'com.atomic.Katana', member: 'Connected', actions: [{deviceId: '', kind: 'on', brightness: null}] }); }
function remove(index: number) { expanded.value.delete(rules.value[index].id); rules.value.splice(index, 1); }
watch(rules, () => {
  revision++;
  edited = true;
  notice.value = '';
}, { deep: true, flush: 'sync' });
</script>
<style scoped>
.add-button { background:#15803d; border-color:#15803d; color:#fff; font-weight:600; } .add-button:hover:not(:disabled) { background:#16a34a; border-color:#16a34a; }
.remove-button { background:#b91c1c; border-color:#b91c1c; color:#fff; font-weight:600; } .remove-button:hover:not(:disabled) { background:#dc2626; border-color:#dc2626; }
.remove-controls { justify-content:flex-end; margin-bottom:0; }
.save-button { background: #2563eb; border-color: #2563eb; color: #fff; font-weight: 600; } .save-button:hover:not(:disabled) { background: #3b82f6; border-color: #3b82f6; }
.automations { min-width: 0; max-width: 960px; margin-bottom: 32px; } .heading,.row { display:flex; align-items:center; gap:10px; flex-wrap:wrap; } .heading { margin: 0 0 12px; } .heading h2 { margin: 0; } .automation-controls { justify-content: space-between; } article { background:#1a1a1a; border:1px solid #333; border-radius:12px; margin:0 0 12px; } .automation-heading { display:flex; align-items:center; gap:8px; width:100%; padding:14px 16px; border:0; border-radius:12px; background:transparent; color:#e5e5e5; font-family:inherit; font-size:16px; font-weight:600; cursor:pointer; text-align:left; } .automation-heading:hover { color:#fff; background:#222; } .automation-heading:focus-visible { outline:2px solid #60a5fa; outline-offset:2px; } .chevron { font-family:"Material Symbols Outlined"; font-size:20px; color:#888; } .automation-name { flex:1; overflow-wrap:anywhere; } .automation-disabled { color:#888; font-size:12px; } .automation-content { border-top:1px solid #333; padding:6px 16px 16px; } .row { margin:10px 0; } label { display:flex; align-items:center; gap:5px; } input:not([type=checkbox]), select { background:#222; color:#eee; border:1px solid #555; border-radius:4px; padding:7px; } input[type=number] { width:85px; } input:not([type=checkbox]), select { max-width: 100%; min-width: 0; } .row > label { max-width: 100%; flex-wrap: wrap; } p { color:#aaa; } .error { color:#ff8585; } h3 { font-size:15px; }
</style>
