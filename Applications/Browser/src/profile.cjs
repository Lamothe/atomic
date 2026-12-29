const { randomUUID } = require('node:crypto');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');

function profileDirectory() {
  if (process.env.ATOMIC_PROFILE) return path.resolve(process.env.ATOMIC_PROFILE);
  switch (process.platform) {
    case 'win32':
      return path.join(process.env.APPDATA || path.join(os.homedir(), 'AppData', 'Roaming'), 'ATOMIC Browser');
    case 'darwin':
      return path.join(os.homedir(), 'Library', 'Application Support', 'ATOMIC Browser');
    default:
      return path.join(process.env.XDG_CONFIG_HOME || path.join(os.homedir(), '.config'), 'ATOMIC Browser');
  }
}

function privateWrite(filename, data) {
  const temporary = `${filename}.${randomUUID()}.tmp`;
  try {
    fs.writeFileSync(temporary, data, { mode: 0o600, flag: 'wx' });
    fs.renameSync(temporary, filename);
  } finally {
    fs.rmSync(temporary, { force: true });
  }
}

class Preferences {
  constructor(directory) {
    this.filename = path.join(directory, 'preferences.json');
    this.data = {
      bypassedSites: [], blockedSitePermissions: [], bookmarks: [], filterMode: 'balanced', siteStyles: {}, siteZoom: {}
    };
    try {
      Object.assign(this.data, JSON.parse(fs.readFileSync(this.filename, 'utf8')));
    } catch (error) {
      if (error.code !== 'ENOENT') throw error;
    }
    // Preserve the choice made before site styles had individual settings.
    if (typeof this.data.guardianCrosswordDark === 'boolean' &&
        typeof this.data.siteStyles?.['guardian-crosswords'] !== 'boolean') {
      this.data.siteStyles = { ...this.data.siteStyles, 'guardian-crosswords': this.data.guardianCrosswordDark };
    }
    delete this.data.guardianCrosswordDark;
  }

  set(key, value) {
    this.update({ [key]: value });
  }

  update(changes) {
    const updated = { ...this.data, ...changes };
    privateWrite(this.filename, JSON.stringify(updated, null, 2));
    this.data = updated;
  }
}

module.exports = { Preferences, privateWrite, profileDirectory };
