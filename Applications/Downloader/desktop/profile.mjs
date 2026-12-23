import { existsSync, readlinkSync, renameSync } from 'node:fs';
import { hostname } from 'node:os';
import { join } from 'node:path';

export const profileName = 'atomic-downloader';

export function migrateProfile(appData) {
  const previous = join(appData, 'Swarm');
  const current = join(appData, profileName);
  if (!existsSync(previous) || existsSync(current)) return;

  // Chromium stores a hostname and PID in the Linux profile's singleton lock.
  if (process.platform === 'linux') {
    let lock;
    try { lock = readlinkSync(join(previous, 'SingletonLock')); }
    catch (error) { if (error.code !== 'ENOENT') throw error; }
    if (lock) {
      const owner = /^(.*)-(\d+)$/.exec(lock);
      if (!owner || owner[1] !== hostname() || existsSync(`/proc/${owner[2]}`)) {
        throw new Error('Close the previous ATOMIC Downloader window before reopening the updated app.');
      }
    }
  }
  renameSync(previous, current);
}
