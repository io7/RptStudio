const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

// Fetch from SQLite… and Import CSV file… in Create New Parameter, in the installed designer. New keys are added
// once, a refused file and a cancelled picker leave the rows, and the report changes only when OK saves the list.
async function testParameterLists({page, openFile, saveFile, closeFile}, sourceFile) {
  const workspace = path.dirname(sourceFile);
  const file = path.join(workspace, 'ParameterLists.rpt');
  await fs.copyFile(sourceFile, file);
  const database = path.join(workspace, 'PreviewCustomers.sqlite');
  const picker = page.locator('.quick-input-widget:visible');
  const input = picker.locator('input:not([type=checkbox])').first();
  const view = await openFile(file);
  const fields = view.getByRole('dialog', {name: 'Parameter Fields'});
  await view.locator('#sheet').getByRole('button', {name: 'Select Text1', exact: true}).click({button: 'right'});
  await view.getByRole('menuitem', {name: 'Report'}).click();
  await view.getByRole('menuitem', {name: 'Parameter Fields…'}).click();
  await fields.getByRole('button', {name: 'New…'}).click();
  const create = view.getByRole('dialog', {name: 'Create New Parameter'});
  await create.getByLabel('Name', {exact: true}).fill('Customers');
  await create.getByLabel('Allow custom values').uncheck();
  await create.getByLabel('Allow multiple values').check();
  const status = create.locator('.parameter-status');
  const listed = () => create.locator('tbody tr').evaluateAll(rows => JSON.stringify(rows.map(row =>
    [row.cells[0].firstElementChild.value, row.cells[1].firstElementChild.value])));
  const choosePath = async (button, target) => {
    await create.getByRole('button', {name: button}).click();
    await until(async () => /^[A-Za-z]:|^\//.test(await input.inputValue()), 'Missing filename for ' + button);
    if (!target) return input.press('Escape');
    await input.fill(target);
    await input.press('Enter');
  };

  // Alpha (A01) and Cedar (C03) share the tier Strategic.
  await choosePath('Fetch from SQLite…', database);
  await picker.getByText('customer', {exact: true}).click();
  await picker.getByText('SQLite · customer · Values', {exact: true}).waitFor();
  await picker.getByText('account_code', {exact: true}).click();
  // The widget keeps the rows of its last list until the new one opens.
  await picker.getByText('SQLite · customer · Labels', {exact: true}).waitFor();
  await picker.getByText('tier', {exact: true}).click();
  const fetched = [['A01', 'Strategic'], ['B02', 'Key'], ['C03', 'Strategic']];
  await until(async () => await listed() === JSON.stringify(fetched), 'Missing fetched values');
  assert.equal(await status.textContent(), 'Added 3 values from customer.account_code.');

  const regions = path.join(workspace, 'regions.csv');
  await fs.writeFile(regions, 'Value,Description\nC03,Strategic\nD04,Prospect\nD04,Prospect\n');
  await choosePath('Import CSV file…', regions);
  const imported = [...fetched, ['D04', 'Prospect']];
  await until(async () => await listed() === JSON.stringify(imported), 'Missing imported value');
  assert.equal(await status.textContent(),
    'Added 1 value from regions.csv. 1 value was in the list already. 1 repeated row with the same value and label was added once.');

  const conflict = path.join(workspace, 'conflict.csv');
  await fs.writeFile(conflict, 'A01,Strategic\nA01,Key\n');
  await create.getByLabel('Replace the list instead of adding to it').check();
  await choosePath('Import CSV file…', conflict);
  await until(async () => /has two labels/.test(await status.textContent()), 'Missing refused file message');
  assert.equal(await status.textContent(),
    'The value "A01" has two labels: "Strategic" on line 1 and "Key" on line 2. Give each value one label. The list is unchanged.');
  assert.equal(await listed(), JSON.stringify(imported));
  await choosePath('Fetch from SQLite…', null);
  await until(async () => await status.textContent() === 'Nothing was added. The list is unchanged.', 'Missing cancel message');
  assert.equal(await listed(), JSON.stringify(imported));

  await create.getByRole('button', {name: 'OK'}).click();
  await create.waitFor({state: 'detached'});
  await fields.getByRole('button', {name: 'Close'}).click();
  await saveFile(file);
  const [saved] = (await run('inspect', await fs.readFile(file))).parameterDefinitions;
  assert.deepEqual([saved.definition.name, saved.definition.allowCustomValues, saved.definition.values.map(v => [v.value, v.description])],
    ['Customers', false, imported]);
  await closeFile(file);
  console.log('Installed VS Code fetched keys from SQLite and imported a CSV file into a parameter list. A refused file and a cancelled picker left the rows.');
}
module.exports = {testParameterLists};
