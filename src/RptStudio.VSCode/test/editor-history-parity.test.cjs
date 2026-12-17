'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const os = require('node:os');
const {Report} = require('../document');
const {run} = require('../engine');

const root = path.resolve(__dirname, '../../..');
const scenarioPath = path.join(root, 'tests/fixtures/editor-history-scenarios.json');

function findObject(layout, name) {
  const found = layout.sections.flatMap(s => s.objects).find(o => o.name === name);
  assert.ok(found, `Expected object ${name}`);
  return found;
}

function tryFindObject(layout, name) {
  return layout.sections.flatMap(s => s.objects).find(o => o.name === name);
}

test('VS Code history counts one step per shared gesture and round-trips undo/redo', async () => {
  const scenarios = JSON.parse(await fs.readFile(scenarioPath, 'utf8'));
  const dir = await fs.mkdtemp(path.join(os.tmpdir(), 'rptstudio-history-parity-'));
  try {
    const file = path.join(dir, path.basename(scenarios.fixture));
    await fs.copyFile(path.join(root, scenarios.fixture), file);
    const doc = await Report.open({fsPath: file});
    const undoStack = [];
    const redoStack = [];
    const pushStep = step => {
      if (!step) return;
      undoStack.push(step);
      redoStack.length = 0;
    };

    for (const gesture of scenarios.gestures) {
      const beforeSteps = undoStack.length;
      if (gesture.action === 'insertControl') {
        const result = await doc.insert({
          scope: '',
          section: gesture.section,
          kind: gesture.kind,
          name: gesture.name,
          bounds: gesture.bounds
        }, doc.epoch);
        pushStep(result);
      } else if (gesture.action === 'setBounds') {
        const obj = findObject(doc.layout, gesture.target);
        const sameAsOriginal = ['left', 'top', 'width', 'height'].every(k => obj.bounds[k] === gesture.bounds[k]);
        const entry = doc.change([{group: 'bounds', id: obj.id, value: sameAsOriginal ? null : gesture.bounds}], doc.epoch);
        pushStep(entry);
      } else if (gesture.action === 'setDrawingStyle') {
        const obj = findObject(doc.layout, gesture.target);
        const current = doc.edits.drawingStyles[obj.id] ?? obj.drawingStyle;
        const next = {...current, widthTwips: gesture.widthTwips};
        const sameAsOriginal = Object.keys(next).every(k => next[k] === obj.drawingStyle[k]);
        const entry = doc.change([{group: 'drawingStyles', id: obj.id, value: sameAsOriginal ? null : next}], doc.epoch);
        pushStep(entry);
      } else if (gesture.action === 'captionSession') {
        const obj = findObject(doc.layout, gesture.target);
        const beforeValue = doc.edits.labels[obj.id] ?? null;
        const gestureId = 'parity-' + gesture.id;
        for (const typed of gesture.inputs) {
          const entry = doc.change([{group: 'labels', id: obj.id, value: typed === obj.text ? null : typed}], doc.epoch, gestureId);
          pushStep(entry);
        }
        if (gesture.cancel) {
          const entry = doc.change([{group: 'labels', id: obj.id, value: beforeValue}], doc.epoch, gestureId);
          pushStep(entry);
        }
        const ended = doc.endGesture(gestureId);
        if (ended?.unchanged) {
          const index = undoStack.lastIndexOf(ended.entry);
          if (index >= 0) undoStack.splice(index, 1);
        }
      } else if (gesture.action === 'setObjectFormat') {
        const obj = findObject(doc.layout, gesture.target);
        const result = await doc.setObjectFormat({
          target: {scope: '', index: obj.formatIndex},
          properties: gesture.properties
        }, doc.epoch);
        pushStep(result);
      } else if (gesture.action === 'deleteControl') {
        const obj = findObject(doc.layout, gesture.target);
        const result = await doc.deleteControl(obj.id, '', doc.epoch);
        pushStep(result);
      } else {
        assert.fail('Unknown gesture action: ' + gesture.action);
      }
      assert.equal(undoStack.length - beforeSteps, gesture.expectedSteps, `Step count mismatch for gesture ${gesture.id}`);
    }

    assert.equal(undoStack.length, scenarios.expectedTotalSteps);
    assert.equal(tryFindObject(doc.layout, 'HistoryBox'), undefined);
    assert.equal(findObject(doc.layout, 'Text1').text, 'Part 1 and 2');

    // Undo every step and confirm clean restoration.
    let undone = 0;
    while (undoStack.length) {
      const step = undoStack.pop();
      const changed = await step.undo();
      assert.notEqual(changed, false, `Undo step ${undone + 1} did not apply`);
      redoStack.push(step);
      undone++;
    }
    assert.equal(undone, scenarios.expectedTotalSteps);
    assert.equal(tryFindObject(doc.layout, 'HistoryBox'), undefined);
    assert.deepEqual({...doc.edits.labels}, {});
    assert.deepEqual({...doc.edits.bounds}, {});

    // Redo every step and confirm final state matches.
    let redone = 0;
    while (redoStack.length) {
      const step = redoStack.pop();
      const changed = await step.redo();
      assert.notEqual(changed, false, `Redo step ${redone + 1} did not apply`);
      undoStack.push(step);
      redone++;
    }
    assert.equal(redone, scenarios.expectedTotalSteps);
    assert.equal(tryFindObject(doc.layout, 'HistoryBox'), undefined);
    assert.equal(findObject(doc.layout, 'Text1').text, 'Part 1 and 2');
    const format = await run('inspect-format', doc.bytes, {scope: '', index: findObject(doc.layout, 'Text1').formatIndex, formatDialog: true});
    const canGrow = format.properties.find(p => p.key === 'CanGrow');
    assert.equal(canGrow.value, 'true');
  } finally {
    await fs.rm(dir, {recursive: true, force: true});
  }
});

test('VS Code keeps one undo step for sidebar edits where Visual Studio clears history', async () => {
  const scenarios = JSON.parse(await fs.readFile(scenarioPath, 'utf8'));
  const dir = await fs.mkdtemp(path.join(os.tmpdir(), 'rptstudio-history-div-'));
  try {
    const file = path.join(dir, path.basename(scenarios.divergenceFixture));
    await fs.copyFile(path.join(root, scenarios.divergenceFixture), file);
    const doc = await Report.open({fsPath: file});
    const text1 = findObject(doc.layout, 'Text1');
    const city = findObject(doc.layout, 'CustomerCity1');
    const pivot = findObject(doc.layout, 'Pivot');

    const fontStep = doc.change([{group: 'fonts', id: text1.id, value: {...text1.font, bold: !text1.font.bold}}], doc.epoch);
    assert.ok(fontStep, 'Font change should produce one undo step in VS Code');
    const altBinding = doc.layout.bindings.find(b => b.type === city.bindingType && b.source !== city.binding);
    assert.ok(altBinding, 'Expected an alternate binding for CustomerCity1');
    const bindingStep = doc.change([{group: 'bindings', id: city.id, value: altBinding.source}], doc.epoch);
    assert.ok(bindingStep, 'Binding change should produce one undo step in VS Code');
    const gridStep = doc.change([{group: 'grids', id: pivot.id, value: {...pivot.crossTab.options, rowGrandTotals: !pivot.crossTab.options.rowGrandTotals}}], doc.epoch);
    assert.ok(gridStep, 'Grid option change should produce one undo step in VS Code');

    assert.equal(gridStep.undo(), true);
    assert.equal(bindingStep.undo(), true);
    assert.equal(fontStep.undo(), true);
    assert.deepEqual({...doc.edits.fonts}, {});
    assert.deepEqual({...doc.edits.bindings}, {});
    assert.deepEqual({...doc.edits.grids}, {});
  } finally {
    await fs.rm(dir, {recursive: true, force: true});
  }
});
