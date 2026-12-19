// Run against a local RptStudio.Web server with node test/formula-browser.cjs <url>.
const assert = require('node:assert/strict');
const path = require('node:path');
const {chromium} = require('playwright-core');

async function run() {
  const browser = await chromium.launch({executablePath:process.env.CHROMIUM_PATH});
  try {
    const page = await browser.newPage({viewport:{width:1440, height:960}});
    page.setDefaultTimeout(10000);
    const report = path.resolve(__dirname, '../../../tests/fixtures/meridian/SuppressionDialects.rpt');
    await page.route('**/sample.rpt', route => route.fulfill({path:report}));
    await page.goto(process.argv[2]);
    const select = () => page.locator('#tree').getByTitle('Text · Text9', {exact:true}).click();
    const field = page.getByLabel('Suppress formula');
    const apply = page.getByRole('button', {name:'Apply suppress formula'});
    const save = page.locator('#save');
    const formula = '{product.is_hazardous} = "1"';
    await select();

    // Delay the request without replacing the result or the downloaded report.
    let release;
    const pending = new Promise(resolve => { release = resolve; });
    await page.route('**/api/check-suppress', async route => {
      await pending;
      await route.continue();
    }, {times:1});
    await field.fill(formula);
    await apply.click();
    try {
      assert.equal(await save.isDisabled(), true, 'Do not save the previous formula during validation');
    } finally {
      release();
    }
    await save.click();
    await page.getByText('Downloaded ReportCustomer-edited.rpt. The edited copy is open.').waitFor();
    await select();
    assert.equal(await field.inputValue(), formula, 'The reopened copy should contain the accepted formula');
    assert.equal(await page.getByRole('button', {name:'Revert formula'}).isDisabled(), true);
    await field.fill('(');
    await apply.click();
    await page.getByText(/Crystal formula is not valid/).waitFor();
    assert.equal(await save.isEnabled(), true, 'An invalid draft must leave the valid copy available');
    console.log('PASS Save copy during formula validation');
  } finally {
    await browser.close();
  }
}

run().catch(error => { console.error(error); process.exitCode = 1; });
