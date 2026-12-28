const { createHash } = require('node:crypto');
const { mkdirSync, readFileSync, readdirSync, rmSync } = require('node:fs');
const path = require('node:path');
const { privateWrite } = require('./profile.cjs');
const { webUrl } = require('./urls.cjs');

const iconName = /^([a-f0-9]{32})\.png$/;

function keyFor(origin) {
  return createHash('sha256').update(origin).digest('hex').slice(0, 32);
}

class BookmarkIcons {
  constructor(profile) {
    this.directory = path.join(profile, 'bookmark-icons');
    this.cached = new Set();
    this.revision = 0;
    try {
      for (const name of readdirSync(this.directory)) {
        const match = iconName.exec(name);
        if (match) this.cached.add(match[1]);
      }
    } catch (error) {
      if (error.code !== 'ENOENT') throw error;
    }
  }

  forDisplay(items) {
    return items.map(item => {
      if (item.children) return { ...item, children: this.forDisplay(item.children) };
      const origin = webUrl(item.url)?.origin;
      if (!origin) return item;
      const key = keyFor(origin);
      return this.cached.has(key) ? { ...item, icon: `atomic://ui/bookmark-icon/${key}.png` } : item;
    });
  }

  read(filename) {
    const match = iconName.exec(filename);
    if (!match || !this.cached.has(match[1])) return null;
    try {
      return readFileSync(path.join(this.directory, filename));
    } catch (error) {
      if (error.code !== 'ENOENT') throw error;
      return null;
    }
  }

  retain(origins) {
    const allowed = new Set([...origins].map(keyFor));
    for (const key of this.cached) {
      if (allowed.has(key)) continue;
      rmSync(path.join(this.directory, key + '.png'), { force: true });
      this.cached.delete(key);
      this.revision++;
    }
  }

  store(origin, image) {
    const key = keyFor(origin);
    const filename = key + '.png';
    if (this.read(filename)?.equals(image)) return false;
    mkdirSync(this.directory, { recursive: true, mode: 0o700 });
    privateWrite(path.join(this.directory, filename), image);
    this.cached.add(key);
    this.revision++;
    return true;
  }
}

module.exports = { BookmarkIcons };
