const assert = require('node:assert/strict');

async function testRowCancellation(view) {
  const preview = view.locator('#row-preview');
  const input = view.getByLabel('JSON row');
  const calculate = view.getByRole('button', {name:'Calculate row'});
  const dialog = view.getByRole('dialog');
  const newer = '{"customer.tier":"Strategic","customer.credit_limit":90000}';
  const older = '{"customer.tier":"Standard","customer.credit_limit":0}';
  await view.locator('#design').click();
  for (const repeat of [false, true]) {
    // Hold the real worker response until after dismissal. The next request runs normally.
    await preview.evaluate(() => {
      const host = globalThis.rptStudioHost;
      const row = host.row;
      host.row = (...args) => {
        host.row = row;
        let release;
        const gate = new Promise(resolve => { release = resolve; });
        const response = Promise.all([row(...args), gate]).then(([result]) => result);
        host.releaseRow = async () => {
          delete host.releaseRow;
          release();
          await response;
        };
        return response;
      };
    });
    await preview.click();
    await input.fill(older);
    await calculate.click();
    assert.equal(await calculate.isDisabled(), true);
    assert.equal(await input.isEditable(), false);
    if (repeat) await input.press('Escape');
    else await dialog.getByRole('button', {name:'Cancel'}).click();
    await dialog.waitFor({state:'detached'});
    if (repeat) {
      await preview.click();
      assert.equal(await input.inputValue(), '{}');
      await input.fill(newer);
      await calculate.click();
      await dialog.waitFor({state:'detached'});
    }
    await preview.evaluate(() => globalThis.rptStudioHost.releaseRow());
    assert.equal(await preview.getAttribute('data-row'), repeat ? newer : null, 'Discard the dismissed result');
    assert.equal(await view.locator('#design').getAttribute('aria-pressed'), String(!repeat));
    if (repeat)
      assert.equal(await view.locator('#sheet .item[title^="DetBasicTierLabel ·"]').textContent(), 'Top tier');
  }
}

module.exports = {testRowCancellation};
