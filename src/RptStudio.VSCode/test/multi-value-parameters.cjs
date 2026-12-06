const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');
const {exportPdf} = require('./printing.cjs');

async function testMultiValueParameters({page, openFile, closeFile}, workspace) {
  const file = path.join(workspace, 'MultiValuePrompts.rpt');
  const original = await fs.readFile(file);
  const data = JSON.parse(await fs.readFile(path.join(workspace, 'MultiValuePrompts.json'), 'utf8'));
  const view = await openFile(file);
  const cases = [
    {parameters: {}, markers: ['PECHO|LIMA:2', 'N4/2033', 'A$32.4745/2033', 'BLIMA:38']},
    {parameters: data.parameters, markers: ['PGOLD|BLUE|GOLD:3', 'OPASS', 'A$11.3750/2044', 'BBLUE:30']},
    {parameters: {...data.parameters, Choice: null}, markers: ['PGOLD|BLUE|GOLD:3', 'N3/2055', 'A$11.3750/2044', 'BBLUE:30']}
  ];
  for (const {parameters, markers} of cases) {
    await view.locator('#row-preview').click();
    await view.getByLabel('JSON row').fill(JSON.stringify({row: {}, parameters}));
    await view.getByRole('button', {name: 'Calculate row'}).click();
    await view.getByRole('dialog').waitFor({state: 'detached'});
    const values = await view.locator('#sheet .item').allTextContents();
    for (const marker of markers) assert.ok(values.includes(marker), JSON.stringify(values));
  }
  await view.getByRole('button', {name: 'Print preview', exact: true}).click();
  const preview = view.getByRole('dialog', {name: 'Print preview'});
  await preview.getByText('Preview data', {exact: true}).click();
  for (const [index, {parameters, markers}] of cases.entries()) {
    await preview.getByLabel('JSON preview data').fill(JSON.stringify({rows: [{}], parameters}));
    await preview.getByRole('button', {name: 'Apply data'}).click();
    const shown = await until(async () => {
      const value = await preview.locator('.print-text pre').textContent();
      return markers.every(marker => value.includes(marker)) && value;
    }, 'Printed prompt values for ' + JSON.stringify(parameters));
    if (index === cases.length - 1) {
      const pdf = await exportPdf(preview, page.locator('.quick-input-widget:visible'), path.join(workspace, 'Multi-value selections.pdf'));
      assert.equal((await run('print-page', pdf, 1)).text, shown);
    }
  }
  await preview.getByRole('button', {name: 'Return to design'}).press('Enter');
  await closeFile(file);
  assert.deepEqual(await fs.readFile(file), original);
  console.log('Installed VS Code verified saved and supplied multi-value selections and No Value in row preview, print preview and the exported PDF.');
}
module.exports = {testMultiValueParameters};
