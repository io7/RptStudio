// Run against the local RptStudio.Web server with node test/workshop-browser.cjs <url>.
const assert = require('node:assert/strict');
const path = require('node:path');
const {chromium} = require('playwright-core');

async function check() {
  const browser = await chromium.launch({executablePath:process.env.CHROMIUM_PATH});
  try {
    for (const child of [false, true]) {
      const page = await browser.newPage({viewport:{width:1440, height:960}});
      page.setDefaultTimeout(8000);
      const file = child ? 'ComponentGallery.rpt' : 'meridian/InvoiceAgingRecordSort.rpt';
      await page.route('**/sample.rpt', route => route.fulfill({path:path.resolve(__dirname, '../../../tests/fixtures', file)}));
      await page.goto(process.argv[2]);
      if (child) await page.locator('#scope').selectOption({label:'Subreport1'});
      await page.locator('#formula-workshop').click();
      const list = page.locator('#script-list');
      const source = page.locator('#script-text');
      const name = page.locator('#script-name');
      const drafts = [['Record selection', '1 > 0'], ['Group selection', '2 > 0'], ['Saved data selection', '3 > 0']];
      if (!child) {
        // Formatting formulas can share a name. Keep their drafts independent.
        drafts.push(['Font_Color (3)', 'crRed'], ['Font_Color (4)', 'crBlue']);
      }
      for (const [label, text] of drafts) {
        await list.selectOption({label});
        await source.fill(text);
      }
      await list.selectOption('new');
      await name.fill('  Harbor  ');
      await source.fill('1 + 3');
      await page.locator('#script-save').click();
      await page.locator('#script-status').filter({hasText:'Saved'}).waitFor();
      assert.equal(await name.inputValue(), 'Harbor');
      assert.equal(await source.inputValue(), '1 + 3');
      assert.equal(await name.getAttribute('readonly'), '');
      for (const [label, text] of drafts) {
        await list.selectOption({label});
        assert.equal(await source.inputValue(), text, label);
      }
      await list.selectOption({label:'Record selection'});
      await page.getByRole('button',{name:'Save and close',exact:true}).click();
      await page.locator('#script-dialog').waitFor({state:'hidden'});
      await page.locator('#save').click();
      await page.locator('#notice').filter({hasText:'Downloaded'}).waitFor();
      await page.locator('#formula-workshop').click();
      await list.selectOption({label:'Record selection'});
      assert.equal(await source.inputValue(), '1 > 0');
      await list.selectOption({label:'Group selection'});
      assert.equal(await source.inputValue(), '');
      await list.selectOption({label:'@Harbor'});
      assert.equal(await source.inputValue(), '1 + 3');
      console.log('PASS Formula drafts and Save copy in ' + (child ? 'the subreport' : 'the main report'));
      await page.close();
    }
  } finally { await browser.close(); }
}
check().catch(error => { console.error(error); process.exitCode = 1; });
