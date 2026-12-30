const assert = require('node:assert/strict');
const { spawnSync } = require('node:child_process');
const { mkdtempSync, readFileSync, renameSync, rmSync } = require('node:fs');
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

test('schema v2 vault stores secrets, defaults logins to Browser, and preserves secrets on login sync', () => {
  const directory = mkdtempSync(path.join(os.tmpdir(), 'atomic-vault-v2-'));
  const core = path.resolve(__dirname, '../sdk/Atomic.Desktop/bin/Release/net10.0/Atomic.Desktop.dll');
  const phrase = 'fixture-vault-passphrase-only';
  const login = { origin: 'https://example.org', username: 'fixture-alice', password: 'fixture-login-password', updated: 10 };
  const secret = {
    id: '', kind: 'secret', origin: '', username: 'fixture-signing-passphrase',
    password: 'fixture-secret-value', updated: 20, allowedApps: ['atomic-terminal']
  };

  function call(command, body) {
    const result = spawnSync('dotnet', [core, command], {
      input: JSON.stringify(body) + '\n',
      encoding: 'utf8'
    });
    assert.equal(result.signal, null, result.stderr);
    return { status: result.status, ...JSON.parse(result.stdout) };
  }
  const syncEntries = entries => call('vault-sync', { directory, passphrase: phrase, entries });
  const syncLogins = local => call('cloud-vault', { directory, passphrase: phrase, local });

  try {
    // v1 file first (via the legacy login sync), then read it back as v2 entries.
    assert.deepEqual(syncLogins([login]).local, [login]);
    const migrated = syncEntries([]).entries;
    assert.equal(migrated.length, 1);
    assert.equal(migrated[0].kind, 'login');
    assert.deepEqual(migrated[0].allowedApps, ['atomic-browser']);

    const withSecret = syncEntries([secret]).entries;
    const storedSecret = withSecret.find(entry => entry.kind === 'secret');
    assert.equal(storedSecret.password, 'fixture-secret-value');
    assert.deepEqual(storedSecret.allowedApps, ['atomic-terminal']);
    assert.ok(storedSecret.id.length > 0);

    const encrypted = readFileSync(path.join(directory, 'atomic-vault.encrypted'), 'utf8');
    assert.ok(!encrypted.includes('fixture-secret-value') && !encrypted.includes('fixture-signing-passphrase'));

    // A login-only sync must preserve the secret entry.
    const afterLoginSync = syncEntries([]).entries;
    assert.ok(afterLoginSync.some(entry => entry.kind === 'secret'));
    assert.deepEqual(syncLogins([]).local, [login]);

    // Secrets fail closed: no application may read an entry with no allowed apps.
    const rejected = syncEntries([{ ...secret, updated: 30, allowedApps: [] }]);
    assert.equal(rejected.status, 1);
    assert.match(rejected.error, /unsupported entries/);
  } finally {
    rmSync(directory, { recursive: true, force: true });
  }
});

test('a legacy vault can be imported by filename without updating it or exposing general secrets', t => {
  const directory = mkdtempSync(path.join(os.tmpdir(), 'atomic-import-vault-'));
  t.after(() => rmSync(directory, { recursive: true, force: true }));
  const core = path.resolve(__dirname, '../sdk/Atomic.Desktop/bin/Release/net10.0/Atomic.Desktop.dll');
  const passphrase = 'fixture-vault-passphrase-only';
  const login = { origin: 'https://example.org', username: 'fixture-alice', password: 'fixture-password', updated: 10 };
  const secret = { id: '', kind: 'secret', origin: '', username: 'private-fixture', password: 'fixture-secret', updated: 12,
    allowedApps: ['atomic-terminal'] };
  const call = (command, body) => {
    const result = spawnSync('dotnet', [core, command], { input: JSON.stringify(body) + '\n', encoding: 'utf8' });
    assert.equal(result.signal, null, result.stderr);
    return { status: result.status, ...JSON.parse(result.stdout) };
  };
  assert.equal(call('cloud-vault', { directory, passphrase, local: [login] }).status, 0);
  assert.equal(call('vault-sync', { directory, passphrase, entries: [secret] }).status, 0);
  const file = path.join(directory, 'backup.encrypted');
  renameSync(path.join(directory, 'atomic-vault.encrypted'), file);
  const before = readFileSync(file);
  assert.match(call('import-vault', { file, passphrase: 'wrong-password' }).error, /could not be opened/);
  assert.deepEqual(call('import-vault', { file, passphrase }), { status: 0, local: [login] });
  assert.deepEqual(readFileSync(file), before);
});
