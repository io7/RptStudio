const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testInsertPicture({page,openFile,closeFile,saveFile,history}, workspace) {
  const file = path.join(workspace,'Picture placement.rpt');
  await run('new-report',Buffer.alloc(0),file);
  let view = await openFile(file);
  const picker = page.locator('.quick-input-widget:visible');
  const button = () => view.getByRole('group',{name:'Report controls'}).getByRole('button',{name:'Picture',exact:true});
  const entry = () => view.locator('#object-picker option').filter({hasText:'Picture1'});
  async function place() {
    await button().click();
    await view.getByLabel('Report header section',{exact:true}).press('Enter');
    await picker.waitFor({state:'visible'});
  }
  await place();
  await picker.locator('input').press('Escape');
  await picker.waitFor({state:'hidden'});
  assert.equal(await entry().count(),0);
  await place();
  await picker.getByText('PictureMark.png',{exact:true}).click();
  await until(async () => await entry().count() === 1, 'Missing new picture');
  await history('Undo');
  await until(async () => await entry().count() === 0, 'Undo kept the picture');
  await history('Redo');
  await until(async () => await entry().count() === 1, 'Redo did not restore the picture');
  await saveFile(file); await closeFile(file);
  view = await openFile(file);
  const layout = await run('inspect',await fs.readFile(file));
  const logo = layout.sections[0].objects[0];
  assert.deepEqual([logo.kind,logo.name,logo.bounds.width,logo.bounds.height],['Picture','Picture1',1440,720]);
  assert.equal(layout.pictures[logo.pictureId].isOle,false);
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const preview = view.getByRole('dialog',{name:'Print preview'});
  const image = preview.getByRole('img',{name:'Page 1 of 1'});
  const colors = await image.evaluate(async img => {
    await img.decode();
    const canvas = document.createElement('canvas');
    canvas.width=img.naturalWidth; canvas.height=img.naturalHeight;
    const ctx=canvas.getContext('2d'); ctx.drawImage(img,0,0);
    const scale=canvas.width/612;
    // A new report prints with 18 pt margins.
    return [[18,9],[54,9],[18,27],[54,27]].map(([x,y]) =>
      Array.from(ctx.getImageData((18+x)*scale,(18+y)*scale,1,1).data).slice(0,3));
  });
  assert.deepEqual(colors,[[216,31,40],[24,151,64],[26,83,197],[255,228,142]]);
  await preview.getByRole('button',{name:'Save PDF…'}).click();
  const name = picker.locator('input').first();
  await until(async () => /\.pdf$/i.test(await name.inputValue()),'Missing picture PDF destination');
  const pdf = path.join(workspace,'Picture placement.pdf');
  await name.fill(pdf); await name.press('Enter');
  const bytes = await until(() => fs.readFile(pdf),'Missing picture PDF');
  const exported = await run('print-page',bytes,1);
  assert.equal(await image.getAttribute('src'),'data:image/png;base64,'+exported.image);
  await preview.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Installed VS Code inserted, undid and reopened the native picture and exported all four colors in position.');
}

module.exports = {testInsertPicture};
