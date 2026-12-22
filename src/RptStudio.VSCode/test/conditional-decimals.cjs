const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

const expectedStyles = [
  'System Default Number Format',
  '-1,123.00',
  '-1123',
  '-1,123',
  '-1123.00',
  '-1123.0000',
  '-1,123.0000',
  '(1123)',
  '(1,123)',
  '(1123.00)',
  '(1,123.00)',
  '(1123.0000)',
  '(1,123.0000)'
];

module.exports = async function testConditionalDecimals({page, openFile, closeFile, saveFile, history}, workspace) {
  const file = path.join(workspace, 'Customer decimal places.rpt');
  await fs.copyFile(path.join(workspace, 'BasicSyntax.rpt'), file);
  let view = await openFile(file);
  const format = () => view.getByRole('dialog', {name: 'Format Editor', exact: true});
  const custom = () => view.getByRole('dialog', {name: 'Custom Style', exact: true});
  const formula = () => view.getByRole('dialog', {name: 'Decimals formula', exact: true});
  const roundingFormula = () => view.getByRole('dialog', {name: 'Rounding formula', exact: true});
  const currencyTypeFormula = () => view.getByRole('dialog', {name: 'Currency symbol type formula', exact: true});
  const currencyPositionFormula = () => view.getByRole('dialog', {name: 'Currency symbol position formula', exact: true});
  const currencySymbolFormula = () => view.getByRole('dialog', {name: 'Currency symbol formula', exact: true});
  const warning = () => view.getByRole('dialog', {name: 'Warning!', exact: true});
  const stylePicker = () => format().getByRole('tabpanel', {name: 'Number', exact: true}).getByRole('listbox', {name: 'Style', exact: true});
  const sample = () => format().locator('#format-number-sample');
  const action = (dialog, label) => dialog.getByRole('button', {name: label, exact: true}).click();
  const source = 'If CurrentFieldValue < 0 Then\n Formula = 3\nElse\n Formula = 1\nEnd If';
  const roundingSource = 'If CurrentFieldValue < 0 Then 1 Else 0';
  const currencyTypeSource = 'If CurrentFieldValue < 0 Then crFloatingCurrencySymbol Else crNoCurrencySymbol';
  const currencyPositionSource = 'If CurrentFieldValue < 0 Then crTrailingCurrencyOutsideNegative Else crLeadingCurrencyOutsideNegative';
  const currencySymbolSource = 'If CurrentFieldValue < 0 Then " kr" Else DefaultAttribute';
  const tab = page.getByRole('tab', {name: path.basename(file), exact: true});
  const dirty = () => tab.evaluate(item => item.classList.contains('dirty'));

  // The workbench changes the dirty flag before the designer finishes a history step.
  async function changeStyle(command, expectedDirty) {
    const field = await view.getByRole('button', {name: 'Select DetCreditLimit', exact: true}).elementHandle();
    try {
      await history(command);
      await until(() => field.evaluate(node => !node.isConnected), command + ' did not redraw DetCreditLimit');
      await until(async () => await dirty() === expectedDirty,
        command + ' left the report tab ' + (expectedDirty ? 'clean' : 'dirty'));
    } finally {
      await field.dispose();
    }
  }

  async function openFormat(name = 'DetCreditLimit') {
    await view.getByRole('button', {name: 'Select ' + name, exact: true}).click({button: 'right'});
    await view.getByRole('menuitem', {name: 'Format Object', exact: true}).click();
    await format().waitFor();
  }
  async function openCustom() {
    await openFormat('DetCreditLimit');
    assert.equal(await format().getByRole('tab', {name: 'Number', exact: true}).getAttribute('aria-selected'), 'true');
    await action(format(), 'Customize…');
    await custom().waitFor();
  }
  async function setRule() {
    await action(custom(), 'Add Decimals formula');
    await formula().getByLabel('Syntax').selectOption('Basic');
    await formula().getByRole('textbox', {name: 'Decimals formula'}).fill(source);
    await action(formula(), 'Check');
    await formula().getByText('Formula checked.', {exact: true}).waitFor();
    await action(formula(), 'OK');
    await custom().getByRole('button', {name: 'Edit Decimals formula'}).waitFor();
    await action(custom(), 'Add Rounding formula');
    await roundingFormula().getByRole('textbox', {name: 'Rounding formula'}).fill(roundingSource);
    await action(roundingFormula(), 'Check');
    await roundingFormula().getByText('Formula checked.', {exact: true}).waitFor();
    await action(roundingFormula(), 'OK');
    await custom().getByRole('button', {name: 'Edit Rounding formula'}).waitFor();
    await action(custom(), 'Add Currency symbol type formula');
    await currencyTypeFormula().getByRole('textbox', {name: 'Currency symbol type formula'}).fill(currencyTypeSource);
    await action(currencyTypeFormula(), 'Check');
    await currencyTypeFormula().getByText('Formula checked.', {exact: true}).waitFor();
    await action(currencyTypeFormula(), 'OK');
    await custom().getByRole('button', {name: 'Edit Currency symbol type formula'}).waitFor();
    await action(custom(), 'Add Currency symbol position formula');
    await currencyPositionFormula().getByRole('textbox', {name: 'Currency symbol position formula'}).fill(currencyPositionSource);
    await action(currencyPositionFormula(), 'Check');
    await currencyPositionFormula().getByText('Formula checked.', {exact: true}).waitFor();
    await action(currencyPositionFormula(), 'OK');
    await custom().getByRole('button', {name: 'Edit Currency symbol position formula'}).waitFor();
    await action(custom(), 'Add Currency symbol formula');
    await currencySymbolFormula().getByRole('textbox', {name: 'Currency symbol formula'}).fill(currencySymbolSource);
    await action(currencySymbolFormula(), 'Check');
    await currencySymbolFormula().getByText('Formula checked.', {exact: true}).waitFor();
    await action(currencySymbolFormula(), 'OK');
    await custom().getByRole('button', {name: 'Edit Currency symbol formula'}).waitFor();
  }

  // Non-numeric fields keep Common as the default tab and do not expose a Number style picker.
  await openFormat('DetName');
  assert.equal(await format().getByRole('tab', {name: 'Common', exact: true}).getAttribute('aria-selected'), 'true');
  assert.equal(await format().locator('#format-number-style').count(), 0);
  await action(format(), 'Cancel');

  // Numeric fields open on Number with exact native styles, live sample, and no-op Customize -> OK.
  await openFormat('DetCreditLimit');
  assert.equal(await format().getByRole('tab', {name: 'Number', exact: true}).getAttribute('aria-selected'), 'true');
  const labels = await stylePicker().locator('option').allTextContents();
  assert.deepEqual(labels, expectedStyles);
  assert.equal(await stylePicker().inputValue(), 'system');
  assert.equal(await sample().textContent(), '-55,555.56');
  await action(format(), 'Customize…');
  await action(custom(), 'OK');
  assert.deepEqual(await stylePicker().locator('option').allTextContents(), expectedStyles);
  assert.equal(await stylePicker().inputValue(), 'system');
  await action(format(), 'OK');
  assert.equal(await dirty(), false);

  // Non-default preset updates sample live and honors Cancel cleanly.
  await openFormat('DetCreditLimit');
  await stylePicker().selectOption({label: '(1,123.0000)'});
  assert.equal(await sample().textContent(), '(55,555.5556)');
  await action(format(), 'Cancel');
  assert.equal(await dirty(), false);

  await openCustom();
  await setRule();
  await action(custom(), 'Cancel');
  await action(format(), 'Customize…');
  await custom().getByRole('button', {name: 'Add Decimals formula'}).waitFor();
  await setRule();
  await action(custom(), 'OK');
  assert.deepEqual(await stylePicker().locator('option').allTextContents(), [...expectedStyles, 'Custom Style']);
  assert.equal(await stylePicker().inputValue(), 'custom');
  await action(format(), 'Cancel');
  assert.equal(await dirty(), false);

  await openCustom();
  await setRule();
  await action(custom(), 'OK');
  assert.equal(await stylePicker().inputValue(), 'custom');
  await action(format(), 'OK');
  await format().waitFor({state: 'hidden'});
  await until(dirty, 'accepted one conditional numeric format');
  await changeStyle('Undo', false);
  await openFormat();
  assert.equal(await stylePicker().inputValue(), 'system');
  await action(format(), 'Cancel');
  await changeStyle('Redo', true);
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  await openFormat('DetCreditLimit');
  assert.equal(await format().getByRole('tab', {name: 'Number', exact: true}).getAttribute('aria-selected'), 'true');
  assert.deepEqual(await stylePicker().locator('option').allTextContents(), [...expectedStyles, 'Custom Style']);
  assert.equal(await stylePicker().inputValue(), 'custom');
  await action(format(), 'Customize…');
  await action(custom(), 'Edit Decimals formula');
  assert.equal(await formula().getByLabel('Syntax').inputValue(), 'Basic');
  assert.equal(await formula().getByRole('textbox', {name: 'Decimals formula'}).inputValue(), source);
  await action(formula(), 'Cancel');
  await action(custom(), 'Edit Rounding formula');
  assert.equal(await roundingFormula().getByLabel('Syntax').inputValue(), 'Crystal');
  assert.equal(await roundingFormula().getByRole('textbox', {name: 'Rounding formula'}).inputValue(), roundingSource);
  await action(roundingFormula(), 'Cancel');
  await action(custom(), 'Edit Currency symbol type formula');
  assert.equal(await currencyTypeFormula().getByLabel('Syntax').inputValue(), 'Crystal');
  assert.equal(await currencyTypeFormula().getByRole('textbox', {name: 'Currency symbol type formula'}).inputValue(), currencyTypeSource);
  await action(currencyTypeFormula(), 'Cancel');
  await action(custom(), 'Edit Currency symbol position formula');
  assert.equal(await currencyPositionFormula().getByLabel('Syntax').inputValue(), 'Crystal');
  assert.equal(await currencyPositionFormula().getByRole('textbox', {name: 'Currency symbol position formula'}).inputValue(), currencyPositionSource);
  await action(currencyPositionFormula(), 'Cancel');
  await action(custom(), 'Edit Currency symbol formula');
  assert.equal(await currencySymbolFormula().getByLabel('Syntax').inputValue(), 'Crystal');
  assert.equal(await currencySymbolFormula().getByRole('textbox', {name: 'Currency symbol formula'}).inputValue(), currencySymbolSource);
  await action(currencySymbolFormula(), 'Cancel'); await action(custom(), 'Cancel'); await action(format(), 'Cancel');

  // An earlier test saves groups by tier and account code in this workspace file.
  const groups = {'customer.tier': null, 'customer.account_code': null};
  const rows = [{'customer.name': 'Aster', 'customer.credit_limit': 124.3489, ...groups}, {'customer.name': 'Birch', 'customer.credit_limit': -243.3218, ...groups}];
  await view.getByRole('button', {name: 'Print preview', exact: true}).click();
  const print = view.getByRole('dialog', {name: 'Print preview'});
  await until(async () => /^Page 1 of/.test(await print.locator('.print-position').textContent()), 'customer numeric print preview');
  await print.getByText('Preview data', {exact: true}).click();
  await print.getByLabel('JSON preview data').fill(JSON.stringify({rows}));
  await action(print, 'Apply data');
  await until(async () => (await print.locator('pre').textContent()).includes('-243.300 kr'), 'negative amount rounded to tenths with three decimal places and trailing currency symbol');
  const visible = await print.locator('pre').textContent();
  assert.match(visible, /124\.0(?!\d)/);
  const saved = await fs.readFile(file);
  const printed = await run('print-report', saved, {rows});
  assert.deepEqual(printed.warnings, []);
  assert.equal((await run('print-page', Buffer.from(printed.pdf, 'base64'), 1)).text, visible);
  await action(print, 'Return to design');

  // Selecting a preset over a conditional formula prompts before deleting it, then roundtrips the preset + Rounding.
  await openFormat('DetCreditLimit');
  await stylePicker().selectOption({label: '(1,123.0000)'});
  assert.equal(await sample().textContent(), '(55,555.5556)');
  await action(format(), 'OK');
  await warning().waitFor();
  assert.equal(await warning().locator('.warning-message').textContent(),
    'A new format without formulas was selected.  This will delete your previous formulas.');
  await action(warning(), 'Cancel');
  await warning().waitFor({state: 'detached'});
  assert.equal(await format().isVisible(), true);
  assert.equal(await stylePicker().inputValue(), 'parens-grouped-4');
  await action(format(), 'OK');
  await warning().waitFor();
  await action(warning(), 'OK');
  await format().waitFor({state: 'detached'});
  await until(dirty, 'accepted preset replacement after warning');
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  await openFormat('DetCreditLimit');
  assert.deepEqual(await stylePicker().locator('option').allTextContents(), expectedStyles);
  assert.equal(await stylePicker().inputValue(), 'parens-grouped-4');
  assert.equal(await sample().textContent(), '(55,555.5556)');
  await action(format(), 'Customize…');
  await custom().getByRole('button', {name: 'Add Decimals formula'}).waitFor();
  await custom().getByRole('button', {name: 'Add Rounding formula'}).waitFor();
  await custom().getByRole('button', {name: 'Add Currency symbol type formula'}).waitFor();
  await custom().getByRole('button', {name: 'Add Currency symbol position formula'}).waitFor();
  await custom().getByRole('button', {name: 'Add Currency symbol formula'}).waitFor();
  assert.equal(await custom().getByLabel('Decimals', {exact: true}).inputValue(), '4');
  assert.equal(await custom().getByLabel('Rounding', {exact: true}).inputValue(), '7');
  await action(custom(), 'Cancel');
  await action(format(), 'Cancel');
  await closeFile(file);
};
