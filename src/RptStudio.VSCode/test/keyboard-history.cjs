const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

// Shared Batch 1 keyboard and history acceptance flow in installed VS Code:
// insert a Box, nudge with arrow keys to the section bounds (with no-op edge clamp),
// delete with keyboard, undo/redo across structural and bounds steps, save and reopen.
async function testKeyboardAndHistory({page, history, openFile, closeFile, saveFile}, sourceFile) {
  const file = path.join(path.dirname(sourceFile), 'KeyboardHistory.rpt');
  await fs.copyFile(sourceFile, file);
  const initial = await run('inspect', await fs.readFile(file));
  let n = 1;
  while (initial.sections.some(s => s.objects.some(o => o.name === 'Box' + n))) n++;
  const boxName = 'Box' + n;

  let view = await openFile(file);
  const tab = page.getByRole('tab', {name: path.basename(file), exact: true});
  const dirty = () => tab.evaluate(node => node.classList.contains('dirty'));
  const boxItem = () => view.getByRole('button', {name: 'Select ' + boxName, exact: true});
  const focused = locator => locator.evaluate(node => node === document.activeElement).catch(() => false);
  const inspector = async key => {
    const input = view.getByLabel(key + ' in twips');
    if (!await input.isVisible()) await view.getByText('Position and size', {exact: true}).click();
    return Number(await input.inputValue());
  };

  // 1. Insert a Box in section 0 and confirm selection, dirty state and focus.
  await view.locator('.report-tools').getByRole('button', {name: 'Box', exact: true}).click();
  await view.locator('#sheet .band').first().focus();
  await view.locator('#sheet .band').first().press('Enter');
  await until(async () => await view.locator('#properties h3').textContent() === boxName, 'Inserted ' + boxName + ' was not selected');
  await until(() => focused(boxItem()), 'Inserted ' + boxName + ' did not receive keyboard focus');
  assert.equal(await dirty(), true, 'Report should be dirty after insert');
  const startLeft = await inspector('Left');
  const startTop = await inspector('Top');
  const boxWidth = await inspector('Width');
  const boxHeight = await inspector('Height');

  // 2. Move with ArrowRight (15 twips), Shift+ArrowRight (150 twips) and ArrowDown (15 twips).
  await boxItem().press('ArrowRight');
  await until(async () => await inspector('Left') === startLeft + 15, 'ArrowRight did not move 15 twips');
  await until(() => focused(boxItem()), 'ArrowRight lost keyboard focus');
  await boxItem().press('Shift+ArrowRight');
  await until(async () => await inspector('Left') === startLeft + 165, 'Shift+ArrowRight did not move 150 twips');
  await until(() => focused(boxItem()), 'Shift+ArrowRight lost keyboard focus');
  await boxItem().press('ArrowDown');
  await until(async () => await inspector('Top') === startTop + 15, 'ArrowDown did not move 15 twips');
  await until(() => focused(boxItem()), 'ArrowDown lost keyboard focus');
  const movedTop = await inspector('Top');

  // 3. Position near the right edge, then nudge to the exact page edge and verify clamping no-op.
  const bandWidthPx = await view.locator('#sheet .band').first().evaluate(el => el.offsetWidth);
  const pageLimit = Math.min(32767, Math.floor(bandWidthPx * 15) - boxWidth);
  const nearEdge = Math.max(startLeft + 165, pageLimit - 10);
  await view.getByLabel('Left in twips').fill(String(nearEdge));
  await view.getByRole('button', {name: 'Apply bounds (twips)'}).click();
  await until(async () => await inspector('Left') === nearEdge, 'Apply bounds did not move near edge');
  await boxItem().focus();
  await boxItem().press('ArrowRight');
  await until(async () => await inspector('Left') === pageLimit, 'ArrowRight did not clamp at page edge ' + pageLimit);
  await until(() => focused(boxItem()), 'Edge ArrowRight lost keyboard focus');
  // One more ArrowRight past the edge must be a no-op and add no undo step.
  await boxItem().press('ArrowRight');
  assert.equal(await inspector('Left'), pageLimit);

  // 4. Delete with Delete key, then Undo Delete, Undo edge nudge, Redo edge nudge, Redo Delete.
  await boxItem().press('Delete');
  await until(async () => await boxItem().count() === 0, 'Delete key did not remove ' + boxName);
  assert.equal(await dirty(), true);

  await history('Undo');
  await until(async () => await boxItem().count() === 1, 'Undo did not restore ' + boxName);
  assert.equal(await view.locator('#properties h3').textContent(), boxName, 'Undo must select the restored box');
  await until(() => focused(boxItem()), 'Undo did not put keyboard focus back on ' + boxName);
  await until(async () => await view.locator('#properties h3').textContent() === boxName && await inspector('Left') === pageLimit, 'Restored ' + boxName + ' did not keep edge position');
  await history('Undo');
  await until(async () => await inspector('Left') === nearEdge, 'Second Undo did not step back the edge nudge');
  await history('Redo');
  await until(async () => await inspector('Left') === pageLimit, 'Redo did not restore edge position');
  await history('Redo');
  await until(async () => await boxItem().count() === 0, 'Second Redo did not delete ' + boxName);

  // 5. Undo Delete once, save, close and reopen to verify persisted clamped bounds.
  await history('Undo');
  await until(async () => await boxItem().count() === 1, 'Undo before save did not restore ' + boxName);
  await until(() => focused(boxItem()), 'Repeated Undo did not restore focus to ' + boxName);
  await until(async () => await inspector('Left') === pageLimit, 'Restored ' + boxName + ' before save did not keep edge position');
  await saveFile(file);
  assert.equal(await dirty(), false, 'Saved report should be clean');
  await closeFile(file);

  view = await openFile(file);
  const saved = (await run('inspect', await fs.readFile(file))).sections[0].objects.find(o => o.name === boxName);
  assert.ok(saved, 'Saved ' + boxName + ' missing after reopen');
  assert.deepEqual(
    {left: saved.bounds.left, top: saved.bounds.top, width: saved.bounds.width, height: saved.bounds.height},
    {left: pageLimit, top: movedTop, width: boxWidth, height: boxHeight}
  );
  assert.equal(await dirty(), false, 'Reopened report should be clean');
  await closeFile(file);
  console.log('Installed VS Code verified keyboard and history flow on ' + boxName + ': insert focus, arrow/Shift-arrow nudges, edge clamp, Delete, Undo/Redo, save and reopen at Left=' + pageLimit + ' Top=' + movedTop + '.');
}

module.exports = {testKeyboardAndHistory};
