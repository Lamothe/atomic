import assert from 'node:assert/strict';
import { existsSync, mkdtempSync, mkdirSync, readFileSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { hostname, tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { terminalLog } from '../desktop/diagnostics.mjs';
import { migrateProfile, profileName } from '../desktop/profile.mjs';

test('desktop diagnostics never write to a launcher pipe', () => {
  const stream = { writable: true, write() { assert.fail('wrote to a launcher pipe'); } };
  terminalLog(stream, 'log line');
  const output = [];
  terminalLog({ isTTY: true, writable: true, write: text => output.push(text) }, 'log line');
  assert.deepEqual(output, ['log line\n']);
});

test('profile migration moves the existing library once', () => {
  const data = mkdtempSync(join(tmpdir(), 'atomic-downloader-'));
  try {
    mkdirSync(join(data, 'Swarm', 'library'), { recursive: true });
    writeFileSync(join(data, 'Swarm', 'library', 'engine.state'), 'existing state');
    migrateProfile(data);
    migrateProfile(data);
    assert.equal(readFileSync(join(data, profileName, 'library', 'engine.state'), 'utf8'), 'existing state');
    assert.equal(existsSync(join(data, 'Swarm')), false);
  } finally {
    rmSync(data, { recursive: true, force: true });
  }
});

test('profile migration leaves a running copy’s library alone', { skip: process.platform !== 'linux' }, () => {
  const data = mkdtempSync(join(tmpdir(), 'atomic-downloader-'));
  try {
    mkdirSync(join(data, 'Swarm'));
    symlinkSync(`${hostname()}-${process.pid}`, join(data, 'Swarm', 'SingletonLock'));
    assert.throws(() => migrateProfile(data), /Close the previous ATOMIC Downloader/);
    assert.equal(existsSync(join(data, profileName)), false);
  } finally {
    rmSync(data, { recursive: true, force: true });
  }
});
