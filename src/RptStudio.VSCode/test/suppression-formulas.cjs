const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function bandShadeByRow(encoded) {
  const bytes = Uint8Array.from(atob(encoded), char => char.charCodeAt(0));
  const bitmap = await createImageBitmap(new Blob([bytes], {type: 'image/png'}));
  const ctx = new OffscreenCanvas(bitmap.width, bitmap.height).getContext('2d');
  ctx.drawImage(bitmap, 0, 0);
  bitmap.close();
  const {width, height} = ctx.canvas;
  const scale = height / 842;
  const data = ctx.getImageData(0, 0, width, height).data;
  const x = Math.round(44 * scale);
  // Row centers in points from the top of the A4 page (SAFE-D, DESK-A, LAMP-C, CHAIR-B).
  return [151, 166, 181, 196].map(yPoints => {
    const y = Math.round(yPoints * scale);
    const p = (y * width + x) * 4;
    const r = data[p], g = data[p + 1], b = data[p + 2];
    return r <= 247 && g <= 250 && b >= 242 && b > r;
  });
}

async function testSuppressionFormulas({page, openFile, saveFile, closeFile}, file, dataFile) {
  const directory = path.dirname(file);
  let view = await openFile(file);
  async function select(kind, name) {
    const entry = view.locator('#tree').getByTitle(kind + ' · ' + name, {exact: true});
    if (await entry.isVisible()) await entry.click();
    else await view.locator('#object-picker').selectOption({label: await entry.getAttribute('aria-label')});
    assert.equal(await view.locator('#properties h3').textContent(), name);
  }
  const summary = () => view.locator('#suppress-summary').textContent();
  const error = () => view.locator('.suppress-error').textContent();
  const formulaBox = () => view.getByLabel('Suppress formula');
  const applyButton = () => view.getByRole('button', {name: 'Apply suppress formula'});

  // Crystal dialect object: invalid edit must keep the original formula and Crystal dialect.
  await select('Text', 'Text9');
  assert.match(await view.locator('.suppress-settings legend').textContent(), /Crystal/);
  assert.equal(await formulaBox().inputValue(), '{product.is_hazardous} <> "1"');
  await require('./delayed-reply.cjs').testLateFormula(view, view.locator('.suppress-settings'),
    'checkSuppress', '{product.is_hazardous} = "1"');
  await formulaBox().fill('{product.is_hazardous} =');
  await applyButton().click();
  await until(async () => /Crystal formula is not valid/i.test(await error()), 'Missing Crystal syntax error');
  assert.equal(await summary(), 'Suppress when (Crystal): {product.is_hazardous} <> "1"');

  // Apply valid Crystal edit, then test another invalid edit and confirm the last valid edit stays.
  await formulaBox().fill('{product.is_hazardous} = "1"');
  await applyButton().click();
  await until(async () => (await summary()) === 'Suppress when (Crystal): {product.is_hazardous} = "1"', 'Valid Crystal edit did not apply');
  assert.equal(await error(), '');
  await formulaBox().fill('PageNumber > 1');
  await applyButton().click();
  await until(async () => /special field pagenumber/i.test(await error()), 'Missing special-field rejection');
  assert.equal(await summary(), 'Suppress when (Crystal): {product.is_hazardous} = "1"');

  // Basic dialect object: invalid edit must keep the original formula and Basic dialect.
  await select('Box', 'Box1');
  assert.match(await view.locator('.suppress-settings legend').textContent(), /Basic/);
  assert.equal(await formulaBox().inputValue(), 'formula = Remainder(RecordNumber, 2) = 0');
  await formulaBox().fill('formula = (');
  await applyButton().click();
  await until(async () => /Basic formula is not valid/i.test(await error()), 'Missing Basic syntax error');
  assert.equal(await summary(), 'Suppress when (Basic): formula = Remainder(RecordNumber, 2) = 0');

  // Apply valid Basic edit, then test an invalid edit and confirm the last valid edit stays.
  await formulaBox().fill('formula = {product.unit_price} > 100');
  await applyButton().click();
  await until(async () => (await summary()) === 'Suppress when (Basic): formula = {product.unit_price} > 100', 'Valid Basic edit did not apply');
  assert.equal(await error(), '');
  await formulaBox().fill('\' commented out');
  await applyButton().click();
  await until(async () => /cannot remove a stored condition/i.test(await error()), 'Missing Basic empty-condition rejection');
  assert.equal(await summary(), 'Suppress when (Basic): formula = {product.unit_price} > 100');

  // Verify both branches in design row preview before saving.
  const warning = view.locator('#sheet .item[title^="Text9 ·"]');
  const band = view.locator('#sheet .box[title="Box1"]');
  for (const [row, hazardVisible, bandVisible] of [
    [{'product.unit_price': 150, 'product.is_hazardous': '0'}, true, false],
    [{'product.unit_price': 50, 'product.is_hazardous': '1'}, false, true]
  ]) {
    await view.locator('#row-preview').click();
    await view.getByLabel('JSON row').fill(JSON.stringify(row));
    await view.getByRole('button', {name: 'Calculate row'}).click();
    await view.getByRole('dialog').waitFor({state: 'detached'});
    assert.equal(await warning.isVisible(), hazardVisible, 'Edited Crystal hazard branch for ' + JSON.stringify(row));
    assert.equal(await band.isVisible(), bandVisible, 'Edited Basic band branch for ' + JSON.stringify(row));
  }
  await view.locator('#design').click();

  await saveFile(file);
  await closeFile(file);

  // Reopen and verify both edited formulas, their original dialects, and printed pages.
  view = await openFile(file);
  const layout = await run('inspect', await fs.readFile(file));
  const objects = layout.sections.flatMap(s => s.objects);
  assert.equal(objects.find(o => o.name === 'Text9').suppressFormula, '{product.is_hazardous} = "1"');
  assert.equal(objects.find(o => o.name === 'Text9').suppressSyntax, 'Crystal');
  assert.equal(objects.find(o => o.name === 'Box1').suppressFormula, 'formula = {product.unit_price} > 100');
  assert.equal(objects.find(o => o.name === 'Box1').suppressSyntax, 'Basic');
  await select('Box', 'Box1');
  assert.equal(await summary(), 'Suppress when (Basic): formula = {product.unit_price} > 100');

  await view.getByRole('button', {name: 'Print preview', exact: true}).click();
  const dialog = view.getByRole('dialog', {name: 'Print preview'});
  await dialog.getByText('Preview data', {exact: true}).click();
  await dialog.getByLabel('JSON preview data').fill(await fs.readFile(dataFile, 'utf8'));
  await dialog.getByRole('button', {name: 'Apply data'}).click();
  const text = dialog.locator('.print-text pre');
  await until(async () => {
    const content = await text.textContent();
    return content.includes('SAFE-D') && content.includes('DESK-A') && content.includes('LAMP-C') && content.includes('CHAIR-B');
  }, 'Missing product rows in suppression print preview');
  assert.equal(await dialog.locator('.print-position').textContent(), 'Page 1 of 1');

  const pdf = path.join(directory, 'VerifiedSuppressionFormulas.pdf');
  await dialog.getByRole('button', {name: 'Save PDF…'}).click();
  const destination = page.locator('.quick-input-widget:visible input').first();
  await until(async () => /\.pdf$/i.test(await destination.inputValue()), 'Missing suggested PDF filename');
  await destination.fill(pdf);
  await destination.press('Enter');
  await until(async () => (await fs.stat(pdf)).size > 1000, 'Missing exported suppression formulas PDF');
  const printed = await run('print-page', await fs.readFile(pdf), 1);
  assert.equal(printed.count, 1);
  assert.equal(printed.text, await text.textContent());
  // Under the edited Crystal rule ({product.is_hazardous} = "1"), DESK-A and LAMP-C show HAZ while SAFE-D and CHAIR-B hide it.
  const lines = printed.text.split(/\r?\n/);
  const rowHasHazard = sku => lines.some(line => line.includes(sku) && line.includes('HAZ'));
  assert.equal(rowHasHazard('SAFE-D'), false, 'SAFE-D should hide HAZ');
  assert.equal(rowHasHazard('DESK-A'), true, 'DESK-A should show HAZ');
  assert.equal(rowHasHazard('LAMP-C'), true, 'LAMP-C should show HAZ');
  assert.equal(rowHasHazard('CHAIR-B'), false, 'CHAIR-B should hide HAZ');
  // Under the edited Basic rule (formula = {product.unit_price} > 100), LAMP-C (40) and CHAIR-B (95) show the shaded band while SAFE-D (250) and DESK-A (180) hide it.
  const shaded = await view.evaluate(bandShadeByRow, printed.image);
  assert.deepEqual(shaded, [false, false, true, true], 'Unexpected shaded rows after Basic suppression edit');

  await dialog.getByRole('button', {name: 'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Installed VS Code edited both Crystal and Basic suppression formulas, kept the last valid rule on invalid edits, and verified both branches in row preview and exported PDF.');
  return pdf;
}
module.exports = {testSuppressionFormulas};
