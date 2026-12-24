import { cpSync, existsSync, mkdirSync } from "node:fs";
import { join } from "node:path";

// Streaming services hosted inside ATOMIC Videos. Each service gets its own
// persistent session partition, so sign-ins never leak between services or
// into the local library's profile. Top-level navigation is confined to the
// service's own HTTPS domains; subresources (CDNs, images, video) are free.
export const SERVICES = Object.freeze({
  netflix: Object.freeze({
    id: "netflix",
    label: "Netflix",
    home: "https://www.netflix.com/browse",
    domain: "netflix.com",
    backgroundColor: "#141414",
    // The retired ATOMIC Netflix app kept its sign-in in this profile. Its
    // web storage is copied into the Videos partition on first use.
    legacyProfileName: "ATOMIC Netflix",
  }),
  crunchyroll: Object.freeze({
    id: "crunchyroll",
    label: "Crunchyroll",
    home: "https://www.crunchyroll.com/",
    domain: "crunchyroll.com",
    backgroundColor: "#000000",
    legacyProfileName: null,
  }),
});

export function isServicePage(serviceId, address) {
  const service = SERVICES[serviceId];
  if (!service) return false;
  try {
    const url = new URL(address);
    return url.protocol === "https:" && !url.username && !url.password && !url.port &&
      (url.hostname === service.domain || url.hostname.endsWith(`.${service.domain}`));
  } catch {
    return false;
  }
}

// Launchers (including the retired atomic-netflix entry point) may ask Videos
// to open straight on a service: --streaming=netflix / --streaming crunchyroll
export function parseStreamingArg(argv) {
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    let id = null;
    if (arg.startsWith("--streaming=")) id = arg.slice("--streaming=".length);
    else if (arg === "--streaming") id = argv[i + 1] ?? null;
    if (id !== null) return SERVICES[id] ? id : null;
  }
  return null;
}

// One-time copy of the old ATOMIC Netflix profile's web storage into the
// Videos partition. Only runs when the partition has no cookies yet, so it
// never overwrites a sign-in made inside Videos. Returns true if it copied.
export function migrateLegacyProfile(serviceId, sourceDir, destDir) {
  if (!sourceDir || existsSync(join(destDir, "Cookies")) || !existsSync(join(sourceDir, "Cookies"))) {
    return false;
  }
  mkdirSync(destDir, { recursive: true, mode: 0o700 });
  const entries = [
    "Cookies", "Cookies-journal", "Local Storage", "IndexedDB", "Session Storage",
    "Network Persistent State", "TransportSecurity",
  ];
  for (const entry of entries) {
    const from = join(sourceDir, entry);
    if (existsSync(from)) cpSync(from, join(destDir, entry), { recursive: true });
  }
  return true;
}
