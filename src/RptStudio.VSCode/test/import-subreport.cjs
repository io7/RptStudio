const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testImportSubreport({page,openFile,closeFile,saveFile,history}, workspace) {
  const file = path.join(workspace,'Embedded customers.rpt');
  const source = path.join(workspace,'Customer list.rpt');
  const original = await fs.readFile(path.resolve(__dirname,'../../../samples/ReportCustomer.rpt'));
  await fs.writeFile(source,original);
  await run('new-report',Buffer.alloc(0),file);
  let view = await openFile(file);
  const picker = page.locator('.quick-input-widget:visible');
  const tool = () => view.getByRole('group',{name:'Report controls'}).getByRole('button',{name:'Subreport',exact:true});
  const placement = () => view.locator('#object-picker option').filter({hasText:'Subreport1'});
  async function chooseFile() {
    await tool().click();
    await view.getByLabel('Report header section',{exact:true}).press('Enter');
    await picker.waitFor({state:'visible'});
  }
  await chooseFile();
  await picker.locator('input').press('Escape');
  await picker.waitFor({state:'hidden'});
  assert.equal(await placement().count(),0);
  await chooseFile();
  await picker.getByText('Customer list.rpt',{exact:true}).click();
  await until(async () => await placement().count() === 1,'Subreport was not placed');
  await history('Undo');
  await until(async () => await placement().count() === 0,'Undo left the subreport in the parent');
  await history('Redo');
  await until(async () => await placement().count() === 1,'Redo did not restore the subreport');
  await saveFile(file); await closeFile(file);
  const relocated = path.join(workspace,'Relocated customer source.rpt');
  await fs.rename(source,relocated);
  view = await openFile(file);
  const model = await run('inspect',await fs.readFile(file));
  assert.deepEqual(model.subreports.map(s => [s.id,s.name]),[['/1','Customer list.rpt']]);
  async function select(kind,name) {
    const object = view.locator('#tree').getByTitle(kind+' · '+name,{exact:true});
    await view.locator('#object-picker').selectOption({label:await object.getAttribute('aria-label')});
  }
  await select('Subreport','Subreport1');
  await view.getByRole('button',{name:'Open subreport'}).click();
  await until(() => tool().isDisabled(),'Nested subreport tool stayed enabled');
  await select('Text','Text1');
  await view.getByLabel('Label text').fill('Imported customer list');
  await saveFile(file);
  await view.locator('#scope').selectOption({label:'Main report'});
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const preview = view.getByRole('dialog',{name:'Print preview'});
  await preview.getByText('Preview data',{exact:true}).click();
  await preview.getByLabel('JSON preview data').fill(JSON.stringify({rows:[{}],subreports:{'Customer list.rpt':[
    {CustomerID:3,CustomerName:'Alder Cycles',CustomerCity:'Northport'},
    {CustomerID:5,CustomerName:'Beech Sports',CustomerCity:'Southport'}]}}));
  await preview.getByRole('button',{name:'Apply data'}).click();
  const shown = await until(async () => {
    const text = await preview.locator('.print-text pre').textContent();
    return text.includes('Imported customer list') && text.includes('Alder Cycles') && text.includes('Beech Sports') && text;
  },'Imported title and both child rows did not print');
  await preview.getByRole('button',{name:'Save PDF…'}).click();
  const target = path.join(workspace,'Embedded customers.pdf');
  const input = picker.locator('input');
  await input.waitFor(); await input.fill(target); await input.press('Enter');
  const pdf = await until(() => fs.readFile(target),'The imported report PDF was not saved');
  const rendered = await run('print-page',pdf,1);
  assert.equal(rendered.count,1);
  assert.equal(rendered.text,shown);
  await preview.getByRole('button',{name:'Return to design'}).press('Enter');
  await view.locator('#sheet').getByRole('button',{name:'Select Subreport1',exact:true}).click({button:'right'});
  await view.getByRole('menuitem',{name:'Format Subreport…',exact:true}).click();
  const format = view.getByRole('dialog',{name:'Format Editor',exact:true});
  assert.equal(await format.getByLabel('Object name',{exact:true}).inputValue(),'Subreport1');
  await format.getByRole('tab',{name:'Subreport',exact:true}).click();
  const name = format.getByLabel('Subreport name',{exact:true});
  assert.equal(await name.inputValue(),'Customer list.rpt');
  await name.fill('Customer detail');
  await format.getByLabel('On-demand subreport',{exact:true}).check();
  await format.getByLabel('Suppress blank subreport',{exact:true}).check();
  await format.getByRole('button',{name:'OK',exact:true}).click();
  await format.waitFor({state:'hidden'});
  await saveFile(file);
  const updated = await fs.readFile(file);
  const saved = await run('inspect',updated);
  assert.equal(saved.subreports[0].name,'Customer detail');
  const out = await run('print-report',updated,{rows:[{}],subreports:{Subreport1:[{CustomerID:5,CustomerName:'Beech Sports'}]}});
  const caption = await run('print-page',Buffer.from(out.pdf,'base64'),1);
  assert.ok(caption.text.includes('Customer detail'));
  assert.ok(!caption.text.includes('Beech Sports'));
  await view.locator('#sheet').getByRole('button',{name:'Select Subreport1',exact:true}).click({button:'right'});
  await view.getByRole('menuitem',{name:'Format Subreport…',exact:true}).click();
  await format.getByRole('tab',{name:'Subreport',exact:true}).click();
  await format.getByRole('button',{name:'Add On-demand subreport caption formula',exact:true}).click();
  const editor = view.getByRole('dialog',{name:'On-demand subreport caption formula',exact:true});
  const sourceText = 'Formula = "Dispatch " & ToText(3, 0)';
  await editor.getByLabel('Syntax').selectOption('Basic');
  await editor.getByRole('textbox').fill(sourceText);
  await editor.getByRole('button',{name:'Check',exact:true}).click();
  await editor.getByText('Formula checked.',{exact:true}).waitFor();
  await editor.getByRole('button',{name:'OK',exact:true}).click();
  await format.getByRole('button',{name:'OK',exact:true}).click();
  await format.waitFor({state:'hidden'});
  await saveFile(file); await closeFile(file);
  view = await openFile(file);
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const reopenedPreview = view.getByRole('dialog',{name:'Print preview'});
  await until(async () => (await reopenedPreview.locator('.print-text pre').textContent()).includes('Dispatch 3'),
    'The reopened report did not show the saved Basic caption.');
  await reopenedPreview.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  assert.deepEqual(await fs.readFile(relocated),original);
  console.log('Installed VS Code reopened the imported subreport after its source moved, exported two child rows and printed the saved Basic on-demand caption.');
}
module.exports = {testImportSubreport};
