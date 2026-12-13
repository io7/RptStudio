const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');
const {alignBounds} = require('../canvas');
// Align with Object… by keyboard in the installed editor: Escape, apply at two zooms, a half
// twip, a refusal, a no-op, one undo step, redo, save and reopen. The statement's first column
// heading lines up with the customer total in the group footer.
async function testAlignObjects({page, history, openFile, closeFile, saveFile}, file) {
  const initial = await run('inspect', await fs.readFile(file));
  const find = name => {
    const section = initial.sections.find(s => s.objects.some(o => o.name === name));
    return {section, obj:section.objects.find(o => o.name === name)};
  };
  const {section:home, obj:target} = find('ColHead0');
  const {section:refSection, obj:reference} = find('TotalDueAmt');
  const width = initial.widthTwips;
  const expected = edge => alignBounds(target.bounds, reference.bounds, edge, width);
  const edge = 'center';
  assert.equal(expected(edge).bounds.left, Math.floor((2 * reference.bounds.left + reference.bounds.width - target.bounds.width + 1) / 2));
  assert.equal((2 * reference.bounds.left + reference.bounds.width - target.bounds.width) % 2, 1, 'The fixture no longer needs a half twip');

  let view = await openFile(file);
  const tab = page.getByRole('tab', {name:path.basename(file), exact:true});
  const dirty = () => tab.evaluate(node => node.classList.contains('dirty'));
  const item = () => view.getByRole('button', {name:'Select ' + target.name, exact:true});
  const focused = locator => locator.evaluate(node => node === document.activeElement).catch(() => false);
  const inspector = async key => {
    const input = view.getByLabel(key + ' in twips');
    if (!await input.isVisible()) await view.getByText('Position and size', {exact:true}).click();
    return Number(await input.inputValue());
  };
  async function openAlign() {
    await item().focus();
    await item().press('Shift+F10');
    await view.getByRole('menuitem', {name:'Align with Object…', exact:true}).press('Enter');
    const dialog = view.getByRole('dialog', {name:'Align with Object', exact:true});
    await dialog.waitFor();
    return dialog;
  }
  async function apply(dialog, edgeLabel) {
    await dialog.getByLabel('Reference object').selectOption({label:refSection.name + ' · ' + reference.name});
    await dialog.getByLabel('Align').selectOption({label:edgeLabel});
    await dialog.getByRole('button', {name:'Apply', exact:true}).press('Enter');
  }
  const labels = {left:'Left edges', right:'Right edges', center:'Horizontal centers'};

  // Escape leaves no edit and gives focus back to the object.
  await view.locator('#zoom').selectOption('1.25');
  let dialog = await openAlign();
  assert.ok(await focused(dialog.getByLabel('Reference object')), 'The reference list did not receive focus');
  const offered = await dialog.getByLabel('Reference object').locator('option').allTextContents();
  assert.ok(offered.includes(refSection.name + ' · ' + reference.name), 'The total is not offered: ' + offered.join(', '));
  assert.ok(!offered.includes(home.name + ' · ' + target.name), 'The object is offered as its own reference');
  await dialog.getByLabel('Reference object').press('Escape');
  await dialog.waitFor({state:'detached'});
  await until(() => focused(item()), 'Escape did not give focus back to the object');
  assert.equal(await dirty(), false, 'Cancel left an edit');

  // Apply at 125%, then undo and redo it as one step.
  dialog = await openAlign();
  await apply(dialog, labels[edge]);
  await dialog.waitFor({state:'detached'});
  await until(() => focused(item()), 'Apply did not give focus back to the object');
  assert.equal(await inspector('Left'), expected(edge).bounds.left);
  assert.equal(await inspector('Top'), target.bounds.top);
  await history('Undo');
  await until(async () => await inspector('Left') === target.bounds.left, 'One undo did not take back the alignment');
  assert.equal(await dirty(), false, 'Undo of the only alignment left the report dirty');
  await history('Redo');
  await until(async () => await inspector('Left') === expected(edge).bounds.left, 'Redo did not restore the alignment');

  // At 100% the same alignment is a no-op that changes nothing. Same width follows it.
  await view.locator('#zoom').selectOption('1');
  dialog = await openAlign();
  await apply(dialog, labels[edge]);
  await until(async () => /Already aligned/.test(await dialog.getByRole('alert').textContent()), 'A no-op did not say so');
  await dialog.getByRole('button', {name:'Cancel', exact:true}).press('Enter');
  await dialog.waitFor({state:'detached'});
  const sameWidth = alignBounds(expected(edge).bounds, reference.bounds, 'width', width);
  dialog = await openAlign();
  await apply(dialog, 'Same width');
  if (sameWidth.error) {
    await until(async () => /right edge of the page/.test(await dialog.getByRole('alert').textContent()), 'An overflow was not refused');
    await dialog.getByRole('button', {name:'Cancel', exact:true}).press('Enter');
  }
  await dialog.waitFor({state:'detached'});
  const final = sameWidth.bounds ?? expected(edge).bounds;
  assert.equal(await inspector('Width'), final.width);

  await saveFile(file);
  const saved = (await run('inspect', await fs.readFile(file))).sections.flatMap(s => s.objects).find(o => o.name === target.name);
  assert.deepEqual({left:saved.bounds.left, top:saved.bounds.top, width:saved.bounds.width, height:saved.bounds.height}, final);
  await closeFile(file);
  view = await openFile(file);
  await item().press('Enter');
  await until(async () => await view.locator('#properties h3').textContent() === target.name, 'The reopened heading did not receive selection');
  assert.equal(await inspector('Left'), final.left);

  // Preview offers no alignment.
  await view.locator('#preview').click();
  // The aligned heading now lies under its right-hand neighbour, so send the menu event to it.
  const shown = view.locator('#sheet .item[title^="' + target.name + ' ·"]');
  await shown.dispatchEvent('contextmenu');
  await view.locator('.control-context-menu').waitFor();
  assert.equal(await view.locator('.control-context-menu').getByText('Align with Object…', {exact:true}).isVisible(), false, 'Preview offers Align with Object');
  await page.keyboard.press('Escape');
  await view.locator('.control-context-menu').waitFor({state:'hidden'});
  await view.locator('#design').click();
  await closeFile(file);
  console.log('Installed VS Code aligned ' + target.name + ' with ' + reference.name + ' at 125% and 100%: Escape, apply, one undo step, redo, no-op, same width, save and reopen; preview hides the command.');
}

module.exports = {testAlignObjects};
