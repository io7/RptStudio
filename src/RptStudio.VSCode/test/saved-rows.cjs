const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function checkSavedPages({page, openFile, closeFile}, workspace, withSubreport) {
  const file = path.join(workspace, withSubreport ? 'SavedSubreport.rpt' : 'SavedOrders.rpt');
  const original = await fs.readFile(file);
  const view = await openFile(file);
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const dialog = view.getByRole('dialog',{name:'Print preview'});
  await dialog.getByText('Preview data',{exact:true}).click();
  await dialog.getByRole('button',{name:'Use saved rows'}).click();
  const message = withSubreport ? 'Loaded 30 main rows and 3 rows from 1 subreport.' : 'Loaded 30 saved rows.';
  await until(async () => (await dialog.locator('.print-message').textContent()).includes(message),
    'The installed reader did not display '+message);
  const data = JSON.parse(await dialog.getByLabel('JSON preview data').inputValue());
  assert.deepEqual(data.rows.map(r => r['orders.id']),Array.from({length:30},(_,i) => i+1));
  assert.equal(data.rows[0]['orders.created_at'],'2024-01-03T00:00:00');
  assert.equal(data.rows.at(-1)['orders.created_at'],'2024-06-29T00:00:00');
  if (withSubreport) {
    assert.deepEqual(Object.keys(data.subreports), ['/7']);
    assert.deepEqual(data.subreports['/7'].map(row => row['underlay_probe1.row_label']), ['R1','R2','R3']);
  }
  const total = 6;
  const monthFirst = new Date(2004,0,22).toLocaleDateString() === '1/22/2004';
  const months = Array.from({length:total}, (_,i) => monthFirst ? (i+1)+'/2024' : '2024-0'+(i+1));
  const text = dialog.locator('pre');
  const pages = [];
  for (let number=1; number<=total; number++) {
    if (number>1) await dialog.getByRole('button',{name:'Next page'}).click();
    await until(async () => (await dialog.locator('.print-position').textContent()) === 'Page '+number+' of '+total, 'Missing saved-data page '+number);
    const value = await text.textContent();
    const chart = number === 1 ? [...months, ...months] : [];
    assert.deepEqual(value.match(/\b(?:\d{1,2}\/2024|2024-\d\d)\b/g), [...chart, months[number-1]]);
    if (withSubreport && number === total) assert.match(value,/R1[\s\S]*R2[\s\S]*R3/);
    pages.push(value);
  }
  await dialog.getByRole('button',{name:'Save PDF…'}).click();
  const output = path.join(workspace,withSubreport ? 'Saved subreport export.pdf' : 'Saved orders export.pdf');
  const destination = page.locator('.quick-input-widget:visible input').first();
  await until(async () => /\.pdf$/i.test(await destination.inputValue()),'Missing export filename');
  await destination.fill(output);
  await destination.press('Enter');
  const pdf = await until(() => fs.readFile(output), 'The saved-row PDF was not exported');
  for (let i=0;i<pages.length;i++) assert.equal((await run('print-page',pdf,i+1)).text,pages[i]);
  await dialog.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  assert.deepEqual(await fs.readFile(file),original);
}

async function testSavedRows(session, workspace) {
  await checkSavedPages(session,workspace,false);
  await checkSavedPages(session,workspace,true);
  const {openFile,closeFile} = session;
  const incomplete = path.join(workspace,'ProductCatalog.rpt');
  const catalog = await openFile(incomplete);
  await catalog.getByRole('button',{name:'Print preview',exact:true}).click();
  const last = catalog.getByRole('dialog',{name:'Print preview'});
  await until(async () => (await last.locator('.print-position').textContent()).startsWith('Page 1 of '), 'Missing baseline catalog preview');
  const oldText = await last.locator('pre').textContent();
  const oldImage = await last.locator('.print-sheet img').getAttribute('src');
  await last.getByText('Preview data',{exact:true}).click();
  await last.getByRole('button',{name:'Use saved rows'}).click();
  await until(async () => (await last.locator('.print-message').textContent()).includes('saved data could not be read'), 'The unreadable rows were not identified');
  const save = last.getByRole('button',{name:'Save PDF…'});
  const print = last.getByRole('button',{name:'Print…',exact:true});
  assert.match(await last.locator('.print-position').textContent(),/^Previous preview/);
  assert.ok(await save.isDisabled());
  assert.ok(await print.isDisabled());
  assert.equal(await last.locator('pre').textContent(),oldText);
  assert.equal(await last.locator('.print-sheet img').getAttribute('src'),oldImage);
  await last.getByRole('button',{name:'Apply data'}).click();
  await until(() => save.isEnabled(),'Retry did not restore export');
  assert.ok(await print.isEnabled());
  assert.match(await last.locator('.print-position').textContent(),/^Page 1 of /);
  assert.doesNotMatch(await last.locator('.print-message').textContent(),/saved data could not be read/);
  await last.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(incomplete);
  console.log('Installed VS Code opened all 30 saved orders and exported six monthly pages, including the three embedded lines on the last page.');
}

module.exports = {testSavedRows};
