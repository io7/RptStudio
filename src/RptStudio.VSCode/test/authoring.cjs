const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testCanvas({page, history, openFile, closeFile, saveFile}, file, binding) {
  const initial = await run('inspect', await fs.readFile(file));
  const section = initial.sections.findIndex(s => s.canInsert);
  let view = await openFile(file);
  const toolbar = view.getByRole('group', {name:'Report controls'});
  const names = {}, taken = new Set(initial.sections.flatMap(s => s.objects.map(o => o.name.toLowerCase())));
  let movedLeft;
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
    const text = view.getByRole('button', {name:'Select '+name, exact:true});
    const editText = view.getByRole('menuitem',{name:'Edit Text Object',exact:true});
    const textDialog = view.getByRole('dialog',{name:'Format Editor',exact:true});
    await text.press('Shift+F10');
    assert.ok(await editText.evaluate(e => e === document.activeElement));
    await editText.press('Enter');
    const caption = textDialog.getByRole('textbox',{name:'Text',exact:true});
    assert.ok(await caption.evaluate(e => e === document.activeElement && e.selectionStart === 0 && e.selectionEnd === e.value.length));
    const beforeEdit = await caption.inputValue();
    await caption.fill('Cancel this edit');
    await textDialog.getByRole('button',{name:'Cancel',exact:true}).click();
    assert.equal(await view.getByLabel('Label text').inputValue(),beforeEdit);
    await text.click({button:'right'});
    await editText.click();
    await caption.fill('Native text placed from VS Code');
    await textDialog.getByRole('button',{name:'OK',exact:true}).click();
    await until(async () => await view.getByLabel('Label text').inputValue() === 'Native text placed from VS Code','Text Object edit was not applied');
    if (!await view.getByLabel('Left in twips').isVisible()) await view.getByText('Position and size',{exact:true}).click();
    const before = Number(await view.getByLabel('Left in twips').inputValue());
    const top = await view.getByLabel('Top in twips').inputValue();
    await text.scrollIntoViewIfNeeded();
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
    await format.getByRole('tab',{name:'Font',exact:true}).click();
    await format.getByRole('button',{name:'Add Size (points) formula',exact:true}).press('Enter');
    const size = view.getByRole('dialog',{name:'Size (points) formula'});
    await size.getByLabel('Syntax').selectOption('Basic');
    await size.getByRole('textbox').fill('Formula = IIf(OnLastRecord, 18, 9)');
    await size.getByRole('button',{name:'Check',exact:true}).press('Enter');
    await size.getByText('Formula checked.').waitFor();
    await size.getByRole('button',{name:'OK',exact:true}).press('Enter');
    await size.waitFor({state:'hidden'});
    await format.getByRole('button',{name:'OK',exact:true}).press('Enter');
    await format.waitFor({state:'hidden'});
    await history('Undo');
    await until(async()=>await view.locator('#properties h3').textContent()===name,'Format undo lost object selection');
    await history('Redo');
    await saveFile(file);
    const bytes=await fs.readFile(file), layout=await run('inspect',bytes);
    const target=layout.sections.flatMap(section=>section.objects).find(o=>o.name===name);
    const sheet=await run('inspect-format',bytes,{scope:'',index:target.formatIndex});
    assert.equal(sheet.properties.find(p=>p.key==='FontSize').formula,'Formula = IIf(OnLastRecord, 18, 9)');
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
  await closeFile(file); view = await openFile(file);
  const saved = (await run('inspect',await fs.readFile(file))).sections[section].objects;
  assert.equal(saved.length, initial.sections[section].objects.length+4);
  for (const [kind,name] of Object.entries(names)) {
    const object = saved.find(o=>o.name===name);
    assert.equal(object.kind,kind);
    assert.equal(await view.getByRole('button',{name:'Select '+name,exact:true}).count(),1);
    if (kind==='Text') { assert.equal(object.bounds.left,movedLeft); assert.equal(object.text,'Native text placed from VS Code'); }
    if (kind==='Field') assert.equal(object.binding,binding);
  }
  console.log('Installed VS Code placed four native object types, dragged a label, opened Properties and saved an undo/redo round trip.');
  return view;
}
module.exports = {testCanvas};
