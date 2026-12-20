const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {DatabaseSync} = require('node:sqlite');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

const {exportPdf} = require('./printing.cjs');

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
    const beforeCancel = await exportPdf(dialog,picker,path.join(workspace,'Completed SQLite preview.pdf'));
    assert.equal((await run('print-page',beforeCancel,1)).text, complete);
    writer.exec('BEGIN EXCLUSIVE');
    await refresh();
    await dialog.getByRole('button',{name:'Cancel refresh'}).click();
    await until(async () => (await dialog.locator('.print-message').textContent()) === 'Refresh cancelled.', 'Refresh did not cancel');
    assert.equal(await text.textContent(), complete);
    assert.deepEqual(await exportPdf(dialog,picker,path.join(workspace,'Cancelled SQLite preview.pdf')), beforeCancel);
    writer.exec('ROLLBACK');

    writer.exec("UPDATE customer SET credit_limit=50 WHERE customer_id=3");
    await refresh();
    await until(async () => (await text.textContent()).trimEnd().endsWith('150.00'), 'A retry did not print the new rows');
    const retry = await exportPdf(dialog,picker,path.join(workspace,'Retried refresh.pdf'));
    assert.equal((await run('print-page',retry,1)).text, await text.textContent());
  } finally { writer.close(); }
  await dialog.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  assert.deepEqual(await fs.readFile(file), original);
  console.log('Installed VS Code refreshed a SQLite subtotal from 75 to 120, kept that PDF on cancellation and exported 150 on retry.');
}

async function testDatabasePictures({page, openFile, closeFile}, workspace) {
  const file = path.join(workspace,'Catalog pictures.rpt');
  const database = path.join(workspace,'ProductPictures.sqlite');
  const original = await fs.readFile(path.join(workspace,'ProductCatalog.rpt'));
  const db = await fs.readFile(database);
  await fs.writeFile(file, original);
  const view = await openFile(file);
  const picker = page.locator('.quick-input-widget:visible');
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const dialog = view.getByRole('dialog',{name:'Print preview'});
  const image = dialog.getByRole('img',{name:'Page 1 of 1'});
  const text = dialog.locator('pre');
  const json = dialog.getByLabel('JSON preview data');
  await dialog.getByText('Preview data',{exact:true}).click();
  await dialog.getByRole('button',{name:'Refresh from SQLite…'}).click();
  await picker.getByText(path.basename(database),{exact:true}).click();
  await picker.waitFor({state:'hidden'});
  await until(async () => (await text.textContent()).includes('Fir Desk'), 'The first catalog product did not print');
  assert.match(await text.textContent(), /Linen Chair/);
  async function checkPage(name, expected) {
    const colors = await image.evaluate(async img => {
      await img.decode();
      const canvas = document.createElement('canvas');
      canvas.width = img.naturalWidth; canvas.height = img.naturalHeight;
      const ctx = canvas.getContext('2d'); ctx.drawImage(img,0,0);
      return [.253,.279].map(y => Array.from(ctx.getImageData(canvas.width*.089,canvas.width*y,1,1).data).slice(0,3));
    });
    assert.deepEqual(colors, expected);
    const bytes = await exportPdf(dialog,picker,path.join(workspace,name));
    const exported = await run('print-page',bytes,1);
    assert.equal(await image.getAttribute('src'),'data:image/png;base64,'+exported.image);
    assert.equal(await text.textContent(),exported.text);
    return bytes;
  }
  const red = [213,31,69], green = [7,154,115], white = [255,255,255];
  await checkPage('Original catalog pictures.pdf',[red,green]);
  const data = JSON.parse(await json.inputValue());
  const [first, second] = data.tables.product;
  first.image = second.image; second.image = null;
  first.name = 'Fir Desk revised';
  async function apply() {
    await json.fill(JSON.stringify(data));
    await dialog.getByRole('button',{name:'Apply data'}).click();
  }
  await apply();
  await until(async () => (await text.textContent()).includes('Fir Desk revised'), 'Edited catalog data did not print');
  await checkPage('Changed catalog pictures.pdf',[green,white]);
  const previousImage = first.image;
  first.image = 'invalid image';
  await apply();
  await until(async () => (await dialog.locator('.print-message').textContent()).includes('product.image'), 'Missing picture field diagnostic');
  const save = dialog.getByRole('button',{name:'Save PDF…'});
  assert.ok(await save.isDisabled());
  assert.match(await dialog.locator('.print-position').textContent(),/^Previous preview/);
  first.image = previousImage;
  await apply();
  await until(() => save.isEnabled(),'Corrected picture data did not restore export');
  await checkPage('Corrected catalog pictures.pdf',[green,white]);
  await dialog.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  assert.deepEqual(await fs.readFile(file),original);
  assert.deepEqual(await fs.readFile(database),db);
  console.log('Installed VS Code exported both catalog pictures and blocked export until the invalid picture was corrected.');
}

module.exports = {testSqlitePreview, testDatabasePictures};
