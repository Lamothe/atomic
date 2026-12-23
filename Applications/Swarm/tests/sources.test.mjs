import { strict as assert } from 'node:assert';
import { test } from 'node:test';
import { sourcesFromArgs } from '../desktop/sources.mjs';

test('accepts magnets and absolute torrent paths and file URLs', () => {
  const magnet = 'magnet:?xt=urn:btih:0123456789012345678901234567890123456789';
  assert.deepEqual(sourcesFromArgs(['electron', '--class=atomic-downloader', magnet, '/tmp/a.torrent', 'file:///tmp/a%20b.torrent', '/tmp/no.txt']),
    [magnet, '/tmp/a.torrent', '/tmp/a b.torrent']);
});

test('normalises the GTK launcher’s magnet URI without changing its query', () => {
  const query = 'xt=urn:btih:0123456789012345678901234567890123456789&dn=ATOMIC%20test&tr=udp%3A%2F%2Fexample.org%3A1337';
  assert.deepEqual(sourcesFromArgs([`magnet:///?${query}`, `magnet://other/?${query}`]), [`magnet:?${query}`]);
});
