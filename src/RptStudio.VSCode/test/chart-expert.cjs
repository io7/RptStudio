const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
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
    const format = view.getByRole('menuitem', {name:'Format Object', exact:true});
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
  await view.getByRole('menuitem', {name:'Format Object', exact:true}).press('Escape');

  // The Chart tool places a bar chart in the report header. The Chart Expert sets its type and a second value.
  const charts = () => view.locator('#sheet').getByRole('button', {name:/^Select Chart\d+$/})
    .evaluateAll(nodes => nodes.map(node => node.getAttribute('aria-label').slice('Select '.length)));
  const placed = new Set(await charts());
  await view.getByRole('group', {name:'Report controls'}).getByRole('button', {name:'Chart', exact:true}).click();
  await view.getByLabel('Report header section', {exact:true}).press('Enter');
  let added;
  await until(async () => (added = (await charts()).find(name => !placed.has(name))) != null, 'The Chart tool did not place a chart');
  const name = added;
  dialog = await open(name);
  await dialog.getByRole('tab', {name:'Type', exact:true}).click();
  assert.equal(await dialog.getByLabel('Printing', {exact:true}).textContent(), 'Printed by RptStudio');
  await dialog.getByLabel('Chart type', {exact:true}).selectOption('Line');
  await dialog.getByRole('tab', {name:'Data', exact:true}).click();
  const first = await dialog.getByLabel('Value', {exact:true}).inputValue();
  const second = dialog.getByLabel('Second value', {exact:true});
  const choices = (await second.locator('option').allTextContents()).filter(v => v !== 'None');
  const second2 = choices.find(v => v !== first) ?? choices[0];
  await second.selectOption(second2);
  await dialog.getByRole('button', {name:'OK', exact:true}).press('Enter');
  await dialog.waitFor({state:'hidden'});
  async function chartType() {
    const expert = await open(name);
    await expert.getByRole('tab', {name:'Type', exact:true}).click();
    const type = await expert.getByLabel('Chart type', {exact:true}).inputValue();
    await expert.getByRole('button', {name:'Cancel', exact:true}).press('Enter');
    await expert.waitFor({state:'hidden'});
    return type;
  }
  assert.equal(await chartType(), 'Line');
  await history('Undo');
  await until(async () => await chartType() === 'Bar', 'Undo did not restore the bar chart');
  await history('Redo');
  await until(async () => await chartType() === 'Line', 'Redo did not restore the line chart');
  await saveFile(file);
  await closeFile(file);
  const stored = (await run('inspect', await fs.readFile(file))).sections.flatMap(s => s.objects).find(o => o.name === name).chart;
  assert.deepEqual([stored.family, stored.styleCode, stored.subtype], ['Line', 1, 10]);
  view = await openFile(file);
  dialog = await open(name);
  await dialog.getByRole('tab', {name:'Data', exact:true}).click();
  assert.deepEqual([await dialog.getByLabel('Value', {exact:true}).inputValue(), await dialog.getByLabel('Second value', {exact:true}).inputValue()],
    [first, second2]);
  await dialog.getByRole('button', {name:'Cancel', exact:true}).press('Enter');
  await closeFile(file);
  console.log('Installed VS Code opened Chart Expert from a chart, canceled an edit, then saved, undid, redid and reopened all five native chart captions.');
  console.log('Installed VS Code placed a chart with the Chart tool, changed its type and added a second value, then undid, redid, saved and reopened them.');
}

module.exports = {testChartExpert};
