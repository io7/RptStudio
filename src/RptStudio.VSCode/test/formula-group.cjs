const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testFormulaGroup({page,openFile,saveFile,closeFile}, workspace) {
  const file = path.join(workspace, 'TransitTime.rpt');
  let view = await openFile(file);
  async function selectGroupHeading() {
    const item = view.locator('#tree').getByTitle('Field · GroupDayVal', {exact:true});
    if (await item.isVisible()) await item.click();
    else await view.locator('#object-picker').selectOption({label:await item.getAttribute('aria-label')});
  }
  await selectGroupHeading();
  const size = Number(await view.getByLabel('Size in points').inputValue()) === 12 ? 13 : 12;
  await view.getByLabel('Size in points').fill(String(size));
  await view.getByRole('button', {name:'Apply font'}).click();
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  await selectGroupHeading();
  assert.equal(Number(await view.getByLabel('Size in points').inputValue()), size);
  await view.getByRole('button', {name:'Print preview',exact:true}).click();
  const preview = view.getByRole('dialog', {name:'Print preview'});
  await preview.getByText('Preview data', {exact:true}).click();
  await preview.getByLabel('JSON preview data').fill(await fs.readFile(path.join(workspace,'TransitShipments.json'),'utf8'));
  await preview.getByRole('button', {name:'Apply data'}).click();
  const printed = preview.locator('.print-text pre');
  await until(async () => (await printed.textContent()).includes('15.00'), 'Missing two-day freight subtotal');
  const text = await printed.textContent();
  assert.equal(await preview.locator('.print-position').textContent(), 'Page 1 of 1');
  const groups = text.split('Transit days:');
  assert.equal(groups.length, 3);
  assert.match(groups[1], /^\s*2(?:\.0+)?\b[\s\S]*Shipments: 2 Weight \(kg\): 11\.00 Cost: 15\.00/);
  assert.match(groups[2], /^\s*5(?:\.0+)?\b[\s\S]*Shipments: 1 Weight \(kg\): 11\.00 Cost: 13\.00/);
  const output = path.join(workspace, 'TransitTime.pdf');
  await preview.getByRole('button', {name:'Save PDF…'}).click();
  const destination = page.locator('.quick-input-widget:visible input').first();
  await until(async () => path.basename(await destination.inputValue()) === path.basename(output), 'Missing freight PDF filename');
  await destination.fill(output);
  await destination.press('Enter');
  await until(async () => (await fs.stat(output)).size > 1000, 'Missing freight PDF');
  assert.equal((await run('print-page', await fs.readFile(output), 1)).text, text);
  await preview.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Installed VS Code saved the transit-day heading and exported two correctly subtotaled shipment groups.');
}

module.exports = {testFormulaGroup};
