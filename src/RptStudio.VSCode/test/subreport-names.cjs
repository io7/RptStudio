const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

function checkPlacements(text, caption, withChildren) {
  const rows = text.split(/\r?\n/).map(line=>line.trim().replace(/\s+/g,' '));
  const first = rows.findIndex(line=>line.includes('ParentA'));
  const second = rows.findIndex(line=>line.includes('ParentB'));
  assert.ok(first>=0 && second>first, 'Missing parent rows in print order');
  const wideHeading = 'Customer ID Customer Name Customer Email Country';
  const empty = [caption,wideHeading,'0','Customer ID','0'];
  const matched = [caption,wideHeading,'11 LineOne','12 LineTwo','2','Customer ID','13','1'];
  assert.deepEqual(rows.slice(first+1,second).filter(Boolean),withChildren?matched:empty);
  assert.deepEqual(rows.slice(second+1).filter(Boolean),empty);
}

async function testSubreportNames({page,openFile,closeFile,saveFile}, file, dataFile, initialCaption='Customers List') {
  const input = JSON.parse(await fs.readFile(dataFile,'utf8'));
  let view = await openFile(file);
  async function select(kind,name) {
    const entry = view.locator('#tree').getByTitle(kind+' · '+name,{exact:true});
    if (await entry.isVisible()) await entry.click();
    else await view.locator('#object-picker').selectOption({label:await entry.getAttribute('aria-label')});
  }
  async function child(name) {
    await select('Subreport',name);
    await view.getByRole('button',{name:'Open subreport'}).click();
    await select('Text','Text1');
    return view.getByLabel('Label text');
  }
  const main = () => view.locator('#scope').selectOption({label:'Main report'});
  async function place(name) {
    await select('Subreport',name);
    const left = view.getByLabel('Left in twips');
    if (!await left.isVisible()) await view.getByText('Position and size',{exact:true}).click();
    assert.equal(await view.getByLabel('Width in twips').inputValue(),name==='By_Map'?'1800':'6500');
    return left;
  }

  const caption = await child('By_Map');
  assert.equal(await caption.inputValue(),initialCaption);
  await caption.fill('Code lines');
  await main();
  const left = await place('By_Map');
  assert.equal(await left.inputValue(),'0');
  const moved = 60;
  await left.fill(String(moved));
  await view.getByRole('button',{name:'Apply bounds (twips)'}).click();
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  const model = await run('inspect',await fs.readFile(file));
  assert.equal(model.subreports.length,1,'Both placements should retain the same native subdocument');
  const objects = model.sections.flatMap(s=>s.objects);
  const narrow = objects.find(o=>o.name==='By_Map'), wide = objects.find(o=>o.name==='By-Map');
  assert.deepEqual([wide.subreportId,narrow.subreportId],[model.subreports[0].id,model.subreports[0].id]);
  assert.deepEqual([wide.bounds.left,wide.bounds.width,narrow.bounds.left,narrow.bounds.width],[0,6500,moved,1800]);
  assert.equal(await (await place('By_Map')).inputValue(),String(moved));
  for (const placement of ['By-Map','By_Map']) {
    assert.equal(await (await child(placement)).inputValue(),'Code lines');
    await main();
  }
  await select('Text','Text1');
  assert.equal(await view.getByLabel('Label text').inputValue(),'Customers List');

  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const preview = view.getByRole('dialog',{name:'Print preview'});
  await preview.getByText('Preview data',{exact:true}).click();
  const printed = preview.locator('.print-text pre');
  async function apply(data,withChildren) {
    await preview.getByLabel('JSON preview data').fill(JSON.stringify(data));
    await preview.getByRole('button',{name:'Apply data'}).click();
    await until(async()=>{
      const text=await printed.textContent();
      return text.includes('ParentB') && text.includes('LineOne')===withChildren;
    },'Missing expected parent and child rows in the printed preview');
    assert.equal(await preview.locator('.print-position').textContent(),'Page 1 of 1');
    checkPlacements(await printed.textContent(),'Code lines',withChildren);
  }
  await apply({rows:input.rows},false);
  await apply(input,true);
  const pdf = path.join(path.dirname(file),'Verified subreport names.pdf');
  await preview.getByRole('button',{name:'Save PDF…'}).click();
  const destination = page.locator('.quick-input-widget:visible input').first();
  await until(async()=>/\.pdf$/i.test(await destination.inputValue()),'Missing suggested PDF filename');
  await destination.fill(pdf); await destination.press('Enter');
  await until(async()=>(await fs.stat(pdf)).size>1000,'Missing PDF export');
  const exported = await run('print-page',await fs.readFile(pdf),1);
  assert.equal(exported.count,1);
  assert.equal(exported.text,await printed.textContent());
  assert.ok(await preview.getByRole('img').getAttribute('src')==='data:image/png;base64,'+exported.image,
    'The exported PDF differs from the displayed page');
  // Measure the first ink in each repeated Customer ID heading on the Letter page. The report stores
  // default margins and no printer, so it prints with 18 pt margins.
  const printedLefts = await view.evaluate(async encoded=>{
    const image=await createImageBitmap(new Blob([Uint8Array.from(atob(encoded),c=>c.charCodeAt(0))],{type:'image/png'}));
    const ctx=new OffscreenCanvas(image.width,image.height).getContext('2d');
    const scale=image.height/792;
    ctx.drawImage(image,0,0); image.close();
    return [150.3,195.3,334.05,379.05].map(top=>{
      const left=Math.round(19*scale),width=Math.round(70*scale),height=Math.round(10*scale);
      const strip=ctx.getImageData(left,Math.round(top*scale),width,height).data;
      for(let x=0;x<width;x++)for(let y=0;y<height;y++){
        const p=(y*width+x)*4;
        if(Math.max(strip[p],strip[p+1],strip[p+2])<150)return (left+x)/scale;
      }
      return null;
    });
  },exported.image);
  for (const [index,x] of printedLefts.entries()) {
    const expected=index%2===0?24:27; // Original margin, plus 60 twips for the narrow copy.
    assert.ok(x!==null && Math.abs(x-expected)<1,'Expected child heading at '+expected+'pt, observed '+x);
  }
  await preview.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Installed VS Code saved and reopened the shared child and parent placement. The wide and narrow reports printed distinct columns and linked counts.');
  return pdf;
}
module.exports = {testSubreportNames};
