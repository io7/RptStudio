const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testCanvas({page, history, palette, openFile, closeFile, saveFile}, file, binding) {
  const initial = await run('inspect', await fs.readFile(file));
  const section = initial.sections.findIndex(s => s.canInsert);
  let view = await openFile(file);
  let toolbar = view.getByRole('group', {name:'Report controls'});
  const names = {}, taken = new Set(initial.sections.flatMap(s => s.objects.map(o => o.name.toLowerCase())));
  let movedLeft, textCaption;
  for (const kind of ['Text','Line','Box','Field']) {
    let i = 1; while (taken.has((kind+i).toLowerCase())) i++;
    const name = names[kind] = kind+i;
    await toolbar.getByRole('button',{name:kind, exact:true}).click();
    if (kind === 'Field') await toolbar.getByLabel('Field source').selectOption(binding);
    const band = view.locator('#sheet .band').nth(section);
    if (kind === 'Box') await band.press('Enter');
    else await band.click({position:{x:20,y:4}});
    await until(async()=>await view.locator('#properties h3').textContent()===name, 'New control did not receive selection: '+kind);
    if (kind === 'Box') {
      await until(async () => await view.evaluate(() => document.activeElement.getAttribute('aria-label')) === 'Select '+name,
        'Keyboard placement did not focus the inserted box');
    }
    if (kind !== 'Text') continue;
    let text = view.getByRole('button', {name:'Select '+name, exact:true});
    let editText = view.getByRole('menuitem',{name:'Edit Text Object',exact:true});
    let inline = view.getByRole('textbox',{name:'Text of '+name,exact:true});
    const focused = locator => locator.evaluate(e => e === document.activeElement).catch(() => false);
    const tab = page.getByRole('tab', {name:path.basename(file), exact:true});
    const dirty = () => tab.evaluate(node => node.classList.contains('dirty'));
    const clean = async () => !await dirty();
    const savedCaption = async () => (await run('inspect', await fs.readFile(file))).sections.flatMap(s => s.objects).find(o => o.name === name).text;
    const openInline = async () => {
      await text.click({button:'right'});
      await editText.click();
      await until(() => focused(inline), 'Right-click Edit Text Object did not focus the caption on the canvas');
    };
    const placed = await text.textContent();
    // The Edit Text Object workflow starts from a clean, saved report.
    await saveFile(file);
    assert.equal(await savedCaption(), placed);
    // Edit Text Object edits the label in place on the canvas. It opens no Format Editor.
    // Escape with no typing changes nothing.
    await text.press('Shift+F10');
    assert.ok(await editText.evaluate(e => e === document.activeElement));
    await editText.press('Enter');
    await until(async () => await inline.evaluate(e => e === document.activeElement && e.selectionStart === 0 && e.selectionEnd === e.value.length),
      'Edit Text Object did not focus and select the caption on the canvas');
    assert.equal(await view.getByRole('dialog',{name:'Format Editor',exact:true}).count(), 0);
    assert.equal(await inline.inputValue(), placed);
    await inline.press(process.platform === 'darwin' ? 'Meta+z' : 'Control+z');
    assert.equal(await inline.inputValue(), placed, 'Undo in an untouched caption changed the previously saved insertion');
    await inline.press('Escape');
    await inline.waitFor({state:'detached'});
    await until(() => focused(text), 'Escape did not return keyboard focus to the label');
    assert.ok(await clean(), 'Opening and cancelling Edit Text Object marked the report dirty');
    // The first keystroke marks the clean report dirty at once. Escape as the only change puts
    // back the caption and leaves the report clean.
    await openInline();
    await inline.fill('Cancel this edit');
    await until(dirty, 'The first inline keystroke did not mark the clean report dirty');
    await inline.press('Escape');
    await inline.waitFor({state:'detached'});
    await until(() => focused(text), 'Escape did not return keyboard focus to the label');
    assert.equal(await text.textContent(), placed);
    assert.equal(await view.getByLabel('Label text').inputValue(), placed);
    await until(clean, 'Escape as the only change left the report dirty');
    // Text edited back to the original caption is no change either.
    await openInline();
    await inline.fill(placed + ' and more');
    await until(dirty, 'The inline edit did not mark the report dirty');
    await inline.fill(placed);
    await inline.press('Control+Enter');
    await inline.waitFor({state:'detached'});
    await until(clean, 'Editing back to the original caption left the report dirty');
    await history('Undo');
    await until(async () => await text.count() === 0, 'Cancelling a caption left an empty undo step before the insertion');
    await history('Redo');
    await until(async () => (await text.textContent()) === placed && await clean(), 'Redo did not restore the saved insertion');
    // One Edit Text Object session is one undo step, however many keystrokes it has.
    const typed = 'Native text placed from VS Code';
    await openInline();
    await inline.fill('Native text');
    await inline.press('End');
    await inline.pressSequentially(' placed from VS Code');
    await until(dirty, 'Typing in the caption box did not mark the report dirty');
    await inline.press('Control+Enter');
    await inline.waitFor({state:'detached'});
    await until(() => focused(text), 'Applying the caption did not return keyboard focus to the label');
    await until(async () => await text.textContent() === typed, 'Edit Text Object did not apply the caption');
    await history('Undo');
    await until(async () => await text.textContent() === placed, 'One undo did not take back the whole inline edit');
    await until(clean, 'Undo of the only inline edit did not make the report clean');
    await history('Redo');
    await until(async () => await text.textContent() === typed, 'Redo did not restore the edited caption');
    await openInline();
    await inline.fill('Saved while typing');
    await inline.press('Control+s');
    await until(clean, 'Save did not finish while the caption had focus');
    assert.equal(await savedCaption(), 'Saved while typing');
    // Switch to another tab and run Save All while the caption box is still open. The hidden
    // view has already sent the text, so the save writes it without waiting for the view.
    const pasted = 'Pasted\tΩ😀\n\nLast line';
    const hidden = 'Saved from another tab\n' + pasted;
    if (!await inline.count()) await openInline();
    await inline.fill(pasted);
    await inline.press('Control+a');
    await inline.press('Control+c');
    await inline.fill('Saved from another tab');
    await inline.press('End');
    await inline.press('Enter');
    await inline.press('Control+v');
    await until(async () => await inline.inputValue() === hidden, 'Paste did not preserve the paragraphs, blank line, tab and Unicode text');
    const otherFile = path.join(path.dirname(file), 'Second inline report.rpt');
    await fs.copyFile(file, otherFile);
    await openFile(otherFile);
    await page.getByRole('tab', {name:path.basename(otherFile), exact:true}).focus();
    await palette('File: Save All');
    await until(clean, 'Save All did not save the report with the open caption box');
    assert.equal(await savedCaption(), hidden);
    await closeFile(otherFile);
    await page.getByRole('tab', {name:path.basename(file), exact:true, selected:true}).waitFor();
    // Close the report while editing. Cancel keeps the typed text; Save writes it.
    const closing = hidden + ' and closed';
    if (await inline.count()) await inline.click();
    else await openInline();
    await inline.press('Control+End');
    await inline.pressSequentially(' and closed');
    await until(dirty, 'Typing after Save All did not mark the report dirty again');
    const prompt = page.locator('.monaco-dialog-box');
    await tab.getByRole('button', {name:/^Close\b/}).click();
    await prompt.getByRole('button', {name:'Cancel', exact:true}).click();
    await prompt.waitFor({state:'hidden'});
    assert.ok(await dirty(), 'Cancel on the close prompt lost the unsaved caption');
    assert.equal(await view.getByLabel('Label text').inputValue(), closing);
    assert.equal(await savedCaption(), hidden);
    await tab.getByRole('button', {name:/^Close\b/}).click();
    await prompt.getByRole('button', {name:'Save', exact:true}).click();
    await tab.waitFor({state:'detached'});
    assert.equal(await savedCaption(), closing);
    textCaption = closing;
    // The reopened report shows the saved caption.
    view = await openFile(file);
    toolbar = view.getByRole('group', {name:'Report controls'});
    text = view.getByRole('button', {name:'Select '+name, exact:true});
    editText = view.getByRole('menuitem',{name:'Edit Text Object',exact:true});
    inline = view.getByRole('textbox',{name:'Text of '+name,exact:true});
    assert.equal(await text.textContent(), closing);
    assert.ok(await clean(), 'The reopened report is dirty');
    // The catalog heading overlaps the center of this new object at some Fit Width scales.
    // Select it with the keyboard before dragging it with the pointer.
    await text.press('Enter');
    await until(async()=>await view.locator('#properties h3').textContent()===name, 'The reopened text did not receive selection');
    assert.equal(await view.getByLabel('Label text').inputValue(), closing);
    if (!await view.getByLabel('Left in twips').isVisible()) await view.getByText('Position and size',{exact:true}).click();
    const before = Number(await view.getByLabel('Left in twips').inputValue());
    const top = await view.getByLabel('Top in twips').inputValue();
    await text.scrollIntoViewIfNeeded();
    assert.ok(await text.evaluate(node => {
      const rect = node.getBoundingClientRect();
      return node.contains(document.elementFromPoint(rect.left + 4, rect.top + 3));
    }), 'The selected text must receive the pointer where the drag begins');
    const box = await text.boundingBox();
    await page.mouse.move(box.x+4,box.y+3);
    await page.mouse.down();
    await page.mouse.move(box.x+28,box.y+3,{steps:6});
    await page.mouse.up();
    await until(async()=>Number(await view.getByLabel('Left in twips').inputValue())>before,'Dragging did not move Left');
    movedLeft = Number(await view.getByLabel('Left in twips').inputValue());
    assert.equal(await view.getByLabel('Top in twips').inputValue(),top);
    await text.click({button:'right',position:{x:4,y:3}});
    await view.getByRole('menuitem',{name:'Format Object'}).click();
    const format = view.getByRole('dialog',{name:'Format Editor',exact:true});
    await format.getByRole('tab',{name:'Common',exact:true}).waitFor();
    assert.deepEqual(await format.getByRole('tab').allTextContents(), ['Common','Border','Font','Paragraph','Hyperlink']);
    const grow = format.getByLabel('Can grow', {exact:true});
    const limit = format.getByRole('spinbutton', {name:'Maximum number of lines (0 for no limit)'});
    await grow.uncheck();
    assert.ok(await limit.isDisabled());
    await grow.check();
    await limit.fill('2');
    await grow.uncheck();
    await grow.check();
    assert.equal(await limit.inputValue(), '2');
    await format.getByRole('button',{name:'Add Suppress formula'}).press('Enter');
    const condition = view.getByRole('dialog',{name:'Suppress formula'});
    await condition.getByRole('textbox',{name:'Suppress formula'}).fill('OnFirstRecord');
    await condition.getByRole('button',{name:'OK',exact:true}).press('Enter');
    await condition.waitFor({state:'hidden'});
    // A static text object has six literal font controls and no font formulas.
    await format.getByRole('tab',{name:'Font',exact:true}).click();
    const fontPage = format.getByRole('tabpanel',{name:'Font',exact:true});
    const fontControls = await fontPage.locator('.format-row > label').allTextContents();
    assert.equal(fontControls.length, 6, 'The text Font tab does not list six controls: '+fontControls.join(', '));
    assert.equal(await fontPage.locator('.formula-button').count(), 0);
    for (const control of fontControls) for (const verb of ['Add','Edit'])
      assert.equal(await format.getByRole('button',{name:verb+' '+control+' formula',exact:true}).count(), 0, control+' offers a formula');
    await fontPage.getByLabel('Size (points)',{exact:true}).fill('14');
    await format.getByRole('button',{name:'OK',exact:true}).press('Enter');
    await format.waitFor({state:'hidden'});
    const appliedSuppress = view.locator('#suppress-summary').filter({hasText:'OnFirstRecord'});
    await appliedSuppress.waitFor({state:'attached'});
    await history('Undo');
    await appliedSuppress.waitFor({state:'detached'});
    assert.equal(await view.locator('#properties h3').textContent(), name);
    await history('Redo');
    await appliedSuppress.waitFor({state:'attached'});
    await saveFile(file);
    const bytes=await fs.readFile(file), layout=await run('inspect',bytes);
    const target=layout.sections.flatMap(section=>section.objects).find(o=>o.name===name);
    assert.equal(target.font.size, 14);
    const sheet=await run('inspect-format',bytes,{scope:'',index:target.formatIndex});
    assert.ok(!sheet.properties.find(p=>p.key==='FontSize')?.formula, 'The static text saved a font size formula');
    assert.equal(sheet.properties.find(p=>p.key==='Suppress').formula,'OnFirstRecord');
    assert.equal(sheet.properties.find(p=>p.key==='MaxLines' && p.tab==='Common').value, '2');
  }
  await history('Undo');
  await until(async()=>await view.getByRole('button',{name:'Select '+names.Field,exact:true}).count()===0,'Undo did not remove the inserted field');
  await history('Redo');
  await until(async()=>await view.locator('#properties h3').textContent()===names.Field,'Redo did not restore the selected database field');
  await saveFile(file);
  const committed = await run('inspect', await fs.readFile(file));
  assert.ok(committed.sections[section].objects.some(o => o.name === names.Field), 'The saved report is missing the redone field');
  // A database field keeps its conditional font size.
  await view.getByRole('button',{name:'Select '+names.Field,exact:true}).click({button:'right'});
  await view.getByRole('menuitem',{name:/^Format /}).click();
  const fieldFormat = view.getByRole('dialog',{name:'Format Editor',exact:true});
  await fieldFormat.getByRole('tab',{name:'Font',exact:true}).click();
  await fieldFormat.getByRole('button',{name:'Add Size (points) formula',exact:true}).press('Enter');
  const size = view.getByRole('dialog',{name:'Size (points) formula'});
  await size.getByLabel('Syntax').selectOption('Basic');
  await size.getByRole('textbox').fill('Formula = IIf(OnLastRecord, 18, 9)');
  await size.getByRole('button',{name:'Check',exact:true}).press('Enter');
  await size.getByText('Formula checked.').waitFor();
  await size.getByRole('button',{name:'OK',exact:true}).press('Enter');
  await size.waitFor({state:'hidden'});
  await fieldFormat.getByRole('button',{name:'OK',exact:true}).press('Enter');
  await fieldFormat.waitFor({state:'hidden'});
  await saveFile(file);
  const fieldBytes = await fs.readFile(file);
  const fieldBand = (await run('inspect', fieldBytes)).sections[section].objects;
  const field = fieldBand.find(o => o.name === names.Field);
  const fieldTarget = field.formatIndex == null ? {scope:'', section, placement:fieldBand.indexOf(field)} : {scope:'', index:field.formatIndex};
  const fieldSheet = await run('inspect-format', fieldBytes, fieldTarget);
  assert.equal(fieldSheet.properties.find(p => p.key === 'FontSize').formula, 'Formula = IIf(OnLastRecord, 18, 9)');
  await closeFile(file); view = await openFile(file);
  const saved = (await run('inspect',await fs.readFile(file))).sections[section].objects;
  assert.equal(saved.length, initial.sections[section].objects.length+4);
  for (const [kind,name] of Object.entries(names)) {
    const object = saved.find(o=>o.name===name);
    assert.equal(object.kind,kind);
    assert.equal(await view.getByRole('button',{name:'Select '+name,exact:true}).count(),1);
    if (kind==='Text') { assert.equal(object.bounds.left,movedLeft); assert.equal(object.text,textCaption); }
    if (kind==='Field') assert.equal(object.binding,binding);
  }
  console.log('Installed VS Code placed four native object types, edited a label in place from a clean report (cancel, edit back, one undo step, Save All from another tab, close prompt, reopen), dragged it, saved its literal font and conditional suppress, and saved a field font size formula.');
  return view;
}
module.exports = {testCanvas};
