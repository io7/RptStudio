const assert = require('node:assert/strict');

async function testRowInput(page, view) {
  const input = view.getByLabel('JSON row');
  const calculate = view.getByRole('button', {name:'Calculate row'});
  const limit = 256 * 1024;
  const valid = '{"customer.tier":"Strategic","customer.credit_limit":90000}';
  // A character cap would quietly remove the final X and calculate a different row.
  for (const text of [valid.padEnd(limit) + 'X', '{"customer.name":"' + 'Ø'.repeat(limit / 2) + '"}']) {
    await input.selectText();
    await page.keyboard.insertText(text);
    await calculate.click();
    await view.getByText('Use a preview row of 256 KiB or less.', {exact:true}).waitFor();
    assert.ok(await input.inputValue() === text, 'The full pasted row must remain editable');
  }
  await input.fill(valid.padEnd(limit));
  await calculate.click();
  await view.getByRole('dialog').waitFor({state:'detached'});
}

module.exports = {testRowInput};
