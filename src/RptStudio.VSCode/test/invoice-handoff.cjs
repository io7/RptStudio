'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {withWorkbench, until} = require('./desktop.cjs');
const {exportPdf} = require('./printing.cjs');

const PARENT_OLD = 'STATEMENT OF ACCOUNT';
const PARENT_NEW = 'INVOICE HANDOFF VS';
const CHILD_OLD = 'Amount (native)';
const CHILD_NEW = 'CHILD AMOUNT';
const EXPECTED_TOTAL = '174.75';

function assertInvoicePages(pages) {
  assert.equal(pages.length, 3, 'Expected a 3-page invoice statement');
  const [p1, p2, p3] = pages;
  for (const token of [PARENT_NEW, 'Juniper QA', 'INV-000015', 'INV-000016', '81.25', '93.50', EXPECTED_TOTAL]) {
    assert.ok(p1.includes(token), `Page 1 missing '${token}'`);
  }
  assert.ok(!p1.includes(PARENT_OLD), `Page 1 still contained '${PARENT_OLD}'`);
  for (const token of [EXPECTED_TOTAL, 'TOTAL DUE', CHILD_NEW, '81.25', '93.50']) {
    assert.ok(p2.includes(token), `Page 2 missing '${token}'`);
  }
  assert.ok(!p2.includes(CHILD_OLD), `Page 2 still contained '${CHILD_OLD}'`);
  for (const token of [EXPECTED_TOTAL, 'GRAND TOTAL DUE']) {
    assert.ok(p3.includes(token), `Page 3 missing '${token}'`);
  }
}

async function runInvoiceHandoff(inputPath, dataPath, outputPath) {
  const resolvedInput = path.resolve(inputPath);
  const resolvedData = path.resolve(dataPath);
  const resolvedOutput = outputPath ? path.resolve(outputPath) : null;
  const dataRaw = await fs.readFile(resolvedData, 'utf8');
  JSON.parse(dataRaw);
  const initialBytes = await fs.readFile(resolvedInput);

  await withWorkbench(resolvedInput, async ({page, editor, report, closeFile, saveFile}) => {
    const view = await editor(path.basename(report));

    // Verify Visual Studio's parent heading edit in Formula Workshop.
    await view.getByRole('button', {name: 'Formula Workshop', exact: true}).click();
    const workshop = view.getByRole('dialog', {name: 'Formula Workshop'});
    await workshop.getByLabel('Script', {exact: true}).selectOption({label: '@ReportTitle'});
    const parentFormula = workshop.getByLabel('Formula', {exact: true});
    await until(async () => (await parentFormula.inputValue()).trim() === `"${PARENT_NEW}"`, 'VS Code did not load edited @ReportTitle');
    await workshop.getByRole('button', {name: 'Cancel', exact: true}).click();
    await workshop.waitFor({state: 'hidden'});

    // Open the embedded child subreport and edit its amount heading.
    const subEntry = view.locator('#tree').getByTitle('Subreport · Subreport1', {exact: true});
    if (await subEntry.isVisible()) await subEntry.click();
    else await view.locator('#object-picker').selectOption({label: await subEntry.getAttribute('aria-label')});
    await view.getByRole('button', {name: 'Open subreport'}).click();
    await until(async () => (await view.locator('#scope').inputValue()) !== '', 'Designer did not open Subreport1');

    await view.getByRole('button', {name: 'Formula Workshop', exact: true}).click();
    const childWorkshop = view.getByRole('dialog', {name: 'Formula Workshop'});
    await childWorkshop.getByLabel('Script', {exact: true}).selectOption({label: '@OiHeadLbl5'});
    const childFormula = childWorkshop.getByLabel('Formula', {exact: true});
    await until(async () => (await childFormula.inputValue()).trim() === `"${CHILD_OLD}"`, 'VS Code did not load initial child @OiHeadLbl5');
    await childFormula.fill(`"${CHILD_NEW}"`);
    await childWorkshop.getByRole('button', {name: 'Save and close', exact: true}).click();
    await childWorkshop.waitFor({state: 'hidden'});

    await saveFile(report);
    await view.locator('#scope').selectOption({label: 'Main report'});
    await until(async () => (await view.locator('#scope').inputValue()) === '', 'Designer did not return to Main report');

    // Print preview with supplied one-customer values and verify the exported PDF.
    await view.getByRole('button', {name: 'Print preview', exact: true}).click();
    const preview = view.getByRole('dialog', {name: 'Print preview'});
    const jsonInput = preview.getByLabel('JSON preview data');
    await until(
      async () => (await preview.locator('.print-message').textContent()).includes("Supply 'Customer'") && await jsonInput.isVisible(),
      'Print preview did not prompt for Customer parameter'
    );
    await jsonInput.fill(dataRaw);
    await preview.getByRole('button', {name: 'Apply data', exact: true}).click();

    const position = preview.locator('.print-position');
    const pageText = preview.locator('.print-text pre');
    await until(
      async () => (await position.textContent()) === 'Page 1 of 3' &&
        (await pageText.textContent()).includes(PARENT_NEW) &&
        (await pageText.textContent()).includes(EXPECTED_TOTAL),
      'VS Code print preview did not render edited parent heading and total'
    );
    assert.equal((await preview.locator('.print-message').textContent()).trim(), '');

    const previewPages = [await pageText.textContent()];
    for (let p = 2; p <= 3; p++) {
      await preview.getByRole('button', {name: 'Next page'}).click();
      await until(async () => (await position.textContent()) === `Page ${p} of 3`, `Preview did not advance to page ${p}`);
      previewPages.push(await pageText.textContent());
    }
    assertInvoicePages(previewPages);

    const pdfPath = path.join(path.dirname(report), 'InvoiceHandoff-vscode.pdf');
    const pdf = await exportPdf(preview, page.locator('.quick-input-widget:visible'), pdfPath);
    assert.ok(pdf.length > 1000 && pdf.subarray(0, 5).toString('ascii') === '%PDF-', 'Exported PDF was invalid');
    const exportedPages = [];
    for (let p = 1; p <= 3; p++) {
      const rendered = await run('print-page', pdf, p);
      assert.equal(rendered.count, 3);
      assert.equal(rendered.text, previewPages[p - 1], `Exported PDF page ${p} differed from preview`);
      exportedPages.push(rendered.text);
    }
    assertInvoicePages(exportedPages);

    await preview.getByRole('button', {name: 'Return to design'}).press('Enter');
    await closeFile(report);

    const savedBytes = await fs.readFile(report);
    assert.ok(!savedBytes.equals(initialBytes), 'VS Code save did not modify report bytes');
    const inspected = await run('inspect', savedBytes);
    assert.equal(inspected.scripts.find(s => s.name === 'ReportTitle')?.text, `"${PARENT_NEW}"`);
    assert.equal(inspected.subreports[0]?.layout?.scripts?.find(s => s.name === 'OiHeadLbl5')?.text, `"${CHILD_NEW}"`);

    if (resolvedOutput) await fs.writeFile(resolvedOutput, savedBytes);
    console.log('Verified VS Code invoice handoff: parent edit preserved, child edited, PDF exported and saved bytes written.');
  });
}

if (require.main === module) {
  const [inputPath, dataPath, outputPath] = process.argv.slice(2);
  if (!inputPath || !dataPath) {
    console.error('Usage: node test/invoice-handoff.cjs <input.rpt> <data.json> [output.rpt]');
    process.exit(2);
  }
  runInvoiceHandoff(inputPath, dataPath, outputPath).catch(err => {
    console.error(err);
    process.exitCode = 1;
  });
}

module.exports = {runInvoiceHandoff, assertInvoicePages};
