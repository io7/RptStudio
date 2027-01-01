const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testRecordSorts({openFile,saveFile,closeFile,history}, workspace) {
  const file = path.join(workspace, 'DetailOrder.rpt');
  await fs.copyFile(path.join(__dirname, '../../../tests/fixtures/meridian/BasicSyntax.rpt'), file);
  let view = await openFile(file);
  const byName = name => view.getByRole('button', {name,exact:true});
  const fields = () => view.locator('.record-sort-list strong').allTextContents();
  const account = 'customer.account_code', name = 'customer.name';
  async function openOutline() {
    if (!await view.locator('#tree').isVisible())
      await view.getByRole('button',{name:'Report outline',exact:true}).click();
  }
  async function expectOrder(...keys) {
    await until(async () => (await fields()).join() === keys.join(), 'Expected record order ' + keys);
    await openOutline();
  }
  async function add(field) {
    await view.getByLabel('New sort field').selectOption(field);
    await byName('Add sort').click();
  }
  await openOutline();
  await add(account);
  await expectOrder(account);
  await add(name);
  await expectOrder(account, name);
  await view.getByLabel('Sort direction for ' + name).selectOption('Descending');
  const locked = await byName('Move ' + name + ' up').evaluate(button => {
    button.click();
    return document.querySelector('#workspace').inert;
  });
  assert.ok(locked, 'A second edit could interrupt the sort change');
  await expectOrder(name, account);
  await history('Undo');
  await expectOrder(account, name);
  await history('Redo');
  await expectOrder(name, account);
  await saveFile(file);
  await closeFile(file);
  const stored = (await run('inspect', await fs.readFile(file))).recordSorts.keys;
  assert.deepEqual(stored.map(k => [k.field,k.direction]), [[name,'Descending'],[account,'Ascending']]);
  view = await openFile(file);
  await expectOrder(name, account);
  await byName('Remove sort on ' + name).click();
  await expectOrder(account);
  await saveFile(file);
  await closeFile(file);
  const last = (await run('inspect', await fs.readFile(file))).recordSorts.keys;
  assert.deepEqual(last.map(k => k.field), [account]);
}

module.exports = {testRecordSorts};
