const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testDrawingStyles({openFile, closeFile, saveFile, history}, template) {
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
  await closeFile(file);
}
module.exports = {testDrawingStyles};
