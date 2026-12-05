const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {until} = require('./desktop.cjs');

async function testLegacyFields({page,openFile,closeFile}, workspace) {
  const original = path.join(workspace,'LegacyFields.rpt');
  const bytes = await fs.readFile(original);
  let view = await openFile(original);
  async function inspect() {
    assert.equal(await view.locator('#row-preview').isDisabled(), true);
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

module.exports = {testLegacyFields};
