import { app } from 'electron';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';

export function keepAppProfile(directory) {
  if (app.commandLine.hasSwitch('user-data-dir')) return;

  // Electron normally derives these paths from the product name.
  const profile = join(app.getPath('appData'), directory);
  mkdirSync(profile, { recursive: true, mode: 0o700 });
  app.setPath('userData', profile);
  app.setPath('sessionData', profile);
}
