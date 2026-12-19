// Run against a local RptStudio.Web server with node test/parameter-browser.cjs <url>.
const assert = require('node:assert/strict');
const path = require('node:path');
const {chromium} = require('playwright-core');

async function run() {
  const browser = await chromium.launch({executablePath: process.env.CHROMIUM_PATH});
  const page = await browser.newPage({viewport: {width: 1440, height: 960}});
  page.setDefaultTimeout(8000);
  const blank = path.resolve(__dirname, '../../RptStudio.Core/BlankReport.rpt');
  const fields = page.locator('.parameter-fields');
  const dialog = page.locator('.parameter-dialog');
  const button = (parent, name) => parent.getByRole('button', {name, exact: true});
  const edit = () => button(fields, 'Edit…').click();
  const submit = async () => {
    await button(dialog, 'OK').click();
    await dialog.waitFor({state: 'detached'});
  };
  async function scenario(name, check) {
    try {
      await page.goto(process.argv[2]);
      await page.locator('.parameter-new').click();
      await dialog.getByLabel('Name', {exact: true}).fill('Harbor');
      await dialog.getByLabel('Prompt Text').fill('First');
      await check();
      console.log('PASS', name);
    } catch (error) {
      process.exitCode = 1;
      console.error('FAIL', name, error.message);
    }
  }
  try {
    await page.route('**/sample.rpt', route => route.fulfill({path: blank}));
    await scenario('Modal undo and redo', async () => {
      await submit();
      await edit();
      await dialog.getByLabel('Prompt Text').fill('Second');
      await submit();
      await fields.locator('select').press('Control+z');
      assert.equal(await page.locator('#redo').isDisabled(), true);
      await button(fields, 'Close').click();
      await page.locator('#undo').click();
      await page.locator('.parameter-outline button').first().click();
      assert.match(await fields.locator('.parameter-detail').innerText(), /First/);
      await fields.locator('select').press('Control+y');
      assert.equal(await page.locator('#redo').isEnabled(), true);
    });
    await scenario('External undo during Edit', async () => {
      await submit();
      await edit();
      await dialog.getByLabel('Prompt Text').fill('Second');
      await submit();
      await edit();
      await dialog.getByLabel('Optional Prompt').check();
      // Force the same model change a host can send while a modal is open.
      await page.locator('#undo').evaluate(node => node.click());
      await button(dialog, 'OK').click();
      assert.match(await dialog.locator('.parameter-status').innerText(), /report changed/i);
      await button(dialog, 'Cancel').click();
      assert.match(await fields.locator('.parameter-detail').innerText(), /First/);
      assert.equal(await page.locator('#redo').isEnabled(), true);
    });
    await scenario('Multiline prompt and list values', async () => {
      const values = [['Prompt Text', 'Choose\none'], ['Value 1', 'Port\nNorth'],
        ['Description 1', 'Upper\ndeck'], ['Default Value', 'Port\nNorth'], ['Edit Mask', 'A\nB']];
      await button(dialog, 'Add value').click();
      for (const [label, value] of values) await dialog.getByLabel(label, {exact:true}).fill(value);
      await submit();
      await edit();
      for (const [label, value] of values) assert.equal(await dialog.getByLabel(label, {exact:true}).inputValue(), value, label);
    });
    await scenario('List row commands follow the displayed order', async () => {
      const value = index => dialog.getByLabel('Value ' + index, {exact:true});
      for (const [index, text] of ['North', 'West', 'South'].entries()) {
        await button(dialog, 'Add value').click();
        await value(index + 1).fill(text);
      }
      await button(dialog, 'Move value 2 up').click();
      assert.equal(await value(1).inputValue(), 'West');
      await button(dialog, 'Move value 2 down').click();
      assert.equal(await value(3).inputValue(), 'North');
      await button(dialog, 'Remove value 2').click();
      await submit();
      await edit();
      assert.equal(await value(1).inputValue(), 'West');
      assert.equal(await value(2).inputValue(), 'North');
    });
    await scenario('Equivalent numeric edit', async () => {
      await dialog.locator('.parameter-head select').selectOption('Number');
      await dialog.getByLabel('Min Value').fill('0');
      await dialog.getByLabel('Max Value').fill('100');
      await submit();
      await edit();
      await dialog.getByLabel('Max Value').fill('100.0');
      await submit();
      await button(fields, 'Close').click();
      await page.locator('#undo').click();
      assert.equal(await page.locator('.parameter-outline button:not(.parameter-new)').count(), 0);
    });
    await scenario('Boolean type change', async () => {
      await button(dialog, 'Add value').click();
      await dialog.getByLabel('Value 1', {exact: true}).fill('North');
      await dialog.locator('.parameter-head select').selectOption('Boolean');
      assert.equal(await dialog.getByLabel('Value 1', {exact: true}).inputValue(), '');
      await dialog.getByLabel('Value 1', {exact: true}).selectOption('false');
      await submit();
      await edit();
      assert.equal(await dialog.getByLabel('Value 1', {exact: true}).inputValue(), 'false');
    });
  } finally {
    await browser.close();
  }
}
run().catch(error => { console.error(error); process.exitCode = 1; });
