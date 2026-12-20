const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function exportPdf(dialog, picker, target) {
  await dialog.getByRole('button',{name:'Save PDF…'}).click();
  const input = picker.locator('input').first();
  await until(async () => /\.pdf$/i.test(await input.inputValue()), 'Missing PDF filename');
  await input.fill(target);
  await input.press('Enter');
  return until(() => fs.readFile(target), 'Missing exported PDF');
}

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
  // Return and open again in one frame, before the old dialog dispatches its close event.
  await view.locator('.modes button').filter({hasText:'Print preview'}).evaluate(async launch => {
    const first = document.querySelector('dialog.print-preview[open]');
    const closed = new Promise(resolve => first.addEventListener('close', () => resolve(), {once:true}));
    first.querySelector('[data-action="close"]').click();
    launch.click();
    await closed;
  });
  await until(async()=>/^Page 1 of \d+$/.test(await position.textContent()), 'The previous dialog discarded the new print preview');
  await preview.getByText('Preview data', {exact:true}).click();
  const invalid = path.join(dir,'Invalid UTF8.json');
  await fs.writeFile(invalid, Buffer.from([0xff]));
  await preview.getByRole('button',{name:'Open JSON…'}).click();
  const picker = page.locator('.quick-input-widget:visible');
  await picker.getByText(path.basename(invalid), {exact:true}).click();
  await until(async()=>/^Previous preview/.test(await position.textContent()), 'Invalid UTF-8 left the old preview current');
  assert.ok(await preview.getByRole('button',{name:'Save PDF…'}).isDisabled());
  await preview.getByRole('button',{name:'Open JSON…'}).click();
  await picker.getByText(path.basename(input), {exact:true}).click();
  await picker.waitFor({state:'hidden'});
  await until(async()=>JSON.parse(await preview.getByLabel('JSON preview data').inputValue()).subreports,
    'The selected data file did not reach the preview');
  await until(async()=>/1,001/.test(await preview.locator('pre').textContent()), 'Child rows did not reach the first printed page');
  const count = Number((await position.textContent()).split(' ').pop());
  assert.ok(count >= 2);
  await until(()=>preview.getByRole('img').evaluate(el=>el.complete && el.naturalWidth>600), 'The actual first page image did not appear');
  const firstImage = await preview.getByRole('img').getAttribute('src');
  const previous = preview.getByRole('button',{name:'Previous page'});
  const next = preview.getByRole('button',{name:'Next page'});
  const focused = control => control.evaluate(el=>el === el.ownerDocument.activeElement && !el.disabled);
  assert.ok(!(await previous.isEnabled()));
  await next.focus();
  for (let p=2;p<=count;p++) {
    await page.keyboard.press('Enter');
    await until(async()=>await position.textContent()==='Page '+p+' of '+count,'Printed page did not change');
    await until(()=>focused(p===count ? previous : next),'Keyboard focus left the page controls');
  }
  const lastText = await preview.locator('pre').textContent();
  assert.match(lastText,/1,075/); assert.match(lastText,/Mainville/);
  assert.notEqual(await preview.getByRole('img').getAttribute('src'), firstImage);
  assert.ok(!(await next.isEnabled()));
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
  assert.match(printed[0], /\(\$84\)/);
  assert.match(printed.at(-1), /kr\s*-42/);
  await previous.press('Enter');
  await until(async()=>await position.textContent()==='Page '+(count-1)+' of '+count,'Previous page did not navigate');
  await until(()=>focused(count===2 ? next : previous),'Keyboard focus did not follow the previous page');
  await preview.getByRole('button',{name:'Return to design'}).press('Enter');
  assert.deepEqual(await fs.readFile(file),initial);
  assert.equal(await view.getByLabel('Label text').inputValue(),'Dispatch preview');
  await saveFile(file);
  await closeFile(file); view = await openFile(file);
  const disk = await run('inspect', await fs.readFile(file));
  assert.ok(disk.sections.flatMap(s=>s.objects).some(o=>o.text==='Dispatch preview'));
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const reopened = view.getByRole('dialog',{name:'Print preview'});
  await reopened.getByText('Preview data',{exact:true}).click();
  await reopened.getByLabel('JSON preview data').fill(await fs.readFile(input,'utf8'));
  await reopened.getByRole('button',{name:'Apply data'}).click();
  await until(async()=>/\(\$84\)/.test(await reopened.locator('pre').textContent()),'Reopened subreport lost its currency format');
  await reopened.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Installed VS Code preserved main and subreport credit signs in preview, the exported PDF and a native save and reopen.');
}
async function testLinkedPrinting({openFile,closeFile,saveFile}, original, input) {
  const file = path.join(path.dirname(original), 'Linked catalog.rpt');
  const before = await fs.readFile(original);
  await fs.writeFile(file, before);
  let view = await openFile(file);
  const title = view.locator('#tree').getByTitle('Text · Text3', {exact:true});
  if (await title.isVisible()) await title.click();
  else await view.locator('#object-picker').selectOption({label:await title.getAttribute('aria-label')});
  await view.getByLabel('Label text').fill('Linked catalog');
  await view.getByRole('button', {name:'Print preview',exact:true}).click();
  const dialog = view.getByRole('dialog', {name:'Print preview'});
  await dialog.getByText('Preview data', {exact:true}).click();
  await dialog.getByText('Report tables and links', {exact:true}).click();
  assert.match(await dialog.getByLabel('Saved tables, columns and links').textContent(), /product\.supplier_id = supplier\.supplier_id \(Inner\)/);
  await dialog.getByLabel('JSON preview data').fill(await fs.readFile(input,'utf8'));
  await dialog.getByRole('button', {name:'Apply data'}).click();
  await until(async()=>/Birch\s+Works/.test(await dialog.locator('.print-text pre').textContent()), 'Supplier name failed to print');
  const text = await dialog.locator('.print-text pre').textContent();
  assert.match(text, /Cedar\s+Supply/);
  assert.match(text, /Linked\s+catalog/);
  assert.doesNotMatch(text, /Unmatched/);
  await dialog.getByRole('button', {name:'Return to design'}).press('Enter');
  assert.deepEqual(await fs.readFile(file), before);
  await saveFile(file);
  await closeFile(file); view = await openFile(file);
  assert.ok((await run('inspect',await fs.readFile(file))).sections.flatMap(s=>s.objects).some(o=>o.text === 'Linked catalog'));
  await closeFile(file);
  console.log('Verified saved table links, distinct supplier names and native save/reopen in the installed VS Code editor.');
}
async function testRangePrinting({openFile,closeFile,saveFile}, original, input) {
  const file = path.join(path.dirname(original), 'Edited range.rpt');
  const before = await fs.readFile(original);
  await fs.writeFile(file, before);
  let view = await openFile(file);
  const heading = view.locator('#tree').getByTitle('Text · Text1', {exact:true});
  if (await heading.isVisible()) await heading.click();
  else await view.locator('#object-picker').selectOption({label:await heading.getAttribute('aria-label')});
  await view.getByLabel('Label text').fill('Range review');
  async function show() {
    await view.getByRole('button',{name:'Print preview',exact:true}).click();
    const panel = view.getByRole('dialog',{name:'Print preview'});
    await panel.getByText('Preview data',{exact:true}).click();
    await panel.getByLabel('JSON preview data').fill(await fs.readFile(input,'utf8'));
    await panel.getByRole('button',{name:'Apply data'}).click();
    await until(async() => /InRange/.test(await panel.locator('.print-text pre').textContent()),'Saved interval did not select its rows');
    const text = await panel.locator('.print-text pre').textContent();
    assert.match(text,/AtLower/);
    assert.doesNotMatch(text,/AtUpper|OutsideBefore|OutsideAfter/);
    await panel.getByText('Report parameters',{exact:true}).click();
    return panel;
  }
  let panel = await show();
  const lower = panel.getByLabel('Customer interval lower bound',{exact:true});
  const upper = panel.getByLabel('Customer interval upper bound',{exact:true});
  assert.equal(await lower.inputValue(),'10');
  assert.equal(await upper.inputValue(),'20');
  await lower.fill('18');
  await panel.getByLabel('Customer interval include upper bound',{exact:true}).check();
  await panel.getByRole('button',{name:'Apply parameters'}).click();
  await until(async()=>/AtUpper/.test(await panel.locator('.print-text pre').textContent()),'Edited upper bound was ignored');
  const edited = await panel.locator('.print-text pre').textContent();
  assert.match(edited,/InRange/);
  assert.doesNotMatch(edited,/AtLower|OutsideBefore|OutsideAfter/);
  // A failed reset must leave the bounds on screen active for the next Apply.
  const data = panel.getByLabel('JSON preview data');
  await data.fill('[');
  await panel.getByRole('button',{name:'Reset parameters'}).click();
  await until(async()=>await panel.getByRole('button',{name:'Apply data'}).isEnabled() &&
    !!(await panel.locator('.print-message').textContent()), 'Incomplete JSON did not fail the reset');
  assert.equal(await lower.inputValue(), '18');
  assert.equal(await panel.locator('.print-text pre').textContent(), edited);
  await data.fill((await fs.readFile(input,'utf8')).replace('InRange', 'Retried'));
  await panel.getByRole('button',{name:'Apply data'}).click();
  const retried = await until(async()=>{
    const text = await panel.locator('.print-text pre').textContent();
    return text.includes('Retried') && text;
  }, 'Corrected JSON did not reach the preview');
  assert.match(retried,/AtUpper/);
  assert.doesNotMatch(retried,/AtLower/);
  assert.equal(await lower.inputValue(), '18');
  await panel.getByRole('button',{name:'Reset parameters'}).click();
  await until(async()=>await lower.inputValue()==='10' && /AtLower/.test(await panel.locator('.print-text pre').textContent()),'Reset did not restore the native interval');
  await panel.getByRole('button',{name:'Return to design'}).press('Enter');
  assert.deepEqual(await fs.readFile(file),before);
  await saveFile(file); await closeFile(file); view = await openFile(file);
  panel = await show();
  assert.equal(await panel.getByLabel('Customer interval lower bound',{exact:true}).inputValue(),'10');
  assert.ok((await run('inspect',await fs.readFile(file))).sections.flatMap(s=>s.objects).some(o=>o.text==='Range review'));
  await panel.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Verified saved and edited parameter bounds, reset and native save/reopen in installed VS Code.');
}
module.exports = {exportPdf, testPrinting,testLinkedPrinting,testRangePrinting};
