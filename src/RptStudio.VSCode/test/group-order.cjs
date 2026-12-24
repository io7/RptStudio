const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testGroupOrder({openFile,saveFile,closeFile,history}, workspace) {
  const file = path.join(workspace, 'GroupOrder.rpt');
  await fs.copyFile(path.join(__dirname, '../../../tests/fixtures/meridian/TransitTime.rpt'), file);
  let view = await openFile(file);
  const dialog = view => view.getByRole('dialog', {name:'Order of the group on @TransitDays'});
  const radio = order => view.getByRole('radio', {name:order,exact:true});
  const text = value => view.locator('#properties').getByText(value, {exact:true});
  async function openOrder() {
    await view.locator('#object-picker').selectOption({label:'Group by @TransitDays'});
    await view.getByRole('button', {name:'Specified order or formula…'}).click();
    return dialog(view);
  }
  let sheet = await openOrder();
  const order = () => sheet.getByRole('combobox', {name:'Print the groups'});
  const ok = () => sheet.getByRole('button', {name:'OK',exact:true}).click();
  assert.equal(await order().inputValue(), 'Ascending');
  await order().selectOption('Specified');
  await sheet.getByRole('textbox', {name:'Name of group 1',exact:true}).fill('Quick');
  await sheet.getByRole('combobox', {name:'Condition of group 1',exact:true}).selectOption('Between');
  await sheet.getByRole('textbox', {name:'Value of group 1',exact:true}).fill('0');
  await sheet.getByRole('textbox', {name:'Last value of group 1',exact:true}).fill('2');
  await sheet.getByRole('button', {name:'Add group',exact:true}).click();
  await sheet.getByRole('textbox', {name:'Name of group 2',exact:true}).fill('Slow');
  await sheet.getByRole('combobox', {name:'Condition of group 2',exact:true}).selectOption('GreaterOrEqual');
  await sheet.getByRole('textbox', {name:'Value of group 2',exact:true}).fill('five');
  await ok();
  await sheet.getByRole('alert').filter({hasText:'Enter a number for the group "Slow"'}).waitFor();
  await sheet.getByRole('textbox', {name:'Value of group 2',exact:true}).fill('5');
  await sheet.getByRole('button', {name:'Move group 2 up',exact:true}).click();
  assert.equal(await sheet.getByRole('textbox', {name:'Name of group 1',exact:true}).inputValue(), 'Slow');
  await ok();
  await sheet.waitFor({state:'detached'});
  await text('Group order: Specified order, 2 named groups').waitFor();
  await until(() => view.locator('#group-order-change').evaluate(node => node === document.activeElement), 'The dialog did not return focus');
  await history('Undo');
  await until(async () => await radio('Ascending').count() === 1 && await radio('Ascending').isChecked(), 'Undo did not restore the ascending order');
  await history('Redo');
  await text('Group order: Specified order, 2 named groups').waitFor();
  assert.deepEqual(await printed(), ['5', '2']);
  await saveFile(file);
  await closeFile(file);
  const saved = (await run('inspect', await fs.readFile(file))).groups[0].orderDetails;
  assert.deepEqual(saved.named.map(g => g.name), ['Slow', 'Quick']);

  view = await openFile(file);
  sheet = await openOrder();
  assert.equal(await sheet.getByRole('textbox', {name:'Last value of group 2',exact:true}).inputValue(), '2.00');
  // A condition keeps its lines when only the name of its group changes.
  const condition = '{@TransitDays} >= 5 // slow\r\nOr {@TransitDays} < 0';
  await sheet.getByRole('combobox', {name:'Condition of group 1',exact:true}).selectOption('Formula');
  await sheet.getByRole('textbox', {name:'Formula of group 1',exact:true}).fill(condition.replace('\r', ''));
  await ok();
  await sheet.waitFor({state:'detached'});
  sheet = await openOrder();
  await sheet.getByRole('textbox', {name:'Name of group 1',exact:true}).fill('Late');
  await ok();
  await sheet.waitFor({state:'detached'});
  await saveFile(file);
  const [late] = (await run('inspect', await fs.readFile(file))).groups[0].orderDetails.named;
  assert.deepEqual([late.name, late.operator, late.value], ['Late', 'Formula', condition]);

  sheet = await openOrder();
  await order().selectOption('Formula');
  await sheet.getByRole('textbox', {name:'Formula',exact:true}).fill('{@TransitDays}');
  await ok();
  await sheet.getByRole('alert').filter({hasText:'The group order formula cannot use'}).waitFor();
  await sheet.getByRole('textbox', {name:'Formula',exact:true}).fill('crDescendingOrder');
  await ok();
  await sheet.waitFor({state:'detached'});
  await text('Group order: Determined by formula').waitFor();
  assert.deepEqual(await printed(), ['5', '2']);
  sheet = await openOrder();
  await order().selectOption('Ascending');
  await ok();
  await sheet.waitFor({state:'detached'});
  await until(async () => await radio('Ascending').count() === 1 && await radio('Ascending').isChecked(), 'The ordinary order did not come back');
  assert.deepEqual(await printed(), ['2', '5']);
  await saveFile(file);
  await closeFile(file);
  const [group] = (await run('inspect', await fs.readFile(file))).groups;
  assert.deepEqual([group.order, group.orderDetails], ['Ascending', undefined]);
  console.log('Installed VS Code stored named groups and an order formula, printed both, and returned to the ordinary order.');

  // The transit days in the order of the printed groups.
  async function printed() {
    await view.getByRole('button', {name:'Print preview',exact:true}).click();
    const preview = view.getByRole('dialog', {name:'Print preview'});
    await preview.getByText('Preview data', {exact:true}).click();
    await preview.getByLabel('JSON preview data').fill(await fs.readFile(path.join(workspace,'TransitShipments.json'),'utf8'));
    await preview.getByRole('button', {name:'Apply data'}).click();
    const page = preview.locator('.print-text pre');
    await until(async () => (await page.textContent()).includes('15.00'), 'Missing two-day freight subtotal');
    const days = (await page.textContent()).split('Transit days:').slice(1).map(group => /^\s*(\d+)/.exec(group)[1]);
    await preview.getByRole('button',{name:'Return to design'}).press('Enter');
    await view.locator('dialog.print-preview').waitFor({state:'detached'});
    return days;
  }
}

module.exports = {testGroupOrder};
