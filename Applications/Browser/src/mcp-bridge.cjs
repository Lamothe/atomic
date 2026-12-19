const { randomBytes, timingSafeEqual } = require('node:crypto');
const { chmodSync, mkdtempSync, readFileSync, rmSync } = require('node:fs');
const net = require('node:net');
const os = require('node:os');
const path = require('node:path');
const { privateWrite, profileDirectory } = require('./profile.cjs');

const descriptorPath = directory => path.join(directory, 'mcp-connection.json');
const limit = 100_000;

function authenticated(token, input) {
  return typeof input === 'string' && input.length === token.length &&
    Buffer.byteLength(input) === token.length && timingSafeEqual(Buffer.from(token), Buffer.from(input));
}

async function startBridge(directory, dispatch) {
  const token = randomBytes(32).toString('hex');
  const temporary = process.platform === 'win32' ? null : mkdtempSync(path.join(os.tmpdir(), 'atomic-'));
  const address = temporary ? path.join(temporary, 'control.sock') : '\\\\.\\pipe\\atomic-' + randomBytes(16).toString('hex');
  const descriptor = descriptorPath(directory);
  const sockets = new Set();
  const server = net.createServer(socket => {
    if (sockets.size >= 16) return socket.destroy();
    sockets.add(socket);
    socket.once('close', () => sockets.delete(socket));
    socket.on('error', () => {});
    socket.setTimeout(10_000, () => socket.destroy());
    socket.setEncoding('utf8');
    let buffer = '';
    socket.on('data', async function receive(chunk) {
      buffer += chunk;
      if (buffer.length > limit) return socket.destroy();
      if (!buffer.includes('\n')) return;
      socket.off('data', receive);
      let response;
      try {
        const message = JSON.parse(buffer.slice(0, buffer.indexOf('\n')));
        if (!authenticated(token, message?.token)) return socket.destroy();
        response = { value: await dispatch(message.method, message.args) };
      } catch (error) {
        response = { error: error instanceof Error ? error.message : 'ATOMIC could not complete the request.' };
      }
      socket.end(JSON.stringify(response) + '\n');
    });
  });

  async function close() {
    rmSync(descriptor, { force: true });
    for (const socket of sockets) socket.destroy();
    if (server.listening) await new Promise(resolve => server.close(resolve));
    if (temporary) rmSync(temporary, { recursive: true, force: true });
  }

  try {
    await new Promise((resolve, reject) => {
      server.once('error', reject);
      server.listen(address, resolve);
    });
    if (temporary) chmodSync(address, 0o600);
    privateWrite(descriptor, JSON.stringify({ address, token }));
    return { close };
  } catch (error) {
    await close();
    throw error;
  }
}

function callBrowser(method, args) {
  let info;
  try {
    info = JSON.parse(readFileSync(descriptorPath(profileDirectory()), 'utf8'));
  } catch {
    throw new Error('Open ATOMIC and enable AI browsing in Settings.');
  }
  return new Promise((resolve, reject) => {
    const socket = net.createConnection(info.address);
    let buffer = '';
    socket.setTimeout(10_000, () => socket.destroy(new Error('ATOMIC did not respond in time.')));
    socket.setEncoding('utf8');
    socket.once('connect', () => socket.write(JSON.stringify({ token: info.token, method, args }) + '\n'));
    socket.on('data', chunk => {
      buffer += chunk;
      if (buffer.length > limit) return socket.destroy(new Error('The browser response is too large.'));
      const newline = buffer.indexOf('\n');
      if (newline < 0) return;
      socket.destroy();
      try {
        const message = JSON.parse(buffer.slice(0, newline));
        if (message.error) reject(new Error(message.error));
        else resolve(message.value);
      } catch (error) {
        reject(error);
      }
    });
    socket.once('error', error => reject(new Error(
      ['ENOENT', 'ECONNREFUSED'].includes(error.code) ? 'ATOMIC AI browsing is offline.' : error.message
    )));
    socket.once('close', () => reject(new Error('ATOMIC closed the connection.')));
  });
}

module.exports = { startBridge, callBrowser, descriptorPath };
