const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testFormulaGroup({page,openFile,saveFile,closeFile,history}, workspace, initialOrder = 'Ascending') {
  const file = path.join(workspace, 'TransitTime.rpt');
  let view = await openFile(file);
  const newOrder = initialOrder === 'Ascending' ? 'Descending' : 'Ascending';
  async function selectGroup() {
    const label = 'Group by @TransitDays';
    const header = view.locator('#tree').getByTitle(label, {exact:true});
    if (await header.isVisible()) {
      await header.click({button:'right'});
      await view.getByRole('menuitem',{name:'Format Group…',exact:true}).click();
      const sheet = view.getByRole('dialog',{name:'Format Editor'});
      assert.equal(await sheet.getByLabel('Group field',{exact:true}).textContent(),'@TransitDays');
      await sheet.getByRole('tab',{name:'Group',exact:true}).click();
      assert.ok(['Ascending','Descending'].includes(await sheet.getByLabel('Group order',{exact:true}).inputValue()));
      await sheet.getByRole('button',{name:'Cancel',exact:true}).click();
    }
    else await view.locator('#object-picker').selectOption({label});
  }
  async function selectGroupHeading() {
    const item = view.locator('#tree').getByTitle('Field · GroupDayVal', {exact:true});
    if (await item.isVisible()) await item.click();
    else await view.locator('#object-picker').selectOption({label:await item.getAttribute('aria-label')});
  }
  await selectGroupHeading();
  const size = Number(await view.getByLabel('Size in points').inputValue()) === 12 ? 13 : 12;
  await view.getByLabel('Size in points').fill(String(size));
  await view.getByRole('button', {name:'Apply font'}).click();
  await selectGroup();
  const radio = order => view.getByRole('radio', {name:order,exact:true});
  assert.equal(await radio(initialOrder).isChecked(), true);
  await radio(newOrder).check();
  // The radio changes before the extension host records the edit. Printing the
  // pending order verifies that the host received it before asking VS Code to undo.
  const pendingPreview = await printGroups();
  await pendingPreview.getByRole('button',{name:'Return to design'}).press('Enter');
  // The dialog's close event returns focus to the designer. Let that finish
  // before sending the workbench shortcut to the active report tab.
  await view.locator('dialog.print-preview').waitFor({state:'detached'});
  await history('Undo');
  await until(() => radio(initialOrder).isChecked(), 'Undo did not restore the saved group order');
  await history('Redo');
  await until(() => radio(newOrder).isChecked(), 'Redo did not restore the edited group order');
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  await selectGroupHeading();
  assert.equal(Number(await view.getByLabel('Size in points').inputValue()), size);
  await selectGroup();
  assert.equal(await radio(newOrder).isChecked(), true);
  const preview = await printGroups();
  const text = await preview.locator('.print-text pre').textContent();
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
  console.log('Installed VS Code saved the transit-day heading and exported both shipment subtotals in ' + newOrder.toLowerCase() + ' order.');

  async function printGroups() {
    await view.getByRole('button', {name:'Print preview',exact:true}).click();
    const preview = view.getByRole('dialog', {name:'Print preview'});
    await preview.getByText('Preview data', {exact:true}).click();
    await preview.getByLabel('JSON preview data').fill(await fs.readFile(path.join(workspace,'TransitShipments.json'),'utf8'));
    await preview.getByRole('button', {name:'Apply data'}).click();
    const printed = preview.locator('.print-text pre');
    await until(async () => (await printed.textContent()).includes('15.00'), 'Missing two-day freight subtotal');
    const groups = (await printed.textContent()).split('Transit days:').slice(1);
    assert.equal(await preview.locator('.print-position').textContent(), 'Page 1 of 1');
    assert.equal(groups.length, 2);
    if (newOrder === 'Descending') groups.reverse();
    assert.match(groups[0], /^\s*2(?:\.0+)?\b[\s\S]*Shipments: 2 Weight \(kg\): 11\.00 Cost: 15\.00/);
    assert.match(groups[1], /^\s*5(?:\.0+)?\b[\s\S]*Shipments: 1 Weight \(kg\): 11\.00 Cost: 13\.00/);
    return preview;
  }
}

module.exports = {testFormulaGroup};
