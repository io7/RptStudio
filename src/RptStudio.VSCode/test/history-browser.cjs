// Run against the local RptStudio.Web server with node test/history-browser.cjs <url>.
const assert = require('node:assert/strict');
const path = require('node:path');
const {chromium} = require('playwright-core');

async function check() {
  const browser = await chromium.launch({executablePath:process.env.CHROMIUM_PATH});
  try {
    const page = await browser.newPage({viewport:{width:1440,height:960}});
    page.setDefaultTimeout(8000);
    const file = path.resolve(__dirname, '../../../tests/fixtures/ComponentGallery.rpt');
    await page.route('**/sample.rpt', route => route.fulfill({path:file}));

    // The two new paragraphs insert records before the selected control.
    // The former ID of the main cross-tab now identifies a line.
    for (const [child, kind, name] of [[false, 'Cross-tab', 'Pivot'], [true, 'Field', 'CustomerCity1']]) {
      await page.goto(process.argv[2]);
      const scope = page.locator('#scope');
      if (child) await scope.selectOption({label:'Subreport1'});
      const select = title => page.locator('#tree').getByTitle(title, {exact:true}).click();
      await select('Text · Text1');
      const originalScope = await scope.inputValue();
      assert.equal(!!originalScope, child);
      const caption = 'First line\nSecond line\nThird line';
      await page.getByLabel('Label text').fill(caption);
      await select(kind + ' · ' + name);
      const current = page.locator('#properties h3');
      assert.equal(await current.textContent(), name);
      await page.locator('#save').click();
      await page.locator('#notice').filter({hasText:'Downloaded'}).waitFor();
      assert.equal(await scope.inputValue(), originalScope);
      assert.equal(await current.textContent(), name, 'Save copy changed the selection');
      await page.locator('#undo').click();
      await page.locator('#redo').click();
      assert.equal(await scope.inputValue(), originalScope);
      assert.equal(await current.textContent(), name, 'Redo changed the selection');
      await select('Text · Text1');
      assert.equal(await page.getByLabel('Label text').inputValue(), caption);
      console.log('PASS Save copy and history kept ' + name + ' selected');
    }
  } finally { await browser.close(); }
}
check().catch(error => { console.error(error); process.exitCode = 1; });
