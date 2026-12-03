const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testSavedRows({page, openFile, closeFile}, workspace) {
  const file = path.join(workspace, 'SavedOrders.rpt');
  const original = await fs.readFile(file);
  const view = await openFile(file);
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const dialog = view.getByRole('dialog',{name:'Print preview'});
  await dialog.getByText('Preview data',{exact:true}).click();
  await dialog.getByRole('button',{name:'Use saved rows'}).click();
  await until(async () => (await dialog.locator('.print-message').textContent()).includes('Loaded 30 saved rows.'),
    'The installed reader did not finish reading 30 offline rows');
  const data = JSON.parse(await dialog.getByLabel('JSON preview data').inputValue());
  assert.deepEqual(data.rows.map(r => r['orders.id']),Array.from({length:30},(_,i) => i+1));
  assert.equal(data.rows[0]['orders.created_at'],'2024-01-03T00:00:00');
  assert.equal(data.rows.at(-1)['orders.created_at'],'2024-06-29T00:00:00');
  const text = dialog.locator('pre');
  const pages = [];
  for (let number=1; number<=3; number++) {
    if (number>1) await dialog.getByRole('button',{name:'Next page'}).click();
    await until(async () => (await dialog.locator('.print-position').textContent()) === 'Page '+number+' of 3', 'Missing saved-data page '+number);
    const value = await text.textContent();
    assert.ok(value.includes('2024-0'+(number*2-1)) && value.includes('2024-0'+number*2));
    pages.push(value);
  }
  await dialog.getByRole('button',{name:'Save PDF…'}).click();
  const output = path.join(workspace,'Saved orders export.pdf');
  const destination = page.locator('.quick-input-widget:visible input').first();
  await until(async () => /\.pdf$/i.test(await destination.inputValue()),'Missing export filename');
  await destination.fill(output);
  await destination.press('Enter');
  const pdf = await until(() => fs.readFile(output), 'The saved-row PDF was not exported');
  for (let i=0;i<pages.length;i++) assert.equal((await run('print-page',pdf,i+1)).text,pages[i]);
  await dialog.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  assert.deepEqual(await fs.readFile(file),original);
  const incomplete = path.join(workspace,'ProductCatalog.rpt');
  const catalog = await openFile(incomplete);
  await catalog.getByRole('button',{name:'Print preview',exact:true}).click();
  const last = catalog.getByRole('dialog',{name:'Print preview'});
  await until(async () => (await last.locator('.print-position').textContent()).startsWith('Page 1 of '), 'Missing baseline catalog preview');
  const oldText = await last.locator('pre').textContent();
  const oldImage = await last.locator('.print-sheet img').getAttribute('src');
  await last.getByText('Preview data',{exact:true}).click();
  await last.getByRole('button',{name:'Use saved rows'}).click();
  await until(async () => (await last.locator('.print-message').textContent()).includes('complete saved row set is unavailable'), 'An incomplete cache was accepted');
  assert.equal(await last.locator('pre').textContent(),oldText);
  assert.equal(await last.locator('.print-sheet img').getAttribute('src'),oldImage);
  await last.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(incomplete);
  console.log('Installed VS Code opened 30 native saved rows offline and exported all three displayed pages.');
}

module.exports = {testSavedRows};
