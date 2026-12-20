const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {until} = require('./desktop.cjs');

async function testLegacyFields({page,openFile,closeFile}, workspace) {
  const grouped = path.join(workspace, 'Legacy85Layout.rpt');
  const groupedView = await openFile(grouped);
  assert.equal(await groupedView.locator('.archive-layout').innerText(), '7 areas · 7 sections · 8 objects');
  assert.deepEqual(await groupedView.locator('.archive-sections li').allTextContents(), [
    'PH · Page header · 2 objects · 300 twips',
    'PF · Page footer · Empty (0 objects) · 300 twips',
    'RH · Report header · 1 object · 420 twips',
    'RF · Report footer · 1 object · 300 twips',
    'GH1 · Group header 1 · 1 object · 300 twips',
    'GF1 · Group footer 1 · 1 object · 300 twips',
    'D · Details · 2 objects · 300 twips'
  ]);
  const colors = await groupedView.locator('#sheet').evaluate(sheet =>
    ['.archive-layout', '.archive-sections li', '.archive-fields li', '.archive-fields summary'].map(selector =>
      getComputedStyle(sheet.querySelector(selector)).color));
  for (const color of colors) {
    const [red, green, blue] = color.match(/\d+/g).map(component => {
      const srgb = Number(component) / 255;
      return srgb <= 0.04045 ? srgb / 12.92 : ((srgb + 0.055) / 1.055) ** 2.4;
    });
    const luminance = 0.2126 * red + 0.7152 * green + 0.0722 * blue;
    assert.ok(1.05 / (luminance + 0.05) >= 4.5, color + ' is hard to read on white paper');
  }
  assert.equal(await groupedView.locator('#row-preview').isDisabled(), true);
  assert.deepEqual(await groupedView.locator('.archive-fields li').allTextContents(),
    ['Orders.Customer · Int32', 'Orders.Amount · Number']);
  await closeFile(grouped);
  const original = path.join(workspace,'LegacyFields.rpt');
  const bytes = await fs.readFile(original);
  let view = await openFile(original);
  async function inspect() {
    assert.equal(await view.locator('#row-preview').isDisabled(), true);
    assert.match(await view.locator('.archive-layout').innerText(), /cannot count/);
    assert.equal(await view.locator('.archive-sections').count(), 0);
    await until(() => view.locator('#sheet').evaluate(sheet => {
      const scale = new DOMMatrix(getComputedStyle(sheet).transform).a;
      return scale > 0 && document.querySelector('#sizer').offsetHeight === Math.ceil(sheet.offsetHeight * scale);
    }), 'Legacy sheet did not fit its scroll area');
    const sheet = view.locator('.archive-fields');
    assert.deepEqual(await sheet.locator('li').allTextContents(), ['orders.total · Number','orders.day · Date']);
    const gross = sheet.locator('details').filter({hasText:'@Gross · Number'});
    await gross.locator('summary').click();
    assert.equal((await gross.locator('pre').textContent()).replace(/\r\n/g,'\n'), '// Café €\n{orders.total} * 1.25');
    const title = sheet.locator('details').filter({hasText:'@Title · String'});
    await title.locator('summary').click();
    assert.equal((await title.locator('pre').textContent()).replace(/\r\n/g,'\n'), '// '+ 'x'.repeat(250) +'\n"Café"');
  }
  await inspect();
  await page.getByRole('tab',{name:path.basename(original),selected:true,exact:true})
    .press((process.platform==='darwin'?'Meta':'Control')+'+Shift+s');
  const dialog = page.getByRole('textbox',{name:/Save As/i});
  await until(async () => path.basename(await dialog.inputValue()) === path.basename(original), 'Missing legacy Save As filename');
  const copy = path.join(workspace,'Archive copy.rpt');
  await dialog.fill(copy);
  await dialog.press('Enter');
  await dialog.waitFor({state:'hidden'});
  await until(async () => (await fs.readFile(copy)).equals(bytes), 'The 8.5 copy differs from the input');
  assert.deepEqual(await fs.readFile(original),bytes);
  await closeFile(copy);
  view = await openFile(copy);
  await inspect();
  await closeFile(copy);
  console.log('Installed VS Code inspected both legacy database fields and formula bodies and reopened a byte-identical Save As copy.');
}

async function testUpgradeCopy({page, palette, editor, openFile, closeFile, saveFile}, workspace) {
  const source = path.join(workspace, 'Legacy85Upgrade.rpt');
  const target = path.join(workspace, 'Upgraded orders.rpt');
  const original = await fs.readFile(source);
  const picker = page.locator('.quick-input-widget:visible');
  const input = picker.locator('input:not([type=checkbox])').first();
  const modal = page.locator('.monaco-dialog-box');
  async function review() {
    await palette('RptStudio: Create Editable Copy from Crystal Reports 8.5…');
    await until(async () => path.isAbsolute(await input.inputValue()), 'Missing legacy report picker');
    await input.fill(source);
    await input.press('Enter');
    await modal.waitFor({state:'visible'});
    const text = await modal.innerText();
    assert.match(text, /Schema-7/);
    assert.match(text, /Record Search/);
    assert.match(text, /Group Search/);
  }
  const before = await fs.readdir(workspace);
  await review();
  await modal.getByRole('button', {name:'Cancel'}).click();
  await modal.waitFor({state:'hidden'});
  assert.deepEqual((await fs.readdir(workspace)).sort(), before.sort());
  await review();
  await modal.getByRole('button', {name:/Accept Losses and Choose File/}).click();
  await until(async () => /Legacy85Upgrade-upgraded\.rpt$/.test(await input.inputValue()), 'Missing new report name');
  await input.fill(target);
  await input.press('Enter');
  await page.getByRole('tab', {name:path.basename(target), exact:true, selected:true}).waitFor();
  async function heading(view) {
    await view.locator('#sheet .item[title^="Text3"]').click();
    return view.getByLabel('Label text');
  }
  const view = await editor(path.basename(target));
  const label = await heading(view);
  assert.equal(await label.inputValue(), 'Open orders');
  await label.fill('Updated orders');
  await view.locator('#filename').click();
  await saveFile(target);
  await closeFile(target);
  assert.equal(await (await heading(await openFile(target))).inputValue(), 'Updated orders');
  await closeFile(target);
  assert.deepEqual(await fs.readFile(source), original);
  console.log('Installed VS Code reviewed both omissions, cancelled, created an editable copy and reopened a saved edit.');
}

module.exports = {testLegacyFields, testUpgradeCopy};
