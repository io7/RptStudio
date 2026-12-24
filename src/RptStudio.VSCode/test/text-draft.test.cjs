'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');
const {pathToFileURL} = require('node:url');
const {paragraphs, scenarios} = require('../../../tests/fixtures/text-draft-scenarios.json');

const load = async () => (await import(pathToFileURL(path.resolve(__dirname, '../../RptStudio.Web/wwwroot/text-object.js')).href)).createTextDraft;
const show = lines => lines.map(line => line.source + ': ' + line.runs.map(run =>
  (run.field == null ? run.text : '[' + run.field + ']') + (run.font.bold ? '*' : '') + (run.element == null ? '' : '#' + run.element) + (run.copy ? '~' : '')).join('|'));

for (const {name, steps, expected} of scenarios) test('Edit Text Object: ' + name, async () => {
  const draft = (await load())(paragraphs);
  let clip;
  for (const {at, type, typing, field, copy, cut, paste, bold, undo, redo} of steps) {
    if (type != null) draft.replace(...at, draft.textItems(type, at[0]), at, typing);
    if (field != null) draft.replace(...at, [{field, kind: 'Database', style: draft.at(at[0]).style}], at);
    if (copy != null) draft.replace(...at, draft.again(draft.items.slice(...copy), ...at), at);
    if (cut != null) { clip = draft.items.slice(...cut); draft.replace(...cut, [], cut); }
    if (paste != null) draft.replace(...paste, draft.again(clip, ...paste, true), paste);
    if (bold != null) draft.format(...at, {bold}, at);
    for (let i = 0; i < (undo ?? 0); i++) assert.ok(draft.undo([1, 1]));
    for (let i = 0; i < (redo ?? 0); i++) assert.ok(draft.redo([1, 1]));
  }
  assert.deepEqual(show(draft.paragraphs()), expected);
});

test('Edit Text Object restores the selection of each step and copies fields by name', async () => {
  const draft = (await load())(paragraphs);
  assert.equal(draft.text(1, draft.end), 'Dear {customer.name}, terms:\n{@Limit}');
  draft.replace(6, 6, draft.textItems('Ms ', 6), [2, 6]);
  assert.deepEqual(draft.undo([9, 9]), [2, 6]);
  assert.equal(draft.undo([2, 6]), undefined);
  assert.deepEqual(draft.redo([2, 6]), [9, 9]);
  // A run with another color is a run of its own, also when the rest is the same.
  draft.format(1, 3, {color: '#FF0000'}, [1, 3]);
  assert.deepEqual(draft.paragraphs()[0].runs.slice(0, 2).map(run => [run.text, run.color]), [['De', '#FF0000'], ['ar Ms ', '#000000']]);
});
