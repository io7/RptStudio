const assert = require('node:assert/strict');
const path = require('node:path');
const {until} = require('./desktop.cjs');

async function testTextElements({page, openFile, closeFile, saveFile, history}, workspace) {
  const file = path.join(workspace, 'MixedTextFields.rpt');
  let view = await openFile(file);
  const owner = () => view.getByRole('button', {name:'Select SizeProbe', exact:true});
  const run = i => owner().locator('[data-text-element="' + i + '"]');
  const dialog = () => view.getByRole('dialog', {name:'Text Format', exact:true});
  async function open(i, command) {
    await run(i).click({button:'right'});
    await view.getByRole('menuitem', {name:command,exact:true}).click();
    const sheet = dialog();
    await sheet.waitFor();
    assert.match(await sheet.locator('.format-object').textContent(), new RegExp('SizeProbe.*' + (i + 1) + '[.]'));
    return sheet;
  }
  let sheet = await open(0, 'Text Formatting…');
  assert.equal(await sheet.getByRole('button', {name:/formula$/}).count(), 0);
  await sheet.getByRole('button', {name:'Cancel',exact:true}).click();
  sheet = await open(1, 'Format Embedded Field…');
  assert.equal(await sheet.getByRole('button', {name:/formula$/}).count(), 6);
  assert.equal(await sheet.getByRole('button', {name:'Edit Size (points) formula'}).count(), 1);
  await sheet.getByRole('button', {name:'Cancel',exact:true}).click();

  // The inspector picker reaches a second copy of the same binding without the mouse.
  await owner().click();
  await view.getByLabel('Text element', {exact:true}).selectOption('3');
  await view.getByRole('button', {name:'Format Embedded Field…', exact:true}).click();
  sheet = dialog();
  await sheet.getByLabel('Size (points)', {exact:true}).fill('11');
  await sheet.getByLabel('Strikethrough', {exact:true}).check();
  await sheet.getByRole('button', {name:'OK',exact:true}).click();
  await until(() => run(3).evaluate(e => e.style.fontSize === '11pt' && e.style.textDecoration.includes('line-through')), 'New font on the second occurrence');
  assert.equal(await view.getByLabel('Text element', {exact:true}).inputValue(), '3');
  await saveFile(file);
  await history('Undo');
  await until(() => run(3).evaluate(e => e.style.fontSize === '8pt'), 'Undo selected occurrence');
  await history('Redo');
  await until(() => run(3).evaluate(e => e.style.fontSize === '11pt'), 'Redo selected occurrence');
  const tab = page.getByRole('tab', {name:path.basename(file),exact:true});
  if (await tab.evaluate(e => e.classList.contains('dirty'))) await saveFile(file);
  await closeFile(file); view = await openFile(file);
  assert.equal(await run(1).evaluate(e => e.style.fontSize), '8pt');
  assert.equal(await run(3).evaluate(e => e.style.fontSize), '11pt');
  await closeFile(file);
}

module.exports = {testTextElements};
