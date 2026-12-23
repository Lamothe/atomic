import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { test } from 'node:test';
import { parse } from 'vue/compiler-sfc';

function* elements(node) {
  if (node.tag) yield node;
  for (const child of node.children ?? []) yield* elements(child);
}

function attribute(node, name) {
  return node.props.find(prop => prop.name === name && prop.value)?.value.content;
}

function hasClass(node, name) {
  return attribute(node, 'class')?.split(/\s+/).includes(name);
}

test('Studio keeps project actions in the main toolbar, not in a separate top row', async () => {
  const source = await readFile(new URL('../src/pages/AudioStudioPage.vue', import.meta.url), 'utf8');
  const { descriptor, errors } = parse(source);
  assert.deepEqual(errors, []);
  const controls = [...elements(descriptor.template.ast)];
  assert.ok(!controls.some(node => hasClass(node, 'studio-brand') || hasClass(node, 'project-bar')));
  const toolbar = controls.find(node => hasClass(node, 'studio-toolbar'));
  assert.ok(toolbar, 'Studio should have a main toolbar');
  const files = [...elements(toolbar)].find(node => hasClass(node, 'file-buttons'));
  assert.ok(files, 'The file controls should be inside the main toolbar');
  assert.deepEqual([...elements(files)].filter(node => node.tag === 'button').map(node => attribute(node, 'aria-label')),
    ['Open project', 'Save project']);
});
