const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testSummaryFunctions({page,openFile,saveFile,closeFile,history}, workspace) {
  const file = path.join(workspace,'Summary statistics.rpt');
  await fs.copyFile(path.join(workspace,'GroupDrawings.rpt'),file);
  let view = await openFile(file);
  const group = 'Group by customer.tier';
  await view.locator('#object-picker').selectOption({label:group});
  const panel = () => view.getByRole('group',{name:'Group summary',exact:true});
  const field = number => view.locator('#tree').getByTitle('Field · GroupSummary'+number,{exact:true});
  const entries = [
    ['Minimum','customer.credit_limit'], ['Maximum','customer.credit_limit'],
    ['Distinct count','customer.name'], ['Sample standard deviation','customer.credit_limit'],
    ['Sample variance','customer.credit_limit'],
    ['Population standard deviation','customer.credit_limit'],
    ['Population variance','customer.credit_limit'],
    ['Weighted average','customer.credit_limit',undefined,'customer.credit_limit'],
    ['Sum','customer.credit_limit','Percentage of the report total']
  ];
  for (const [i,[label,source,show,weight]] of entries.entries()) {
    await panel().getByLabel('Summary function').selectOption({label});
    const picker = panel().getByLabel('Summary field');
    assert.equal((await picker.locator('option').allTextContents()).includes('customer.name'),['Minimum','Maximum','Distinct count'].includes(label));
    await picker.selectOption(source);
    assert.equal(await panel().getByLabel('Weight field').isVisible(),Boolean(weight));
    if (weight) await panel().getByLabel('Weight field').selectOption(weight);
    // Only a sum has a stored example of a percentage.
    assert.equal(await panel().getByLabel('Show as').isVisible(),Boolean(show));
    if (show) await panel().getByLabel('Show as').selectOption({label:show});
    await panel().getByRole('button',{name:'Add summary'}).click();
    await until(async () => await field(i+1).count() === 1,'Missing native '+label+' placement');
  }
  await history('Undo');
  await until(async () => await field(entries.length).count() === 0,'Undo did not remove the percentage');
  await history('Redo');
  await until(async () => await field(entries.length).count() === 1,'Redo did not restore the percentage');
  await saveFile(file); await closeFile(file); view = await openFile(file);
  for (let i=1;i<=entries.length;i++) assert.equal(await field(i).count(),1);
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const preview = view.getByRole('dialog',{name:'Print preview'});
  await preview.getByText('Preview data',{exact:true}).click();
  await preview.getByLabel('JSON preview data').fill(await fs.readFile(path.join(workspace,'SummaryCustomers.json'),'utf8'));
  await preview.getByRole('button',{name:'Apply data'}).click();
  const text = await until(async () => {
    const value = await preview.locator('pre').textContent();
    return value.includes('North') && value.includes('South') && value;
  },'Missing group statistics in print preview');
  assert.match(text,/North[\s\S]*?30\.00\s+-10\.00\s+30\.00\s+2(?:\.00)?\s+20\.00\s+400\.00\s+16\.33\s+266\.67\s+36\.67\s+65\.22%\s+South/);
  assert.match(text,/South[\s\S]*?16\.00\s+8\.00\s+8\.00\s+1(?:\.00)?\s+0\.00\s+0\.00\s+0\.00\s+0\.00\s+8\.00\s+34\.78%\s*$/);
  await preview.getByRole('button',{name:'Save PDF…'}).click();
  const destination = page.locator('.quick-input-widget:visible input').first();
  await until(async () => /\.pdf$/i.test(await destination.inputValue()),'Missing PDF filename');
  const pdf = path.join(workspace,'Grouped statistics.pdf');
  await destination.fill(pdf); await destination.press('Enter');
  const bytes = await until(() => fs.readFile(pdf),'The grouped statistics PDF was not exported');
  assert.equal((await run('print-page',bytes,1)).text,text);
  await preview.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Installed VS Code saved and reopened nine group summaries, including sample and population statistics, a weighted average and a percentage, and exported both groups.');
}

module.exports = {testSummaryFunctions};
