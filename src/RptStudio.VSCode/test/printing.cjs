const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testPrinting({page, openFile, closeFile, saveFile}, original, input) {
  const dir = path.dirname(original), file = path.join(dir, 'Print gallery.rpt');
  const initial = await fs.readFile(original);
  await fs.writeFile(file, initial);
  let view = await openFile(file);
  const title = view.locator('#tree').getByTitle('Text · Text1', {exact:true});
  if (await title.isVisible()) await title.click();
  else await view.locator('#object-picker').selectOption({label:await title.getAttribute('aria-label')});
  await view.getByLabel('Label text').fill('Dispatch preview');
  await view.getByRole('button', {name:'Print preview', exact:true}).click();
  const preview = view.getByRole('dialog', {name:'Print preview'});
  const position = preview.locator('.print-position');
  await until(async()=>/^Page 1 of \d+$/.test(await position.textContent()), 'The unloaded report did not produce a printable page');
  await preview.getByText('Preview data', {exact:true}).click();
  await preview.getByRole('button',{name:'Open JSON…'}).click();
  const picker = page.locator('.quick-input-widget:visible');
  await picker.getByText(path.basename(input), {exact:true}).click();
  await picker.waitFor({state:'hidden'});
  await until(async()=>JSON.parse(await preview.getByLabel('JSON preview data').inputValue()).subreports,
    'The selected data file did not reach the preview');
  await until(async()=>/1,001/.test(await preview.locator('pre').textContent()), 'Child rows did not reach the first printed page');
  const count = Number((await position.textContent()).split(' ').pop());
  assert.ok(count >= 2);
  await until(()=>preview.getByRole('img').evaluate(el=>el.complete && el.naturalWidth>600), 'The actual first page image did not appear');
  const firstImage = await preview.getByRole('img').getAttribute('src');
  assert.ok(!(await preview.getByRole('button',{name:'Previous page'}).isEnabled()));
  for (let p=2;p<=count;p++) {
    await preview.getByRole('button',{name:'Next page'}).click();
    await until(async()=>await position.textContent()==='Page '+p+' of '+count,'Printed page did not change');
  }
  const lastText = await preview.locator('pre').textContent();
  assert.match(lastText,/1,075/); assert.match(lastText,/Mainville/);
  assert.notEqual(await preview.getByRole('img').getAttribute('src'), firstImage);
  assert.ok(!(await preview.getByRole('button',{name:'Next page'}).isEnabled()));
  const output = path.join(dir,'Verified printout.pdf');
  await preview.getByRole('button',{name:'Save PDF…'}).click();
  const destination = page.locator('.quick-input-widget:visible input').first();
  await until(async()=>path.basename(await destination.inputValue())==='Print gallery.pdf','PDF name was not populated');
  await destination.fill(output); await destination.press('Enter');
  await until(async()=> (await fs.stat(output)).size > 1000, 'The displayed PDF was not exported');
  const pdf = await fs.readFile(output);
  assert.equal((await run('print-page',pdf,count)).text, lastText);
  const printed = [];
  for (let p=1;p<=count;p++) printed.push((await run('print-page',pdf,p)).text);
  assert.match(printed.join('\n'), /Dispatch\s+preview/);
  await preview.getByRole('button',{name:'Previous page'}).click();
  await until(async()=>await position.textContent()==='Page '+(count-1)+' of '+count,'Previous page did not navigate');
  await preview.getByRole('button',{name:'Return to design'}).press('Enter');
  assert.deepEqual(await fs.readFile(file),initial);
  assert.equal(await view.getByLabel('Label text').inputValue(),'Dispatch preview');
  await saveFile(file);
  await closeFile(file); view = await openFile(file);
  const disk = await run('inspect', await fs.readFile(file));
  assert.ok(disk.sections.flatMap(s=>s.objects).some(o=>o.text==='Dispatch preview'));
  console.log('Installed VS Code paginated subreport data, showed and exported the same PDF, then saved and reopened the native design.');
}
module.exports = {testPrinting};
