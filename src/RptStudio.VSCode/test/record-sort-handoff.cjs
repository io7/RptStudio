'use strict';
// VS Code's half of Test-RecordSortHandoff in tools/Test-RecordSorts.ps1.
//   node test/record-sort-handoff.cjs rows <folder>
//     Writes the invented customers that both editors print.
//   node test/record-sort-handoff.cjs edit <folder>
//     Opens FromVisualStudio.rpt, checks its two detail sorts, moves the second one first, saves, reopens and
//     prints. Writes FromVSCode.rpt and VSCode.pdf.
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');

const CODE = 'customer.account_code', NAME = 'customer.name';
// The tier marks each row. Codes and names both repeat, so each sort key decides part of the order, and no
// two rows agree on both keys.
const ROWS = [['Birch', 'B02', 'A'], ['Alder', 'B02', 'B'], ['Cedar', 'A01', 'C'], ['Alder', 'A01', 'D'], ['Birch', 'A01', 'E']]
  .map(([name, code, tier], index) => ({[NAME]: name, [CODE]: code, 'customer.tier': tier, 'customer.credit_limit': 10 + index}));
// The sort keys that each editor saves and the order in which the rows then print.
const VISUAL_STUDIO = {keys: [[CODE, 'Ascending'], [NAME, 'Descending']], marks: 'C E D A B'};
const VS_CODE = {keys: [[NAME, 'Descending'], [CODE, 'Ascending']], marks: 'C E A D B'};

const printedMarks = text => [...text.matchAll(/\b(?:Alder|Birch|Cedar)\s+(?:A01|B02)\s+([A-E])\b/g)].map(match => match[1]).join(' ');
const sortKeys = layout => (layout.recordSorts?.keys ?? []).map(key => [key.field, key.direction]);

async function edit(folder) {
  // The engine test also loads this file. It needs the rows above, but no installed VS Code.
  const {withWorkbench, until} = require('./desktop.cjs');
  const {exportPdf} = require('./printing.cjs');
  const input = path.join(folder, 'FromVisualStudio.rpt');
  assert.deepEqual(sortKeys(await run('inspect', await fs.readFile(input))), VISUAL_STUDIO.keys);

  await withWorkbench(input, async ({page, editor, report, openFile, saveFile, closeFile}) => {
    async function expectSorts(view, {keys}) {
      if (!await view.locator('#tree').isVisible()) await view.getByRole('button', {name: 'Report outline', exact: true}).click();
      await until(async () => (await view.locator('.record-sort-list strong').allTextContents()).join() === keys.map(key => key[0]).join(),
        'Expected the detail sorts ' + keys.map(key => key[0]));
      for (const [field, direction] of keys)
        assert.equal(await view.getByLabel('Sort direction for ' + field, {exact: true}).inputValue(), direction, field);
    }

    let view = await editor(path.basename(report));
    await expectSorts(view, VISUAL_STUDIO);
    await view.getByRole('button', {name: 'Move ' + NAME + ' up', exact: true}).click();
    await expectSorts(view, VS_CODE);
    await saveFile(report);
    await closeFile(report);

    const saved = await fs.readFile(report);
    assert.deepEqual(sortKeys(await run('inspect', saved)), VS_CODE.keys);
    view = await openFile(report);
    await expectSorts(view, VS_CODE);

    await view.getByRole('button', {name: 'Print preview', exact: true}).click();
    const preview = view.getByRole('dialog', {name: 'Print preview'});
    const position = preview.locator('.print-position'), text = preview.locator('.print-text pre');
    await until(async () => /^Page 1 of/.test(await position.textContent()), 'The sorted report did not open in print preview');
    await preview.getByText('Preview data', {exact: true}).click();
    await preview.getByLabel('JSON preview data').fill(await fs.readFile(path.join(folder, 'Rows.json'), 'utf8'));
    await preview.getByRole('button', {name: 'Apply data', exact: true}).click();
    await until(async () => printedMarks(await text.textContent()).length === VS_CODE.marks.length, 'The preview did not print the five customers');
    const printed = await text.textContent();
    assert.equal(printedMarks(printed), VS_CODE.marks);
    assert.equal(await position.textContent(), 'Page 1 of 1');
    assert.equal(await preview.locator('.print-message').textContent(), '');
    const pdf = await exportPdf(preview, page.locator('.quick-input-widget:visible'), path.join(path.dirname(report), 'VSCode.pdf'));
    const exported = await run('print-page', pdf, 1);
    assert.deepEqual([exported.count, exported.text], [1, printed]);
    await preview.getByRole('button', {name: 'Return to design'}).press('Enter');
    await preview.waitFor({state: 'hidden'});
    await closeFile(report);
    assert.deepEqual(await fs.readFile(report), saved, 'Printing changed the saved report');

    await fs.writeFile(path.join(folder, 'FromVSCode.rpt'), saved);
    await fs.writeFile(path.join(folder, 'VSCode.pdf'), pdf);
  });
  console.log('VS Code read the detail sorts from Visual Studio, moved the second one first, reopened the report and printed the new order.');
}

async function main([mode, folder]) {
  if (folder && mode === 'rows') {
    await fs.mkdir(path.resolve(folder), {recursive: true});
    const list = ROWS.map(row => JSON.stringify(row)).join(',\n');
    return fs.writeFile(path.join(path.resolve(folder), 'Rows.json'), '{"rows":[\n' + list + '\n]}\n');
  }
  if (folder && mode === 'edit') return edit(path.resolve(folder));
  throw new Error('Choose rows <folder> or edit <folder>.');
}

module.exports = {CODE, NAME, ROWS, VISUAL_STUDIO, VS_CODE, printedMarks, sortKeys};

if (require.main === module) main(process.argv.slice(2)).catch(error => {
  console.error(error);
  process.exitCode = 1;
});
