<template>
  <div class="atomic-home">
    <div
      v-if="error || loadError"
      class="error"
    >
      {{ error || loadError }}
    </div>

    <div class="home-columns">
      <section class="rooms-column" aria-labelledby="rooms-heading">
        <div class="rooms-heading">
          <h2 id="rooms-heading">Rooms &amp; devices</h2>
          <button class="btn" :disabled="loading || pairingState === 'waiting'" @click="refreshManually">
            {{ loading ? "Loading…" : "Refresh" }}
          </button>
        </div>

    <!-- Pairing UI -->
    <div
      v-if="!loading && !isPaired && !loadError"
      class="pairing-card"
    >
      <div class="pairing-icon">hub</div>
      <h2>Dirigera Hub Not Paired</h2>
      <p class="pairing-text">
        Connect to your IKEA Dirigera hub to control your smart home devices.
      </p>

      <div
        v-if="pairingState === 'idle'"
        class="pairing-actions"
      >
        <button
          class="btn pair-btn"
          @click="startPairingFlow"
        >
          Start Pairing
        </button>
      </div>

      <div
        v-else-if="pairingState === 'waiting'"
        class="pairing-actions"
      >
        <div class="pairing-instruction">
          Press the
          <strong>action button</strong>
          on your Dirigera hub now.
        </div>
        <div class="pairing-spinner" />
        <div class="pairing-status">Waiting for hub… ({{ pairingAttempts }})</div>
      </div>

      <div
        v-else-if="pairingState === 'success'"
        class="pairing-actions"
      >
        <div class="pairing-success">Pairing complete! Loading devices…</div>
      </div>
    </div>

    <div
      v-if="!loading && isPaired && devices.length === 0 && !error && !loadError"
      class="status"
    >
      No devices found. Check that your Dirigera hub is online.
    </div>

    <!-- Devices grouped by room -->
    <div
      v-for="group in groupedDevices"
      :key="group.room"
      class="room-group"
      :class="{ 'room-group--expanded': isRoomExpanded(group.room) }"
    >
      <div
        class="room-header"
        :class="{ 'room-header--expanded': isRoomExpanded(group.room) }"
      >
        <button
          class="room-header-btn"
          @click="toggleRoomCollapse(group.room)"
        >
          <span class="room-chevron">{{
            isRoomExpanded(group.room) ? "expand_more" : "chevron_right"
          }}</span>
          <span class="room-heading">{{ group.room }}</span>
          <span
            v-for="sensor in group.sensors"
            :key="sensor.id"
            class="room-sensor-readings"
          >
            <span v-if="sensor.currentTemperature != null"
                  class="room-sensor-reading"
            >
              <span class="sensor-icon-inline">thermostat</span>
              {{ sensor.currentTemperature.toFixed(1) }}°C
            </span>
            <span v-if="sensor.currentHumidity != null"
                  class="room-sensor-reading"
            >
              <span class="sensor-icon-inline">humidity_percentage</span>
              {{ Math.round(sensor.currentHumidity) }}%
            </span>
          </span>
          <span class="room-count">{{ group.devices.length }}</span>
        </button>
        <select
          v-if="group.lights.length > 0"
          class="room-level-select"
          :value="roomLevel(group.lights)"
          @click.stop
          @change="setRoomLevel(group.lights, ($event.target as HTMLSelectElement).value)"
        >
          <option value="off">Off</option>
          <option value="25">25%</option>
          <option value="50">50%</option>
          <option value="75">75%</option>
          <option value="100">100%</option>
        </select>
      </div>

      <div v-if="isRoomExpanded(group.room)">
        <!-- Device cards -->
        <div
          v-if="group.lights.length > 0 || group.outlets.length > 0"
          class="device-grid"
        >
          <div
            v-for="device in group.lights"
            :key="device.id"
            class="device-card"
            :class="{ expanded: isDeviceExpanded(device.id) }"
          >
            <button
              class="device-card-header"
              @click="toggleDeviceExpand(device.id)"
            >
              <span
                class="power-dot"
                :class="{ on: lightStates[device.id]?.isOn }"
                @click.stop="doToggle(device.id)"
              />
              <span class="device-name">{{ device.name }}</span>
              <span class="expand-icon">{{
                isDeviceExpanded(device.id) ? "expand_less" : "expand_more"
              }}</span>
            </button>

            <div
              v-if="isDeviceExpanded(device.id) && lightStates[device.id]"
              class="light-controls"
            >
              <div class="control-row">
                <button
                  class="btn power-btn"
                  :class="{ on: lightStates[device.id].isOn }"
                  :disabled="pendingPower.has(device.id)"
                  @click="doToggle(device.id)"
                >
                  {{ lightStates[device.id].isOn ? "On" : "Off" }}
                </button>
                <span
                  v-if="lightStates[device.id].brightness != null"
                  class="brightness-label"
                >{{ lightStates[device.id].brightness }}%</span>
              </div>

              <div
                v-if="lightStates[device.id].brightness != null"
                class="control-row slider-row"
              >
                <span class="slider-label">Brightness</span>
                <input
                  type="range"
                  min="1"
                  max="100"
                  :value="lightStates[device.id].brightness"
                  class="slider"
                  @change="(e) => doDim(device.id, parseInt((e.target as HTMLInputElement).value))"
                />
              </div>

              <div class="control-row slider-row">
                <span class="slider-label">Colour temp</span>
                <input
                  type="range"
                  min="2200"
                  max="4000"
                  step="100"
                  :value="lightStates[device.id].colorTemperature ?? 2700"
                  class="slider"
                  @change="
                    (e) =>
                      doSetTemperature(device.id, parseInt((e.target as HTMLInputElement).value))
                  "
                />
                <span class="value-label">{{ lightStates[device.id].colorTemperature ?? 2700 }}K</span>
              </div>

              <div class="control-row">
                <label class="color-picker-label">
                  <span class="slider-label">Colour</span>
                  <input
                    type="color"
                    class="color-picker"
                    @change="
                      (e) => doSetColorFromHex(device.id, (e.target as HTMLInputElement).value)
                    "
                  />
                </label>
              </div>
            </div>
          </div>

          <!-- Outlet cards -->
          <div
            v-for="device in group.outlets"
            :key="device.id"
            class="device-card"
          >
            <button
              class="device-card-header"
              @click="doToggleOutlet(device.id)"
            >
              <span
                class="power-dot"
                :class="{ on: device.isOn }"
              />
              <span class="device-name">{{ device.name }}</span>
              <span class="device-status">{{ device.isOn ? "On" : "Off" }}</span>
            </button>
          </div>
        </div>
      </div>
    </div>
      </section>
      <Automations :devices="devices" />
    </div>
  </div>
</template>

<script setup lang="ts">
import { ref, computed } from "vue";
import Automations from "./Automations.vue";
import { useVisibleRefresh } from "../services/visibleRefresh";
import {
  type DeviceDto,
  type LightStatusDto,
  getHubStatus,
  startPairing,
  confirmPairing,
  getDevices,
  turnOn,
  toggle,
  turnOff,
  dim,
  setTemperature,
  setColor,
  toggleOutlet,
} from "../services/home";

const devices = ref<DeviceDto[]>([]);
const lightStates = ref<Record<string, LightStatusDto>>({});
const pendingPower = ref(new Set<string>());
const loading = ref(true);
const error = ref("");
const loadError = ref("");
const isPaired = ref(false);
const pairingState = ref<"idle" | "waiting" | "success">("idle");
const pairingAttempts = ref(0);
const collapsedRooms = ref<Record<string, boolean>>({});
const collapsedDevices = ref<Record<string, boolean>>({});
let pendingChanges = 0;
let deviceRevision = 0;

async function changeDevices(change: () => Promise<void>) {
  pendingChanges++;
  deviceRevision++;
  try { await change(); }
  finally { pendingChanges--; }
}

const isLight = (d: DeviceDto) => {
  const t = d.deviceType.toLowerCase();
  return t === "light" || t === "bulb";
};

const isOutlet = (d: DeviceDto) => {
  const t = d.deviceType.toLowerCase();
  return t === "outlet" || t === "plug";
};

const isSensor = (d: DeviceDto) => {
  const t = d.deviceType.toLowerCase();
  return (t.includes("sensor") && d.currentTemperature != null) || d.currentHumidity != null;
};

const isHidden = (d: DeviceDto) => {
  const t = d.deviceType.toLowerCase();
  return t === "gateway" || t === "lightcontroller" || t === "controller";
};

const toggleRoomCollapse = (room: string) => {
  collapsedRooms.value[room] = isRoomExpanded(room);
};

const isRoomExpanded = (room: string) => collapsedRooms.value[room] === false;

const isDeviceExpanded = (id: string) => collapsedDevices.value[id] === false;

const toggleDeviceExpand = (id: string) => {
  collapsedDevices.value[id] = isDeviceExpanded(id);
};

const groupedDevices = computed(() => {
  const visible = devices.value.filter((d) => !isHidden(d));

  // Merge sensors by relationId
  const sensorMap = new Map<string, DeviceDto>();
  for (const d of visible) {
    if (!isSensor(d)) continue;
    const key = d.relationId ?? d.id;
    if (sensorMap.has(key)) {
      const existing = sensorMap.get(key)!;
      if (d.currentTemperature != null) existing.currentTemperature = d.currentTemperature;
      if (d.currentHumidity != null) existing.currentHumidity = d.currentHumidity;
      if (existing.name.startsWith("TIMMERFLOTTE") && d.name !== "TIMMERFLOTTE")
        existing.name = d.name;
    } else {
      sensorMap.set(key, { ...d });
    }
  }

  const sensors = Array.from(sensorMap.values());

  const nonSensorDevices = visible.filter((d) => !isSensor(d));

  const groups = new Map<
    string,
    { lights: DeviceDto[]; outlets: DeviceDto[]; sensors: DeviceDto[] }
  >();
  for (const d of nonSensorDevices) {
    const room = d.roomName ?? "Other";
    if (!groups.has(room)) groups.set(room, { lights: [], outlets: [], sensors: [] });
    const g = groups.get(room)!;
    if (isLight(d)) g.lights.push(d);
    else if (isOutlet(d)) g.outlets.push(d);
  }

  // Add sensors to their rooms
  for (const s of sensors) {
    const room = s.roomName ?? "Other";
    if (!groups.has(room)) groups.set(room, { lights: [], outlets: [], sensors: [] });
    groups.get(room)!.sensors.push(s);
  }

  const sorted = Array.from(groups.entries()).sort(([a], [b]) => {
    if (a === "Other") return 1;
    if (b === "Other") return -1;
    return a.localeCompare(b);
  });

  return sorted
    .filter(([, g]) => g.lights.length > 0 || g.outlets.length > 0 || g.sensors.length > 0)
    .map(([room, g]) => ({
      room,
      lights: g.lights.sort((a, b) => a.name.localeCompare(b.name)),
      outlets: g.outlets.sort((a, b) => a.name.localeCompare(b.name)),
      sensors: g.sensors.sort((a, b) => a.name.localeCompare(b.name)),
      devices: [...g.lights, ...g.outlets, ...g.sensors],
    }));
});

const roomLevel = (lights: DeviceDto[]): string => {
  const onLights = lights.filter((l) => lightStates.value[l.id]?.isOn);
  if (onLights.length === 0) return "off";
  const b = lightStates.value[onLights[0].id]?.brightness ?? 100;
  if (b <= 25) return "25";
  if (b <= 50) return "50";
  if (b <= 75) return "75";
  return "100";
};

const setRoomLevel = (lights: DeviceDto[], level: string) => changeDevices(async () => {
  if (level === "off") {
    await Promise.all(
      lights.map(async (l) => {
        try {
          const r = await turnOff(l.id);
          if (r?.data) updateLight(l.id, r.data);
        } catch { /* ignore */ }
      }),
    );
  } else {
    const brightness = parseInt(level);
    await Promise.all(
      lights.map(async (l) => {
        try {
          const current = lightStates.value[l.id];
          if (!current?.isOn) {
            await turnOn(l.id);
          }
          const r = await dim(l.id, brightness);
          if (r?.data) updateLight(l.id, r.data);
        } catch { /* ignore */ }
      }),
    );
  }
});

const refreshDevices = useVisibleRefresh(async (signal) => {
  if (pairingState.value === "waiting" || pendingChanges > 0) return;
  const revision = deviceRevision;
  try {
    const status = await getHubStatus(signal);
    const paired = status.data.isPaired;
    const snapshot = paired ? (await getDevices(signal)).data : [];
    // A command started after this refresh may have already changed the devices.
    if (signal.aborted || revision !== deviceRevision) return;

    const lights: Record<string, LightStatusDto> = {};
    for (const device of snapshot) {
      if (device.lightStatus) lights[device.id] = device.lightStatus;
    }
    devices.value = snapshot;
    lightStates.value = lights;
    isPaired.value = paired;
    if (paired) pairingState.value = "idle";
    loadError.value = "";
  } catch (e: unknown) {
    if (!signal.aborted && revision === deviceRevision) {
      loadError.value = e instanceof Error ? e.message : "Failed to load devices";
    }
  } finally {
    loading.value = false;
  }
});

const refreshManually = async () => {
  loading.value = true;
  error.value = "";
  try { await refreshDevices(); }
  finally { loading.value = false; }
};

const startPairingFlow = async () => {
  error.value = "";
  deviceRevision++;
  pairingState.value = "waiting";
  pairingAttempts.value = 0;
  try {
    await startPairing();
    void pollPairing();
  } catch (e: unknown) {
    pairingState.value = "idle";
    error.value = e instanceof Error ? e.message : "Failed to start pairing";
  }
};

const pollPairing = async () => {
  const maxAttempts = 40;
  while (pairingAttempts.value < maxAttempts) {
    pairingAttempts.value++;
    await new Promise((resolve) => setTimeout(resolve, 3000));
    try {
      const res = await confirmPairing();
      if (res.data?.success) {
        pairingState.value = "success";
        isPaired.value = true;
        await refreshDevices();
        return;
      }
    } catch {
      // keep polling
    }
  }
  pairingState.value = "idle";
  error.value = "Pairing timed out. Please try again.";
};

const updateLight = (id: string, s: LightStatusDto) => {
  lightStates.value[id] = s;
};

const doToggle = (id: string) => changeDevices(async () => {
  if (pendingPower.value.has(id)) return;
  pendingPower.value.add(id);
  error.value = "";
  try {
    const r = await toggle(id);
    if (r?.data) updateLight(id, r.data);
  } catch {
    error.value = "Could not confirm the light's power change.";
  } finally {
    pendingPower.value.delete(id);
  }
});

const doDim = (id: string, b: number) => changeDevices(async () => {
  try {
    const r = await dim(id, b);
    if (r?.data) {
      updateLight(id, r.data);
      if (!r.data.isOn) {
        const r2 = await turnOn(id, b);
        if (r2?.data) updateLight(id, r2.data);
      }
    }
  } catch {
    /* ignore */
  }
});

const doSetTemperature = (id: string, k: number) => changeDevices(async () => {
  try {
    const r = await setTemperature(id, k);
    if (r?.data) updateLight(id, r.data);
  } catch {
    /* ignore */
  }
});

const doSetColorFromHex = (id: string, hex: string) => changeDevices(async () => {
  const r = parseInt(hex.slice(1, 3), 16);
  const g = parseInt(hex.slice(3, 5), 16);
  const b = parseInt(hex.slice(5, 7), 16);
  try {
    const res = await setColor(id, r, g, b);
    if (res?.data) updateLight(id, res.data);
  } catch {
    /* ignore */
  }
});

const doToggleOutlet = (id: string) => changeDevices(async () => {
  try {
    const r = await toggleOutlet(id);
    if (r?.data) {
      const dev = devices.value.find((d) => d.id === id);
      if (dev) dev.isOn = r.data.isOn;
    }
  } catch {
    /* ignore */
  }
});

</script>

<style scoped>
.atomic-home {
  padding: 24px;
}

.rooms-heading {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  margin-bottom: 12px;
}
.rooms-heading h2 {
  margin: 0;
}
.home-columns {
  display: grid;
  grid-template-columns: minmax(0, 1fr) minmax(0, 1fr);
  gap: 32px;
  align-items: start;
}

.rooms-column {
  min-width: 0;
}

@media (max-width: 900px) {
  .home-columns {
    grid-template-columns: minmax(0, 1fr);
    gap: 16px;
  }
}

/* Pairing */
.pairing-card {
  background: #141414;
  border: 1px solid #2a2a2a;
  border-radius: 16px;
  padding: 48px 32px;
  text-align: center;
  max-width: 480px;
  margin: 0 auto 32px;
}

.pairing-icon {
  font-family: "Material Symbols Outlined";
  font-weight: 300;
  font-size: 48px;
  color: #2563eb;
  margin-bottom: 16px;
}

.pairing-card h2 {
  margin: 0 0 8px;
  font-size: 20px;
  color: #f5f5f5;
}
.pairing-text {
  color: #888;
  font-size: 14px;
  margin: 0 0 24px;
}
.pairing-actions {
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 16px;
}
.pair-btn {
  background: #2563eb !important;
  border-color: #2563eb !important;
  padding: 12px 32px !important;
  font-size: 16px !important;
}
.pair-btn:hover:not(:disabled) {
  background: #3b82f6 !important;
}
.pairing-instruction {
  font-size: 15px;
  color: #e5e5e5;
}
.pairing-spinner {
  width: 32px;
  height: 32px;
  border: 3px solid #333;
  border-top-color: #2563eb;
  border-radius: 50%;
  animation: spin 1s linear infinite;
}
@keyframes spin {
  to {
    transform: rotate(360deg);
  }
}
.pairing-status {
  font-size: 13px;
  color: #888;
}
.pairing-success {
  color: #34d399;
  font-size: 15px;
  font-weight: 500;
}

/* Room groups */
.room-group {
  margin-bottom: 16px;
  max-width: 960px;
  background: #1a1a1a;
  border: 1px solid #2a2a2a;
  border-radius: 12px;
  padding: 0 16px;
}

.room-group--expanded {
  padding-bottom: 16px;
}

.room-header {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
}

.room-header--expanded {
  border-bottom: 1px solid #2a2a2a;
  margin-bottom: 12px;
}

.room-header-btn {
  display: flex;
  align-items: center;
  gap: 8px;
  flex: 1;
  background: none;
  border: none;
  color: #d4d4d4;
  padding: 14px 0;
  cursor: pointer;
  text-align: left;
  font-size: 16px;
  font-weight: 600;
  font-family: inherit;
}

.room-header-btn:hover {
  color: #f5f5f5;
}

.room-chevron {
  font-family: "Material Symbols Outlined";
  font-size: 20px;
  color: #666;
  transition: transform 0.15s;
}

.room-heading {
  flex: 1;
  margin: 0;
  font-size: 16px;
  font-weight: 600;
}

.room-count {
  font-size: 12px;
  font-weight: 400;
  color: #666;
  background: #1a1a1a;
  border-radius: 10px;
  padding: 1px 8px;
}

.room-level-select {
  font-size: 12px;
  font-weight: 500;
  color: #aaa;
  background: #1a1a1a;
  border: 1px solid #333;
  border-radius: 6px;
  padding: 3px 8px;
  cursor: pointer;
  outline: none;
  font-family: inherit;
}

.room-level-select:hover {
  border-color: #555;
  color: #e5e5e5;
}

.room-level-select:focus {
  border-color: #2563eb;
  box-shadow: 0 0 0 2px rgba(37, 99, 235, 0.2);
}

.room-sensor-readings {
  display: inline-flex;
  gap: 12px;
  margin-left: 8px;
}

.room-sensor-reading {
  display: inline-flex;
  align-items: center;
  gap: 3px;
  font-size: 12px;
  font-weight: 400;
  color: #888;
}

.sensor-icon-inline {
  font-family: "Material Symbols Outlined";
  font-size: 14px;
  color: #60a5fa;
}

/* Device grid */
.device-grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(260px, 1fr));
  gap: 10px;
}

/* Device card */
.device-card {
  background: #141414;
  border: 1px solid #2a2a2a;
  border-radius: 10px;
  transition: border-color 0.15s;
  align-self: start;
}

.device-card:hover {
  border-color: #3a3a3a;
}
.device-card.expanded {
  border-color: #2563eb33;
}

.device-card-header {
  display: flex;
  align-items: center;
  gap: 10px;
  width: 100%;
  background: none;
  border: none;
  color: #e5e5e5;
  padding: 12px 14px;
  cursor: pointer;
  font-family: inherit;
  font-size: 14px;
  text-align: left;
}

.device-name {
  flex: 1;
  font-weight: 500;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.power-dot {
  width: 10px;
  height: 10px;
  border-radius: 50%;
  background: #444;
  flex-shrink: 0;
  cursor: pointer;
  transition: background 0.15s;
}

.power-dot.on {
  background: #fbbf24;
}
.power-dot:hover {
  background: #888;
}
.power-dot.on:hover {
  background: #f59e0b;
}

.expand-icon {
  font-family: "Material Symbols Outlined";
  font-size: 18px;
  color: #555;
  transition: transform 0.15s;
}

.device-status {
  font-size: 13px;
  color: #666;
  font-variant-numeric: tabular-nums;
}

/* Light controls */
.light-controls {
  display: flex;
  flex-direction: column;
  gap: 10px;
  padding: 0 14px 14px;
  border-top: 1px solid #2a2a2a;
  margin-top: 0;
  padding-top: 12px;
}

.control-row {
  display: flex;
  align-items: center;
  gap: 10px;
}

.power-btn {
  min-width: 56px;
  text-align: center;
}
.power-btn.on {
  background: #fbbf24 !important;
  color: #111 !important;
  border-color: #fbbf24 !important;
}

.brightness-label {
  font-size: 14px;
  color: #aaa;
  font-variant-numeric: tabular-nums;
}

.slider-row {
  flex-wrap: wrap;
}
.slider-label {
  font-size: 12px;
  color: #888;
  min-width: 70px;
}
.value-label {
  font-size: 12px;
  color: #aaa;
  font-variant-numeric: tabular-nums;
}

.slider {
  flex: 1;
  -webkit-appearance: none;
  appearance: none;
  height: 4px;
  background: #333;
  border-radius: 2px;
  outline: none;
}

.slider::-webkit-slider-thumb {
  -webkit-appearance: none;
  appearance: none;
  width: 14px;
  height: 14px;
  border-radius: 50%;
  background: #2563eb;
  cursor: pointer;
}

.slider::-moz-range-thumb {
  width: 14px;
  height: 14px;
  border-radius: 50%;
  background: #2563eb;
  cursor: pointer;
  border: none;
}

.color-picker-label {
  display: flex;
  align-items: center;
  gap: 10px;
  cursor: pointer;
}

.color-picker {
  width: 32px;
  height: 24px;
  border: 1px solid #444;
  border-radius: 4px;
  cursor: pointer;
  background: transparent;
  padding: 2px;
}

.icon {
  font-family: "Material Symbols Outlined";
  font-weight: 300;
  font-size: 20px;
  color: #888;
}

</style>
