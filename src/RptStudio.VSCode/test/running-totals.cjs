const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testRunningTotal({openFile, saveFile, closeFile, history}, sourceFile) {
  const file = path.join(path.dirname(sourceFile), 'NewTotals.rpt');
  const original = await fs.readFile(sourceFile);
  await fs.copyFile(sourceFile, file);
  const view = await openFile(file);
  const toolbar = view.getByRole('group', {name:'Report controls'});
  const picker = toolbar.getByLabel('Field source');
  const dialog = view.getByRole('dialog', {name:'Create Running Total'});
  const select = name => dialog.getByRole('combobox', {name, exact:true});
  const name = dialog.getByRole('textbox', {name:'Running total name'});
  const create = dialog.getByRole('button', {name:'Create', exact:true});

  const title = view.locator('#sheet').getByRole('button', {name:'Select Title1', exact:true});
  const report = view.getByRole('menuitem', {name:'Report', exact:true});
  const command = view.getByRole('menuitem', {name:'New Running Total…'});
  await title.click({button:'right'});
  await report.hover();
  await command.waitFor();
  // A diagonal path to the last command crosses the menu's padding.
  await report.locator('..').dispatchEvent('pointerover', {pointerType:'mouse'});
  assert.equal(await command.isVisible(), true);
  await command.click();
  await name.fill('Cancelled');
  await name.press('Escape');
  await dialog.waitFor({state:'detached'});
  assert.equal(await picker.locator('option[value="#Cancelled"]').count(), 0);

  await title.click({button:'right'});
  await report.press('Enter');
  await command.click();
  await select('Field to summarize').selectOption('Entry.Item');
  assert.equal(await select('Type of summary').locator('option').count(), 8);
  await select('Field to summarize').selectOption('Entry.Amount');
  assert.equal(await select('Type of summary').locator('option').count(), 19);
  await select('Type of summary').selectOption('WeightedAverage');
  await select('Weight field').selectOption('Entry.Units');
  await select('Reset').selectOption({index:1});
  await name.fill('Amount');
  await create.click();
  await dialog.getByRole('alert').filter({hasText:'print field'}).waitFor();
  assert.equal(await select('Weight field').inputValue(), 'Entry.Units');
  await name.fill('Grønn sum');
  await select('Type of summary').selectOption('Sum');
  await create.click();
  await dialog.waitFor({state:'detached'});
  await until(async () => await picker.isVisible() && await picker.inputValue() === '#Grønn sum',
    'Creation did not select the new field for placement');

  const option = picker.locator('option[value="#Grønn sum"]');
  await history('Undo');
  await until(async () => await option.count() === 0, 'Undo left the new running total in the field list');
  await history('Redo');
  await until(async () => await option.count() === 1, 'Redo did not restore the new running total');

  // A condition formula in Basic syntax. A formula field has no "On change of" choice.
  await title.click({button:'right'});
  await report.press('Enter');
  await command.click();
  assert.equal(await select('Evaluate').locator('option', {hasText:'On change of @'}).count(), 0);
  const formula = dialog.getByRole('textbox', {name:'Evaluate formula'});
  assert.equal(await formula.isVisible(), false);
  await select('Evaluate').selectOption({label:'Use a formula'});
  await formula.fill('formula = {Entry.Units} > 1');
  await select('Evaluate syntax').selectOption('Basic');
  await name.fill('Pens counted');
  await create.click();
  await dialog.waitFor({state:'detached'});
  await until(async () => await picker.inputValue() === '#Pens counted', 'Creation did not select the formula total for placement');
  await toolbar.getByRole('button', {name:'Field', exact:true}).click();
  await picker.selectOption('#Grønn sum');
  // Place it in the free space to the right of the price, at any zoom.
  const band = view.locator('#sheet .band').nth(3);
  const scale = await band.evaluate(e => e.getBoundingClientRect().width / e.offsetWidth);
  await band.click({position:{x:Math.round(535 * scale), y:1}});
  const detail = 'Running sum of {Entry.Amount} · Evaluate every record · Reset on change of group 1';
  await until(async () => await view.locator('#properties .binding-detail').first().textContent() === detail,
    'The placed field did not describe the new calculation');
  assert.deepEqual(await fs.readFile(file), original);
  await saveFile(file);
  await closeFile(file);

  const saved = await run('inspect', await fs.readFile(file));
  const before = await run('inspect', original);
  assert.deepEqual(saved.runningTotals.slice(0, -2), before.runningTotals);
  assert.equal(saved.runningTotals.at(-2).name, 'Grønn sum');
  assert.equal(saved.runningTotals.at(-1).name, 'Pens counted');
  const counted = saved.runningTotalEntries.find(e => e.name === 'Pens counted');
  assert.equal(counted.evaluate.formula, 'formula = {Entry.Units} > 1');
  assert.equal(counted.evaluate.syntax, 'Basic');
  assert.equal(counted.canEdit, true);
  const field = saved.sections.find(s => s.name === 'Details').objects.find(o => o.binding === '#Grønn sum');
  assert.equal(field.detail, detail);
  assert.deepEqual(await fs.readFile(sourceFile), original);
  console.log('Installed VS Code created, undid, restored, placed and saved a running total with a group reset, and one with a Basic condition formula.');
  return file;
}

module.exports = {testRunningTotal};
