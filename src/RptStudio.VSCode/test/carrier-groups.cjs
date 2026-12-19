const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testCarrierGroups(session,workspace) {
  const monthFirst = new Date(2004,0,22).toLocaleDateString() === '1/22/2004';
  // Formula group names use the worker's decimal separator. The amounts
  // below each group use the report's own two-place format.
  const decimal = (1.5).toLocaleString() === '1,5' ? ',' : '\\.';
  await checkGroup(session,workspace,{
    name:'Targets by carrier', field:'@TargetPct', data:'FormulaScorecards.json',
    first:new RegExp('Apex Freight.*?\\b94'+decimal+'0+\\s.*?31\\.00\\s+85'+decimal+'0+\\s.*?20\\.00\\s+Avg.*?Claims:\\s*51\\.00','s'),
    second:new RegExp('Beacon Line\\s+85'+decimal+'0+\\s.*?18\\.00\\s+Avg.*?Claims:\\s*18\\.00','s')
  });
  await checkGroup(session,workspace,{
    name:'Months by carrier', field:'carrier_scorecard.period_month', interval:'Monthly', data:'DateScorecards.json',
    first:monthFirst
      ? /Apex Freight.*?\b1\/2026\s+.*?20\.00\s+1\/2025\s+.*?31\.00\s+Avg.*?Claims:\s*51\.00/s
      : /Apex Freight.*?2026-01\s+.*?20\.00\s+2025-01\s+.*?31\.00\s+Avg.*?Claims:\s*51\.00/s,
    second:monthFirst
      ? /Beacon Line\s+1\/2025\s+.*?18\.00\s+Avg.*?Claims:\s*18\.00/s
      : /Beacon Line\s+2025-01\s+.*?18\.00\s+Avg.*?Claims:\s*18\.00/s
  });
}

async function checkGroup({page,openFile,closeFile,saveFile,history}, workspace, scenario) {
  const file = path.join(workspace,scenario.name+'.rpt');
  await fs.copyFile(path.join(workspace,'CarrierScorecard.rpt'),file);
  let view = await openFile(file);
  await view.getByRole('button',{name:'Insert group…'}).click();
  const form = view.getByRole('form',{name:'Insert group'});
  const group = form.getByLabel('Group by');
  assert.ok(!(await group.locator('option').allTextContents()).includes('@ReportTitle'));
  const calendar = form.locator('select[name=interval]');
  assert.equal(await calendar.isVisible(),false);
  await group.selectOption(scenario.field);
  assert.equal(await calendar.isVisible(),!!scenario.interval);
  if (scenario.interval) {
    assert.equal(await calendar.inputValue(),'Daily');
    await calendar.selectOption(scenario.interval);
  }
  await form.getByLabel('Order').selectOption('Descending');
  await form.getByLabel('Sum').selectOption('carrier_scorecard.claims_count');
  await form.getByRole('button',{name:'Insert',exact:true}).click();
  const title = 'Group by '+scenario.field;
  const item = () => view.locator('#object-picker option').filter({hasText:title});
  await until(async () => await item().count() === 1,'Missing '+title);
  await history('Undo');
  await until(async () => await item().count() === 0,'Undo left '+title+' in the report');
  await history('Redo');
  await until(async () => await item().count() === 1,'Redo did not restore '+title);
  await saveFile(file); await closeFile(file);
  view = await openFile(file);
  await view.locator('#object-picker').selectOption({label:title});
  assert.equal(await view.getByRole('radio',{name:'Descending'}).isChecked(),true);
  const interval = () => view.getByLabel('Calendar interval', {exact:true});
  if (scenario.interval) assert.equal(await interval().inputValue(),scenario.interval);
  else assert.equal(await interval().count(),0);

  async function verifyPreview(first, second, output) {
    await view.getByRole('button',{name:'Print preview',exact:true}).click();
    const print = view.getByRole('dialog',{name:'Print preview'});
    if (!await print.getByLabel('JSON preview data').isVisible()) await print.getByText('Preview data',{exact:true}).click();
    await print.getByLabel('JSON preview data').fill(await fs.readFile(path.join(workspace,scenario.data),'utf8'));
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
    assert.match(text,first);
    assert.match(text,second);
    if (output) {
      await print.getByRole('button',{name:'Save PDF…'}).click();
      const destination = page.locator('.quick-input-widget:visible input').first();
      const pdf = path.join(workspace,output+'.pdf');
      await until(async () => /\.pdf$/i.test(await destination.inputValue()),'Missing PDF export filename');
      await destination.fill(pdf); await destination.press('Enter');
      const bytes = await until(() => fs.readFile(pdf), 'Missing exported carrier PDF');
      for (const [i,expected] of pages.entries()) assert.equal((await run('print-page',bytes,i+1)).text,expected);
    }
    await print.getByRole('button',{name:'Return to design'}).press('Enter');
    return text;
  }

  await verifyPreview(scenario.first,scenario.second,scenario.name);
  if (scenario.interval) {
    const dailyApex = /Apex Freight.*?\s20\.00\s.*?\s19\.00\s.*?\s12\.00\s.*?Claims:\s*51\.00/s;
    const dailyBeacon = /Beacon Line.*?\s18\.00\s.*?Claims:\s*18\.00/s;
    await interval().selectOption('Daily');
    await verifyPreview(dailyApex,dailyBeacon);
    await history('Undo');
    await until(async () => await interval().inputValue() === 'Monthly', 'Undo did not restore the monthly interval');
    await history('Redo');
    await until(async () => await interval().inputValue() === 'Daily', 'Redo did not restore the daily interval');
    await saveFile(file);
    await closeFile(file);
    view = await openFile(file);
    await view.locator('#object-picker').selectOption({label:title});
    assert.equal(await interval().inputValue(),'Daily');
    assert.equal(await view.getByRole('radio',{name:'Descending'}).isChecked(),true);
    const daily = await verifyPreview(dailyApex,dailyBeacon,'Daily carrier subtotals');
    assert.doesNotMatch(daily,/^\s*31\.00\s*$/m);
    console.log('Installed VS Code changed the monthly group to daily, verified undo and redo, reopened the native report and exported its four daily subtotals.');
  }
  await closeFile(file);
  console.log('Installed VS Code created, undid and reopened '+scenario.name+' and exported its three subtotals.');
}

module.exports = {testCarrierGroups};
