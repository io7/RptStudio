const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testDeleteControls({page, openFile, saveFile, closeFile, history}, sourceFile, dataFile) {
  const file = path.join(path.dirname(sourceFile), 'DeleteControls.rpt');
  await fs.copyFile(sourceFile, file);
  let view = await openFile(file);
  async function selectObject(kind, name) {
    const entry = view.locator('#tree').getByTitle(kind + ' · ' + name, {exact: true});
    if (await entry.isVisible()) await entry.click();
    else await view.locator('#object-picker').selectOption({label: await entry.getAttribute('aria-label')});
    assert.equal(await view.locator('#properties h3').textContent(), name);
  }

  // Edit Text1, then delete HoursHeading via the Delete control button.
  await selectObject('Text', 'Text1');
  await view.getByLabel('Label text').fill('Kept heading');
  await selectObject('Field heading', 'HoursHeading');
  await view.getByRole('button', {name: 'Delete control'}).click();
  await until(async () => (await view.locator('#tree').getByTitle('Field heading · HoursHeading', {exact: true}).count()) === 0, 'HoursHeading was not deleted');

  // Undo restores HoursHeading and preserves Text1 pending label; Redo deletes HoursHeading again.
  await history('Undo');
  await until(async () => (await view.locator('#tree').getByTitle('Field heading · HoursHeading', {exact: true}).count()) === 1, 'Undo did not restore HoursHeading');
  assert.equal(await view.locator('#properties h3').textContent(), 'HoursHeading');
  await history('Redo');
  await until(async () => (await view.locator('#tree').getByTitle('Field heading · HoursHeading', {exact: true}).count()) === 0, 'Redo did not delete HoursHeading');

  await saveFile(file);
  await closeFile(file);

  // Reopen, verify saved layout, print preview, and exported PDF.
  view = await openFile(file);
  const layout = await run('inspect', await fs.readFile(file));
  const objects = layout.sections.flatMap(s => s.objects);
  assert.equal(objects.find(o => o.name === 'HoursHeading'), undefined);
  assert.equal(objects.find(o => o.name === 'Text1').text, 'Kept heading');

  await view.getByRole('button', {name: 'Print preview', exact: true}).click();
  const dialog = view.getByRole('dialog', {name: 'Print preview'});
  await dialog.getByText('Preview data', {exact: true}).click();
  await dialog.getByLabel('JSON preview data').fill(await fs.readFile(dataFile, 'utf8'));
  await dialog.getByRole('button', {name: 'Apply data'}).click();
  await until(async () => (await dialog.locator('.print-text pre').textContent()).includes('Kept heading'), 'Kept heading missing in print preview');
  assert.ok(!(await dialog.locator('.print-text pre').textContent()).includes('Hours'), 'Deleted HoursHeading still printed');

  await dialog.getByRole('button', {name: 'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Installed VS Code deleted a native control while preserving pending edits, supported undo/redo, saved, reopened, and printed without the deleted control.');

  const drawing = path.join(path.dirname(sourceFile), 'Drawing destination.rpt');
  await fs.copyFile(sourceFile, drawing);
  view = await openFile(drawing);
  await selectObject('Text','Text1');
  await view.getByLabel('Label text').fill('Heading\nLine two\nLine three');
  await selectObject('Box','Frame');
  const offset = view.getByLabel('End offset (twips)');
  const original = await offset.inputValue();
  await offset.fill('200');
  const previous = await offset.elementHandle();
  await view.getByRole('button',{name:'Apply drawing destination'}).click();
  await until(() => previous.evaluate(node => !node.isConnected), 'The box did not update');
  await previous.dispose();
  assert.equal(await view.locator('#properties h3').textContent(), 'Frame');
  assert.equal(await offset.inputValue(), '200');
  await history('Undo');
  await until(async () => await offset.inputValue() === original, 'Undo did not select the original frame');
  await history('Redo');
  await until(async () => await offset.inputValue() === '200', 'Redo did not select the moved frame');
  await saveFile(drawing);
  await closeFile(drawing);
  const saved = await run('inspect',await fs.readFile(drawing));
  assert.equal(saved.sections.flatMap(s => s.objects).find(o => o.name === 'Frame').endpoint.y,200);
  console.log('Installed VS Code kept the same frame selected across a caption edit, changed endpoint, Undo and Redo.');
}
module.exports = {testDeleteControls};
