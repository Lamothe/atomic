<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, reactive, ref, shallowRef, watch } from 'vue';
import appIcon from '../desktop/atomic-slicer.png';
import { defaultSettings, layerHeights, machine, materials, maxStlBytes, maxTriangles } from '../machine.mjs';
import { createPart, findBase, printVertices, resetPart, rotatePart, type Axis, type Part } from './model.ts';
import { autoFit, plateIssues } from './layout.ts';
import { createViewport, type View } from './viewport.ts';

const parts = shallowRef<Part[]>([]);
const selectedId = ref<number | null>(null);
const selected = computed(() => parts.value.find(part => part.id === selectedId.value));
const issues = computed(() => plateIssues(parts.value));
const triangles = computed(() => parts.value.reduce((total, part) => total + part.triangles, 0));
const settings = reactive<SliceSettings>({ ...defaultSettings });
const material = computed(() => materials[settings.material]);
const validSettings = computed(() => Number.isInteger(settings.infill) && settings.infill >= 0 && settings.infill <= 100);
const canExport = computed(() => parts.value.length > 0 && !issues.value.size && validSettings.value && !busy.value);
const axes: Axis[] = ['X', 'Y', 'Z'];
const step = ref(15);
const viewMode = ref<View>('perspective');
const showVolume = ref(false);
const fileInput = ref<HTMLInputElement>();
const viewportHost = ref<HTMLElement>();
const viewportError = ref(false);
const loading = ref(false);
const exporting = ref(false);
const phase = ref('');
const busy = computed(() => loading.value || exporting.value);
const dragDepth = ref(0);
const message = ref({ text: '', error: false });
let nextId = 1;
let viewport: ReturnType<typeof createViewport> | undefined;
let disconnectProgress: (() => void) | undefined;

const formatSize = (part: Part) => part.bounds.size.toArray().map(value => value.toFixed(1)).join(' × ');
const plural = (count: number, word: string) => `${count} ${word}${count === 1 ? '' : 's'}`;
const setMessage = (text = '', error = false) => { message.value = { text, error }; };
const pickFiles = () => { if (!busy.value) fileInput.value?.click(); };
const cancelExport = () => { void window.slicer.cancelExport(); };

async function importFiles(files: File[]) {
  if (busy.value || !files.length) return;
  loading.value = true;
  setMessage();
  const imported: Part[] = [];
  const failures: string[] = [];
  let count = triangles.value;
  try {
    for (const file of files) {
      try {
        if (!/\.stl$/i.test(file.name)) throw new Error('Choose an STL file.');
        if (file.size > maxStlBytes) throw new Error('The file exceeds 128 MB.');
        if (parts.value.length + imported.length >= 100) throw new Error('The plate is limited to 100 parts.');
        const part = createPart(await file.arrayBuffer(), file.name.replace(/\.stl$/i, ''), nextId);
        if (count + part.triangles > maxTriangles) {
          part.geometry.dispose();
          throw new Error('The plate exceeds 2 million triangles.');
        }
        nextId++;
        count += part.triangles;
        imported.push(part);
      } catch (error) {
        failures.push(`${file.name} · ${(error as Error).message}`);
      }
    }
    if (imported.length) {
      const wasEmpty = !parts.value.length;
      selectedId.value = imported[0].id;
      parts.value = autoFit([...parts.value, ...imported]);
      if (wasEmpty) viewport?.frame();
    }
    if (failures.length) setMessage(failures[0] + (failures.length > 1 ? ` (+${failures.length - 1} more)` : ''), true);
  } finally {
    loading.value = false;
  }
}

function onFiles(event: Event) {
  const input = event.target as HTMLInputElement;
  void importFiles(Array.from(input.files ?? []));
  input.value = '';
}

function fileDrag(event: DragEvent) {
  return event.dataTransfer?.types.includes('Files');
}

function drop(event: DragEvent) {
  dragDepth.value = 0;
  void importFiles(Array.from(event.dataTransfer?.files ?? []));
}

function arrange() {
  if (!parts.value.length || busy.value) return;
  parts.value = autoFit(parts.value);
  setMessage();
}

function editPart(part: Part) {
  parts.value = parts.value.map(model => model.id === part.id ? part : model);
  setMessage();
}

function turn(axis: Axis, direction: number) {
  if (selected.value && !busy.value) editPart(rotatePart(selected.value, axis, direction * step.value));
}

function layFlat() {
  if (!selected.value || busy.value) return;
  const flat = findBase(selected.value);
  if (!flat) {
    setMessage('No flat base that fits was found. Rotate the part manually, then run Auto-fit.', true);
    return;
  }
  editPart(flat);
  if (issues.value.has(flat.id)) arrange();
}

function remove(id: number) {
  if (busy.value) return;
  const index = parts.value.findIndex(part => part.id === id);
  if (index < 0) return;
  const remaining = parts.value.filter(part => part.id !== id);
  if (selectedId.value === id) selectedId.value = remaining[Math.min(index, remaining.length - 1)]?.id ?? null;
  parts.value[index].geometry.dispose();
  parts.value = remaining;
  setMessage();
}

function setView(next: View) {
  viewMode.value = next;
  viewport?.setView(next);
}

async function exportGcode() {
  if (!canExport.value) return;
  exporting.value = true;
  phase.value = 'Preparing the plate…';
  setMessage();
  try {
    const result = await window.slicer.exportGcode({
      meshes: parts.value.map(printVertices),
      settings: { ...settings },
      name: parts.value.length === 1 ? parts.value[0].name : 'Ender-5 Pro plate',
    });
    if (result.error) setMessage(result.error, true);
    else if (result.filename) setMessage(`Saved ${result.filename} · ${plural(result.layers ?? 0, 'layer')}`);
  } catch (error) {
    setMessage((error as Error).message, true);
  } finally {
    exporting.value = false;
  }
}

function keyboard(event: KeyboardEvent) {
  if (event.key.toLowerCase() === 'o' && (event.ctrlKey || event.metaKey) && !event.altKey) {
    event.preventDefault();
    pickFiles();
  } else if (event.key === 'Delete' && selectedId.value !== null &&
      (event.target === document.body || viewportHost.value?.contains(event.target as Node))) {
    remove(selectedId.value);
  }
}

watch([parts, selectedId, issues], () => viewport?.sync(parts.value, selectedId.value, issues.value), { flush: 'sync' });
watch(showVolume, value => viewport?.showVolume(value));
watch(settings, () => { if (message.value.text.startsWith('Saved ')) setMessage(); });

onMounted(() => {
  try {
    viewport = createViewport(viewportHost.value!, id => { if (!busy.value) selectedId.value = id; });
  } catch {
    viewportError.value = true;
  }
  disconnectProgress = window.slicer?.onProgress(value => { phase.value = value; });
  window.addEventListener('keydown', keyboard);
});
onBeforeUnmount(() => {
  disconnectProgress?.();
  viewport?.dispose();
  for (const part of parts.value) part.geometry.dispose();
  window.removeEventListener('keydown', keyboard);
});
</script>

<template>
  <div class="app-shell"
    @dragenter.prevent="event => { if (fileDrag(event)) dragDepth++ }"
    @dragover.prevent
    @dragleave.prevent="dragDepth = Math.max(0, dragDepth - 1)"
    @drop.prevent="drop">
    <header class="top-bar">
      <div class="brand">
        <img class="brand-mark" :src="appIcon" alt="" />
        <h1>ATOMIC <span>Slicer</span></h1>
      </div>
      <div class="header-actions">
        <input ref="fileInput" type="file" accept=".stl" multiple hidden @change="onFiles" />
        <button class="button open-button" title="Add STL files (Ctrl+O)" :disabled="busy" @click="pickFiles">
          <span class="material-symbols-outlined" aria-hidden="true">create_new_folder</span>
          Add STL
        </button>
        <button v-if="exporting" class="button" @click="cancelExport">
          <span class="material-symbols-outlined" aria-hidden="true">close</span>
          Cancel
        </button>
        <button v-else class="button primary" :disabled="!canExport" @click="exportGcode">
          <span class="material-symbols-outlined" aria-hidden="true">download</span>
          Export G-code
        </button>
      </div>
    </header>

    <main class="workbench">
      <aside class="left panel" aria-label="Parts and orientation">
        <section class="parts-section">
          <div class="section-heading">
            <h2>Parts</h2><span class="part-count">{{ parts.length }}</span>
          </div>
          <ul v-if="parts.length" class="parts-list">
            <li v-for="part in parts" :key="part.id" class="part-row" :class="{ selected: part.id === selectedId, invalid: issues.has(part.id) }">
              <button class="part-select" :aria-pressed="part.id === selectedId" :title="part.name" :disabled="busy" @click="selectedId = part.id">
                <span class="part-mark" :style="{ color: part.color }">
                  <span class="material-symbols-outlined" aria-hidden="true">deployed_code</span>
                </span>
                <span class="part-details">
                  <span class="part-name">{{ part.name }}</span>
                  <span v-if="issues.has(part.id)" class="part-warning">{{ issues.get(part.id) }}</span>
                  <span v-else class="part-size">{{ formatSize(part) }} mm</span>
                </span>
              </button>
              <button class="icon-button remove-button" :title="'Remove ' + part.name" :aria-label="'Remove ' + part.name"
                :disabled="busy" @click="remove(part.id)">
                <span class="material-symbols-outlined" aria-hidden="true">close</span>
              </button>
            </li>
          </ul>
          <div v-else class="empty-list">STL files you add will appear here.</div>
          <button class="button fit-button" :disabled="!parts.length || busy" @click="arrange">
            <span class="material-symbols-outlined" aria-hidden="true">space_dashboard</span>
            Auto-fit
          </button>
        </section>

        <section class="orientation-section">
          <div class="section-heading"><h2>Orientation</h2></div>
          <template v-if="selected">
            <p class="selection-name" :title="selected.name">{{ selected.name }}</p>
            <div class="angle-row">
              <label for="angle">Rotation step</label>
              <select id="angle" v-model.number="step" :disabled="busy">
                <option v-for="amount in [5, 15, 45, 90]" :key="amount" :value="amount">{{ amount }}°</option>
              </select>
            </div>
            <div v-for="axis in axes" :key="axis" class="axis-row">
              <span :class="'axis-' + axis.toLowerCase()">{{ axis }}</span>
              <button type="button" class="button turn-button" :aria-label="`Rotate ${axis} minus ${step} degrees`"
                :disabled="busy" @click="turn(axis, -1)">−{{ step }}°</button>
              <button type="button" class="button turn-button" :aria-label="`Rotate ${axis} plus ${step} degrees`"
                :disabled="busy" @click="turn(axis, 1)">+{{ step }}°</button>
            </div>
            <button class="button find-button" :disabled="busy" @click="layFlat">
              <span class="material-symbols-outlined" aria-hidden="true">vertical_align_bottom</span>
              Find flat base
            </button>
            <button class="text-button" :disabled="busy" @click="editPart(resetPart(selected))">Reset rotation</button>
          </template>
          <p v-else class="empty-list">Select a part to rotate it or find a flat base.</p>
        </section>
      </aside>

      <section class="build-area" aria-label="Build plate">
        <div ref="viewportHost" class="viewport"></div>
        <div class="viewport-top">
          <div class="view-title">
            <h2>Build plate</h2>
            <span>{{ machine.width }} × {{ machine.depth }} mm</span>
          </div>
          <div v-if="!viewportError" class="view-controls">
            <div class="view-switch" role="group" aria-label="Camera angle">
              <button title="Perspective view" :class="{ active: viewMode === 'perspective' }"
                :aria-pressed="viewMode === 'perspective'" @click="setView('perspective')">3D</button>
              <button title="Orthographic top view" :class="{ active: viewMode === 'top' }"
                :aria-pressed="viewMode === 'top'" @click="setView('top')">Top</button>
              <button title="Orthographic underside view" :class="{ active: viewMode === 'bottom' }"
                :aria-pressed="viewMode === 'bottom'" @click="setView('bottom')">Bottom</button>
            </div>
            <button class="icon-button view-icon" title="Frame build plate" aria-label="Frame build plate" @click="viewport?.frame()">
              <span class="material-symbols-outlined" aria-hidden="true">center_focus_weak</span>
            </button>
            <button class="icon-button view-icon" :class="{ active: showVolume }" :aria-pressed="showVolume"
              title="Show build volume" aria-label="Show build volume" @click="showVolume = !showVolume">
              <span class="material-symbols-outlined" aria-hidden="true">view_in_ar</span>
            </button>
          </div>
        </div>
        <div v-if="viewportError" class="preview-error">The 3D preview requires WebGL 2. You can still arrange and export from the parts list.</div>
        <div v-if="!parts.length && !loading" class="drop-card">
          <span class="material-symbols-outlined drop-icon" aria-hidden="true">upload_file</span>
          <div><strong>Drop STL files here</strong><span>Add one or several parts</span></div>
          <button class="button" @click="pickFiles">Browse</button>
        </div>
        <div v-if="!viewportError" class="view-hints">
          <span><span class="material-symbols-outlined" aria-hidden="true">mouse</span> Drag to orbit</span>
          <span>Right drag to pan</span>
          <span>Scroll to zoom</span>
        </div>
        <div v-if="dragDepth && !busy" class="drop-target"><span>Drop STL files to add them</span></div>
      </section>

      <aside class="right panel" aria-label="Printer and print settings">
        <section class="printer-section">
          <div class="section-heading"><h2>Printer</h2></div>
          <div class="printer-card">
            <span class="material-symbols-outlined printer-icon" aria-hidden="true">print</span>
            <div><strong>Ender-5 Pro</strong><span>Creality · Marlin</span></div>
          </div>
          <dl class="machine-specs">
            <div><dt>Build volume</dt><dd>{{ machine.width }} × {{ machine.depth }} × {{ machine.height }} mm</dd></div>
            <div><dt>Nozzle</dt><dd>{{ machine.nozzle.toFixed(2) }} mm</dd></div>
          </dl>
        </section>
        <section class="print-section">
          <div class="section-heading"><h2>Print settings</h2></div>
          <label for="material">Material</label>
          <select id="material" v-model="settings.material" :disabled="busy">
            <option v-for="(_preset, name) in materials" :key="name" :value="name">{{ name }}</option>
          </select>
          <div class="temperatures" aria-label="Preset temperatures">
            <span title="Nozzle temperature"><span class="material-symbols-outlined" aria-hidden="true">thermostat</span> {{ material.nozzle }} °C</span>
            <span title="Bed temperature"><span class="material-symbols-outlined" aria-hidden="true">heat</span> {{ material.bed }} °C</span>
          </div>
          <label for="layer-height">Layer height</label>
          <select id="layer-height" v-model.number="settings.layerHeight" :disabled="busy">
            <option v-for="height in layerHeights" :key="height" :value="height">{{ height.toFixed(2) }} mm</option>
          </select>
          <label for="infill">Infill</label>
          <div class="number-field">
            <input id="infill" v-model.number="settings.infill" :aria-invalid="!validSettings" type="number" min="0" max="100" step="1" :disabled="busy" />
            <span>%</span>
          </div>
          <p v-if="!validSettings" class="field-error">Enter a whole number from 0 to 100.</p>
        </section>
      </aside>
    </main>

    <footer class="status-bar">
      <div v-if="exporting || loading" class="status-message" role="status">
        <span class="spinner" aria-hidden="true"></span>{{ exporting ? phase : 'Loading STL files…' }}
      </div>
      <div v-else-if="message.text" class="status-message" :class="{ error: message.error }" :title="message.text" role="status">
        <span class="material-symbols-outlined" aria-hidden="true">{{ message.error ? 'error' : 'check_circle' }}</span><span>{{ message.text }}</span>
      </div>
      <div v-else-if="issues.size" class="status-message error" role="status">
        <span class="material-symbols-outlined" aria-hidden="true">warning</span><span>{{ plural(issues.size, 'part') }} need{{ issues.size === 1 ? 's' : '' }} placement changes</span>
      </div>
      <div v-else class="status-message" role="status">
        <span class="status-dot" :class="{ ready: parts.length && validSettings }"></span>
        {{ parts.length ? (validSettings ? 'Ready to export' : 'Check print settings') : 'Build plate empty' }}
      </div>
      <span class="status-count">{{ plural(parts.length, 'part') }}<template v-if="triangles"> <span>·</span> {{ triangles.toLocaleString() }} triangles</template></span>
    </footer>
  </div>
</template>
