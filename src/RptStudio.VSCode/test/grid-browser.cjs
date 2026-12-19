// Run against the local RptStudio.Web server with node test/grid-browser.cjs <url>.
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
    await page.goto(process.argv[2]);
    const select = title => page.locator('#tree').getByTitle(title,{exact:true}).click();
    const rows = [
      {'Work.Team':'Red','Work.Date':'2026-09-01','Work.Hours':3},
      {'Work.Team':'Red','Work.Date':'2026-09-02','Work.Hours':9}
    ];
    await select('Text · Text1');
    await page.getByLabel('Label text').fill('One\nTwo\nThree');
    await select('Cross-tab · Pivot');
    await page.getByLabel('Row totals').uncheck();
    await page.locator('#properties input[type=file]').setInputFiles({
      name:'work.json', mimeType:'application/json', buffer:Buffer.from(JSON.stringify(rows))
    });
    await page.locator('dialog[open] table, #notice.error').first().waitFor();
    assert.equal(await page.locator('#notice').textContent(), '');
    const dialog = page.locator('dialog[open]');
    assert.deepEqual(await dialog.locator('th').allTextContents(), ['Work.Team','2026-09']);
    assert.deepEqual(await dialog.locator('tr').last().locator('td').allTextContents(), ['Total','12']);
    await dialog.getByRole('button',{name:'Close'}).click();
    await select('Text · Text1');
    assert.equal(await page.getByLabel('Label text').inputValue(), 'One\nTwo\nThree');
    console.log('PASS Preview followed the cross-tab and included pending changes.');
  } finally { await browser.close(); }
}
check().catch(error => { console.error(error); process.exitCode = 1; });
