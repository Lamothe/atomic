const assert = require('node:assert/strict');
const { spawnSync } = require('node:child_process');
const { mkdtempSync, readFileSync, rmSync } = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { test } = require('node:test');

test('encrypted cloud vault merges changes across devices and preserves a deletion', () => {
  const directory = mkdtempSync(path.join(os.tmpdir(), 'atomic-cloud-'));
  const core = path.resolve(__dirname, '../sdk/Atomic.Desktop/bin/Release/net10.0/Atomic.Desktop.dll');
  const phrase = 'fixture-vault-passphrase-only';
  const a = { origin: 'https://example.org', username: 'fixture-alice', password: 'fixture-local-password', updated: 10 };
  const b = { origin: 'https://example.org', username: 'fixture-bob', password: 'fixture-remote-password', updated: 20 };

  function sync(local, passphrase = phrase) {
    const result = spawnSync('dotnet', [core, 'cloud-vault'], {
      input: JSON.stringify({ directory, passphrase, local }) + '\n',
      encoding: 'utf8'
    });
    assert.equal(result.signal, null);
    return { status: result.status, ...JSON.parse(result.stdout) };
  }

  try {
    assert.deepEqual(sync([a]), { status: 0, local: [a] });
    const filename = path.join(directory, 'atomic-vault.encrypted');
    const first = readFileSync(filename, 'utf8');
    assert.ok(!first.includes(a.password) && !first.includes(a.username) && !first.includes(a.origin));
    assert.match(sync([], 'wrong-but-long-passphrase').error, /could not be opened/);
    assert.equal(readFileSync(filename, 'utf8'), first);
    assert.deepEqual(sync([b]), { status: 0, local: [a, b] });
    const deleted = { ...a, password: null, updated: 30 };
    assert.deepEqual(sync([deleted, b]).local, [deleted, b]);
    assert.deepEqual(sync([a]).local, [deleted, b]);
  } finally {
    rmSync(directory, { recursive: true, force: true });
  }
});
