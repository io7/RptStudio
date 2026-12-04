const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testStringRange({page,openFile,closeFile}, workspace) {
  const file = path.join(workspace,'StringRangeCustomers.rpt');
  const original = await fs.readFile(file);
  const view = await openFile(file);
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const panel = view.getByRole('dialog',{name:'Print preview'});
  await panel.getByText('Preview data',{exact:true}).click();
  await panel.getByLabel('JSON preview data').fill(await fs.readFile(path.join(workspace,'StringRangeCustomers.json'),'utf8'));
  await panel.getByRole('button',{name:'Apply data'}).click();
  const text = panel.locator('.print-text pre');
  const initial = await until(async () => {
    const value = await text.textContent();
    return value.includes('Aster & Wheel') && value;
  },'Missing the native string range');
  assert.match(initial,/ALDER CYCLES/); assert.match(initial,/Beech Sports/);
  assert.doesNotMatch(initial,/Aardvark|Cedar Trail/);
  await panel.getByText('Report parameters',{exact:true}).click();
  const low = panel.getByLabel('Customer interval lower bound',{exact:true});
  const high = panel.getByLabel('Customer interval upper bound',{exact:true});
  assert.equal(await low.inputValue(),'Alder Cycles');
  assert.equal(await high.inputValue(),'Beech Sports');
  await high.fill('Aster & Wheel');
  await panel.getByLabel('Customer interval unbounded lower').check();
  assert.equal(await low.isDisabled(),true);
  await panel.getByRole('button',{name:'Apply parameters'}).click();
  const shown = await until(async () => {
    const value = await text.textContent();
    return value.includes('Aardvark') && !value.includes('Beech Sports') && value;
  },'The open lower bound did not include the preceding name');
  assert.match(shown,/Aster & Wheel/);
  await panel.getByRole('button',{name:'Save PDF…'}).click();
  const output = path.join(workspace,'String range.pdf');
  const destination = page.locator('.quick-input-widget:visible input').first();
  await until(async () => /\.pdf$/i.test(await destination.inputValue()),'Missing PDF filename');
  await destination.fill(output); await destination.press('Enter');
  const pdf = await until(() => fs.readFile(output),'The string-range PDF was not saved');
  assert.equal((await run('print-page',pdf,1)).text,shown);
  await panel.getByRole('button',{name:'Reset parameters'}).click();
  await until(async () => await low.inputValue()==='Alder Cycles' && await text.textContent()===initial,
    'The native string interval was not restored');
  await panel.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  assert.deepEqual(await fs.readFile(file),original);
  console.log('Installed VS Code applied the stored name range and an open lower bound, exported the displayed names and restored the original interval.');
}

module.exports = {testStringRange};
