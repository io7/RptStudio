const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testLinkedSubreport({page, openFile, closeFile, saveFile}, template, input) {
  const file = path.join(path.dirname(template), 'Linked placements.rpt');
  await fs.copyFile(template, file);
  let view = await openFile(file);

  async function select(kind, name) {
    const entry = view.locator('#tree').getByTitle(kind + ' · ' + name, {exact:true});
    if (await entry.isVisible()) await entry.click();
    else await view.locator('#object-picker').selectOption({label:await entry.getAttribute('aria-label')});
  }
  async function openChild(placement) {
    await select('Subreport', placement);
    await view.getByRole('button', {name:'Open subreport'}).click();
    await select('Text', 'Text1');
  }
  await openChild('ByName');
  assert.equal(await view.getByLabel('Label text').inputValue(), 'Customers List');
  await view.getByLabel('Label text').fill('Order lines');
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  await select('Text', 'Text1');
  assert.equal(await view.getByLabel('Label text').inputValue(), 'Customers List');
  await openChild('ByCity');
  assert.equal(await view.getByLabel('Label text').inputValue(), 'Order lines');
  await view.locator('#scope').selectOption({label:'Main report'});

  await view.getByRole('button', {name:'Print preview', exact:true}).click();
  const preview = view.getByRole('dialog', {name:'Print preview'});
  await preview.getByText('Preview data', {exact:true}).click();
  await preview.getByLabel('JSON preview data').fill(await fs.readFile(input, 'utf8'));
  await preview.getByRole('button', {name:'Apply data'}).click();
  const pageText = preview.locator('.print-text pre');
  await until(async () => (await pageText.textContent()).includes('ParentB'), 'The linked orders did not print');
  assert.equal(await preview.locator('.print-position').textContent(), 'Page 1 of 1');
  const text = await pageText.textContent();
  const sections = text.split('Order lines');
  assert.equal(sections.length, 5);
  assert.match(sections[0], /ParentA/);
  assert.match(sections[1], /LineOne[\s\S]*LineTwo/);
  assert.match(sections[2], /LineAlt[\s\S]*ParentB/);
  assert.doesNotMatch(sections.slice(3).join('\n'), /LineOne|LineTwo|LineAlt/);
  assert.doesNotMatch(text, /Orphan/);
  assert.deepEqual([...text.matchAll(/^[ \t]*(\d+)[ \t]*\r?$/gm)].map(m => m[1]), ['2','1','0','0']);

  const pdf = path.join(path.dirname(file), 'Linked placements.pdf');
  await preview.getByRole('button', {name:'Save PDF…'}).click();
  const destination = page.locator('.quick-input-widget:visible input').first();
  await until(async () => path.basename(await destination.inputValue()) === path.basename(pdf), 'Missing PDF filename');
  await destination.fill(pdf);
  await destination.press('Enter');
  await until(async () => (await fs.stat(pdf)).size > 1000, 'The linked orders were not exported');
  assert.equal((await run('print-page', await fs.readFile(pdf), 1)).text, text);
  await preview.getByRole('button', {name:'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Verified both placements of one saved subreport, four independent counts and the exported PDF in VS Code.');
}

module.exports = {testLinkedSubreport};
