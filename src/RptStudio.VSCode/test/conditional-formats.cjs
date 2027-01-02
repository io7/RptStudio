const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function checkColorRegion({encoded, bandY, backRgb, textRgb}) {
  const bytes = Uint8Array.from(atob(encoded), char => char.charCodeAt(0));
  const bitmap = await createImageBitmap(new Blob([bytes], {type: 'image/png'}));
  const ctx = new OffscreenCanvas(bitmap.width, bitmap.height).getContext('2d');
  ctx.drawImage(bitmap, 0, 0);
  bitmap.close();
  const {width, height} = ctx.canvas;
  const scale = height / 841;
  const data = ctx.getImageData(0, 0, width, height).data;
  const close = (p, rgb, tol) =>
    Math.abs(data[p] - rgb[0]) <= tol && Math.abs(data[p + 1] - rgb[1]) <= tol && Math.abs(data[p + 2] - rgb[2]) <= tol;
  // Check the band fill across the row at y=bandY and the carrier name ink in x=34..115pt.
  const by = Math.round(bandY * scale);
  let bandHits = 0;
  for (let x = 0; x < width; x += 4) {
    if (close((by * width + x) * 4, backRgb, 12)) bandHits++;
  }
  const bandOk = bandHits >= 100;
  let textInk = false;
  const x0 = Math.round(34 * scale), x1 = Math.round(115 * scale);
  const y0 = Math.round((bandY - 8) * scale), y1 = Math.round((bandY + 8) * scale);
  for (let y = y0; y <= y1 && !textInk; y++) {
    for (let x = x0; x <= x1; x++) {
      if (close((y * width + x) * 4, textRgb, 36)) { textInk = true; break; }
    }
  }
  return {bandOk, textInk};
}

async function testConditionalFormats({page, openFile, saveFile, closeFile}, file, dataFile) {
  const directory = path.dirname(file);
  let view = await openFile(file);
  async function selectObject(kind, name) {
    const entry = view.locator('#tree').getByTitle(kind + ' · ' + name, {exact: true});
    if (await entry.isVisible()) await entry.click();
    else await view.locator('#object-picker').selectOption({label: await entry.getAttribute('aria-label')});
    assert.equal(await view.locator('#properties h3').textContent(), name);
  }
  async function selectGroup(field) {
    const entry = view.locator('#tree').getByTitle('Group by ' + field, {exact: true});
    if (await entry.isVisible()) await entry.click();
    else await view.locator('#object-picker').selectOption({label: 'Group by ' + field});
    assert.equal(await view.locator('#properties h3').textContent(), 'Group by ' + field);
  }

  // Edit Crystal FontColor rule on GroupCarrierName; verify invalid edit preserves last valid formula and dialect.
  await selectObject('Field', 'GroupCarrierName');
  const fontPanel = view.locator('.format-rule[data-property="FontColor"]');
  assert.match(await fontPanel.locator('legend').textContent(), /Crystal/);
  await require('./delayed-reply.cjs').testLateFormula(view, fontPanel,
    'checkFormat', 'if {@IsUnderperformer} then crBlue else crBlack');
  await fontPanel.getByLabel('Font color formula').fill('if {@IsUnderperformer} then');
  await fontPanel.getByRole('button', {name: 'Apply font color'}).click();
  await until(async () => /Crystal formula is not valid/i.test(await fontPanel.locator('.format-error').textContent()), 'Missing Crystal font-color error');
  assert.equal(await fontPanel.locator('.format-summary').textContent(), 'Font color (Crystal): if {@IsUnderperformer} then crRed else crBlack');

  await fontPanel.getByLabel('Font color formula').fill('if {@IsUnderperformer} then crBlue else RGB(0, 128, 0)');
  await fontPanel.getByRole('button', {name: 'Apply font color'}).click();
  await until(async () => (await fontPanel.locator('.format-summary').textContent()) === 'Font color (Crystal): if {@IsUnderperformer} then crBlue else RGB(0, 128, 0)', 'Valid font-color edit did not apply');

  // Edit Basic SectionBackColor rule on Group header 0; verify invalid edit preserves last valid formula and dialect.
  await selectGroup('carrier.name');
  const secPanel = view.locator('.format-rule[data-property="SectionBackColor"]');
  assert.match(await secPanel.locator('legend').textContent(), /Basic/);
  await secPanel.getByLabel('Section background color formula').fill('formula = (');
  await secPanel.getByRole('button', {name: 'Apply section background color'}).click();
  await until(async () => /Basic formula is not valid/i.test(await secPanel.locator('.format-error').textContent()), 'Missing Basic section-color error');
  assert.equal(await secPanel.locator('.format-summary').textContent(), 'Section background color (Basic): formula = IIf({@IsUnderperformer}, RGB(255, 220, 220), crWhite)');

  await secPanel.getByLabel('Section background color formula').fill('formula = IIf({@IsUnderperformer}, RGB(220, 235, 255), RGB(255, 250, 200))');
  await secPanel.getByRole('button', {name: 'Apply section background color'}).click();
  await until(async () => (await secPanel.locator('.format-summary').textContent()) === 'Section background color (Basic): formula = IIf({@IsUnderperformer}, RGB(220, 235, 255), RGB(255, 250, 200))', 'Valid section-color edit did not apply');

  // Verify both branches in design row preview before saving.
  const carrierItem = view.locator('#sheet .item[title^="GroupCarrierName"]');
  const ghBand = view.locator('#sheet .band[data-section="Group header 0"]');
  for (const [carrierId, expectedColor, expectedBg] of [
    [1, 'rgb(0, 0, 255)', 'rgb(220, 235, 255)'],
    [2, 'rgb(0, 128, 0)', 'rgb(255, 250, 200)']
  ]) {
    await view.locator('#row-preview').click();
    await view.getByLabel('JSON row').fill(JSON.stringify({'carrier.carrier_id': carrierId, 'carrier.name': 'Sample'}));
    await view.getByRole('button', {name: 'Calculate row'}).click();
    await view.getByRole('dialog').waitFor({state: 'detached'});
    assert.equal(await carrierItem.evaluate(el => getComputedStyle(el).color), expectedColor, 'Row preview font color for carrier ' + carrierId);
    assert.equal(await ghBand.evaluate(el => getComputedStyle(el).backgroundColor), expectedBg, 'Row preview band color for carrier ' + carrierId);
  }
  await view.locator('#design').click();

  await saveFile(file);
  await closeFile(file);

  // Reopen, inspect, print preview and export PDF to verify both branches on printed pages.
  view = await openFile(file);
  const layout = await run('inspect', await fs.readFile(file));
  const rules = layout.sections.flatMap(s => [...(s.formatRules ?? []), ...s.objects.flatMap(o => o.formatRules ?? [])]);
  assert.equal(rules.find(r => r.id === ':385#FontColor').formula, 'if {@IsUnderperformer} then crBlue else RGB(0, 128, 0)');
  assert.equal(rules.find(r => r.id === ':385#FontColor').syntax, 'Crystal');
  assert.equal(rules.find(r => r.id === 's:5#SectionBackColor').formula, 'formula = IIf({@IsUnderperformer}, RGB(220, 235, 255), RGB(255, 250, 200))');
  assert.equal(rules.find(r => r.id === 's:5#SectionBackColor').syntax, 'Basic');

  await view.getByRole('button', {name: 'Print preview', exact: true}).click();
  const dialog = view.getByRole('dialog', {name: 'Print preview'});
  await dialog.getByText('Preview data', {exact: true}).click();
  await dialog.getByLabel('JSON preview data').fill(await fs.readFile(dataFile, 'utf8'));
  await dialog.getByRole('button', {name: 'Apply data'}).click();
  await until(async () => (await dialog.locator('.print-text pre').textContent()).includes('Beacon Line'), 'Missing second carrier in print preview');

  const pdf = path.join(directory, 'VerifiedConditionalFormats.pdf');
  await dialog.getByRole('button', {name: 'Save PDF…'}).click();
  const destination = page.locator('.quick-input-widget:visible input').first();
  await until(async () => /\.pdf$/i.test(await destination.inputValue()), 'Missing suggested PDF filename');
  await destination.fill(pdf);
  await destination.press('Enter');
  await until(async () => (await fs.stat(pdf)).size > 1000, 'Missing exported conditional formats PDF');

  const pdfBytes = await fs.readFile(pdf);
  const p1 = await run('print-page', pdfBytes, 1);
  assert.equal(p1.count, 1);
  assert.ok(p1.text.includes('Apex Freight'));
  // One matching scorecard per carrier puts the Beacon header after one Apex detail row.
  assert.match(p1.text, /Claims:\s*40\.00\s+Beacon Line.*?Claims:\s*5\.00\b/s, 'Expected separate Apex and Beacon claim totals');
  // Both carriers fit below the two native report headers once the substitute columns are gone.
  const apexCheck = await view.evaluate(checkColorRegion, {encoded: p1.image, bandY: 604, backRgb: [220, 235, 255], textRgb: [0, 0, 255]});
  assert.deepEqual(apexCheck, {bandOk: true, textInk: true}, 'Apex Freight printed colors mismatch');
  const beaconCheck = await view.evaluate(checkColorRegion, {encoded: p1.image, bandY: 648, backRgb: [255, 250, 200], textRgb: [0, 128, 0]});
  assert.deepEqual(beaconCheck, {bandOk: true, textInk: true}, 'Beacon Line printed colors mismatch');

  await dialog.getByRole('button', {name: 'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Installed VS Code edited Crystal font-color and Basic section-color rules, preserved valid rules on error, and verified both branches in row preview and exported PDF.');
  return pdf;
}
module.exports = {testConditionalFormats};
