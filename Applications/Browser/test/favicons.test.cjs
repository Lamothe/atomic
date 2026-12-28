const assert = require('node:assert/strict');
const { test } = require('node:test');
const { faviconCandidates, loadFavicon } = require('../src/favicons.cjs');

const origin = 'https://example.org';
const dataIcon = 'data:image/png;base64,AA==';

test('favicon candidates allow only web and bounded image data URLs, with an ICO fallback', () => {
  assert.deepEqual(faviconCandidates(origin, [
    null, 'file:///tmp/icon.png', 'https://alice@example.org/icon.png', 'data:text/html,icon',
    `data:image/png,${'A'.repeat(130_000)}`, 'https://example.org/favicon.ico', dataIcon
  ]), [`${origin}/favicon.ico`, dataIcon]);
  assert.deepEqual(faviconCandidates(origin, []), [`${origin}/favicon.ico`]);
});

test('only bounded PNG output from the page decoder reaches browser chrome', async () => {
  const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aWfkAAAAASUVORK5CYII=', 'base64');
  const decode = result => loadFavicon({ async executeJavaScriptInIsolatedWorld(world) {
    assert.ok(world >= 1000);
    return result;
  } }, origin, [dataIcon]);
  assert.deepEqual(await decode([...png]), png);
  assert.equal(await decode([...Buffer.from('<svg/>')]), null);
  assert.equal(await decode([...png, ...Array(16_384).fill(0)]), null);
});
