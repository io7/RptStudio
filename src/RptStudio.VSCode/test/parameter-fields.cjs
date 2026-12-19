const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

// Field Explorer > Parameter Fields in the installed designer: New…, Rename… and Delete are single
// undo steps of the report engine, and the native report keeps what was saved.
async function testParameterFields({openFile, saveFile, closeFile, history}, sourceFile) {
  const file = path.join(path.dirname(sourceFile), 'ParameterFields.rpt');
  await fs.copyFile(sourceFile, file);
  let view = await openFile(file);
  let fields = view.getByRole('dialog', {name: 'Parameter Fields'});
  // Report > Parameter Fields… on the canvas works in every editor width. The outline is hidden in narrow editors.
  const openFields = async () => {
    await view.locator('#sheet').getByRole('button', {name: 'Select Text1', exact: true}).click({button: 'right'});
    await view.getByRole('menuitem', {name: 'Report'}).click();
    await view.getByRole('menuitem', {name: 'Parameter Fields…'}).click();
    await fields.waitFor();
  };
  const closeFields = async () => {
    await fields.getByRole('button', {name: 'Close'}).click();
    await fields.waitFor({state: 'detached'});
  };
  const listed = async () => {
    await openFields();
    const names = await fields.getByLabel('Parameter fields').locator('option').allTextContents();
    await closeFields();
    return JSON.stringify(names);
  };
  await openFields();
  await fields.getByRole('button', {name: 'New…'}).click();
  const create = view.getByRole('dialog', {name: 'Create New Parameter'});
  await create.getByLabel('Name', {exact: true}).fill('Region');
  await create.getByLabel('Prompt Text').fill('Choose a region');
  await create.getByRole('button', {name: 'Add value'}).click();
  await create.getByLabel('Value 1', {exact: true}).fill('N');
  await create.getByLabel('Description 1', {exact: true}).fill('North');
  await create.getByLabel('Allow multiple values').check();
  await create.getByRole('button', {name: 'OK'}).click();
  await create.waitFor({state: 'detached'});
  assert.equal(await fields.getByLabel('Parameter fields').inputValue(), 'Region');
  await fields.getByRole('button', {name: 'Rename…'}).click();
  const rename = view.getByRole('dialog', {name: 'Rename Parameter Field'});
  await rename.getByLabel('Name').fill('Sales region');
  await rename.getByRole('button', {name: 'OK'}).click();
  await rename.waitFor({state: 'detached'});
  assert.equal(await fields.getByLabel('Parameter fields').inputValue(), 'Sales region');
  await closeFields();
  await history('Undo');
  await until(async () => await listed() === '["Region · String"]', 'Undo did not restore the parameter name');
  await history('Redo');
  await until(async () => await listed() === '["Sales region · String"]', 'Redo did not rename the parameter again');
  await saveFile(file);
  let layout = await run('inspect', await fs.readFile(file));
  assert.deepEqual(layout.parameterDefinitions.map(({definition: d}) => [d.name, d.promptText, d.allowMultipleValues, d.values]),
    [['Sales region', 'Choose a region', true, [{value: 'N', description: 'North'}]]]);

  await openFields();
  await fields.getByRole('button', {name: 'Delete'}).click();
  const remove = view.getByRole('dialog', {name: 'Delete Parameter Field'});
  await remove.getByRole('button', {name: 'Delete'}).click();
  await remove.waitFor({state: 'detached'});
  assert.deepEqual(await fields.getByLabel('Parameter fields').locator('option').allTextContents(), []);
  await closeFields();
  await saveFile(file);
  layout = await run('inspect', await fs.readFile(file));
  assert.deepEqual(layout.parameterDefinitions, []);
  await closeFile(file);

  // The native format keeps CR, LF and CRLF distinct. Toggling a checkbox must
  // preserve the original strings even though the browser displays LF for all three.
  const lines = path.join(path.dirname(sourceFile), 'ParameterLines.rpt');
  const definition = {name:'Note', type:'String', promptText:'Next\r\nline\rhere',
    values:[{value:'N\r\nW', description:'North\rWest'}], defaultValue:'N\r\nW', editMask:'A\nB'};
  await fs.writeFile(lines, await run('edit-v1', await fs.readFile(file), {revision:layout.revision,
    setParameter:{scope:'', action:'Create', definition}}));
  view = await openFile(lines);
  fields = view.getByRole('dialog', {name: 'Parameter Fields'});
  await openFields();
  await fields.getByRole('button', {name:'Edit…'}).click();
  const dialog = view.getByRole('dialog', {name:'Edit Parameter'});
  await dialog.getByLabel('Optional Prompt').check();
  await dialog.getByRole('button', {name:'OK'}).click();
  await dialog.waitFor({state:'detached'});
  await closeFields();
  await saveFile(lines);
  const [saved] = (await run('inspect', await fs.readFile(lines))).parameterDefinitions;
  assert.equal(saved.definition.optional, true);
  for (const [key, expected] of Object.entries(definition)) assert.deepEqual(saved.definition[key], expected, key);
  await closeFile(lines);
  console.log('An unrelated parameter edit preserved every stored line ending.');
  console.log('Installed VS Code created, renamed and deleted a parameter field through Report > Parameter Fields…, with undo and redo, and saved each state in the native report.');
}
module.exports = {testParameterFields};
