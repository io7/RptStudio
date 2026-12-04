const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');
const {exportPdf} = require('./printing.cjs');

async function testPlaceDatabasePicture({page,openFile,closeFile,saveFile,history}, workspace) {
  const file = path.join(workspace,'Catalog with supplier logos.rpt');
  const original = path.join(workspace,'ProductCatalog.rpt');
  await fs.copyFile(original, file);
  let view = await openFile(file);
  const toolbar = view.getByRole('group',{name:'Report controls'});
  await toolbar.getByRole('button',{name:'Field',exact:true}).click();
  const picker = toolbar.getByLabel('Field source');
  await picker.selectOption('supplier.logo');
  assert.equal(await picker.evaluate(el=>el.selectedOptions[0].parentElement.label),'Database picture');
  await view.getByLabel('Details section',{exact:true}).press('Enter');
  const name = 'DatabasePicture1';
  const selected = () => view.locator('#properties h3').textContent();
  const entry = view.locator('#tree').getByTitle('BLOB field · '+name,{exact:true});
  await until(async () => await selected() === name,'Supplier picture not selected');
  const tab = page.getByRole('tab',{name:path.basename(file),exact:true});
  await until(() => tab.evaluate(t=>t.classList.contains('dirty')), 'Placement did not reach document history');
  await history('Undo');
  await until(async () => await entry.count() === 0,'Undo kept the supplier picture');
  await history('Redo');
  await until(async () => await selected() === name,'Redo did not restore the supplier picture');
  await saveFile(file);
  if (!await view.getByLabel('Left in twips').isVisible()) await view.getByText('Position and size',{exact:true}).click();
  for (const [label,value] of [['Left','9250'],['Top','0'],['Width','495'],['Height','300']])
    await view.getByLabel(label+' in twips').fill(value);
  await view.getByRole('button',{name:'Apply bounds (twips)'}).click();
  await saveFile(file); await closeFile(file);
  view = await openFile(file);
  const layout = await run('inspect',await fs.readFile(file));
  const added = layout.sections.flatMap(s=>s.objects).find(o=>o.name === name);
  assert.deepEqual([added.kind,added.binding,added.bounds.left,added.bounds.width,added.bounds.height],
    ['BLOB field','supplier.logo',9250,495,300]);
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const dialog = view.getByRole('dialog',{name:'Print preview'});
  await until(async () => /Page 1 of/.test(await dialog.locator('.print-position').textContent()), 'Catalog preview did not open');
  await dialog.getByText('Preview data',{exact:true}).click();
  await dialog.getByLabel('JSON preview data').fill(await fs.readFile(path.join(workspace,'LinkedProducts.json'),'utf8'));
  await dialog.getByRole('button',{name:'Apply data'}).click();
  await until(async () => (await dialog.locator('pre').textContent()).includes('Linen Chair'),'Missing joined catalog rows');
  const image = dialog.getByRole('img',{name:'Page 1 of 1'});
  const rows = await image.evaluate(async img => {
    await img.decode();
    const canvas=document.createElement('canvas');canvas.width=img.naturalWidth;canvas.height=img.naturalHeight;
    const ctx=canvas.getContext('2d'); ctx.drawImage(img,0,0);
    return [.089,.855].map(x => {
      const pixels=ctx.getImageData(canvas.width*x,0,1,canvas.height).data;
      const colors=[]; let previous;
      for (let i=0;i<pixels.length;i+=4) {
        const color=(pixels[i]<<16) | (pixels[i+1]<<8) | pixels[i+2];
        if (color!==previous && (color===0xd51f45 || color===0x079a73)) colors.push(color);
        previous=color;
      }
      return colors;
    });
  });
  assert.deepEqual(rows, [[0xd51f45,0x079a73],[0x079a73,0xd51f45]]);
  const exported = await exportPdf(dialog,page.locator('.quick-input-widget:visible'),path.join(workspace,'Products and supplier logos.pdf'));
  assert.equal(await image.getAttribute('src'),'data:image/png;base64,'+(await run('print-page',exported,1)).image);
  await dialog.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Installed VS Code placed, undid, reopened and exported the supplier logo beside each product photo.');
}

module.exports = {testPlaceDatabasePicture};
