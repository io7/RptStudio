const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {DatabaseSync} = require('node:sqlite');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testSqlitePreview({page, openFile, closeFile}, workspace) {
  const file = path.join(workspace,'SQLite group preview.rpt');
  const source = path.join(workspace,'PreviewCustomers.sqlite');
  const database = path.join(workspace,'Local customers.sqlite');
  const original = await fs.readFile(path.join(workspace,'GroupDrawings.rpt'));
  await fs.writeFile(file, original);
  await fs.copyFile(source, database);
  const view = await openFile(file);
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const dialog = view.getByRole('dialog',{name:'Print preview'});
  const choose = dialog.getByRole('button',{name:'Refresh from SQLite…'});
  const picker = page.locator('.quick-input-widget:visible');
  const text = dialog.locator('pre');
  const json = dialog.getByLabel('JSON preview data');
  await dialog.getByText('Preview data',{exact:true}).click();
  async function refresh() {
    await choose.click();
    await picker.getByText(path.basename(database),{exact:true}).click();
    await picker.waitFor({state:'hidden'});
  }
  async function exportPdf(name) {
    await dialog.getByRole('button',{name:'Save PDF…'}).click();
    const target = path.join(workspace,name);
    const input = picker.locator('input').first();
    await until(async () => /\.pdf$/i.test(await input.inputValue()), 'Missing PDF filename');
    await input.fill(target);
    await input.press('Enter');
    return until(() => fs.readFile(target), 'Missing exported SQLite PDF');
  }
  await refresh();
  await until(async () => (await text.textContent()).trimEnd().endsWith('75.00'), 'Missing original SQLite group subtotal');
  assert.equal(JSON.parse(await json.inputValue()).tables.customer.length, 3);
  assert.deepEqual(await fs.readFile(database), await fs.readFile(source));
  const writer = new DatabaseSync(database);
  try {
    writer.exec("UPDATE customer SET name='Cedar East', credit_limit=20 WHERE customer_id=3");
    await refresh();
    await until(async () => (await text.textContent()).trimEnd().endsWith('120.00'), 'Changed group subtotal did not print');
    const complete = await text.textContent();
    assert.match(complete,/Cedar East/);
    const beforeCancel = await exportPdf('Completed SQLite preview.pdf');
    assert.equal((await run('print-page',beforeCancel,1)).text, complete);
    writer.exec('BEGIN EXCLUSIVE');
    await refresh();
    await dialog.getByRole('button',{name:'Cancel refresh'}).click();
    await until(async () => (await dialog.locator('.print-message').textContent()) === 'Refresh cancelled.', 'Refresh did not cancel');
    assert.equal(await text.textContent(), complete);
    assert.deepEqual(await exportPdf('Cancelled SQLite preview.pdf'), beforeCancel);
    writer.exec('ROLLBACK');
  } finally { writer.close(); }
  await dialog.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  assert.deepEqual(await fs.readFile(file), original);
  console.log('Installed VS Code refreshed a live SQLite subtotal from 75 to 120 and exported the same PDF after cancelling a locked refresh.');
}

module.exports = {testSqlitePreview};
