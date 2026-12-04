const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testDrawingStyles({page, openFile, closeFile, saveFile, history}, template) {
  const file = path.join(path.dirname(template), 'Drawing styles.rpt');
  await fs.copyFile(template, file);
  let view = await openFile(file);
  async function selectFrame() {
    const entry = view.locator('#tree').getByTitle('Box · GroupFrame', {exact:true});
    if (await entry.isVisible()) await entry.click();
    else await view.locator('#object-picker').selectOption({label:await entry.getAttribute('aria-label')});
  }
  await selectFrame();
  const panel = view.locator('.drawing-settings');
  await panel.getByLabel('Line pattern').selectOption({label:'Dashed'});
  await panel.getByLabel('Width (twips)').fill('40');
  await panel.getByLabel('Line color').fill('#112233');
  await panel.getByLabel('Fill (blank for none)').fill('#445566');
  await panel.getByRole('button', {name:'Apply drawing style'}).click();
  const painted = () => view.locator('.shape-fragment rect[fill="#445566"][stroke="#112233"][stroke-dasharray]').count();
  await until(async () => (await painted()) > 0, 'Missing dashed, filled frame in the design');
  const tab = page.getByRole('tab', {name:path.basename(file), exact:true, selected:true});
  await until(() => tab.evaluate(el => el.classList.contains('dirty')), 'The workbench did not register the style edit');
  await history('Undo');
  await until(async () => (await painted()) === 0, 'Undo did not restore the box');
  await history('Redo');
  await until(async () => (await painted()) > 0, 'Redo did not restore the drawing style');
  await saveFile(file);
  await closeFile(file);

  view = await openFile(file);
  await selectFrame();
  assert.equal(await view.getByLabel('Fill (blank for none)').inputValue(), '#445566');
  const layout = await run('inspect', await fs.readFile(file));
  const box = layout.sections.flatMap(s => s.objects).find(o => o.name === 'GroupFrame');
  assert.deepEqual(box.drawingStyle, {pattern:3, widthTwips:40, color:'#112233', fill:'#445566'});
  await view.getByRole('button', {name:'Print preview', exact:true}).click();
  const dialog = view.getByRole('dialog', {name:'Print preview'});
  await dialog.getByText('Preview data', {exact:true}).click();
  const data = await fs.readFile(path.join(path.dirname(template), 'CustomerGroups.json'), 'utf8');
  await dialog.getByLabel('JSON preview data').fill(data);
  await dialog.getByRole('button', {name:'Apply data'}).click();
  const text = dialog.locator('.print-text pre');
  await until(async () => (await text.textContent()).includes('Cedar'), 'Missing customer rows in the preview');
  await dialog.getByRole('button', {name:'Save PDF…'}).click();
  const destination = page.locator('.quick-input-widget:visible input').first();
  await until(async () => /\.pdf$/i.test(await destination.inputValue()), 'Missing PDF destination');
  const pdf = path.join(path.dirname(file), 'Drawing styles.pdf');
  await destination.fill(pdf);
  await destination.press('Enter');
  await until(async () => (await fs.stat(pdf)).size > 1000, 'Missing exported drawing styles PDF');
  const printed = await run('print-page', await fs.readFile(pdf), 1);
  assert.equal(printed.count, 1);
  assert.equal(printed.text, await text.textContent());
  assert.equal(await dialog.getByRole('img', {name:'Page 1 of 1'}).getAttribute('src'), 'data:image/png;base64,' + printed.image);
  const fills = await view.evaluate(async encoded => {
    const bytes = Uint8Array.from(atob(encoded), char => char.charCodeAt(0));
    const bitmap = await createImageBitmap(new Blob([bytes], {type:'image/png'}));
    const ctx = new OffscreenCanvas(bitmap.width, bitmap.height).getContext('2d');
    const scale = bitmap.height / 841;
    ctx.drawImage(bitmap, 0, 0);
    bitmap.close();
    return [100, 150].map(y => Array.from(ctx.getImageData(Math.round(102 * scale), Math.round(y * scale), 1, 1).data));
  }, printed.image);
  assert.deepEqual(fills, [[68, 85, 102, 255], [68, 85, 102, 255]]);
  await dialog.getByRole('button', {name:'Return to design'}).press('Enter');
  await closeFile(file);
}
module.exports = {testDrawingStyles};
