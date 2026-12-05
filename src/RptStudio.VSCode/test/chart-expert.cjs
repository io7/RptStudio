const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {until} = require('./desktop.cjs');

async function testChartExpert({openFile, closeFile, saveFile, history}, gallery) {
  const file = path.join(path.dirname(gallery), 'Chart titles.rpt');
  await fs.copyFile(gallery, file);
  let view = await openFile(file);
  const chart = name => view.locator('#sheet').getByRole('button', {name:'Select '+name, exact:true});
  const editor = () => view.getByRole('dialog', {name:'Chart Expert', exact:true});
  const expert = view => view.getByRole('menuitem', {name:'Chart Expert…', exact:true});
  async function open(name, keyboard = false) {
    const node = chart(name);
    await node.press('Shift+F10');
    const format = view.getByRole('menuitem', {name:'Format Chart…', exact:true});
    if (keyboard) {
      await format.press('ArrowDown');
      assert.equal(await expert(view).evaluate(e => document.activeElement === e), true);
      await expert(view).press('Enter');
    } else await expert(view).click();
    const dialog = editor();
    assert.equal(await dialog.getByRole('tab', {name:'Text', exact:true}).getAttribute('aria-selected'), 'true');
    return dialog;
  }
  let dialog = await open('Chart0', true);
  await dialog.getByLabel('Subtitle', {exact:true}).fill('Discarded');
  await dialog.getByRole('button', {name:'Cancel', exact:true}).press('Enter');
  dialog = await open('Chart0');
  assert.equal(await dialog.getByLabel('Subtitle', {exact:true}).inputValue(), '');
  const labels = {Title:'Quarterly orders', Subtitle:'North region', Footnote:'Source register',
    'Group title':'Month', 'Data title':'Order amount'};
  for (const [label, value] of Object.entries(labels)) await dialog.getByLabel(label, {exact:true}).fill(value);
  await dialog.getByRole('tab', {name:'Type', exact:true}).click();
  assert.equal(await dialog.getByLabel('Chart type', {exact:true}).textContent(), 'Bar');
  await dialog.getByRole('button', {name:'OK', exact:true}).press('Enter');
  await dialog.waitFor({state:'hidden'});
  const title = () => view.getByLabel('Chart title', {exact:true}).inputValue();
  await until(async () => await title() === labels.Title, 'Chart title did not reach the selected chart');
  await history('Undo');
  await until(async () => await title() === 'Bar example', 'Undo did not restore the chart');
  await history('Redo');
  await until(async () => await title() === labels.Title, 'Redo did not restore the chart titles');
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  dialog = await open('Chart0');
  for (const [label, value] of Object.entries(labels)) assert.equal(await dialog.getByLabel(label, {exact:true}).inputValue(), value);
  await dialog.getByRole('button', {name:'Cancel', exact:true}).press('Enter');
  dialog = await open('Chart3');
  assert.equal(await dialog.getByRole('textbox', {name:'Group title', exact:true}).count(), 0);
  assert.equal(await dialog.getByLabel('Title', {exact:true}).inputValue(), 'Pie example');
  await dialog.getByRole('button', {name:'Cancel', exact:true}).press('Enter');
  await chart('CustomerPhoto').press('Shift+F10');
  assert.equal(await expert(view).count(), 0);
  await view.getByRole('menuitem', {name:'Format Graphic…', exact:true}).press('Escape');
  await closeFile(file);
  console.log('Installed VS Code opened Chart Expert from a chart, canceled an edit, then saved, undid, redid and reopened all five native chart captions.');
}

module.exports = {testChartExpert};
