const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testExtendedLines({page, openFile, closeFile, saveFile, history}, template) {
  const file = path.join(path.dirname(template), 'Diagonal.rpt');
  await fs.copyFile(template, file);
  let view = await openFile(file);
  const mode = () => view.getByLabel('Compatibility mode');
  const tool = () => view.getByRole('button', {name:'Diagonal',exact:true});
  const list = () => view.locator('.extended-features');
  const pattern = () => view.getByLabel('Line pattern');
  const change = async value => {
    await mode().selectOption(value);
    await until(async () => await mode().isEnabled() && await tool().isVisible() === (value === 'extended'),
      'Missing compatibility mode change');
  };
  const input = name => view.getByLabel(name + ' in twips');
  const positions = async () => {
    if (!await input('Width').isVisible()) await view.getByText('Position and size',{exact:true}).click();
  };
  const apply = () => view.getByRole('button',{name:'Apply bounds (twips)'}).click();

  assert.equal(await mode().inputValue(),'sap');
  assert.ok(!await tool().isVisible() && !await list().isVisible());
  await change('extended');
  await tool().click();
  await view.getByLabel('Group header 0 section',{exact:true}).press('Enter');
  await list().waitFor();
  await history('Undo');
  await list().waitFor({state:'hidden'});
  await history('Redo');
  await list().waitFor();
  await positions();
  await input('Height').fill('-200');
  await apply();
  await until(async () => /top left to bottom right/.test(await view.locator('#notice').textContent()), 'Upward line was not refused');
  for (const [key,value] of Object.entries({Left:1500, Top:40, Width:800, Height:200})) await input(key).fill(String(value));
  await apply();
  assert.deepEqual(await pattern().locator('option').allTextContents(), ['Single','Dashed','Dotted']);
  await pattern().selectOption('3');
  const width = view.getByLabel('Width (twips)',{exact:true});
  assert.equal(await width.inputValue(),'0');
  assert.equal(await width.isDisabled(),true);
  await view.getByRole('button',{name:'Apply drawing style'}).click();
  await change('sap');
  await saveFile(file);
  await closeFile(file);

  const layout = await run('inspect',await fs.readFile(file));
  const diagonal = layout.sections[2].objects.filter(o => o.isDiagonal);
  assert.equal(diagonal.length,1);
  const {bounds,endpoint,drawingStyle} = diagonal[0];
  assert.deepEqual([bounds.left,bounds.top,bounds.width,bounds.height,endpoint.x,endpoint.y],[1500,40,800,200,1500,240]);
  assert.deepEqual([drawingStyle.pattern,drawingStyle.widthTwips],[3,0]);
  view = await openFile(file);
  assert.equal(await mode().inputValue(),'sap');
  await list().locator('summary').click();
  assert.match(await list().innerText(),/may straighten/);
  await list().getByRole('button',{name:/Main report .*Group header 0/}).click();
  await positions();
  await input('Height').fill('180');
  await apply();
  await until(async () => /Only vertical or horizontal lines/.test(await view.locator('#notice').textContent()), 'The default accepted a resize');
  await closeFile(file);

  // Extended mode draws a diagonal from the group header into the group footer in one step, in the
  // form SAP's own designer stores and SP40 prints there (R-042 V7a).
  view = await openFile(file);
  await change('extended');
  // The list can be collapsed: count its buttons whether or not they show.
  const listed = () => list().locator('button',{hasText:/Main report .*Group header 0/}).count();
  await list().waitFor();
  assert.equal(await listed(),1);
  await tool().click();
  const from = await view.getByLabel('Group header 0 section',{exact:true}).boundingBox();
  const to = await view.getByLabel('Group footer 0 section',{exact:true}).boundingBox();
  await page.mouse.move(from.x+200, from.y+3);
  await page.mouse.down();
  await page.mouse.move(to.x+240, to.y+5, {steps:8});
  await page.mouse.up();
  await until(async () => await listed() === 2, 'The diagonal into the group footer was not inserted');
  await history('Undo');
  await until(async () => await listed() === 1, 'Undo did not remove the whole diagonal');
  await history('Redo');
  await until(async () => await listed() === 2, 'Redo did not restore the diagonal');
  await change('sap');
  await saveFile(file);
  await closeFile(file);
  const spanning = (await run('inspect',await fs.readFile(file))).sections[2].objects
    .filter(o => o.isDiagonal && o.stroke?.endSection === 4);
  assert.equal(spanning.length,1);
  assert.ok(spanning[0].bounds.width > 0 && spanning[0].stroke.endBottom >= 0);
  return file;
}

module.exports = {testExtendedLines};
