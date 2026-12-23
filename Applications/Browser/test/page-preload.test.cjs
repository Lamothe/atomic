const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const path = require('node:path');
const { test } = require('node:test');
const { runInNewContext } = require('node:vm');

const source = readFileSync(path.join(__dirname, '../src/page-preload.cjs'), 'utf8');
const magnet = 'magnet:?xt=urn:btih:0123456789012345678901234567890123456789&dn=ATOMIC%20test';

function click(href, { isTrusted = true, type = 'click', button = 0, target = '_self' } = {}) {
  const listeners = new Map();
  const messages = [];
  class HTMLAnchorElement {}
  class HTMLAreaElement {}
  const link = Object.assign(new HTMLAnchorElement(), { href, target });
  runInNewContext(source, {
    require: () => ({ ipcRenderer: { send: (...args) => messages.push(args) } }),
    window: { addEventListener: (type, listener) => listeners.set(type, listener) },
    HTMLAnchorElement, HTMLAreaElement
  });
  let prevented = false;
  listeners.get(type)({
    type, isTrusted, button,
    composedPath: () => [{}, link],
    preventDefault: () => { prevented = true; }
  });
  return { prevented, messages };
}

test('trusted magnet clicks hand off the full link without navigating', () => {
  const expected = { prevented: true, messages: [['page:open-magnet', magnet]] };
  assert.deepEqual(click(magnet), expected);
  assert.deepEqual(click(magnet, { target: '_blank' }), expected);
  assert.deepEqual(click(magnet, { type: 'auxclick', button: 1 }), expected);
});

test('the magnet hand-off ignores scripted clicks, right clicks and other schemes', () => {
  const ignored = { prevented: false, messages: [] };
  assert.deepEqual(click(magnet, { isTrusted: false }), ignored);
  assert.deepEqual(click(magnet, { type: 'auxclick', button: 2 }), ignored);
  for (const link of ['https://example.org', 'file:///tmp/file', 'mailto:test@example.org']) {
    assert.deepEqual(click(link), ignored);
  }
});
