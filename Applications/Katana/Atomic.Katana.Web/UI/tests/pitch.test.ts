import assert from 'node:assert/strict';
import { test } from 'node:test';
import { closestNote, createPitchDetector } from '../src/editor/pitch.ts';

const frequencyOf = (note: number) => 440 * 2 ** ((note - 69) / 12);

test('the tuner identifies all 12 chromatic notes and the octave', () => {
  const names = ['C', 'C♯', 'D', 'D♯', 'E', 'F', 'F♯', 'G', 'G♯', 'A', 'A♯', 'B'];
  for (const [index, name] of names.entries()) {
    assert.deepEqual(closestNote(frequencyOf(60 + index)), { name, octave: 4, cents: 0 });
  }
  assert.deepEqual(closestNote(frequencyOf(71.8)), { name: 'C', octave: 5, cents: -20 });
  assert.deepEqual(closestNote(frequencyOf(40.15)), { name: 'E', octave: 2, cents: 15 });
});

test('pitch detection follows the fundamental of detuned strings across sample rates', () => {
  for (const sampleRate of [44100, 48000, 96000]) {
    const frameSize = 2 ** Math.ceil(Math.log2(sampleRate * 0.085));
    const detect = createPitchDetector(sampleRate, frameSize);
    for (const note of [33.18, 39.82, 45, 50, 55, 59, 64.21, 72.16, 88.12]) {
      const expected = frequencyOf(note);
      const samples = Float32Array.from({ length: frameSize }, (_, index) => {
        const phase = 2 * Math.PI * index * expected / sampleRate;
        return (0.2 * Math.sin(phase) + 0.45 * Math.sin(2 * phase) + 0.17 * Math.sin(3 * phase))
          * Math.exp(-index / frameSize);
      });
      const actual = detect(samples);
      assert.ok(actual !== null, `No pitch detected for ${expected} Hz at ${sampleRate} Hz`);
      assert.ok(Math.abs(1200 * Math.log2(actual / expected)) < 2, `Expected ${expected} Hz, got ${actual} Hz`);
    }
  }
});

test('silence, DC offset and unpitched noise do not produce a note', () => {
  const samples = new Float32Array(4096);
  const detect = createPitchDetector(48000, samples.length);
  assert.equal(detect(samples), null);
  assert.equal(detect(samples.fill(0.05)), null);
  let seed = 1;
  const noise = samples.map(() => {
    seed = (Math.imul(seed, 1664525) + 1013904223) >>> 0;
    return seed / 2 ** 32 - 0.5;
  });
  assert.equal(detect(noise), null);
});
