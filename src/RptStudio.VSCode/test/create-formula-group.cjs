const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testCreateFormulaGroup({page,openFile,closeFile,saveFile,history}, workspace) {
  const file = path.join(workspace,'Targets by carrier.rpt');
  await fs.copyFile(path.join(workspace,'CarrierScorecard.rpt'),file);
  let view = await openFile(file);
  await view.getByRole('button',{name:'Insert group…'}).click();
  const form = view.getByRole('form',{name:'Insert group'});
  const group = form.getByLabel('Group by');
  assert.ok(!(await group.locator('option').allTextContents()).includes('@ReportTitle'));
  await group.selectOption('@TargetPct');
  await form.getByLabel('Order').selectOption('Descending');
  await form.getByLabel('Sum').selectOption('carrier_scorecard.claims_count');
  await form.getByRole('button',{name:'Insert',exact:true}).click();
  const title = 'Group by @TargetPct';
  const item = () => view.locator('#object-picker option').filter({hasText:title});
  await until(async () => await item().count() === 1,'The new formula group was not inserted');
  await history('Undo');
  await until(async () => await item().count() === 0,'Undo left the formula group in the report');
  await history('Redo');
  await until(async () => await item().count() === 1,'Redo did not restore the formula group');
  await saveFile(file); await closeFile(file);
  view = await openFile(file);
  await view.locator('#object-picker').selectOption({label:title});
  assert.equal(await view.getByRole('radio',{name:'Descending'}).isChecked(),true);
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const print = view.getByRole('dialog',{name:'Print preview'});
  await print.getByText('Preview data',{exact:true}).click();
  await print.getByLabel('JSON preview data').fill(await fs.readFile(path.join(workspace,'FormulaScorecards.json'),'utf8'));
  await print.getByRole('button',{name:'Apply data'}).click();
  const visible = print.locator('pre');
  await until(async () => (await visible.textContent()).includes('Apex Freight'),'Missing first carrier after applying records');
  const pages = [await visible.textContent()];
  const count = Number((await print.locator('.print-position').textContent()).match(/of (\d+)/)[1]);
  for (let number=2; number<=count; number++) {
    await print.getByRole('button',{name:'Next page'}).click();
    await until(async () => (await print.locator('.print-position').textContent()) === 'Page '+number+' of '+count,'Missing page '+number);
    pages.push(await visible.textContent());
  }
  const text = pages.join('\n');
  assert.match(text,/Apex Freight[\s\S]*?\b94\.0+\s[\s\S]*?31\.00\s+85\.0+\s[\s\S]*?20\.00\s+Avg[\s\S]*?Claims:\s*51\.00/);
  assert.match(text,/Beacon Line\s+85\.0+\s[\s\S]*?18\.00\s+Avg[\s\S]*?Claims:\s*18\.00/);
  await print.getByRole('button',{name:'Save PDF…'}).click();
  const destination = page.locator('.quick-input-widget:visible input').first();
  const pdf = path.join(workspace,'Carrier targets.pdf');
  await until(async () => /\.pdf$/i.test(await destination.inputValue()),'Missing PDF export filename');
  await destination.fill(pdf); await destination.press('Enter');
  const bytes = await until(() => fs.readFile(pdf), 'Missing exported carrier PDF');
  for (const [i,expected] of pages.entries()) assert.equal((await run('print-page',bytes,i+1)).text,expected);
  await print.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Installed VS Code created, undid and reopened a numeric formula group and exported the three carrier subtotals.');
}

module.exports = {testCreateFormulaGroup};
