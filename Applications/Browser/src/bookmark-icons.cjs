const { createHash } = require('node:crypto');
const { mkdirSync, readFileSync, readdirSync, rmSync } = require('node:fs');
const path = require('node:path');
const { privateWrite } = require('./profile.cjs');
const { webUrl } = require('./urls.cjs');

const iconSize = 32;
const pngSignature = Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]);
const maxInputSize = 96 * 1024;
const iconName = /^([a-f0-9]{32})\.png$/;

function keyFor(origin) {
  return createHash('sha256').update(origin).digest('hex').slice(0, 32);
}

// Run decoding in the page's sandbox so favicon requests follow Chromium's web policies.
async function readFavicon(origin, candidates, limit, size) {
  if (location.origin !== origin) return null;
  const signal = AbortSignal.timeout(4500);
  for (const candidate of candidates) {
    try {
      const response = await fetch(candidate, { credentials: 'omit', referrerPolicy: 'no-referrer', signal });
      if (!response.ok || !response.body) continue;
      const kind = response.headers.get('content-type')?.split(';')[0].trim();
      if (kind && !kind.startsWith('image/') && kind !== 'application/octet-stream') continue;
      const chunks = [];
      let length = 0;
      for await (const chunk of response.body) {
        length += chunk.length;
        if (length > limit) break;
        chunks.push(chunk);
      }
      if (!length || length > limit) continue;
      const image = await createImageBitmap(new Blob(chunks, { type: kind }));
      const canvas = new OffscreenCanvas(size, size);
      const scale = size / Math.max(image.width, image.height);
      const width = Math.max(1, Math.round(image.width * scale));
      const height = Math.max(1, Math.round(image.height * scale));
      canvas.getContext('2d').drawImage(image, Math.floor((size - width) / 2), Math.floor((size - height) / 2), width, height);
      image.close();
      const png = await canvas.convertToBlob({ type: 'image/png' });
      return Array.from(new Uint8Array(await png.arrayBuffer()));
    } catch {
      if (signal.aborted) break;
    }
  }
  return null;
}

class BookmarkIcons {
  constructor(profile) {
    this.directory = path.join(profile, 'bookmark-icons');
    this.cached = new Set();
    this.requests = new Map();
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
    for (const key of this.requests.keys()) if (!allowed.has(key)) this.requests.delete(key);
  }

  async remember(contents, origin, urls, stillBookmarked) {
    const key = keyFor(origin);
    const icons = urls.map(url => {
      if (url.length > 130_000) return null;
      return webUrl(url)?.href || (/^data:image\//i.test(url) ? url : null);
    }).filter(Boolean).slice(0, 4);
    const candidates = [...new Set([...icons, new URL('/favicon.ico', origin).href])];
    const signature = candidates.join('\n');
    if (this.requests.get(key)?.signature === signature) return false;
    const request = { signature };
    this.requests.set(key, request);
    const result = await contents.executeJavaScriptInIsolatedWorld(1003, [{
      code: `(${readFavicon.toString()})(${JSON.stringify(origin)}, ${JSON.stringify(candidates)}, ${maxInputSize}, ${iconSize})`
    }]).catch(() => null);
    if (!Array.isArray(result) || result.length > 16_384 ||
        this.requests.get(key) !== request || !stillBookmarked()) return false;
    const image = Buffer.from(result);
    if (!image.subarray(0, 8).equals(pngSignature)) return false;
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
