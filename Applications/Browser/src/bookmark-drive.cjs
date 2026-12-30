const { driveRequest } = require('./desktop-integration.cjs');

const fileLimit = 32 * 1024 * 1024;
const drivePath = 'My Drive / ATOMIC Browser Bookmarks';

class BookmarkDrive {
  constructor(request = data => driveRequest('bookmark-drive', data, Math.ceil(fileLimit / 3) * 4 + 256, 25_000)) {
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
