<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from 'vue';
import downloaderIcon from '../../desktop/swarm.png';
import { api } from '../services/api';
import {
  formatBytes,
  formatEta,
  formatRatio,
  formatSpeed,
  isMagnet,
  magnetLinks,
  statusLabel,
  statusTone,
} from '../modules/swarm/format';
import type {
  PreferencesRequest,
  Priority,
  SwarmState,
  TorrentDetails,
  TorrentSummary,
} from '../modules/swarm/model';

const state = ref<SwarmState>({
  torrents: [],
  stats: {
    downloadRate: 0, uploadRate: 0, downloaded: 0, uploaded: 0,
    downloading: 0, seeding: 0, paused: 0, total: 0,
  },
  preferences: {
    downloadDirectory: '', downloadLimit: 0, uploadLimit: 0,
    allowDht: true, allowLocalPeerDiscovery: true, listenPort: 0,
  },
});
const details = ref<TorrentDetails | null>(null);
const selectedId = ref<string | null>(null);
const busy = ref(false);
const notice = ref('');
const noticeError = ref(false);
const magnetText = ref('');
const magnetFolder = ref<string>();
const magnetFolderError = ref('');
const magnetDestination = computed(() => magnetFolder.value ?? state.value.preferences.downloadDirectory);
const removeData = ref(false);
const removeTarget = ref<TorrentSummary | null>(null);
const removing = ref(false);
const trackerUri = ref('');
const limits = ref({ downloadRate: 0, uploadRate: 0 });
const limitsDirty = ref(false);
const settingsDraft = ref<PreferencesRequest>({});
const magnetDialog = ref<HTMLDialogElement | null>(null);
const settingsDialog = ref<HTMLDialogElement | null>(null);
const removeDialog = ref<HTMLDialogElement | null>(null);
const fileInput = ref<HTMLInputElement | null>(null);

let pollTimer: number | undefined;
let noticeTimer: number | undefined;
let unsubscribeMagnet: (() => void) | undefined;

const selected = computed(() => state.value.torrents.find(item => item.id === selectedId.value) ?? null);

function showNotice(message: string, isError = false): void {
  notice.value = message;
  noticeError.value = isError;
  window.clearTimeout(noticeTimer);
  noticeTimer = window.setTimeout(() => { notice.value = ''; }, 4200);
}

async function refresh(): Promise<void> {
  try
  {
    state.value = await api.state();
    if (selectedId.value && !state.value.torrents.some(item => item.id === selectedId.value))
      selectedId.value = null;
    if (selectedId.value && details.value)
      details.value = await api.details(selectedId.value).catch(() => null);
  }
  catch (error)
  {
    showNotice(error instanceof Error ? error.message : 'Could not reach the ATOMIC Downloader backend.', true);
  }
}

async function loadDetails(id: string): Promise<void> {
  try
  {
    details.value = await api.details(id);
    limits.value = {
      downloadRate: (details.value?.downloadLimit ?? 0) / 1024,
      uploadRate: (details.value?.uploadLimit ?? 0) / 1024,
    };
    limitsDirty.value = false;
  }
  catch (error)
  {
    details.value = null;
    showNotice(error instanceof Error ? error.message : 'Could not load transfer details.', true);
  }
}

watch(selectedId, id => {
  details.value = null;
  if (id) void loadDetails(id);
});

async function select(item: TorrentSummary): Promise<void> {
  selectedId.value = item.id;
}

async function openTransferMenu(event: MouseEvent, torrent: TorrentSummary): Promise<void> {
  const row = event.currentTarget as HTMLButtonElement;
  const bounds = row.getBoundingClientRect();
  const x = event.button === 2 ? event.clientX : bounds.left;
  const y = event.button === 2 ? event.clientY : bounds.bottom;
  const action = ['Stopped', 'Paused', 'HashingPaused', 'Error'].includes(torrent.state)
    ? 'start'
    : torrent.state === 'Stopping' ? null : 'stop';
  try
  {
    const choice = await window.swarm.showTransferMenu(action, x, y);
    if (choice === 'delete') askRemove(torrent);
    else if (choice) await change(torrent.id, choice);
  }
  catch (error)
  {
    showNotice(error instanceof Error ? error.message : 'Could not open the transfer menu.', true);
  }
}

async function addSources(sources: string[], downloadDirectory?: string): Promise<void> {
  if (sources.length === 0) return;
  busy.value = true;
  let added = 0;
  for (const source of sources)
  {
    try
    {
      await api.add({ source, downloadDirectory });
      added += 1;
    }
    catch (error)
    {
      showNotice(error instanceof Error ? error.message : 'Could not add the transfer.', true);
    }
  }
  busy.value = false;
  if (added > 0)
  {
    await refresh();
    showNotice(added === 1 ? 'Transfer added.' : `${added} transfers added.`);
  }
}

async function addFiles(): Promise<void> {
  if (fileInput.value)
  {
    fileInput.value.value = '';
    fileInput.value.click();
    return;
  }
  try
  {
    const paths = await window.swarm?.pickTorrentFiles() ?? [];
    await addSources(paths);
  }
  catch (error)
  {
    showNotice(error instanceof Error ? error.message : 'Could not choose a torrent file.', true);
  }
}

async function onFileInput(event: Event): Promise<void> {
  const input = event.target as HTMLInputElement;
  const paths = Array.from(input.files ?? [])
    .map(file => window.swarm?.getPathForFile?.(file))
    .filter((path): path is string => Boolean(path));
  if (paths.length === 0) showNotice('Open .torrent files with the Add torrent button.', true);
  await addSources(paths);
}

async function onDrop(event: DragEvent): Promise<void> {
  const files = Array.from(event.dataTransfer?.files ?? []);
  if (files.length === 0) return;
  const paths = files
    .map(file => window.swarm?.getPathForFile?.(file))
    .filter((path): path is string => Boolean(path));
  await addSources(paths);
}

function openMagnet(link?: string): void {
  magnetText.value = link ?? '';
  magnetFolder.value = undefined;
  magnetFolderError.value = '';
  magnetDialog.value?.showModal();
}

async function pickMagnetFolder(): Promise<void> {
  magnetFolderError.value = '';
  try
  {
    const folder = await window.swarm.pickDownloadFolder(magnetDestination.value);
    if (folder) magnetFolder.value = folder;
  }
  catch (error)
  {
    magnetFolderError.value = error instanceof Error ? error.message : 'Could not choose a download folder.';
  }
}

async function addMagnets(): Promise<void> {
  const links = magnetLinks(magnetText.value);
  if (links.length === 0)
  {
    showNotice('Paste one or more magnet links.', true);
    return;
  }
  magnetDialog.value?.close();
  await addSources(links, magnetFolder.value);
  magnetText.value = '';
}

async function change(id: string, action: string): Promise<void> {
  try
  {
    await api.action(id, action);
    await refresh();
  }
  catch (error)
  {
    showNotice(error instanceof Error ? error.message : 'The transfer could not be changed.', true);
  }
}

async function changeAll(action: string): Promise<void> {
  try
  {
    await api.all(action);
    await refresh();
  }
  catch (error)
  {
    showNotice(error instanceof Error ? error.message : 'The transfers could not be changed.', true);
  }
}

function askRemove(torrent: TorrentSummary): void {
  removeTarget.value = torrent;
  removeData.value = false;
  removeDialog.value?.showModal();
}

async function removeSelected(): Promise<void> {
  const id = removeTarget.value?.id;
  if (!id || removing.value) return;
  const deleteFiles = removeData.value;
  removing.value = true;
  try
  {
    await api.remove(id, deleteFiles);
    removeDialog.value?.close();
    if (selectedId.value === id) selectedId.value = null;
    await refresh();
    showNotice(deleteFiles ? 'Transfer and files removed.' : 'Transfer removed, files kept.');
  }
  catch (error)
  {
    showNotice(error instanceof Error ? error.message : 'Could not remove the transfer.', true);
  }
  finally
  {
    removing.value = false;
  }
}

async function setPriority(index: number, priority: string): Promise<void> {
  const id = selectedId.value;
  if (!id) return;
  try
  {
    details.value = await api.priority(id, { index, priority: priority as Priority });
    await refresh();
  }
  catch (error)
  {
    showNotice(error instanceof Error ? error.message : 'Could not update the file.', true);
  }
}

async function saveLimits(): Promise<void> {
  const id = selectedId.value;
  if (!id) return;
  try
  {
    details.value = await api.limits(id, {
      downloadRate: Math.round(limits.value.downloadRate * 1024),
      uploadRate: Math.round(limits.value.uploadRate * 1024),
    });
    limitsDirty.value = false;
    await refresh();
    showNotice('Transfer limits saved.');
  }
  catch (error)
  {
    showNotice(error instanceof Error ? error.message : 'Could not save the limits.', true);
  }
}

async function addTracker(): Promise<void> {
  const id = selectedId.value;
  if (!id || !trackerUri.value.trim()) return;
  try
  {
    details.value = await api.tracker(id, { uri: trackerUri.value.trim() });
    trackerUri.value = '';
    await refresh();
    showNotice('Tracker added.');
  }
  catch (error)
  {
    showNotice(error instanceof Error ? error.message : 'Could not add the tracker.', true);
  }
}

function openSettings(): void {
  const preferences = state.value.preferences;
  settingsDraft.value = {
    downloadDirectory: preferences.downloadDirectory,
    downloadLimit: preferences.downloadLimit / 1024,
    uploadLimit: preferences.uploadLimit / 1024,
    allowDht: preferences.allowDht,
    allowLocalPeerDiscovery: preferences.allowLocalPeerDiscovery,
    listenPort: preferences.listenPort,
  };
  settingsDialog.value?.showModal();
}

async function saveSettings(): Promise<void> {
  try
  {
    state.value = await api.settings({
      ...settingsDraft.value,
      downloadLimit: Math.round((settingsDraft.value.downloadLimit ?? 0) * 1024),
      uploadLimit: Math.round((settingsDraft.value.uploadLimit ?? 0) * 1024),
    });
    settingsDialog.value?.close();
    showNotice('ATOMIC Downloader settings saved.');
  }
  catch (error)
  {
    showNotice(error instanceof Error ? error.message : 'Could not save settings.', true);
  }
}

async function openPath(path: string): Promise<void> {
  try
  {
    const failure = await window.swarm?.openPath(path);
    if (failure) showNotice(failure, true);
  }
  catch (error)
  {
    showNotice(error instanceof Error ? error.message : 'Could not open the path.', true);
  }
}

function onKeydown(event: KeyboardEvent): void {
  if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'n')
  {
    event.preventDefault();
    void addFiles();
  }
}

onMounted(async () => {
  unsubscribeMagnet = window.swarm?.onAddSources(sources => {
    const magnets = sources.filter(isMagnet);
    const files = sources.filter(source => !isMagnet(source));
    if (magnets.length) openMagnet(magnets.join('\n'));
    if (files.length) void addSources(files);
  });
  window.addEventListener('keydown', onKeydown);
  await refresh();
  pollTimer = window.setInterval(() => void refresh(), 1200);
});

onUnmounted(() => {
  window.clearInterval(pollTimer);
  window.clearTimeout(noticeTimer);
  window.removeEventListener('keydown', onKeydown);
  unsubscribeMagnet?.();
});
</script>

<template>
  <div class="swarm-app">
    <header class="app-header">
      <div class="brand">
        <img class="brand-mark" :src="downloaderIcon" alt="">
        <div>
          <h1>ATOMIC Downloader</h1>
          <p>Peer-to-peer transfers</p>
        </div>
      </div>

      <div class="live-rates" aria-label="Current transfer speeds">
        <div class="rate-chip down">
          <span class="material-symbols-outlined" aria-hidden="true">arrow_downward</span>
          <span>{{ formatSpeed(state.stats.downloadRate) }}</span>
        </div>
        <div class="rate-chip up">
          <span class="material-symbols-outlined" aria-hidden="true">arrow_upward</span>
          <span>{{ formatSpeed(state.stats.uploadRate) }}</span>
        </div>
      </div>

      <div class="header-actions">
        <button class="icon-button" title="Resume all" aria-label="Resume all" @click="changeAll('start')">
          <span class="material-symbols-outlined" aria-hidden="true">play_arrow</span>
        </button>
        <button class="icon-button" title="Pause all" aria-label="Pause all" @click="changeAll('pause')">
          <span class="material-symbols-outlined" aria-hidden="true">pause</span>
        </button>
        <button class="btn" :disabled="busy" @click="openMagnet()">
          <span class="material-symbols-outlined" aria-hidden="true">link</span>
          Magnet link
        </button>
        <button class="btn btn-primary" :disabled="busy" @click="addFiles">
          <span class="material-symbols-outlined" aria-hidden="true">add</span>
          Add torrent
        </button>
        <button class="icon-button" title="Settings" aria-label="Settings" @click="openSettings">
          <span class="material-symbols-outlined" aria-hidden="true">settings</span>
        </button>
      </div>
    </header>

    <main class="workspace">
      <section class="transfer-panel" @dragover.prevent @drop.prevent="onDrop">
        <div class="transfer-list">
          <button
            v-for="torrent in state.torrents"
            :key="torrent.id"
            class="transfer-row"
            :class="{ selected: torrent.id === selectedId }"
            @click="select(torrent)"
            @contextmenu.prevent="openTransferMenu($event, torrent)"
          >
            <span class="name-cell">
              <span class="status-dot" :class="statusTone(torrent.state)" aria-hidden="true"></span>
              <span class="name-text">
                <strong>{{ torrent.name ?? 'Fetching metadata…' }}</strong>
                <small>{{ statusLabel(torrent.state) }} · {{ formatBytes(torrent.downloaded) }} of {{ formatBytes(torrent.size) }}<template v-if="torrent.etaSeconds"> · {{ formatEta(torrent.etaSeconds) }} left</template></small>
              </span>
              <span class="row-rates">↓ {{ formatSpeed(torrent.downloadRate) }} &nbsp; ↑ {{ formatSpeed(torrent.uploadRate) }}</span>
            </span>
            <span class="progress-cell">
              <span class="progress-track"><span :style="{ width: `${torrent.progress}%` }"></span></span>
              <small>{{ torrent.progress.toFixed(torrent.progress > 0 && torrent.progress < 100 ? 1 : 0) }}%</small>
            </span>
          </button>

          <div v-if="state.torrents.length === 0" class="empty">
            <span class="material-symbols-outlined" aria-hidden="true">cloud_download</span>
            <strong>Your swarm is quiet.</strong>
            <span>Add a .torrent file or paste a magnet link to start a transfer.</span>
            <button class="btn btn-primary" :disabled="busy" @click="addFiles">Add torrent</button>
          </div>
        </div>

        <input ref="fileInput" class="visually-hidden" type="file" accept=".torrent" multiple @change="onFileInput">
      </section>

      <aside v-if="selected" class="detail-panel" aria-label="Transfer details">
        <div class="detail-head">
          <div class="detail-title">
            <span class="material-symbols-outlined" aria-hidden="true">dns</span>
            <div>
              <strong>{{ selected.name ?? 'Fetching metadata…' }}</strong>
              <small :title="selected.downloadDirectory">{{ selected.downloadDirectory }}</small>
            </div>
          </div>
          <button class="icon-button" title="Close details" aria-label="Close details" @click="selectedId = null">
            <span class="material-symbols-outlined" aria-hidden="true">close</span>
          </button>
        </div>

        <div class="detail-body">
          <div class="overview">
            <div v-if="selected.error" class="transfer-error" role="alert">
              <span class="material-symbols-outlined" aria-hidden="true">error</span>
              {{ selected.error }}
            </div>

            <div class="progress-hero">
              <div class="progress-ring" :style="{ '--value': `${selected.progress * 3.6}deg` }">
                <span>{{ selected.progress.toFixed(0) }}%</span>
              </div>
              <div>
                <strong>{{ statusLabel(selected.state) }}</strong>
                <span>{{ formatBytes(selected.downloaded) }} of {{ formatBytes(selected.size) }}</span>
                <span v-if="selected.etaSeconds" class="hint">About {{ formatEta(selected.etaSeconds) }} left</span>
              </div>
            </div>

            <dl class="facts">
              <div><dt>Download</dt><dd>{{ formatSpeed(selected.downloadRate) }}</dd></div>
              <div><dt>Upload</dt><dd>{{ formatSpeed(selected.uploadRate) }}</dd></div>
              <div><dt>Seeds / peers</dt><dd>{{ selected.seeds }} / {{ selected.peers }}</dd></div>
              <div><dt>Ratio</dt><dd>{{ formatRatio(selected.uploaded, selected.downloaded) }}</dd></div>
              <div><dt>Uploaded</dt><dd>{{ formatBytes(selected.uploaded) }}</dd></div>
              <div><dt>Added</dt><dd>{{ new Date(selected.addedAt).toLocaleString() }}</dd></div>
            </dl>

            <div class="detail-actions">
              <button v-if="selected.state !== 'Seeding'" class="btn btn-primary" @click="change(selected.id, 'start')">
                <span class="material-symbols-outlined" aria-hidden="true">play_arrow</span> Resume
              </button>
              <button v-else class="btn" @click="change(selected.id, 'start')">
                <span class="material-symbols-outlined" aria-hidden="true">bolt</span> Keep seeding
              </button>
              <button class="btn" @click="change(selected.id, 'pause')">
                <span class="material-symbols-outlined" aria-hidden="true">pause</span> Pause
              </button>
              <button class="btn" @click="change(selected.id, 'recheck')">
                <span class="material-symbols-outlined" aria-hidden="true">fact_check</span> Check files
              </button>
              <button class="btn btn-danger" @click="askRemove(selected)">
                <span class="material-symbols-outlined" aria-hidden="true">delete</span> Remove
              </button>
              <button class="btn btn-quiet" @click="openPath(selected.downloadDirectory)">
                <span class="material-symbols-outlined" aria-hidden="true">folder_open</span> Open folder
              </button>
            </div>

            <section class="limit-box">
              <h3>Speed limits <small>0 = unlimited, in KB/s</small></h3>
              <div class="limit-fields">
                <label>Down <input v-model.number="limits.downloadRate" type="number" min="0" step="any" @input="limitsDirty = true"></label>
                <label>Up <input v-model.number="limits.uploadRate" type="number" min="0" step="any" @input="limitsDirty = true"></label>
                <button class="btn" :disabled="!limitsDirty" @click="saveLimits">Save</button>
              </div>
            </section>
          </div>

          <details class="details-section files">
            <summary>Files</summary>
            <p v-if="!details" class="hint">Loading files…</p>
            <template v-else-if="details.files.length">
              <div class="file-hint">Deselect files you do not want. Off means their pieces are skipped.</div>
              <div v-for="file in details.files" :key="file.index" class="file-row">
                <span class="file-name" :title="file.path">{{ file.path }}</span>
                <span class="file-size">{{ formatBytes(file.length) }}</span>
                <span class="file-progress">{{ file.progress.toFixed(0) }}%</span>
                <select
                  :value="file.priority"
                  :aria-label="`Priority for ${file.path}`"
                  @change="setPriority(file.index, ($event.target as HTMLSelectElement).value)"
                >
                  <option value="off">Off</option>
                  <option value="low">Low</option>
                  <option value="normal">Normal</option>
                  <option value="high">High</option>
                </select>
              </div>
            </template>
            <p v-else class="hint">Metadata has not arrived yet. Files appear once the magnet has resolved.</p>
          </details>

          <details class="details-section trackers">
            <summary>Trackers</summary>
            <p v-if="!details" class="hint">Loading trackers…</p>
            <template v-else>
              <div v-for="tracker in details.trackers" :key="tracker.uri" class="tracker-row">
                <span class="status-dot" :class="tracker.status === 'Connecting' ? 'idle' : 'up'" aria-hidden="true"></span>
                <div>
                  <strong :title="tracker.uri">{{ tracker.uri }}</strong>
                  <small>{{ tracker.status }}{{ tracker.message ? ` · ${tracker.message}` : '' }}</small>
                </div>
              </div>
              <p v-if="details.trackers.length === 0" class="hint">No trackers. DHT and local peer discovery can still find peers.</p>
              <div class="add-tracker">
                <input v-model="trackerUri" placeholder="http://…/announce or udp://…" aria-label="Tracker URL" @keyup.enter="addTracker">
                <button class="btn" :disabled="!trackerUri.trim()" @click="addTracker">Add</button>
              </div>
            </template>
          </details>
        </div>
      </aside>
    </main>

    <dialog ref="magnetDialog" aria-labelledby="magnet-title">
      <form method="dialog" class="dialog-form" @submit.prevent="addMagnets">
        <h2 id="magnet-title">Add magnet links</h2>
        <p class="hint">One link per line. Metadata arrives from peers after you add it.</p>
        <textarea v-model="magnetText" rows="5" placeholder="magnet:?xt=urn:btih:…" aria-label="Magnet links"></textarea>
        <div class="field">
          <label for="magnet-folder">Download folder</label>
          <div class="field-row folder-picker">
            <input id="magnet-folder" :value="magnetDestination" placeholder="Default download folder" readonly>
            <button class="btn" type="button" @click="pickMagnetFolder">Browse…</button>
          </div>
          <small v-if="magnetFolderError" role="alert">{{ magnetFolderError }}</small>
        </div>
        <div class="dialog-actions">
          <button class="btn" type="button" @click="magnetDialog?.close()">Cancel</button>
          <button class="btn btn-primary" type="submit" :disabled="busy">Add transfers</button>
        </div>
      </form>
    </dialog>

    <dialog ref="settingsDialog" aria-labelledby="settings-title">
      <form method="dialog" class="dialog-form" @submit.prevent="saveSettings">
        <h2 id="settings-title">ATOMIC Downloader settings</h2>
        <label class="field">Download folder
          <input v-model="settingsDraft.downloadDirectory" type="text" spellcheck="false">
        </label>
        <div class="field-row">
          <label class="field">Download limit (KB/s)
            <input v-model.number="settingsDraft.downloadLimit" type="number" min="0" step="any">
          </label>
          <label class="field">Upload limit (KB/s)
            <input v-model.number="settingsDraft.uploadLimit" type="number" min="0" step="any">
          </label>
        </div>
        <label class="field">Listen port <small>0 chooses a random port</small>
          <input v-model.number="settingsDraft.listenPort" type="number" min="0" max="65535">
        </label>
        <label class="check"><input v-model="settingsDraft.allowDht" type="checkbox"> Allow DHT peers</label>
        <label class="check"><input v-model="settingsDraft.allowLocalPeerDiscovery" type="checkbox"> Allow local peer discovery</label>
        <div class="dialog-actions">
          <button class="btn" type="button" @click="settingsDialog?.close()">Cancel</button>
          <button class="btn btn-primary" type="submit">Save settings</button>
        </div>
      </form>
    </dialog>

    <dialog ref="removeDialog" aria-labelledby="remove-title" @cancel="removing && $event.preventDefault()">
      <form method="dialog" class="dialog-form" @submit.prevent="removeSelected">
        <h2 id="remove-title">Remove this transfer?</h2>
        <p v-if="removeTarget?.name" class="hint">{{ removeTarget.name }}</p>
        <p class="hint">The torrent itself is always removed from ATOMIC Downloader.</p>
        <label class="check"><input v-model="removeData" type="checkbox" :disabled="removing"> Also delete downloaded files from disk</label>
        <div class="dialog-actions">
          <button class="btn" type="button" :disabled="removing" @click="removeDialog?.close()">Cancel</button>
          <button class="btn btn-danger" type="submit" :disabled="removing">Remove transfer</button>
        </div>
      </form>
    </dialog>

    <div v-if="notice" class="toast" :class="{ error: noticeError }" role="status">{{ notice }}</div>
  </div>
</template>

<style scoped>
.swarm-app { height: 100%; display: flex; flex-direction: column; min-width: 0; background: var(--bg); }

.app-header {
  display: flex; align-items: center; gap: 22px; flex-wrap: wrap;
  padding: 14px 18px 12px; border-bottom: 1px solid var(--border); background: var(--bg-raised);
}
.brand { display: flex; align-items: center; gap: 12px; }
.brand-mark { width: 42px; height: 42px; flex: none; }
.brand h1 { margin: 0; font-size: 20px; letter-spacing: .01em; color: var(--text-strong); }
.brand p { margin: 2px 0 0; font-size: 11px; color: var(--text-muted); letter-spacing: .06em; text-transform: uppercase; }
.live-rates { display: flex; gap: 8px; margin-left: auto; }
.rate-chip {
  display: flex; align-items: center; gap: 6px; padding: 6px 11px; min-width: 104px;
  border: 1px solid var(--border); border-radius: 999px; background: var(--surface-card);
  font-family: var(--font-mono); font-size: 12px;
}
.rate-chip .material-symbols-outlined { font-size: 17px; }
.rate-chip.down { color: var(--swarm-accent-bright); }
.rate-chip.up { color: var(--success); }
.header-actions { display: flex; align-items: center; gap: 8px; }

.workspace { display: flex; flex: 1; min-height: 0; }
.transfer-panel { display: flex; flex-direction: column; flex: 1; min-width: 0; }
.transfer-list { flex: 1; overflow-y: auto; padding: 20px; }
.transfer-row {
  display: flex; flex-direction: column; gap: 12px; width: 100%; min-height: 92px; margin-bottom: 8px;
  padding: 15px 17px; border: 1px solid var(--border); border-radius: 9px; text-align: left;
  background: var(--surface-card); color: var(--text); transition: background .12s, border-color .12s;
}
.transfer-row:hover { background: var(--surface-hover); }
.transfer-row.selected { background: var(--swarm-accent-soft); border-color: var(--swarm-accent-edge); }
.name-cell { display: flex; align-items: center; gap: 12px; width: 100%; min-width: 0; }
.status-dot { flex: none; width: 8px; height: 8px; border-radius: 50%; background: var(--text-muted); }
.status-dot.down { background: var(--swarm-accent); box-shadow: 0 0 0 3px var(--swarm-accent-soft); }
.status-dot.up { background: var(--success); box-shadow: 0 0 0 3px #8ddab520; }
.status-dot.error { background: var(--danger-text); }
.name-text { display: flex; flex-direction: column; gap: 3px; min-width: 0; }
.row-rates { margin-left: auto; flex: none; color: var(--text-secondary); font-family: var(--font-mono); font-size: 11px; }
.name-text strong { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-size: 13px; font-weight: 600; }
.name-text small, .progress-cell small { color: var(--text-muted); font-size: 11px; }
.progress-cell { display: flex; align-items: center; gap: 10px; width: 100%; }
.progress-track { flex: 1; height: 5px; border-radius: 4px; background: var(--surface-input); overflow: hidden; }
.progress-track span { display: block; height: 100%; border-radius: inherit; background: linear-gradient(90deg, var(--swarm-accent), var(--swarm-accent-bright)); }
.empty { display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 10px; height: 100%; min-height: 240px; color: var(--text-muted); text-align: center; }
.empty .material-symbols-outlined { font-size: 46px; color: var(--swarm-accent-edge); }
.empty strong { color: var(--text-strong); font-size: 15px; }
.visually-hidden { position: absolute; width: 1px; height: 1px; opacity: 0; pointer-events: none; }

.detail-panel {
  display: flex; flex-direction: column; width: 380px; flex: none; min-height: 0;
  border-left: 1px solid var(--border); background: var(--surface-card);
}
.detail-head { display: flex; align-items: flex-start; gap: 8px; padding: 14px 14px 10px; }
.detail-title { display: flex; gap: 10px; min-width: 0; flex: 1; }
.detail-title > .material-symbols-outlined { color: var(--swarm-accent); }
.detail-title div { display: flex; flex-direction: column; min-width: 0; gap: 3px; }
.detail-title strong { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-size: 14px; }
.detail-title small { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; color: var(--text-muted); font-size: 11px; }
.detail-body { flex: 1; overflow-y: auto; padding: 14px; }
.details-section { margin-top: 16px; padding-top: 14px; border-top: 1px solid var(--border); }
.details-section summary { cursor: pointer; color: var(--text-strong); font-size: 13px; font-weight: 600; margin-bottom: 10px; }
.transfer-error { display: flex; gap: 8px; margin-bottom: 12px; padding: 9px; border: 1px solid var(--danger-border); border-radius: 7px; background: var(--danger-bg); color: var(--danger-text); font-size: 12px; }
.transfer-error .material-symbols-outlined { font-size: 18px; }
.progress-hero { display: flex; align-items: center; gap: 15px; padding: 12px; border: 1px solid var(--border); border-radius: var(--radius); background: var(--bg-raised); }
.progress-ring { display: grid; place-items: center; flex: none; width: 64px; height: 64px; border-radius: 50%; background: conic-gradient(var(--swarm-accent) var(--value), var(--surface-input) 0); }
.progress-ring span { display: grid; place-items: center; width: 52px; height: 52px; border-radius: 50%; background: var(--bg-raised); font-family: var(--font-mono); font-size: 13px; }
.progress-hero > div:last-child { display: flex; flex-direction: column; gap: 3px; min-width: 0; }
.progress-hero strong { font-size: 14px; }
.progress-hero span { color: var(--text-secondary); font-size: 12px; }
.facts { display: grid; grid-template-columns: 1fr 1fr; gap: 1px; margin: 14px 0; background: var(--border); border: 1px solid var(--border); border-radius: var(--radius); overflow: hidden; }
.facts div { padding: 9px 11px; background: var(--surface-card); }
.facts dt { color: var(--text-muted); font-size: 10px; text-transform: uppercase; letter-spacing: .05em; }
.facts dd { margin: 4px 0 0; font-family: var(--font-mono); font-size: 12px; color: var(--text-strong); }
.detail-actions { display: flex; flex-wrap: wrap; gap: 6px; }
.detail-actions .btn { flex: 1 1 auto; font-size: 11px; padding: 6px 9px; }
.limit-box { margin-top: 18px; padding-top: 14px; border-top: 1px solid var(--border); }
.limit-box h3 { margin: 0 0 10px; font-size: 13px; }
.limit-box h3 small { display: block; margin-top: 3px; color: var(--text-muted); font-size: 11px; font-weight: 400; }
.limit-fields { display: flex; align-items: flex-end; gap: 7px; }
.limit-fields label { display: flex; flex-direction: column; gap: 4px; flex: 1; color: var(--text-muted); font-size: 11px; }
.limit-fields input { width: 100%; min-height: 32px; font-family: var(--font-mono); }
.file-hint { margin: 0 0 10px; font-size: 11px; color: var(--text-muted); }
.file-row { display: grid; grid-template-columns: minmax(0, 1fr) 68px 42px 78px; gap: 6px; align-items: center; padding: 7px 0; border-bottom: 1px solid var(--border); font-size: 11px; }
.file-name { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.file-size, .file-progress { font-family: var(--font-mono); color: var(--text-muted); text-align: right; }
.file-row select { min-height: 28px; padding: 3px 5px; font-size: 11px; }
.tracker-row { display: flex; gap: 9px; padding: 9px 0; border-bottom: 1px solid var(--border); }
.tracker-row > div { display: flex; flex-direction: column; gap: 3px; min-width: 0; }
.tracker-row strong { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-family: var(--font-mono); font-size: 11px; }
.tracker-row small { color: var(--text-muted); font-size: 10px; }
.add-tracker { display: flex; gap: 6px; margin-top: 14px; }
.add-tracker input { flex: 1; min-width: 0; font-size: 11px; }

.dialog-form { display: flex; flex-direction: column; gap: 12px; width: min(480px, 90vw); padding: 20px; }
.dialog-form h2 { margin: 0; font-size: 17px; color: var(--text-strong); }
.dialog-form textarea { width: 100%; resize: vertical; font-family: var(--font-mono); font-size: 12px; }
.dialog-form .hint { margin: -6px 0 0; }
.field { display: flex; flex-direction: column; gap: 5px; font-size: 12px; color: var(--text-secondary); }
.field small { color: var(--text-muted); font-size: 10px; }
.field-row { display: flex; gap: 10px; }
.field-row .field { flex: 1; }
.folder-picker input { flex: 1; min-width: 0; }
.check { display: flex; align-items: center; gap: 9px; font-size: 12px; color: var(--text-secondary); }
.check input { min-height: 0; width: 16px; height: 16px; accent-color: var(--swarm-accent); }
.dialog-actions { display: flex; justify-content: flex-end; gap: 8px; margin-top: 4px; }

.toast { position: fixed; right: 20px; bottom: 48px; z-index: 10; max-width: 420px; padding: 11px 15px; border: 1px solid var(--swarm-accent-edge); border-radius: 9px; background: var(--surface-overlay); color: var(--text-strong); font-size: 12px; box-shadow: 0 12px 40px #0008; }
.toast.error { border-color: var(--danger-border); color: var(--danger-text); }

@media (max-width: 1100px) {
  .detail-panel { width: 330px; }
}

@media (max-width: 780px) {
  .detail-panel { position: absolute; inset: 0 0 0 auto; width: min(380px, 100%); z-index: 2; box-shadow: -12px 0 35px #0008; }
  .workspace { position: relative; }
  .live-rates { display: none; }
  .row-rates { display: none; }
}
</style>
