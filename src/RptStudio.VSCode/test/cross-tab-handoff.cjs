'use strict';
// Cross-editor check of a cross-tab with two levels on each axis.
//   node test/cross-tab-handoff.cjs create <out.rpt>
//     VS Code inserts the grid into the invented sales report, adds a level on each axis,
//     reorders the row levels, undoes and redoes that, and saves.
//   node test/cross-tab-handoff.cjs edit <in.rpt> <out.rpt>
//     VS Code opens the copy that Visual Studio saved, checks Visual Studio's levels,
//     changes a field and saves.
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {withWorkbench, until} = require('./desktop.cjs');

const fixture = path.resolve(__dirname, '../../../tests/fixtures/CrossTabSales.rpt');
const paired = ['Sum of Sales.Amount', 'Sum of Sales.Amount as a percentage of the column total'];

async function axes(file) {
  const layout = await run('inspect', await fs.readFile(file));
  const grids = layout.sections.flatMap(s => s.objects).filter(o => o.kind === 'Cross-tab');
  assert.equal(grids.length, 1, 'Expected one cross-tab in ' + file);
  return {name: grids[0].name, rows: grids[0].crossTab.rows.map(a => a.field), columns: grids[0].crossTab.columns.map(a => a.field),
    measures: grids[0].crossTab.measures.map(m => m.label)};
}

function session({page, editor, history, report, openFile, saveFile, closeFile}) {
  const expert = view => view.getByRole('dialog', {name: 'Cross-Tab Expert', exact: true});
  async function select(view, name) {
    const entry = view.locator('#tree').getByTitle('Cross-tab · ' + name, {exact: true});
    await until(async () => await entry.count() === 1, 'The outline did not list ' + name);
    if (await entry.isVisible()) await entry.click();
    else await view.locator('#object-picker').selectOption({label: await entry.getAttribute('aria-label')});
  }
  async function openExpert(view, name) {
    await select(view, name);
    const grid = view.locator('#sheet').getByRole('button', {name: 'Select ' + name, exact: true});
    await grid.focus();
    await grid.press('Shift+F10');
    await view.getByRole('menuitem', {name: 'Cross-Tab Expert…', exact: true}).click();
    try { await expert(view).getByRole('tab', {name: 'Cross-Tab', exact: true}).waitFor(); }
    catch (error) {
      if (process.env.RPT_DEBUG_DIR) {
        await page.screenshot({path: path.join(process.env.RPT_DEBUG_DIR, 'expert.png')});
        console.error('notice: ' + await view.locator('#notice').textContent());
      }
      throw error;
    }
    return expert(view);
  }
  async function levels(view, name) {
    const dialog = await openExpert(view, name);
    const value = label => dialog.getByLabel(label, {exact: true}).inputValue();
    const result = {rows: [await value('Row field 1'), await value('Row field 2')],
      columns: [await value('Column field 1'), await value('Column field 2')]};
    await dialog.getByRole('button', {name: 'Cancel', exact: true}).click();
    await dialog.waitFor({state: 'hidden'});
    return result;
  }
  async function change(view, name, values) {
    const dialog = await openExpert(view, name);
    for (const [label, field] of Object.entries(values)) await dialog.getByLabel(label, {exact: true}).selectOption(field);
    await dialog.getByRole('button', {name: 'OK', exact: true}).click();
    await dialog.waitFor({state: 'hidden'});
  }
  return {page, editor, history, report, openFile, saveFile, closeFile, levels, change, select};
}

// Insert the grid, add a level on each axis, move the row levels with undo and redo, and save.
// The desktop suite runs this in its shared workbench; the handoff runs it in a workbench of its own.
async function testCrossTabLevels(options, file) {
  const {editor, history, report, openFile, saveFile, closeFile, levels, change} = session(options);
  const view = file === report ? await editor(path.basename(report)) : await openFile(file);
  const toolbar = view.getByRole('group', {name: 'Report controls'});
  await toolbar.getByRole('button', {name: 'Insert cross-tab…'}).click();
  const form = view.getByRole('form', {name: 'Insert cross-tab'});
  await form.getByLabel('Rows').selectOption('Sales.Region');
  await form.getByLabel('Columns').selectOption('Sales.Year');
  await form.getByLabel('Calculation').selectOption('Sum');
  await form.getByLabel('Summarized field').selectOption('Sales.Amount');
  await form.getByLabel('Section').selectOption({label: 'Report header'});
  await form.getByRole('button', {name: 'Insert', exact: true}).click();
  await until(async () => (await view.locator('#properties h3').textContent()).includes('CrossTab1'),
    'The inserted cross-tab did not receive selection');

  await change(view, 'CrossTab1', {'Row field 2': 'Sales.City', 'Column field 2': 'Sales.Quarter', Calculation: 'SumAndColumnPercentage'});
  assert.deepEqual(await levels(view, 'CrossTab1'),
    {rows: ['Sales.Region', 'Sales.City'], columns: ['Sales.Year', 'Sales.Quarter']});
  // Reorder the row levels, then undo and redo the move.
  await change(view, 'CrossTab1', {'Row field 1': 'Sales.City', 'Row field 2': 'Sales.Region'});
  assert.deepEqual((await levels(view, 'CrossTab1')).rows, ['Sales.City', 'Sales.Region']);
  await history('Undo');
  await until(async () => (await levels(view, 'CrossTab1')).rows.join() === 'Sales.Region,Sales.City', 'Undo did not restore the row order');
  await history('Redo');
  await until(async () => (await levels(view, 'CrossTab1')).rows.join() === 'Sales.City,Sales.Region', 'Redo did not move the rows again');
  await saveFile(file);
  assert.deepEqual(await axes(file), {name: 'CrossTab1', rows: ['Sales.City', 'Sales.Region'],
    columns: ['Sales.Year', 'Sales.Quarter'], measures: paired});
  if (file !== report) await closeFile(file);
  console.log('VS Code inserted the two-level cross-tab, moved its row levels with undo and redo, and saved it.');
}

async function create(out) {
  await withWorkbench(fixture, async options => {
    await testCrossTabLevels(options, options.report);
    await fs.copyFile(options.report, out);
  });
}

async function edit(input, out) {
  // Visual Studio made Channel the outer row and swapped the columns.
  assert.deepEqual(await axes(input), {name: 'CrossTab1', rows: ['Sales.Channel', 'Sales.Region'],
    columns: ['Sales.Quarter', 'Sales.Year'], measures: paired});
  await withWorkbench(input, async options => {
    const {editor, report, saveFile, closeFile, openFile, levels, change} = session(options);
    let view = await editor(path.basename(report));
    assert.deepEqual(await levels(view, 'CrossTab1'),
      {rows: ['Sales.Channel', 'Sales.Region'], columns: ['Sales.Quarter', 'Sales.Year']});
    await change(view, 'CrossTab1', {'Row field 2': 'Sales.City', Calculation: 'Sum'});
    await saveFile(report);
    await closeFile(report);
    view = await openFile(report);
    assert.deepEqual(await levels(view, 'CrossTab1'),
      {rows: ['Sales.Channel', 'Sales.City'], columns: ['Sales.Quarter', 'Sales.Year']});
    await fs.copyFile(report, out);
    console.log('VS Code reopened the Visual Studio cross-tab, changed a row field and saved it.');
  });
  assert.deepEqual(await axes(out), {name: 'CrossTab1', rows: ['Sales.Channel', 'Sales.City'],
    columns: ['Sales.Quarter', 'Sales.Year'], measures: ['Sum of Sales.Amount']});
}

async function main([mode, ...files]) {
  if (mode === 'create') return create(path.resolve(files[0]));
  if (mode === 'edit') return edit(path.resolve(files[0]), path.resolve(files[1]));
  throw new Error('Choose create <out> or edit <in> <out>.');
}

module.exports = {testCrossTabLevels};

if (require.main === module) main(process.argv.slice(2)).catch(error => {
  console.error(error);
  process.exitCode = 1;
});
