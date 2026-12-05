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
  const red = 0xd51f45, green = 0x079a73;
  await verifyCatalogPictures(view,page,workspace,'Products and supplier logos.pdf',[[red,green],[green,red]]);
  await closeFile(file);
  console.log('Installed VS Code placed, undid, reopened and exported the supplier logo beside each product photo.');

  const rebound = path.join(workspace,'Catalog with rebound picture.rpt');
  await fs.copyFile(original, rebound);
  view = await openFile(rebound);
  const selectPicture = async () => {
    const entry = view.locator('#tree').getByTitle('BLOB field · image1',{exact:true});
    if (await entry.isVisible()) await entry.click();
    else await view.locator('#object-picker').selectOption({label:await entry.getAttribute('aria-label')});
  };
  await selectPicture();
  const field = () => view.getByLabel('Picture field',{exact:true});
  const sourceIs = async source => await field().inputValue() === source;
  assert.deepEqual(await field().locator('option').allTextContents(),['product.image','supplier.logo']);
  assert.ok(await sourceIs('product.image'));
  await field().selectOption('supplier.logo');
  await until(async () => !await view.locator('#workspace').evaluate(el=>el.inert) && await sourceIs('supplier.logo'),
    'The picture field did not change');
  await saveFile(rebound);
  await history('Undo');
  await until(() => sourceIs('product.image'),'Undo did not restore the product photo');
  await history('Redo');
  await until(() => sourceIs('supplier.logo'),'Redo did not restore the supplier logo');
  await closeFile(rebound);
  view = await openFile(rebound);
  await selectPicture();
  assert.ok(await sourceIs('supplier.logo'));
  const pictures = (await run('inspect',await fs.readFile(rebound))).sections.flatMap(s=>s.objects).filter(o=>o.kind==='BLOB field');
  assert.equal(pictures.length,1);
  assert.deepEqual([pictures[0].name,pictures[0].bounds.left,pictures[0].bounds.top,pictures[0].bounds.width,pictures[0].bounds.height],
    ['image1',120,0,495,300]);
  await verifyCatalogPictures(view,page,workspace,'Rebound catalog.pdf',[[green,red],[]]);

  const openFormat = async (objectName = 'image1') => {
    await view.locator('#sheet').getByRole('button',{name:'Select '+objectName,exact:true}).click({button:'right'});
    await view.getByRole('menuitem',{name:'Format Object',exact:true}).click();
    return view.getByRole('dialog',{name:'Format Editor',exact:true});
  };
  let sheet = await openFormat();
  await sheet.getByLabel('Object name',{exact:true}).fill('Discarded name');
  await sheet.getByRole('button',{name:'Cancel',exact:true}).click();
  sheet = await openFormat();
  await sheet.getByRole('tab',{name:'Common',exact:true}).waitFor();
  assert.deepEqual(await sheet.getByRole('tab').allTextContents(),['Common','Picture','Border','Hyperlink']);
  assert.equal(await sheet.getByLabel('Object name',{exact:true}).inputValue(),'image1');
  await sheet.getByLabel('Object name',{exact:true}).fill('Supplier logo');
  await sheet.getByRole('button',{name:'Add Suppress formula'}).click();
  const formula = view.getByRole('dialog',{name:'Suppress formula'});
  await formula.getByRole('textbox').fill('{product.name} = "Fir Desk"');
  await formula.getByRole('button',{name:'OK',exact:true}).click();
  await sheet.getByRole('tab',{name:'Picture',exact:true}).click();
  const scale = sheet.getByLabel('Scale width (%)',{exact:true});
  const width = sheet.getByLabel('Width (twips)',{exact:true});
  assert.equal(await scale.inputValue(),'825');
  await width.fill('600');
  assert.equal(await scale.inputValue(),'1000');
  await scale.fill('1100.1');
  assert.equal(await width.inputValue(),'660');
  await sheet.getByRole('button',{name:'OK',exact:true}).click();
  const named = () => view.locator('#sheet').getByRole('button',{name:'Select Supplier logo',exact:true}).count();
  await until(async()=>await named() === 1,'Renamed picture missing from canvas');
  await history('Undo');
  await until(async()=>await named() === 0,'Undo kept the picture name');
  await history('Redo');
  await until(async()=>await named() === 1,'Redo lost the picture name');
  await saveFile(rebound);
  await closeFile(rebound);
  view = await openFile(rebound);
  sheet = await openFormat('Supplier logo');
  assert.equal(await sheet.getByLabel('Object name',{exact:true}).inputValue(),'Supplier logo');
  await sheet.getByRole('tab',{name:'Picture',exact:true}).click();
  assert.equal(await sheet.getByLabel('Scale width (%)',{exact:true}).inputValue(),'1100.1');
  await sheet.getByRole('button',{name:'Cancel'}).click();
  await verifyCatalogPictures(view,page,workspace,'Formatted supplier logo.pdf',[[red],[]]);
  console.log('Installed VS Code saved a precise picture scale and printed only the second supplier logo.');
  await closeFile(rebound);
  console.log('Installed VS Code rebound the original product picture, undid and redid it, reopened it and exported both supplier logos.');
}

async function verifyCatalogPictures(view,page,workspace,pdfName,expectedRows) {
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
  assert.deepEqual(rows,expectedRows);
  const exported = await exportPdf(dialog,page.locator('.quick-input-widget:visible'),path.join(workspace,pdfName));
  assert.equal(await image.getAttribute('src'),'data:image/png;base64,'+(await run('print-page',exported,1)).image);
  await dialog.getByRole('button',{name:'Return to design'}).press('Enter');
}

module.exports = {testPlaceDatabasePicture};
