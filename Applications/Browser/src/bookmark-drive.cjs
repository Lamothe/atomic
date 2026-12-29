const path = require('node:path');
const { runJson } = require('./child-json.cjs');

const fileLimit = 32 * 1024 * 1024;
const drivePath = 'My Drive / ATOMIC Browser Bookmarks';

function desktopRequest(request) {
  const core = process.env.ATOMIC_DESKTOP_CORE;
  if (!core || process.platform !== 'linux') {
    throw new Error('Open ATOMIC Browser from ATOMIC Desktop to use Google Drive.');
  }
  // Use the suite's native apphost, not dotnet: the Drive service checks the peer executable.
  return runJson(path.join(path.dirname(core), 'Atomic.Desktop'), ['bookmark-drive'], request, {
    label: 'the Desktop Drive service', milliseconds: 25_000, limit: Math.ceil(fileLimit / 3) * 4 + 256
  });
}

class BookmarkDrive {
  constructor(request = desktopRequest) {
    this.request = request;
    this.cache = new Map();
  }

  async open(folder) {
    const { folder: id, replicas } = await this.request({ operation: 'open', folder });
    const entries = new Map(replicas.map(file => [file.name, file]));
    const previous = this.cache;
    this.cache = new Map();
    let cachedBytes = 0;
    return {
      id,
      replicas: [...entries.keys()],
      read: async name => {
        const file = entries.get(name);
        const key = file.version ? JSON.stringify([id, file.id, file.version]) : null;
        let contents = key ? previous.get(key) : undefined;
        if (contents === undefined) {
          const response = await this.request({ operation: 'read', folder: id, name });
          if (response.contents === null) return;
          contents = Buffer.from(response.contents, 'base64').toString('utf8');
        }
        if (key) {
          cachedBytes += Buffer.byteLength(contents);
          if (cachedBytes <= fileLimit) this.cache.set(key, contents);
        }
        return contents;
      },
      write: (name, contents) => this.request({ operation: 'write', folder: id, name, contents: Buffer.from(contents).toString('base64') })
    };
  }
}

module.exports = { BookmarkDrive, drivePath, fileLimit };
