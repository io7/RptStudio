const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');
const {exportPdf} = require('./printing.cjs');

async function testNewSqliteReport({page, palette, editor, history, saveFile, closeFile, openFile}, workspace) {
  const database = path.join(workspace, 'PreviewCustomers.sqlite');
  const before = await fs.readFile(database);
  const file = path.join(workspace, 'Credit review.rpt');
  const picker = page.locator('.quick-input-widget:visible');
  const input = picker.locator('input:not([type=checkbox])').first();
  async function chooseTable() {
    await palette('RptStudio: New Report from SQLite…');
    await until(async () => /^[A-Za-z]:|^\//.test(await input.inputValue()), 'Missing SQLite filename');
    await input.fill(database);
    await input.press('Enter');
    await picker.getByText('customer', {exact:true}).click();
    await picker.getByText('credit_limit', {exact:true}).waitFor();
  }

  await chooseTable();
  await input.press('Escape');
  await picker.waitFor({state:'hidden'});
  await assert.rejects(fs.access(file), {code:'ENOENT'});
  await chooseTable();
  const keep = ['credit_limit', 'name', 'tier'];
  // The fixture has eleven supported columns and one BLOB.
  const rows = picker.locator('.monaco-list-row');
  const fields = await rows.evaluateAll(items => items.map(row => row.getAttribute('aria-label').split(',')[0]));
  assert.equal(fields.length, 11);
  assert.ok(!fields.includes('logo'));
  for (const field of fields) {
    if (!keep.includes(field)) await rows.filter({has:page.getByText(field, {exact:true})}).click();
  }
  await input.press('Enter');
  await until(async () => /Report\.rpt$/i.test(await input.inputValue()), 'Missing report filename');
  await input.fill(file);
  await input.press('Enter');
  let view = await editor(path.basename(file));
  const initial = await run('inspect', await fs.readFile(file));
  assert.deepEqual(initial.databaseFields.sort(), keep.map(field => 'customer.' + field));
  assert.equal(initial.sections.length, 5);
  assert.ok(initial.sections.every(s => s.canInsert && !s.objects.length));

  const tools = view.getByRole('group', {name:'Report controls'});
  for (const [index, field] of ['customer.name', 'customer.credit_limit'].entries()) {
    await tools.getByRole('button', {name:'Field', exact:true}).click();
    await tools.getByLabel('Field source').selectOption(field);
    await view.getByLabel('Details section', {exact:true}).press('Enter');
    await until(async () => await view.locator('#properties h3').textContent() === 'Field' + (index + 1), 'Missing new field');
    if (!await view.getByLabel('Left in twips').isVisible()) await view.getByText('Position and size', {exact:true}).click();
    for (const [label, value] of [['Left', index * 3600], ['Width', 2500]]) {
      const control = view.getByLabel(label + ' in twips');
      await control.fill(String(value));
      await control.press('Tab');
    }
    await view.getByRole('button', {name:'Apply bounds (twips)'}).click();
  }
  await tools.getByRole('button', {name:'Insert group…'}).click();
  const form = view.getByRole('form', {name:'Insert group'});
  await form.getByLabel('Group by').selectOption('customer.tier');
  await form.getByLabel('Sum').selectOption('customer.credit_limit');
  await form.getByRole('button', {name:'Insert', exact:true}).click();
  const group = view.locator('#tree').getByTitle('Group by customer.tier', {exact:true});
  await group.waitFor({state:'attached'});
  await history('Undo');
  await group.waitFor({state:'detached'});
  await history('Redo');
  await group.waitFor({state:'attached'});
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  const saved = await fs.readFile(file);
  const layout = await run('inspect', saved);
  assert.equal(layout.groups[0].field, 'customer.tier');
  const details = layout.sections.find(s => s.name === 'Details');
  assert.deepEqual(details.objects.map(o => [o.bounds.left, o.bounds.width]), [[0,2500],[3600,2500]]);

  await view.getByRole('button', {name:'Print preview', exact:true}).click();
  const preview = view.getByRole('dialog', {name:'Print preview'});
  await preview.getByText('Preview data', {exact:true}).click();
  await preview.getByRole('button', {name:'Refresh from SQLite…'}).click();
  await picker.getByText(path.basename(database), {exact:true}).click();
  await picker.waitFor({state:'hidden'});
  const text = preview.locator('pre');
  await until(async () => (await text.textContent()).trimEnd().endsWith('75.00'), 'Missing SQLite group subtotal');
  const pdf = await exportPdf(preview, picker, path.join(workspace, 'Credit review.pdf'));
  const printed = await run('print-page', pdf, 1);
  assert.equal(printed.count, 1);
  assert.equal(printed.text, await text.textContent());
  assert.match(printed.text, /Key\s+Birch\s+50\.00\s+50\.00\s+Strategic\s+Alpha\s+100\.00\s+Cedar\s+-25\.00\s+75\.00/);
  assert.deepEqual(await fs.readFile(database), before);
  assert.deepEqual(await fs.readFile(file), saved);
  await preview.getByRole('button', {name:'Return to design'}).click();
  await closeFile(file);
}

module.exports = {testNewSqliteReport};
