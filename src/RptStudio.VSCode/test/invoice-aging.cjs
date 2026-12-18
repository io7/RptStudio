const assert = require('node:assert/strict');
const fs = require('node:fs/promises'), path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testInvoiceAging({page, openFile, closeFile, saveFile, history}, workspace) {
  const aging = path.join(workspace, 'InvoiceAging.rpt');
  let view = await openFile(aging);
  await selectGrid();
  const grid = () => view.locator('#sheet').getByRole('button',{name:'Select CrossTab1',exact:true});
  const expert = () => view.getByRole('dialog',{name:'Cross-Tab Expert',exact:true});
  await grid().click({button:'right'});
  await view.getByRole('menuitem',{name:'Format Object',exact:true}).click();
  const format = view.getByRole('dialog',{name:'Format Editor',exact:true});
  await format.getByRole('tab',{name:'Common',exact:true}).waitFor();
  assert.deepEqual(await format.getByRole('tab').allTextContents(),['Common','Border','Hyperlink']);
  await format.getByRole('button',{name:'Cancel',exact:true}).click();
  async function openExpert(style = true) {
    await grid().focus();
    await grid().press('Shift+F10');
    await view.getByRole('menuitem',{name:'Cross-Tab Expert…',exact:true}).click();
    await expert().getByRole('tab',{name:'Cross-Tab',exact:true}).waitFor();
    assert.ok((await expert().textContent()).includes('@AgingBucket'));
    if (style) await expert().getByRole('tab',{name:'Customize Style',exact:true}).click();
  }
  await openExpert();
  await expert().getByRole('tab',{name:'Cross-Tab',exact:true}).click();
  const calculation = () => expert().getByLabel('Summary of invoice.amount_gross',{exact:true});
  assert.equal(await calculation().inputValue(),'Sum');
  await calculation().selectOption({label:'Nth largest'});
  await expert().getByLabel('Rank',{exact:true}).fill('2');
  await calculation().selectOption({label:'Percentile'});
  assert.equal(await expert().getByLabel('Rank',{exact:true}).isVisible(),false);
  assert.equal(await expert().getByLabel('Percentile (0–100)',{exact:true}).inputValue(),'50');
  await expert().getByRole('tab',{name:'Customize Style',exact:true}).click();
  await expert().getByLabel('Suppress row grand totals',{exact:true}).check();
  await expert().getByRole('button',{name:'Cancel',exact:true}).click();
  await openExpert();
  assert.equal(await expert().getByLabel('Suppress row grand totals',{exact:true}).isChecked(),false);
  await expert().getByLabel('Grid lines',{exact:true}).uncheck();
  await expert().getByRole('button',{name:'OK',exact:true}).click();
  await expert().waitFor({state:'hidden'});
  await saveFile(aging);
  await closeFile(aging);
  view = await openFile(aging);
  await selectGrid();
  assert.equal(await view.getByLabel('Grid lines').isChecked(), false);
  const saved = await fs.readFile(aging);
  async function selectGrid() {
    const entry = view.locator('#tree').getByTitle('Cross-tab · CrossTab1', {exact:true});
    if (await entry.isVisible()) await entry.click();
    else await view.locator('#object-picker').selectOption({label:await entry.getAttribute('aria-label')});
  }
  async function gridRows(summary) {
    const choice = view.getByLabel('Preview summaries',{exact:true});
    if (summary) await choice.selectOption({label:summary});
    else assert.equal(await choice.inputValue(), '0');
    await view.getByRole('button',{name:'Preview with JSON data…'}).click();
    const picker = page.locator('.quick-input-widget:visible input').first();
    const file = path.join(workspace,'AgingInvoices.json');
    if (!summary) {
      const data = await fs.readFile(file);
      const full = path.join(workspace,'Full grid.json');
      await fs.writeFile(full,Buffer.concat([data,Buffer.alloc(1024*1024-data.length,32)]));
      await picker.fill(full);
    } else await picker.fill(file);
    await picker.press('Enter');
    const grid = view.getByRole('dialog').getByRole('table');
    await grid.waitFor();
    const rows = await grid.getByRole('row').evaluateAll(rows => rows.map(row => Array.from(row.cells, cell => cell.textContent)));
    await view.getByRole('button',{name:'Close',exact:true}).click();
    return rows;
  }
  const expected = [
    ['@AgingBucket','East','West','Total'],
    ['31-60','0.00','1,234.50','1,234.50'],
    ['Current','-2.25','0.00','-2.25'],
    ['Total','-2.25','1,234.50','1,232.25']
  ];
  const sum = 'Sum of invoice.amount_gross', count = 'Distinct count of invoice.invoice_id';
  const counts = [['31-60','0','1','1'],['Current','1','0','1'],['Total','1','1','2']];
  assert.deepEqual(await gridRows(), expected);
  assert.deepEqual(await gridRows(count), [expected[0], ...counts]);
  const all = [['@AgingBucket','Summary','East','West','Total']];
  for (const [index, [bucket, ...amounts]] of expected.slice(1).entries())
    all.push([bucket, sum, ...amounts], [bucket, count, ...counts[index].slice(1)]);
  assert.deepEqual(await gridRows('All summaries'), all);
  const dirty = () => page.getByRole('tab',{name:'InvoiceAging.rpt',exact:true}).evaluate(el => el.classList.contains('dirty'));
  assert.equal(await dirty(), false);
  // The added paragraphs shift the grid's native record without moving it.
  const title = view.locator('#tree').getByTitle('Text · Text1',{exact:true});
  if (await title.isVisible()) await title.click();
  else await view.locator('#object-picker').selectOption({label:await title.getAttribute('aria-label')});
  await view.getByLabel('Label text').fill('Invoice aging\nNew heading\nPending text');
  await selectGrid();
  assert.deepEqual(await gridRows('All summaries'), all);
  assert.equal(await dirty(), true);
  await history('Undo');
  await until(async () => !await dirty(), 'Undo did not clear the pending title');
  await selectGrid();
  assert.deepEqual(await fs.readFile(aging), saved);
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const dialog = view.getByRole('dialog',{name:'Print preview'});
  await until(async()=>/Page 1 of/.test(await dialog.locator('.print-position').textContent()), 'Invoice preview did not open');
  await dialog.getByText('Preview data',{exact:true}).click();
  await dialog.getByLabel('JSON preview data').fill(await fs.readFile(path.join(workspace,'AgingInvoices.json'),'utf8'));
  await dialog.getByRole('button',{name:'Apply data'}).click();
  await until(async()=>/31-60/.test(await dialog.locator('.print-text pre').textContent()), 'Calculated aging buckets did not print');
  const text = await dialog.locator('.print-text pre').textContent();
  for (const [index, row] of expected.slice(1).entries()) {
    const printed = row.join(' ') + ' ' + counts[index].slice(1).join(' ');
    assert.ok(text.replace(/\s+/g,' ').includes(printed), printed);
  }
  await dialog.getByRole('button',{name:'Save PDF…'}).click();
  const destination = page.locator('.quick-input-widget:visible input').first();
  await until(async()=>path.basename(await destination.inputValue()) === 'InvoiceAging.pdf','Aging PDF destination did not appear');
  const output = path.join(workspace,'Aging export.pdf');
  await destination.fill(output); await destination.press('Enter');
  await until(async()=>(await fs.stat(output)).size > 1000, 'Aging PDF was not exported');
  assert.equal((await run('print-page',await fs.readFile(output),1)).text,text);
  const back = dialog.getByRole('button',{name:'Return to design'});
  // Move to the next control as soon as close() releases the modal, before
  // the browser dispatches its queued close event.
  await back.evaluate(button => {
    button.addEventListener('click', () => {
      document.querySelector('#sheet [aria-label="Select CrossTab1"]').focus();
    }, {once:true});
  });
  await back.press('Enter');
  await view.locator('dialog.print-preview').waitFor({state:'detached'});
  assert.ok(await grid().evaluate(node => document.activeElement === node),'Print preview took focus back from the cross-tab');
  await openExpert(false);
  assert.equal(await calculation().inputValue(),'Sum');
  await calculation().selectOption({label:'Nth largest'});
  await expert().getByLabel('Rank',{exact:true}).fill('2');
  await calculation().selectOption({label:'Minimum'});
  await expert().getByRole('button',{name:'OK',exact:true}).click();
  await expert().waitFor({state:'hidden'});
  await saveFile(aging);
  await closeFile(aging);
  view = await openFile(aging);
  await selectGrid();
  await openExpert(false);
  assert.equal(await calculation().inputValue(),'Minimum');
  assert.equal(await expert().getByLabel('Rank',{exact:true}).isVisible(),false);
  await expert().getByRole('button',{name:'Cancel',exact:true}).click();
  assert.deepEqual((await gridRows('Minimum of invoice.amount_gross')).at(-1),['Total','-2.25','1,234.50','-2.25']);
  await closeFile(aging);
  console.log('The reopened invoice grid and exported PDF matched all six rows. A new minimum survived save and reopen.');
}

module.exports = {testInvoiceAging};
