const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testWideShape(session, file, initialLeft = 0) {
  const {page, openFile, closeFile, saveFile, history} = session;
  const target = initialLeft + 120;
  const base = path.dirname(file);
  const objectName = 'ColHeadBar';
  const brown = [95,58,31];
  let view = await openFile(file);

  async function native(left) {
    const model = await run('inspect',await fs.readFile(file));
    const band = model.sections[1], shape = band.objects.find(o => o.name === objectName);
    assert.equal(band.name, 'Page header');
    assert.equal(model.sections[2].name, 'Page header');
    assert.equal(shape.stroke.endSection, 2);
    assert.equal(shape.stroke.endBottom, 300);
    assert.equal(shape.endpoint.x, 50000 + left);
    assert.equal(shape.endpoint.y, 300);
    assert.equal(shape.verticalBoundsReadOnly, true);
    assert.equal(shape.canSetBounds, true);
    const {top,width,height} = shape.bounds;
    assert.deepEqual([shape.bounds.left,top,width,height], [left,0,50000,300]);
  }
  async function select() {
    const entry = view.locator('#tree').getByTitle('Box · '+objectName,{exact:true});
    if (await entry.isVisible()) await entry.click();
    else await view.locator('#object-picker').selectOption({label:objectName});
    if (!await view.getByLabel('Left in twips').isVisible())
      await view.getByText('Position and size',{exact:true}).click();
    assert.equal(await view.getByLabel('Top in twips').evaluate(n => n.readOnly), true);
    assert.equal(await view.getByLabel('Height in twips').evaluate(n => n.readOnly), true);
    assert.equal(await view.getByLabel('Width in twips').inputValue(), '50000');
    assert.match(await view.locator('#properties').innerText(), /Ends in Page header \(section 3\), 300 twips/);
  }
  const left = () => view.getByLabel('Left in twips');
  async function canvas(expected) {
    const bands = view.locator('#sheet .band');
    const pieces = await bands.evaluateAll((nodes,name) => nodes.flatMap((band,index) => {
      const part = band.querySelector('.shape-fragment [title="'+name+'"] svg rect');
      if (!part) return [];
      const area = band.getBoundingClientRect(), box = part.getBoundingClientRect();
      const scale = area.width/band.offsetWidth;
      return [{index, left:(box.left - area.left)/scale,
        top:Math.max(0, (box.top - area.top)/scale), bottom:Math.min(area.height, box.bottom-area.top)/scale,
        width:box.width/scale, clipped:getComputedStyle(part.closest('.shape-fragment')).overflow}];
    }),objectName);
    assert.deepEqual(pieces.map(p=>p.index),[1,2]);
    for (const p of pieces) {
      assert.ok(Math.abs(p.left - expected/15)<0.4, 'Wrong horizontal drawing position');
      assert.ok(Math.abs(p.width - 50000/15)<4, 'Drawing was resized to fit the page');
      assert.equal(p.clipped,'hidden');
      assert.ok(p.top<0.3);
    }
    assert.ok(Math.abs(pieces[0].bottom-340/15)<0.3 && Math.abs(pieces[1].bottom-300/15)<0.3,
      'Wrong visible extent in the originating or ending section');
    // Sample the real webview raster on each side of the saved bottom edge.
    const band = bands.nth(2);
    const png = await band.screenshot({scale:'css'});
    const samples = await view.evaluate(async encoded => {
      const bytes = Uint8Array.from(atob(encoded), c=>c.charCodeAt(0));
      const bitmap = await createImageBitmap(new Blob([bytes],{type:'image/png'}));
      const ctx = new OffscreenCanvas(bitmap.width,bitmap.height).getContext('2d');
      ctx.drawImage(bitmap,0,0);
      return [0.3,0.8].map(y=>Array.from(ctx.getImageData(Math.floor(bitmap.width/2),Math.floor(bitmap.height*y),1,1).data).slice(0,3));
    },png.toString('base64'));
    assert.deepEqual(samples[0],brown);
    assert.notDeepEqual(samples[1],brown);
  }

  await native(initialLeft); await select(); await canvas(initialLeft);
  const hit = view.getByRole('button',{name:'Select '+objectName,exact:true});
  await hit.scrollIntoViewIfNeeded();
  const rect = await hit.boundingBox();
  const scale = await hit.evaluate(el=>el.parentNode.getBoundingClientRect().width/el.parentNode.offsetWidth);
  const point = await hit.evaluate(el => {
    const bounds = el.getBoundingClientRect();
    for (let y = 1; y < bounds.height - 1; y += 2)
      for (let x = 2; x < Math.min(180, bounds.width-1); x+=5)
        if (document.elementFromPoint(bounds.left+x,bounds.top+y) === el) return {x,y};
  });
  assert.ok(point, 'The spanning drawing did not expose a reachable canvas surface');
  await page.mouse.move(rect.x+point.x, rect.y+point.y);
  await page.mouse.down();
  try {
    await page.mouse.move(rect.x+point.x+24*scale, rect.y+point.y+11*scale,{steps:4});
    const position = await view.locator('.shape-fragment [title="'+objectName+'"]').evaluateAll(
      parts => parts.map(n=>new DOMMatrix(getComputedStyle(n).transform).m41));
    assert.ok(position.length===2 && position.every(x=>x>0), 'Dragging did not move both visible drawing fragments');
  } finally { await page.mouse.up(); }
  await until(async()=>Number(await left().inputValue())>initialLeft,'The visible wide drawing did not move right');
  assert.equal(await view.getByLabel('Top in twips').inputValue(),'0');
  await history('Undo');
  await until(async()=>Number(await left().inputValue())===initialLeft,'Undo did not restore the wide drawing');
  await history('Redo');
  await until(async()=>Number(await left().inputValue())>initialLeft,'Redo did not restore the wide drawing move');
  await left().fill(String(target));
  await view.getByRole('button',{name:'Apply bounds (twips)'}).click();
  await canvas(target);
  await saveFile(file);
  await closeFile(file); view=await openFile(file);
  await native(target); await select(); await canvas(target);
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const dialog=view.getByRole('dialog',{name:'Print preview'});
  await dialog.getByText('Preview data',{exact:true}).click();
  await dialog.getByLabel('JSON preview data').fill(await fs.readFile(path.join(base,'CustomerGroups.json'),'utf8'));
  await dialog.getByRole('button',{name:'Apply data'}).click();
  await until(async()=>(await dialog.locator('.print-text pre').textContent()).includes('Cedar'),'Missing printed fictional customer');
  const pdf=path.join(base,'VerifiedWideShape.pdf');
  await dialog.getByRole('button',{name:'Save PDF…'}).click();
  const destination=page.locator('.quick-input-widget:visible input').first();
  await until(async()=>/\.pdf$/i.test(await destination.inputValue()),'Missing suggested PDF filename');
  await destination.fill(pdf); await destination.press('Enter');
  await until(async()=>(await fs.stat(pdf)).size>1000,'Missing exported wide-shape PDF');
  const printed=await run('print-page',await fs.readFile(pdf),1);
  assert.equal(printed.count,1);
  assert.equal(printed.text,await dialog.locator('.print-text pre').textContent());
  // The two header parts span 340 + 300 twips. The 1 pt top and bottom strokes
  // paint inside those bounds, leaving 30 pt of brown in the 32 pt box.
  const heights = await view.evaluate(async encoded => {
    const image=await createImageBitmap(new Blob([Uint8Array.from(atob(encoded),c=>c.charCodeAt(0))],{type:'image/png'}));
    const ctx=new OffscreenCanvas(image.width,image.height).getContext('2d');
    ctx.drawImage(image,0,0);
    const data=ctx.getImageData(Math.floor(image.width/2),0,1,image.height).data;
    let min=image.height,max=-1;
    for(let y=0;y<image.height;y++)if(data[y*4]===95 && data[y*4+1]===58 && data[y*4+2]===31) {
      min=Math.min(y,min);max=Math.max(y,max);
    }
    const pt = 841/image.height;
    const brown = (max-min+1)*pt;
    const border = y => data[y*4]<48 && data[y*4+1]<48 && data[y*4+2]<48;
    let top=min, bottom=max;
    while(top>0 && border(top-1)) top--;
    while(bottom+1<image.height && border(bottom+1)) bottom++;
    image.close();
    return {brown,top:(min-top)*pt,bottom:(bottom-max)*pt,box:(bottom-top+1)*pt};
  },printed.image);
  assert.ok(Math.abs(heights.brown-30)<1,'Expected 30 pt of brown between the borders, got '+heights.brown);
  for (const edge of ['top','bottom'])
    assert.ok(Math.abs(heights[edge]-1)<0.6,'Expected a 1 pt '+edge+' border, got '+heights[edge]);
  assert.ok(Math.abs(heights.box-32)<1,'The exported wide box measured '+heights.box+' pt instead of 32 pt');
  await dialog.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Installed VS Code dragged a wide drawing across two page headers, verified both canvas fragments, and exported its 32-point span.');
  return pdf;
}
module.exports = {testWideShape};
