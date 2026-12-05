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
    const start = code.slice(0, code.indexOf(';LAYER:0'));
    assert.match(start, /M109 S200\n;Prime nozzle along the left edge\nG92 E0\nG0 X3 Y20 F4200\nG1 Z0\.28 F600\nG1 Y200 E14 F1200\nG0 X3\.6 F2000\nG1 Y20 E28 F1200\nG92 E0/);
    assert.match(code.slice(code.lastIndexOf(';TIME_ELAPSED:')), /G90\nG0 Z10\.000 F600\nG0 X0 Y0 F4200\nM400\nM84 X Y E/);
    assert.doesNotMatch(code, /;ATOMIC_END_MOVES/);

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
    assert.doesNotMatch(code, /^G0 X0 Y0\b/m);
    assert.match(code, /^;XY park skipped: less than 1 mm of Z travel remains$/m);
  } finally {
    await rm(dir, { recursive: true, force: true });
  }
});

test('parks near the height limit with only the available Z clearance', {
  skip: !engineAvailable && 'Install CuraEngine to exercise G-code generation',
}, async () => {
  const dir = await mkdtemp(join(tmpdir(), 'atomic-slicer-test-'));
  try {
    const output = join(dir, 'near-limit.gcode');
    await slicePlate({ meshes: [box(15, 15, 298, 80, 80)], settings, output });
    const code = await readFile(output, 'utf8');
    const end = code.slice(code.lastIndexOf(';TIME_ELAPSED:'));
    assert.match(end, /G0 Z300\.000 F600\nG0 X0 Y0 F4200\nM400\nM84 X Y E/);
  } finally {
    await rm(dir, { recursive: true, force: true });
  }
});
