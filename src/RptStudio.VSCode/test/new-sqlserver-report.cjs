const assert = require('node:assert/strict');
const fs = require('node:fs/promises'), path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');
const {exportPdf} = require('./printing.cjs');
const {fixtureServer} = require('./sql-server-worker.cjs');

async function testSqlServer({page,palette,editor,saveFile,openFile,closeFile},workspace) {
  const picker = page.locator('.quick-input-widget:visible');
  const input = picker.locator('input:not([type=checkbox])').first();
  const start = () => palette('RptStudio: New Report from SQL Server…');
  const heading = async label => {
    await picker.getByText('SQL Server · '+label,{exact:true}).waitFor();
    assert.equal(await input.inputValue(),'');
  };
  await start();
  await heading('Server');
  await input.fill('invalid;uid=never');
  await input.press('Enter');
  await picker.getByText('Enter only a server name or address.').waitFor();
  await input.fill('example.invalid');
  await input.press('Enter');
  await heading('Database');
  await input.press('Escape');
  await picker.waitFor({state:'hidden'});

  const template = path.join(workspace,'GroupDrawings.rpt');
  const view = await openFile(template);
  const bytes = await fs.readFile(template);
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const preview = view.getByRole('dialog',{name:'Print preview'});
  await preview.getByText('Preview data',{exact:true}).click();
  const json = preview.getByLabel('JSON preview data');
  const previous = await fs.readFile(path.join(workspace,'CustomerGroups.json'),'utf8');
  await json.fill(previous);
  await preview.getByRole('button',{name:'Apply data'}).click();
  const text = preview.locator('pre');
  await until(async () => (await text.textContent()).includes('Alpha'),'Missing original customer rows');
  const pdf = await exportPdf(preview,picker,path.join(workspace,'Before SQL Server.pdf'));
  const refresh = preview.getByRole('button',{name:'Refresh from SQL Server…'});
  await refresh.click();
  await heading('Server');
  await input.press('Escape');
  await picker.waitFor({state:'hidden'});
  await until(() => refresh.isEnabled(),'SQL Server refresh did not cancel');
  assert.equal(await json.inputValue(),previous.replace(/\r\n/g,'\n'));
  assert.deepEqual(await exportPdf(preview,picker,path.join(workspace,'After SQL Server cancel.pdf')),pdf);
  assert.deepEqual(await fs.readFile(template),bytes);
  await preview.getByRole('button',{name:'Return to design'}).click();
  await closeFile(template);
  console.log('SQL Server prompts rejected connection options. Cancel kept the earlier rows and PDF.');
  if (!process.env.RPTSTUDIO_TEST_LOCALDB) return;

  const server = fixtureServer();
  async function chooseView() {
    await heading('Server');
    await input.fill(server);
    await input.press('Enter');
    await heading('Database');
    await input.fill('tempdb');
    await input.press('Enter');
    // The widget keeps the rows of its last list until the new one opens.
    await picker.getByText('SQL Server · Choose a table or view',{exact:true}).waitFor({timeout:45000});
    await picker.getByText('dbo.Posted entries',{exact:true}).click();
  }
  await start();
  await chooseView();
  await picker.getByText('Credit',{exact:true}).click();
  await input.press('Enter');
  const file = path.join(workspace,'Posted.rpt');
  await until(async () => /Report\.rpt$/i.test(await input.inputValue()), 'Missing new report filename');
  await input.fill(file);
  await input.press('Enter');
  const created = await editor(path.basename(file));
  const layout = await run('inspect',await fs.readFile(file));
  assert.deepEqual(layout.databaseFields.sort(),['Posted entries.Label','Posted entries.SequenceNo']);
  const tools = created.getByRole('group',{name:'Report controls'});
  await tools.getByRole('button',{name:'Field',exact:true}).click();
  await tools.getByLabel('Field source').selectOption('Posted entries.Label');
  await created.getByLabel('Details section',{exact:true}).press('Enter');
  await until(async () => await created.locator('#properties h3').textContent() === 'Field1','Missing label field');
  await saveFile(file);
  await closeFile(file);

  const saved = await fs.readFile(file);
  const reopened = await openFile(file);
  await reopened.getByRole('button',{name:'Print preview',exact:true}).click();
  const dialog = reopened.getByRole('dialog',{name:'Print preview'});
  await dialog.getByText('Preview data',{exact:true}).click();
  for (const [key,labels] of [['SequenceNo',['North Studio','Birch West']],['Label',['Birch West','North Studio']]]) {
    await dialog.getByRole('button',{name:'Refresh from SQL Server…'}).click();
    await chooseView();
    await picker.getByText(key,{exact:true}).click();
    await until(async () => (await dialog.locator('pre').textContent()).trimStart().startsWith(labels[0]),'Missing refreshed labels');
    assert.match(await dialog.locator('.print-message').textContent(),/Loaded 2 rows from SQL Server/);
    const refreshed = JSON.parse(await dialog.getByLabel('JSON preview data').inputValue());
    assert.deepEqual(refreshed.tables['Posted entries'].map(r => r.Label),labels);
    const exportBytes = await exportPdf(dialog,picker,path.join(workspace,key+'.pdf'));
    const page = await run('print-page',exportBytes,1);
    assert.equal(page.text.trim().replace(/\s+/g,' '),labels.join(' '));
  }
  assert.deepEqual(await fs.readFile(file),saved);
  await dialog.getByRole('button',{name:'Return to design'}).click();
  await closeFile(file);
  console.log('SQL Server view reopened in the installed designer. Both orders matched the exported PDFs.');
}

module.exports = {testSqlServer};
