import assert from 'node:assert/strict';
import test from 'node:test';
import {
  formatBytes,
  formatEta,
  formatRatio,
  formatSpeed,
  isMagnet,
  magnetLinks,
  matchesFilter,
  statusLabel,
  statusTone,
} from '../src/modules/downloader/format.ts';

test('formatBytes scales with binary units', () => {
  assert.equal(formatBytes(0), '0 B');
  assert.equal(formatBytes(512), '512 B');
  assert.equal(formatBytes(2048), '2 KB');
  assert.equal(formatBytes(5 * 1024 * 1024), '5 MB');
  assert.equal(formatBytes(1_500_000_000), '1.4 GB');
});

test('formatSpeed is empty for an idle connection', () => {
  assert.equal(formatSpeed(0), '—');
  assert.equal(formatSpeed(-1), '—');
  assert.equal(formatSpeed(1024 * 100), '100 KB/s');
});

test('formatEta shortens long waits and handles missing values', () => {
  assert.equal(formatEta(null), '—');
  assert.equal(formatEta(undefined), '—');
  assert.equal(formatEta(30), '<1m');
  assert.equal(formatEta(90), '1m');
  assert.equal(formatEta(3600), '1h');
  assert.equal(formatEta(5400), '1h 30m');
  assert.equal(formatEta(100_000), '1d 3h');
});

test('formatRatio uses transferred bytes and tolerates empty downloads', () => {
  assert.equal(formatRatio(0, 0), '—');
  assert.equal(formatRatio(200, 100), '2.00');
  assert.equal(formatRatio(50, 200), '0.25');
});

test('status text and tone map engine states to the UI', () => {
  assert.equal(statusLabel('Hashing'), 'Checking');
  assert.equal(statusLabel('Seeding'), 'Seeding');
  assert.equal(statusTone('Seeding'), 'up');
  assert.equal(statusTone('Downloading'), 'down');
  assert.equal(statusTone('Error'), 'error');
  assert.equal(statusTone('Paused'), 'idle');
});

test('filters classify transfers', () => {
  assert.ok(matchesFilter('downloading', 'Downloading', 40));
  assert.ok(!matchesFilter('downloading', 'Seeding', 100));
  assert.ok(matchesFilter('seeding', 'Seeding', 100));
  assert.ok(matchesFilter('paused', 'Stopped', 0));
  assert.ok(matchesFilter('completed', 'Downloading', 100));
  assert.ok(!matchesFilter('completed', 'Downloading', 99));
  assert.ok(matchesFilter('all', 'Error', 0));
});

test('magnet parsing ignores surrounding text and accepts several links', () => {
  const first = 'magnet:?xt=urn:btih:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA';
  const second = 'magnet:?xt=urn:btih:BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB';
  assert.deepEqual(magnetLinks(`Add these:\n${first}\n${second}\nthanks`), [first, second]);
  assert.equal(isMagnet(` ${first} `), true);
  assert.equal(isMagnet('/home/user/file.torrent'), false);
});
