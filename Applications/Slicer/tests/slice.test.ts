import assert from 'node:assert/strict';
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { spawnSync } from 'node:child_process';
import { test } from 'node:test';
import { slicePlate } from '../desktop/slice.mjs';
import { box } from './fixture.ts';

const engineAvailable = !spawnSync(process.env.CURA_ENGINE || 'CuraEngine', ['help'], { stdio: 'ignore' }).error;
const settings = { material: 'PLA', layerHeight: 0.20, infill: 20 };

test('exports two parts at the previewed coordinates with bounded stock Marlin G-code', {
  skip: !engineAvailable && 'Install CuraEngine to exercise G-code generation',
}, async () => {
  const dir = await mkdtemp(join(tmpdir(), 'atomic-slicer-test-'));
  try {
    const output = join(dir, 'plate.gcode');
    const result = await slicePlate({
      meshes: [box(20, 20, 5, 40, 50), box(15, 20, 5, 140, 150)],
      settings, output,
    });
    const code = await readFile(output, 'utf8');
    assert.equal(result.layers, 25);
    assert.match(code, /^;FLAVOR:Marlin/m);
    assert.match(code, /^;TIME:\d+$/m);
    assert.doesNotMatch(code, /;TIME:6666|;TYPE:SUPPORT|;Filament used: 0m/);
    assert.match(code, /^G28$/m);
    assert.match(code, /^M190 S60$/m);
    assert.match(code, /^M109 S200$/m);
    assert.match(code, /^M104 S0$/m);
    assert.match(code, /^M140 S0$/m);

    const expected = [[40, 60, 50, 70], [140, 155, 150, 170]];
    const seen = new Set<number>();
    let current = -1;
    for (const line of code.split('\n')) {
      if (line.startsWith(';MESH:')) current = Number(line.match(/part-(\d+)\.stl$/)?.[1]) - 1;
      if (line.startsWith(';LAYER:')) current = -1;
      if (current < 0 || !Number.isInteger(current) || !/^G1\s.+\sE\d/.test(line)) continue;
      const [minX, maxX, minY, maxY] = expected[current];
      const x = line.match(/ X([\d.]+)/)?.[1];
      const y = line.match(/ Y([\d.]+)/)?.[1];
      if (x === undefined && y === undefined) continue;
      if (x !== undefined) assert.ok(Number(x) >= minX && Number(x) <= maxX, line);
      if (y !== undefined) assert.ok(Number(y) >= minY && Number(y) <= maxY, line);
      seen.add(current);
    }
    assert.deepEqual([...seen].sort(), [0, 1]);
  } finally {
    await rm(dir, { recursive: true, force: true });
  }
});

test('a plate with invalid placement leaves the existing output alone', async () => {
  const dir = await mkdtemp(join(tmpdir(), 'atomic-slicer-test-'));
  try {
    const output = join(dir, 'plate.gcode');
    await writeFile(output, 'old output');
    await assert.rejects(slicePlate({ meshes: [box(8, 8, 5, 0, 0)], settings, output }), /printable area/);
    assert.equal(await readFile(output, 'utf8'), 'old output');
  } finally {
    await rm(dir, { recursive: true, force: true });
  }
});

test('the draft layer height stays inside the full 300 mm build volume', {
  skip: !engineAvailable && 'Install CuraEngine to exercise G-code generation',
}, async () => {
  const dir = await mkdtemp(join(tmpdir(), 'atomic-slicer-test-'));
  try {
    const output = join(dir, 'tall.gcode');
    const result = await slicePlate({
      meshes: [box(15, 15, 300, 80, 80)],
      settings: { material: 'PETG', layerHeight: 0.24, infill: 0 },
      output,
    });
    assert.ok(result.layers > 1200);
    const code = await readFile(output, 'utf8');
    assert.match(code, /^M109 S235$/m);
    assert.match(code, /^M190 S75$/m);
    assert.doesNotMatch(code, /;TYPE:FILL/);
  } finally {
    await rm(dir, { recursive: true, force: true });
  }
});
