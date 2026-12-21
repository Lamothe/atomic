import { strict as assert } from 'node:assert';
import { test } from 'node:test';
import { sourcesFromArgs } from '../desktop/sources.mjs';

test('accepts magnets and absolute torrent paths and file URLs', () => {
  const magnet = 'magnet:?xt=urn:btih:0123456789012345678901234567890123456789';
  assert.deepEqual(sourcesFromArgs(['electron', '--class=atomic-downloader', magnet, '/tmp/a.torrent', 'file:///tmp/a%20b.torrent', '/tmp/no.txt']),
    [magnet, '/tmp/a.torrent', '/tmp/a b.torrent']);
});
