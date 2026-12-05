import assert from 'node:assert/strict';
import { test } from 'node:test';
import { machine } from '../machine.mjs';
import { autoFit, plateIssues } from '../src/layout.ts';
import { createPart, findBase, printVertices, rotatePart } from '../src/model.ts';
import { asciiStl, binaryStl, box } from './fixture.ts';

test('opens ASCII and binary STLs and keeps their original base when it fits', () => {
  const vertices = box(13, 24, 8, 600, -150);
  for (const [id, file] of [asciiStl(vertices), binaryStl(vertices)].entries()) {
    const part = createPart(file, 'box', id + 1);
    assert.equal(part.triangles, 12);
    assert.deepEqual(part.bounds.size.toArray(), [13, 24, 8]);
    const print = printVertices(part);
    assert.equal(Math.min(...print.filter((_, index) => index % 3 === 2)), 0);
  }
});

test('manual rotation drops the part to the bed and Find flat base chooses a broad face', () => {
  const part = createPart(asciiStl(box(5, 22, 50)), 'tall', 1);
  const angled = rotatePart(part, 'X', 45);
  assert.ok(angled.bounds.size.z > 50);
  const vertices = printVertices(angled);
  assert.ok(Math.abs(Math.min(...vertices.filter((_, index) => index % 3 === 2))) < 0.001);
  const flat = findBase(angled);
  assert.ok(flat);
  assert.ok(Math.abs(flat.bounds.size.z - 5) < 0.001);
});

test('auto-fit quarter-turns multiple long parts and leaves clearance for the purge line', () => {
  const model = (id: number, width: number, depth: number) => createPart(asciiStl(box(width, depth, 5)), 'box', id);
  const fit = autoFit([model(1, 216, 80), model(2, 216, 80)]);
  assert.equal(plateIssues(fit).size, 0);
  for (const part of fit) {
    assert.ok(Math.abs(part.bounds.size.y - 216) < 0.001);
    assert.ok(part.x - part.bounds.size.x / 2 >= machine.plate.left);
  }
});

test('parts that exceed plate capacity are marked and kept apart', () => {
  const parts = [1, 2].map(id => createPart(binaryStl(box(175, 175, 10)), 'box', id));
  const fit = autoFit(parts);
  assert.equal(plateIssues(parts).size, 2);
  assert.equal(plateIssues(fit).size, 1);
  assert.ok(fit.some(part => part.x > machine.width));
});

test('rejects truncated or non-finite binary geometry', () => {
  const binary = binaryStl(box(10, 10, 10));
  assert.throws(() => createPart(binary.slice(0, 55), 'bad', 1));
  new DataView(binary).setFloat32(96, NaN, true);
  assert.throws(() => createPart(binary, 'bad', 1), /invalid coordinates/);
});
