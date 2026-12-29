const assert = require('node:assert/strict');
const { test } = require('node:test');
const { runInNewContext } = require('node:vm');
const { faviconCandidates, loadFavicon } = require('../src/favicons.cjs');

const origin = 'https://example.org';
const dataIcon = 'data:image/png;base64,AA==';
const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aWfkAAAAASUVORK5CYII=', 'base64');

test('favicon candidates allow only web and bounded image data URLs, with an ICO fallback', () => {
  assert.deepEqual(faviconCandidates(origin, [
    null, 'file:///tmp/icon.png', 'https://alice@example.org/icon.png', 'data:text/html,icon',
    `data:image/png,${'A'.repeat(130_000)}`, 'https://example.org/favicon.ico', dataIcon
  ]), [`${origin}/favicon.ico`, dataIcon]);
  assert.deepEqual(faviconCandidates(origin, []), [`${origin}/favicon.ico`]);
});

test('each document uses its declared favicon without needing an Electron favicon event', async () => {
  const declared = `${origin}/assets/icon.png`;
  const fallback = `${origin}/favicon.ico`;
  const requests = [];
  const page = (path, urls) => ({ async executeJavaScriptInIsolatedWorld(_, [{ code }]) {
    return runInNewContext(code, {
      URL, AbortSignal, Blob,
      location: new URL(path, origin),
      document: { querySelectorAll: () => urls.map(href => ({ href })) },
      fetch: async (url, { credentials, referrerPolicy }) => {
        requests.push([url, credentials, referrerPolicy]);
        return new Response(png, { headers: { 'Content-Type': 'image/png' } });
      },
      createImageBitmap: async () => ({ width: 32, height: 32 }),
      OffscreenCanvas: class {
        getContext() { return { drawImage() {} }; }
        async convertToBlob() { return new Blob([png]); }
      }
    });
  } });

  assert.deepEqual(await loadFavicon(page('/login', [declared]), origin), png);
  assert.deepEqual(await loadFavicon(page('/dashboard', [declared]), origin), png);
  assert.deepEqual(await loadFavicon(page('/no-links', []), origin), png);
  assert.deepEqual(requests, [declared, declared, fallback].map(url => [url, 'omit', 'no-referrer']));
});

test('only bounded PNG output from the page decoder reaches browser chrome', async () => {
  const decode = result => loadFavicon({ async executeJavaScriptInIsolatedWorld(world) {
    assert.ok(world >= 1000);
    return result;
  } }, origin);
  assert.deepEqual(await decode([...png]), png);
  assert.equal(await decode([...Buffer.from('<svg/>')]), null);
  assert.equal(await decode([...png, ...Array(16_384).fill(0)]), null);
});
