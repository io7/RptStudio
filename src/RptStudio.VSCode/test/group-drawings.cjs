const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');
const {assertCustomerGroups} = require('./insert-group.cjs');

// Read a vertical strip of the actual A4 page raster in the editor's Chromium.
// The line, both sides of the box, and its four horizontal edges have distinct runs.
async function inkRuns({encoded,shift}) {
  const bytes = Uint8Array.from(atob(encoded), char => char.charCodeAt(0));
  const bitmap = await createImageBitmap(new Blob([bytes], {type:'image/png'}));
  const ctx = new OffscreenCanvas(bitmap.width,bitmap.height).getContext('2d');
  ctx.drawImage(bitmap,0,0);
  bitmap.close();
  const {width,height} = ctx.canvas;
  const scale = height/841;
  const data = ctx.getImageData(0,0,width,height).data;
  function scan(xPoints, rgb) {
    const x = Math.round((xPoints+shift/20)*scale);
    const runs = [];
    for (let y = 0; y < height; y++) {
      let ink = false;
      for (let col = x-2; col <= x+2; col++) {
        const pixel = (y*width+col)*4;
        if (rgb.every((value, channel) => Math.abs(data[pixel+channel]-value)<60)) ink = true;
      }
      if (!ink) continue;
      const last = runs.at(-1);
      if (last && y===last[1]+1) last[1]=y;
      else runs.push([y,y]);
    }
    return runs.map(([first,last])=>[first/scale,(last+1)/scale]);
  }
  const blue = [24,112,184];
  return {line:scan(72,[192,0,160]),left:scan(90,blue),right:scan(114,blue),caps:scan(102,blue)};
}

async function testGroupDrawings({page,openFile,saveFile,closeFile}, file, initialShift=0) {
  const directory = path.dirname(file);
  const shapes = [
    {kind:'Line',name:'GroupGuide',left:720,width:0},
    {kind:'Box',name:'GroupFrame',left:1080,width:480}
  ];
  const shift = initialShift+60;
  let view = await openFile(file);
  async function select(shape) {
    const entry = view.locator('#tree').getByTitle(shape.kind+' · '+shape.name,{exact:true});
    if (await entry.isVisible()) await entry.click();
    else await view.locator('#object-picker').selectOption({label:await entry.getAttribute('aria-label')});
    if (!await view.getByLabel('Left in twips').isVisible()) await view.getByText('Position and size',{exact:true}).click();
    assert.match(await view.locator('#properties').innerText(), /Ends in Group footer 0 \(section 5\), 180 twips/);
    for (const name of ['Top','Height']) assert.ok(await view.getByLabel(name+' in twips').evaluate(input => input.readOnly));
  }
  for (const shape of shapes) {
    await select(shape);
    const left = view.getByLabel('Left in twips');
    assert.equal(Number(await left.inputValue()),shape.left+initialShift);
    await left.fill(String(shape.left+shift));
    await view.getByRole('button',{name:'Apply bounds (twips)'}).click();
  }
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  const layout = await run('inspect',await fs.readFile(file));
  assert.equal(layout.sections[2].name,'Group header 0');
  assert.equal(layout.sections[4].name,'Group footer 0');
  for (const shape of shapes) {
    await select(shape);
    const left = shape.left+shift;
    assert.equal(Number(await view.getByLabel('Left in twips').inputValue()),left);
    const saved = layout.sections[2].objects.find(object=>object.name===shape.name);
    assert.deepEqual([saved.bounds.left,saved.bounds.top,saved.bounds.width,saved.bounds.height],[left,40,shape.width,60]);
    assert.deepEqual([saved.endpoint.x,saved.endpoint.y,saved.stroke.endSection],[left+shape.width,180,4]);
  }
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const dialog = view.getByRole('dialog',{name:'Print preview'});
  await dialog.getByText('Preview data',{exact:true}).click();
  await dialog.getByLabel('JSON preview data').fill(await fs.readFile(path.join(directory,'CustomerGroups.json'),'utf8'));
  await dialog.getByRole('button',{name:'Apply data'}).click();
  const text = dialog.locator('.print-text pre');
  await until(async()=>(await text.textContent()).includes('Cedar'),'Missing customer rows in print preview');
  assertCustomerGroups(await text.textContent(),'Ascending');
  const pdf = path.join(directory,'VerifiedGroupDrawings.pdf');
  await dialog.getByRole('button',{name:'Save PDF…'}).click();
  const destination = page.locator('.quick-input-widget:visible input').first();
  await until(async()=>/\.pdf$/i.test(await destination.inputValue()),'Missing suggested PDF filename');
  await destination.fill(pdf); await destination.press('Enter');
  await until(async()=>(await fs.stat(pdf)).size>1000,'Missing exported group drawings PDF');
  const printed = await run('print-page',await fs.readFile(pdf),1);
  assert.equal(printed.count,1);
  assert.equal(printed.text,await text.textContent());
  const visibleImage = await dialog.getByRole('img',{name:'Page 1 of 1'}).getAttribute('src');
  assert.ok(visibleImage === 'data:image/png;base64,'+printed.image, 'The saved page differs from the visible preview');
  const runs = await view.evaluate(inkRuns,{encoded:printed.image,shift});
  const expected = [[84.1,118.1],[126.1,172.1]];
  function near(value,target,label) {
    assert.ok(Math.abs(value-target)<1.5,label+' measured '+value.toFixed(2)+' pt, expected '+target.toFixed(2)+' pt');
  }
  for (const name of ['line','left','right']) {
    assert.equal(runs[name].length,2,'Expected one '+name+' edge per group: '+JSON.stringify(runs[name]));
    runs[name].forEach(([top,bottom],i)=>{
      near(top,expected[i][0],name+' top');
      near(bottom,expected[i][1],name+' bottom');
      near(bottom-top,expected[i][1]-expected[i][0],name+' height');
    });
  }
  assert.equal(runs.caps.length,4,'Each frame should print just its top and bottom edge: '+JSON.stringify(runs.caps));
  runs.caps.forEach(([top,bottom],i)=>{
    near((top+bottom)/2,expected.flat()[i],'frame cap');
    assert.ok(bottom-top<2,'A box edge was unexpectedly thick');
  });
  await dialog.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Installed VS Code saved and reopened both group drawings. The PDF contains a 34-point line and frame for one row and a 46-point line and frame for two rows.');
  return pdf;
}
module.exports = {testGroupDrawings};
