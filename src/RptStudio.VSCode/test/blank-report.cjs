const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testBlankReport({page, palette, editor, saveFile, closeFile, openFile}, workspace) {
  const file = path.join(workspace, 'Quarterly report.rpt');
  const caption = 'Quarterly totals';
  const picker = page.locator('.quick-input-widget:visible input').first();
  await palette('RptStudio: New Blank Report');
  await until(async () => /Report\.rpt$/i.test(await picker.inputValue()), 'Blank report picker did not open');
  await picker.press('Escape');
  await assert.rejects(fs.access(path.join(workspace, 'Report.rpt')), {code:'ENOENT'});
  await palette('RptStudio: New Blank Report');
  await until(async () => /Report\.rpt$/i.test(await picker.inputValue()), 'Blank report filename missing');
  await picker.fill(file);
  await picker.press('Enter');
  let view = await editor(path.basename(file));
  const initial = await run('inspect', await fs.readFile(file));
  assert.deepEqual(initial.sections.map(s => s.name), ['Report header','Page header','Details','Report footer','Page footer']);
  assert.ok(initial.sections.every(s => s.canInsert && !s.objects.length));
  await view.getByRole('group',{name:'Report controls'}).getByRole('button',{name:'Text',exact:true}).click();
  await view.getByLabel('Report header section',{exact:true}).press('Enter');
  await view.getByLabel('Label text').fill(caption);
  await view.locator('#filename').click();
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  assert.equal((await run('inspect', await fs.readFile(file))).sections[0].objects[0].text, caption);
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const preview = view.getByRole('dialog',{name:'Print preview'});
  await until(async () => await preview.locator('pre').textContent() === caption, 'New heading did not print');
  assert.equal(await preview.locator('.print-position').textContent(), 'Page 1 of 1');
  await preview.getByRole('button',{name:'Save PDF…'}).click();
  await until(async () => /\.pdf$/i.test(await picker.inputValue()), 'PDF destination missing');
  const pdf = path.join(workspace, 'Quarterly report.pdf');
  await picker.fill(pdf);
  await picker.press('Enter');
  await until(async () => (await fs.stat(pdf)).size > 0, 'New report PDF missing');
  assert.equal((await run('print-page', await fs.readFile(pdf), 1)).text, caption);
  await preview.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Installed VS Code created a blank report, saved its first heading, reopened it and exported one page.');
}

module.exports = {testBlankReport};
