import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { once } from 'node:events';
import { mkdtemp, readFile, readdir, rename, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { createInterface } from 'node:readline';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const dll = join(root, 'backend/bin/Release/net10.0/Atomic.Studio.Backend.dll');

function monoWav() {
  const bytes = Buffer.alloc(44 + 4800 * 2);
  bytes.write('RIFF'); bytes.writeUInt32LE(bytes.length - 8, 4); bytes.write('WAVEfmt ', 8);
  bytes.writeUInt32LE(16, 16); bytes.writeUInt16LE(1, 20); bytes.writeUInt16LE(1, 22);
  bytes.writeUInt32LE(48000, 24); bytes.writeUInt32LE(96000, 28); bytes.writeUInt16LE(2, 32);
  bytes.writeUInt16LE(16, 34); bytes.write('data', 36); bytes.writeUInt32LE(bytes.length - 44, 40);
  bytes.writeInt16LE(2048, 44);
  return bytes;
}

function form(project, audio = new Map()) {
  const body = new FormData();
  body.set('project.json', new Blob([JSON.stringify(project)]), 'project.json');
  for (const [id, wav] of audio) body.append(`audio/${id}.wav`, new Blob([wav]), `${id}.wav`);
  return body;
}

test('portable files round-trip their audio and failed saves leave the destination intact', { timeout: 15000 }, async t => {
  const tmp = await mkdtemp(join(tmpdir(), 'studio-package-test-'));
  const token = randomUUID();
  const backend = spawn('dotnet', [dll], {
    cwd: root,
    env: { ...process.env, ATOMIC_STUDIO_TOKEN: token, ATOMIC_STUDIO_STATE: join(tmp, 'legacy'), ATOMIC_STUDIO_RENDERER: join(root, 'dist') },
    stdio: ['pipe', 'pipe', 'inherit'],
  });
  const closed = once(backend, 'close');
  t.after(async () => { backend.stdin.end(); await closed; await rm(tmp, { recursive: true, force: true }); });
  const lines = createInterface({ input: backend.stdout });
  let origin;
  for await (const line of lines) {
    if (line.startsWith('ATOMIC_STUDIO_READY ')) { origin = line.split(' ')[1]; break; }
  }
  assert.ok(origin, 'Studio backend should start');
  const fileRequest = (path, options = {}, suffix = '') => {
    const headers = { 'X-Audio-Studio-Token': token };
    if (path) headers['X-Audio-Studio-Project-Path'] = Buffer.from(path).toString('base64');
    return fetch(origin + '/studio-file' + suffix, { ...options, headers });
  };
  const assetId = randomUUID();
  const wav = monoWav();
  const project = {
    version: 1, id: randomUUID(), name: 'Round trip',
    tracks: [{ id: 'track-1', name: 'Bass', volume: 0.8, pan: -0.2, reverb: 0, mute: false, solo: false,
      clips: [{ id: 'clip-1', assetId, start: 4, offset: 0.01, duration: 0.08 }, { id: 'clip-2', assetId, start: 8, offset: 0, duration: 0.025 }] }],
  };
  const file = join(tmp, '録音 & takes.atomicstudio');
  const put = (value, audio) => fileRequest(file, { method: 'PUT', body: form(value, audio) });
  assert.equal((await fileRequest()).status, 404);
  assert.equal((await fileRequest(join(tmp, 'not-a-project.txt'))).status, 400);
  const saved = await put(project, new Map([[assetId, wav]]));
  assert.equal(saved.status, 204, await saved.text());
  const before = await readFile(file);
  assert.equal(before.subarray(0, 2).toString(), 'PK');

  const missingAudio = await put(project);
  assert.equal(missingAudio.status, 400, await missingAudio.text());
  const corruptAudio = await put(project, new Map([[assetId, Buffer.from('not audio')]]));
  assert.equal(corruptAudio.status, 400, await corruptAudio.text());
  assert.deepEqual(await readFile(file), before);

  const moved = join(tmp, 'Moved.atomicstudio');
  await rename(file, moved);
  const opened = await fileRequest(moved);
  assert.equal(opened.status, 200);
  const reopened = await opened.json();
  assert.equal(reopened.name, project.name);
  assert.deepEqual(reopened.tracks.map(({ eq, ...track }) => track), project.tracks);
  const audio = await fileRequest(moved, {}, `/assets/${assetId}`);
  assert.equal(audio.status, 200);
  assert.deepEqual(Buffer.from(await audio.arrayBuffer()), wav);
  assert.equal((await fileRequest(moved, {}, `/assets/${randomUUID()}`)).status, 400);

  const corrupt = join(tmp, 'Truncated.atomicstudio');
  await writeFile(corrupt, before.subarray(0, 7));
  assert.equal((await fileRequest(corrupt)).status, 400);
  assert.deepEqual((await readdir(tmp)).sort(), ['Moved.atomicstudio', 'Truncated.atomicstudio']);
});
