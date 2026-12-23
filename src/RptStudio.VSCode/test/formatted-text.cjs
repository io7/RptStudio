'use strict';
// Edit Text Object: one text with a bold opening, a field, plain text, a line break and a formula.
//   node test/formatted-text.cjs create <out.rpt>
//     VS Code writes it into a report that SAP's designer saved: once around the text's own fields,
//     and once in a new text object.
//   node test/formatted-text.cjs edit <in.rpt> <out.rpt>
//     VS Code opens the copy that Visual Studio saved, checks its changes, makes one more and saves.
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {withWorkbench, until} = require('./desktop.cjs');

const fixture = path.resolve(__dirname, '../../../tests/fixtures/EmbeddedPrintCounter.rpt');
const modifier = process.platform === 'darwin' ? 'Meta' : 'Control';

// The lines of the stored text. [name] is a field and * bold.
async function stored(file) {
  const bytes = await fs.readFile(file), layout = await run('inspect', bytes);
  const {formatIndex:index} = layout.sections.flatMap(s => s.objects).find(o => o.name === 'SizeProbe');
  const {paragraphs} = await run('inspect-text', bytes, {scope: '', index});
  return paragraphs.map(p => p.runs.map(r => (r.field == null ? r.text : '[' + r.field + ']') + (r.font.bold ? '*' : '')).join('|'));
}

const written = ['Dear *|[customer.account_code]*|, your terms:|[@SelectedSequence]| SEQMIDDLE |[@SelectedSequence]| SEQEND', '[customer.account_code]'];

function dialogs({page, history, saveFile, closeFile, openFile}) {
  const dialog = view => view.getByRole('dialog', {name: 'Edit Text Object', exact: true});
  const text = view => dialog(view).getByRole('textbox', {name: /^Text of /});
  async function open(view, name, command) {
    const frame = view.locator('#sheet').getByRole('button', {name: 'Select ' + name, exact: true});
    await frame.focus();
    await frame.press('Shift+F10');
    await view.getByRole('menuitem', {name: command, exact: true}).click();
    await dialog(view).waitFor();
    await until(() => text(view).evaluate(e => e === document.activeElement), 'Edit Text Object did not focus the text');
    return dialog(view);
  }
  async function insertField(view, kind, source) {
    await dialog(view).getByLabel('Field to insert', {exact: true}).selectOption(JSON.stringify([kind, source]));
    await dialog(view).getByRole('button', {name: 'Insert Field', exact: true}).click();
  }
  async function close(view, button) {
    await dialog(view).getByRole('button', {name: button, exact: true}).click();
    await dialog(view).waitFor({state: 'detached'});
  }
  const press = async (...keys) => { for (const key of keys) await page.keyboard.press(key); };
  return {page, history, saveFile, closeFile, openFile, dialog, text, open, insertField, close, press};
}

async function writeText(options, file) {
  const {page, history, saveFile, closeFile, openFile, dialog, text, open, insertField, close, press} = dialogs(options);
  let view = await openFile(file);
  const lines = name => view.locator('#sheet').getByRole('button', {name: 'Select ' + name, exact: true}).innerText();
  assert.equal((await stored(file)).length, 1);

  // Around the fields of a stored text: replace the first run, keep the rest.
  await open(view, 'SizeProbe', 'Edit Text Object…');
  // The style of the text shows at once. A size that a report cannot hold is refused, also by OK.
  const size = dialog(view).getByLabel('Size', {exact: true});
  assert.deepEqual([await dialog(view).getByLabel('Font', {exact: true}).inputValue(), await size.inputValue()], ['Arial', '10']);
  await size.fill('300');
  await dialog(view).getByRole('button', {name: 'OK', exact: true}).click();
  assert.equal(await dialog(view).getByRole('alert').textContent(), 'Use a size from 1 to 255 points, in steps of 0.05.');
  await size.click();
  await page.keyboard.press(modifier + '+a');
  await page.keyboard.type('1e');
  await dialog(view).getByRole('button', {name: 'OK', exact: true}).click();
  assert.equal(await dialog(view).count(), 1, 'OK took a size that is no number');
  await text(view).focus();
  assert.equal(await size.inputValue(), '10');
  await press(modifier + '+Home');
  for (let i = 0; i < 'SEQLEFT '.length; i++) await press('Shift+ArrowRight');
  await page.keyboard.type('Dear ');
  await insertField(view, 'Database', 'customer.account_code');
  await page.keyboard.type(', your terms:');
  // Bold from the opening over the field, across a run boundary.
  await press(modifier + '+Home');
  for (let i = 0; i < 'Dear '.length + 1; i++) await press('Shift+ArrowRight');
  await dialog(view).getByRole('button', {name: 'Bold', exact: true}).click();
  await press(modifier + '+End', 'Enter');
  await insertField(view, 'Database', 'customer.account_code');
  // Undo and redo inside the dialog.
  await press(modifier + '+z', modifier + '+z');
  assert.doesNotMatch(await text(view).innerText(), /SEQEND\s*\n\s*\{/);
  await press(modifier + '+Shift+z', modifier + '+Shift+z');
  await close(view, 'OK');
  await until(async () => (await lines('SizeProbe')).startsWith('Dear {customer.account_code}, your terms:'), 'The canvas does not show the new text');

  // The change is one step of the report's Undo.
  await history('Undo');
  await until(async () => (await lines('SizeProbe')).startsWith('SEQLEFT'), 'Undo did not restore the stored text');
  await history('Redo');
  await until(async () => (await lines('SizeProbe')).startsWith('Dear'), 'Redo did not bring the new text back');

  // A new text object. Its plain caption can still be typed on the canvas.
  await view.getByRole('group', {name: 'Report controls'}).getByRole('button', {name: 'Text', exact: true}).click();
  const layout = await run('inspect', await fs.readFile(file));
  await view.locator('#sheet .band').nth(layout.sections.findIndex(s => s.canInsert)).click({position: {x: 20, y: 4}});
  await until(async () => /^Text\d+$/.test(await view.locator('#properties h3').textContent()), 'The new text object did not receive selection');
  const name = await view.locator('#properties h3').textContent();
  const frame = view.locator('#sheet').getByRole('button', {name: 'Select ' + name, exact: true});
  await frame.press('Shift+F10');
  assert.equal(await view.getByRole('menuitem', {name: 'Edit Text Object', exact: true}).count(), 1);
  await press('Escape');
  await open(view, name, 'Edit Formatted Text…');
  await press(modifier + '+a', modifier + '+b');
  await page.keyboard.type('Dear ');
  await press(modifier + '+b');
  await insertField(view, 'Database', 'customer.account_code');
  await page.keyboard.type(', your terms:');
  await press('Enter');
  await insertField(view, 'Formula', '@SelectedSequence');
  await close(view, 'OK');
  await until(async () => /^Dear \{customer\.account_code\}, your terms:\s*\{@SelectedSequence\}/.test(await lines(name)), 'The canvas does not show the formatted text');
  // Text with fields has no in-place edit, which would turn the fields into text.
  await frame.press('Shift+F10');
  assert.equal(await view.getByRole('menuitem', {name: 'Edit Text Object', exact: true}).count(), 0);
  await press('Escape');
  await saveFile(file);
  await closeFile(file);

  view = await openFile(file);
  const saved = await run('inspect', await fs.readFile(file));
  assert.deepEqual(await stored(file), written);
  const letter = saved.sections.flatMap(s => s.objects).find(o => o.name === name);
  assert.deepEqual(letter.textElements.map(e => [e.text, e.isField, e.font.bold, e.paragraph]),
    [['Dear ', false, true, 0], ['{customer.account_code}', true, false, 0], [', your terms:', false, false, 0], ['{@SelectedSequence}', true, false, 1]]);
  // Cancel, and OK without a change, leave the report clean.
  const dirty = () => page.getByRole('tab', {name: path.basename(file), exact: true}).evaluate(node => node.classList.contains('dirty'));
  await open(view, 'SizeProbe', 'Edit Text Object…');
  await page.keyboard.type('Gone');
  await close(view, 'Cancel');
  await open(view, 'SizeProbe', 'Edit Text Object…');
  await close(view, 'OK');
  assert.equal(await dirty(), false);
  await closeFile(file);
  console.log('VS Code wrote one text with styles, fields and a line break into a stored and a new text object, and reopened both.');
  return name;
}

const testFormattedText = (options, workspace) => writeText(options, path.join(workspace, 'EmbeddedPrintCounter.rpt'));

async function create(out) {
  await withWorkbench(fixture, async options => {
    await writeText(options, options.report);
    await fs.copyFile(options.report, out);
  });
}

async function edit(input, out) {
  // Visual Studio underlined a word of the stored text and put a field before the new one.
  const before = await run('inspect', await fs.readFile(input));
  const shown = object => object.textElements.map(e => e.text + (e.font.bold ? '*' : '') + (e.font.underline ? '^' : '')).join('|');
  const objects = layout => layout.sections.flatMap(s => s.objects).filter(o => o.textElements?.some(e => e.text.startsWith('Dear ')));
  const [first, added] = objects(before).sort((a, b) => b.textElements.length - a.textElements.length);
  assert.equal(shown(first), 'Dear *|{customer.account_code}*|, |your^| terms:|{@SelectedSequence}| SEQMIDDLE |{@SelectedSequence}| SEQEND|{customer.account_code}');
  assert.equal(shown(added), 'Dear *|{customer.account_code}|, your terms:|{@SelectedSequence}|{customer.customer_id}');
  await withWorkbench(input, async options => {
    const {page, saveFile, open, close, press} = dialogs(options);
    const view = await options.editor(path.basename(options.report));
    await open(view, added.name, 'Edit Text Object…');
    await press(modifier + '+End');
    await page.keyboard.type(' done');
    await close(view, 'OK');
    await saveFile(options.report);
    await fs.copyFile(options.report, out);
  });
  const after = objects(await run('inspect', await fs.readFile(out)));
  assert.equal(shown(after.find(o => o.name === first.name)), shown(first));
  assert.equal(shown(after.find(o => o.name === added.name)), shown(added) + '| done');
  console.log('VS Code reopened the texts that Visual Studio saved and changed one of them.');
}

async function main([mode, ...files]) {
  if (mode === 'create') return create(path.resolve(files[0]));
  if (mode === 'edit') return edit(path.resolve(files[0]), path.resolve(files[1]));
  throw new Error('Choose create <out> or edit <in> <out>.');
}

module.exports = {testFormattedText};

if (require.main === module) main(process.argv.slice(2)).catch(error => {
  console.error(error);
  process.exitCode = 1;
});
