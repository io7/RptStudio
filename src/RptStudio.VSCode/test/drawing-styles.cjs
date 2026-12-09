const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testDrawingStyles({page, openFile, closeFile, saveFile, history}, template) {
  const file = path.join(path.dirname(template), 'Drawing styles.rpt');
  await fs.copyFile(template, file);
  let view = await openFile(file);
  async function selectDrawing(title) {
    const entry = view.locator('#tree').getByTitle(title, {exact:true});
    if (await entry.isVisible()) await entry.click();
    else await view.locator('#object-picker').selectOption({label:await entry.getAttribute('aria-label')});
  }
  const selectFrame = () => selectDrawing('Box · GroupFrame');
  // GroupGuide is a vertical line that ends in the group footer. Like SP40, the editor refuses to give
  // it a width, which would make it a diagonal, and keeps the report unchanged.
  await selectDrawing('Line · GroupGuide');
  const guideWidth = view.getByLabel('Width in twips');
  if (!await guideWidth.isVisible()) await view.getByText('Position and size', {exact:true}).click();
  await guideWidth.fill('300');
  await view.getByRole('button', {name:'Apply bounds (twips)'}).click();
  await until(async () => (await view.locator('#notice').textContent()) ===
    'Only vertical or horizontal lines are supported. A line that ends in another section must have a width of 0.',
    'The editor did not refuse a width for the spanning line');
  const unchanged = page.getByRole('tab', {name:path.basename(file), exact:true, selected:true});
  const dirty = () => unchanged.evaluate(el => el.classList.contains('dirty'));
  assert.equal(await dirty(), false);
  // The refusal leaves no pending edit behind, also a moment later.
  await new Promise(resolve => setTimeout(resolve, 500));
  assert.equal(await dirty(), false);
  // A move keeps the line straight, so the editor takes it.
  const guideLeft = view.getByLabel('Left in twips');
  await guideWidth.fill('0');
  await guideLeft.fill('780');
  await view.getByRole('button', {name:'Apply bounds (twips)'}).click();
  await until(dirty, 'The editor did not take the move of the spanning line');
  await history('Undo');
  await until(async () => await guideLeft.inputValue() === '720', 'Undo did not return the guide');
  // Ended in its own section, the guide is refused a width with the message for such a line.
  const endSection = view.getByRole('combobox', {name:'End section', exact:true});
  const offset = view.getByLabel('End offset (twips)');
  const applyEnd = view.getByRole('button', {name:'Apply drawing destination'});
  const fixedTop = () => view.getByLabel('Top in twips').evaluate(input => input.readOnly);
  await endSection.selectOption('2');
  await offset.fill('160');
  await applyEnd.click();
  await until(async () => !await fixedTop() && await offset.inputValue() === '160', 'The guide did not end in the group header');
  await guideWidth.fill('300');
  await view.getByRole('button', {name:'Apply bounds (twips)'}).click();
  await until(async () => (await view.locator('#notice').textContent()) ===
    'Only vertical or horizontal lines are supported. Give the line a width of 0 or a height of 0.',
    'The editor did not refuse a width for the vertical line');
  await history('Undo');
  await until(async () => await fixedTop() && await offset.inputValue() === '180', 'Undo did not return the guide to the group footer');
  await selectFrame();
  assert.equal(await endSection.inputValue(), '4');
  await endSection.selectOption('2');
  await offset.fill('160');
  await applyEnd.click();
  const fragments = () => view.locator('.shape-fragment rect').count();
  await until(async () => await fragments() === 0, 'The local frame still spans sections');
  await history('Undo');
  await until(async () => await fragments() > 0 && await offset.inputValue() === '180', 'Undo did not restore the footer');
  await history('Redo');
  await until(async () => await fragments() === 0 && await endSection.inputValue() === '2', 'Redo did not restore the local frame');
  await endSection.selectOption('4');
  await offset.fill('280');
  await applyEnd.click();
  await until(async () => await fragments() > 0 && await offset.inputValue() === '280', 'The frame did not return to the new footer offset');
  const panel = view.getByRole('group', {name:'Drawing style', exact:true});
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
  assert.deepEqual([box.stroke.endSection, box.endpoint.y], [4, 280]);
  assert.deepEqual(box.drawingStyle, {pattern:3, widthTwips:40, color:'#112233', fill:'#445566'});
  await view.getByRole('button', {name:'Print preview', exact:true}).click();
  const dialog = view.getByRole('dialog', {name:'Print preview'});
  await until(async () => /^Page 1 of/.test(await dialog.locator('.print-position').textContent()), 'Initial drawing print preview did not finish');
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
    // Inside each extended frame, including the five points below its original bottom.
    return [100, 120, 150, 174].map(y => Array.from(ctx.getImageData(Math.round(102 * scale), Math.round(y * scale), 1, 1).data));
  }, printed.image);
  for (const fill of fills) assert.deepEqual(fill, [68, 85, 102, 255]);
  await dialog.getByRole('button', {name:'Return to design'}).press('Enter');
  await closeFile(file);
}
module.exports = {testDrawingStyles};
