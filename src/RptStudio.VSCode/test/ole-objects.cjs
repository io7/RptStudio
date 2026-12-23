const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

// The objects are invented and inert. Neither linked file exists.
async function testOleObjects({openFile,closeFile,saveFile,history}, workspace) {
  const file = path.join(workspace,'Move objects.rpt');
  await fs.copyFile(path.join(workspace,'OleObjects.rpt'),file);
  const original = await run('inspect',await fs.readFile(file));
  let view = await openFile(file);
  const detail = () => view.locator('#properties .binding-detail').first();
  async function select(name) {
    const entry = view.locator('#tree').getByTitle('OLE object · '+name,{exact:true});
    if (await entry.isVisible()) await entry.click();
    else await view.locator('#object-picker').selectOption({label:await entry.getAttribute('aria-label')});
    await until(async () => await view.locator('#properties h3').textContent() === name,'Missing OLE object '+name);
    if (!await view.getByLabel('Left in twips').isVisible())
      await view.getByText('Position and size',{exact:true}).click();
  }
  const bounds = async () => Promise.all(['Left','Top','Width','Height'].map(async side =>
    Number(await view.getByLabel(side+' in twips').inputValue())));
  async function resize(values) {
    for (const [side,value] of Object.entries(values)) await view.getByLabel(side+' in twips').fill(String(value));
    await view.getByRole('button',{name:'Apply bounds (twips)'}).click();
  }

  await select('Contract');
  assert.match(await detail().textContent(),/Linked object: Invented document[^]*rptstudio\.invalid[^]*never opens it[^]*no stored picture/);
  assert.equal(await view.locator('#sheet img').count(),2);
  await select('Budget');
  assert.match(await detail().textContent(),/Embedded object: Invented worksheet/);
  const before = await bounds();
  const after = [600,300,2000,1000];
  await resize({Left:600,Top:300,Width:2000,Height:1000});
  assert.deepEqual(await bounds(),after);
  await history('Undo');
  await until(async () => { await select('Budget'); return String(await bounds()) === String(before); },'Undo kept the new bounds');
  await history('Redo');
  await until(async () => { await select('Budget'); return String(await bounds()) === String(after); },'Redo lost the new bounds');
  await saveFile(file);
  await closeFile(file);

  view = await openFile(file);
  await select('Budget');
  assert.deepEqual(await bounds(),after);
  const saved = await run('inspect',await fs.readFile(file));
  assert.deepEqual(saved.pictures,original.pictures);
  assert.deepEqual(saved.sections[0].objects.map(o => [o.kind,o.name,o.detail]),original.sections[0].objects.map(o => [o.kind,o.name,o.detail]));
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const preview = view.getByRole('dialog',{name:'Print preview'});
  await preview.getByRole('img',{name:'Page 1 of 1'}).waitFor();
  const text = await preview.innerText();
  for (const part of ['"Plan" prints the picture that the report stores','"Contract" has no stored picture','"Worksheet" has no stored picture'])
    assert.ok(text.includes(part),'Missing print warning: '+part+'\n'+text);
  await preview.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Installed VS Code moved, resized, undid and reopened an embedded object and named the pictures that are missing.');
}

module.exports = {testOleObjects};
