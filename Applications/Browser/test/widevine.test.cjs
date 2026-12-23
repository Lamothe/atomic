const assert = require('node:assert/strict');
const { test } = require('node:test');
const { WidevinePlayback } = require('../src/widevine.cjs');

function fakeComponents(install) {
  return { WIDEVINE_CDM_ID: 'widevine', start() {}, whenReady: install };
}

test('the normal build and runtimes without explicit component registration do not enable Widevine', () => {
  assert.equal(WidevinePlayback.forRuntime(fakeComponents(), false), null);
  assert.equal(WidevinePlayback.forRuntime(undefined, true), null);
  assert.equal(WidevinePlayback.forRuntime({ whenReady() {}, WIDEVINE_CDM_ID: 'widevine' }, true), null);
});

test('Widevine is off without consent and preference changes take effect at restart', async () => {
  let installs = 0;
  const components = fakeComponents(async ids => {
    assert.deepEqual(ids, ['widevine']);
    installs++;
    return [{ version: '4.10.3112.0' }];
  });
  const off = WidevinePlayback.forRuntime(components, true);
  await off.start(undefined);
  assert.equal(installs, 0);
  assert.deepEqual(off.state(true), { enabled: true, restartRequired: true, status: 'off', version: '' });
  const on = WidevinePlayback.forRuntime(components, true);
  await on.start(true);
  assert.equal(installs, 1);
  assert.deepEqual(on.state(true), { enabled: true, restartRequired: false, status: 'ready', version: '4.10.3112.0' });
  assert.equal(on.state(false).restartRequired, true);
  const disabled = WidevinePlayback.forRuntime(components, true);
  await disabled.start(false);
  assert.equal(installs, 1);
  assert.equal(disabled.state(false).restartRequired, false);
});

test('a missing or failed component never reports ready', async t => {
  t.mock.method(console, 'warn', () => {});
  for (const install of [async () => [], async () => { throw new Error('Component unavailable.'); }]) {
    const playback = WidevinePlayback.forRuntime(fakeComponents(install), true);
    await playback.start(true);
    assert.deepEqual(playback.state(true), { enabled: true, restartRequired: false, status: 'failed', version: '' });
  }
});
