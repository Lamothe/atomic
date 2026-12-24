import { app } from 'electron';
import { existsSync, mkdirSync, readlinkSync, renameSync } from 'node:fs';
import { hostname } from 'node:os';
import { join } from 'node:path';

export function keepAppProfile(directory, previousDirectory) {
  if (app.commandLine.hasSwitch('user-data-dir')) return;

  // Electron normally derives these paths from the product name.
  const profile = join(app.getPath('appData'), directory);
  if (previousDirectory) {
    const previous = join(app.getPath('appData'), previousDirectory);
    if (existsSync(previous) && !existsSync(profile)) {
      // Chromium stores a hostname and PID in the Linux profile's singleton lock.
      if (process.platform === 'linux') {
        let lock;
        try { lock = readlinkSync(join(previous, 'SingletonLock')); }
        catch (error) { if (error.code !== 'ENOENT') throw error; }
        if (lock) {
          const owner = /^(.*)-(\d+)$/.exec(lock);
          if (!owner || owner[1] !== hostname() || existsSync(`/proc/${owner[2]}`)) {
            throw new Error(`Close the previous ${directory} window before reopening the updated app.`);
          }
        }
      }
      renameSync(previous, profile);
    }
  }
  mkdirSync(profile, { recursive: true, mode: 0o700 });
  app.setPath('userData', profile);
  app.setPath('sessionData', profile);
}
