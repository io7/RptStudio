const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

function assertCustomerGroups(text, order) {
  const lines = text.split(/\r?\n/).map(line => line.trim());
  const key = lines.indexOf('Key'), strategic = lines.indexOf('Strategic');
  assert.ok(key >= 0 && strategic >= 0, 'Missing printed group names');
  assert.equal(strategic < key, order === 'Descending');
  function linesInGroup(start, next) {
    return lines.slice(start + 1, next > start ? next : undefined);
  }
  const keyRows = linesInGroup(key, strategic), strategicRows = linesInGroup(strategic, key);
  assert.match(keyRows.join(' '), /\bBirch\b/);
  assert.doesNotMatch(keyRows.join(' '), /\b(?:Alpha|Cedar)\b/);
  assert.ok(keyRows.includes('50.00'), 'Missing Key subtotal');
  assert.match(strategicRows.join(' '), /\bAlpha\b[\s\S]*\bCedar\b/);
  assert.doesNotMatch(strategicRows.join(' '), /\bBirch\b/);
  assert.ok(strategicRows.includes('75.00'), 'Missing Strategic subtotal');
}

async function testInsertGroup({page, openFile, saveFile, closeFile, history}, workspace) {
  const file = path.join(workspace, 'BasicSyntax.rpt');
  const pristine = await fs.readFile(file);
  let view = await openFile(file);
  const toolbar = () => view.getByRole('group',{name:'Report controls'});
  const form = () => view.getByRole('form',{name:'Insert group'});
  const groupTitle = 'Group by customer.tier';
  const inserted = () => view.locator('#tree').getByTitle(groupTitle,{exact:true});
  const caption = 'Balances';

  await toolbar().getByRole('button',{name:'Text',exact:true}).click();
  await view.getByLabel('Report header section',{exact:true}).press('Enter');
  await view.getByLabel('Label text').fill(caption);
  await toolbar().getByRole('button',{name:'Insert group…'}).click();
  await form().getByLabel('Group by').selectOption('customer.tier');
  assert.equal(await form().getByLabel('Order').inputValue(), 'Ascending');
  assert.equal(await form().getByLabel('Sum').inputValue(), '');
  assert.ok(!(await form().getByLabel('Sum').locator('option').allTextContents()).includes('customer.tier'));
  await form().getByRole('button',{name:'Cancel'}).click();
  assert.equal(await inserted().count(), 0);
  assert.equal(await view.getByLabel('Label text').inputValue(), caption);
  await toolbar().getByRole('button',{name:'Insert group…'}).click();
  await form().getByLabel('Group by').selectOption('customer.tier');
  await form().getByLabel('Order').selectOption('Descending');
  // Simulate an outdated field list offering a nonnumeric sum. A rejected write
  // leaves the form open so the user can correct the field without losing edits.
  await form().getByLabel('Sum').evaluate(select => select.add(new Option('customer.tier', 'customer.tier')));
  await form().getByLabel('Sum').selectOption('customer.tier');
  await form().getByRole('button',{name:'Insert',exact:true}).click();
  await until(async () => !!(await view.locator('#notice.error').textContent({timeout:200})),
    'The worker did not report the rejected subtotal field');
  assert.equal(await inserted().count(), 0);
  assert.equal(await form().getByLabel('Order').inputValue(), 'Descending');
  assert.equal(await view.getByLabel('Label text').inputValue(), caption);
  await form().getByLabel('Sum').selectOption('customer.credit_limit');
  await form().getByRole('button',{name:'Insert',exact:true}).click();
  await until(async () => await view.locator('#properties h3').textContent() === groupTitle,
    'The inserted customer group did not receive selection');
  assert.equal(await view.getByRole('radio',{name:'Descending'}).isChecked(), true);
  assert.equal(await form().count(), 0);
  const add = toolbar().getByRole('button',{name:'Insert group…'});
  assert.ok(await add.isEnabled());
  await history('Undo');
  await until(async () => await inserted().count() === 0, 'Undo did not remove the inserted group');
  assert.equal(await view.locator('#tree').getByText(caption,{exact:true}).count(), 1);
  await history('Redo');
  await until(async () => await view.locator('#properties h3').textContent() === groupTitle,
    'Redo did not restore and select the inserted group');
  assert.deepEqual(await fs.readFile(file), pristine);
  await printBalances(false);
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  if (await inserted().isVisible()) await inserted().click();
  else await view.locator('#object-picker').selectOption({label:groupTitle});
  assert.equal(await view.getByRole('radio',{name:'Descending'}).isChecked(), true);
  assert.equal(await view.locator('#tree').getByText(caption,{exact:true}).count(), 1);
  await printBalances(true);
  await toolbar().getByRole('button', {name:'Insert group…'}).click();
  await form().getByLabel('Group by').selectOption('customer.account_code');
  await form().getByLabel('Order').selectOption('Descending');
  await form().getByLabel('Sum').selectOption('customer.credit_limit');
  await form().getByRole('button', {name:'Insert',exact:true}).click();
  const innerTitle = 'Group by customer.account_code';
  const inner = () => view.locator('#tree').getByTitle(innerTitle, {exact:true});
  await until(async () => await view.locator('#properties h3').textContent() === innerTitle, 'The inner group was not selected');
  await history('Undo');
  await until(async () => await inner().count() === 0 && await inserted().count() === 1, 'Undo removed the wrong group');
  await history('Redo');
  await until(async () => await inner().count() === 1, 'Redo did not restore the inner group');
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  assert.equal(await inner().count(), 1);
  await printBalances(true, true);
  await view.locator('#object-picker').selectOption({label:groupTitle});
  const summary = () => view.getByRole('group', {name:'Group summary', exact:true});
  const newField = name => view.locator('#tree').getByTitle('Field · ' + name, {exact:true});
  for (const [fn, field, name] of [['Count','customer.name','GroupSummary1'], ['Average','customer.credit_limit','GroupSummary2']]) {
    await summary().getByLabel('Summary function').selectOption(fn);
    if (fn === 'Average') assert.ok(!(await summary().getByLabel('Summary field').locator('option').allTextContents()).includes('customer.name'));
    await summary().getByLabel('Summary field').selectOption(field);
    await summary().getByRole('button',{name:'Add summary'}).click();
    await until(async () => await newField(name).count() === 1, fn + ' did not appear in the outer group footer');
  }
  await history('Undo');
  await until(async () => await newField('GroupSummary2').count() === 0 && await newField('GroupSummary1').count() === 1, 'Undo removed the wrong summary');
  await history('Redo');
  await until(async () => await newField('GroupSummary2').count() === 1, 'Redo did not restore the average');
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  assert.equal(await newField('GroupSummary1').count(), 1);
  assert.equal(await newField('GroupSummary2').count(), 1);
  await printBalances(true, true, true);
  await closeFile(file);
  console.log('Installed VS Code reopened both native groups and verified their memberships, subtotals, counts and averages in exported PDFs.');

  async function printBalances(exportPdf, nested = false, summaries = false) {
    await view.getByRole('button', {name:'Print preview',exact:true}).click();
    const preview = view.getByRole('dialog',{name:'Print preview'});
    await preview.getByText('Preview data',{exact:true}).click();
    await preview.getByLabel('JSON preview data').fill(await fs.readFile(path.join(workspace,'CustomerGroups.json'),'utf8'));
    await preview.getByRole('button',{name:'Apply data'}).click();
    const printed = preview.locator('.print-text pre');
    await until(async () => (await printed.textContent()).includes('Birch'), 'Missing customer group rows in the printed page');
    const text = await printed.textContent();
    assert.equal(await preview.locator('.print-position').textContent(), 'Page 1 of 1');
    assert.ok(text.includes(caption));
    if (summaries) {
      assert.match(text, /Strategic\s+C03\s+Cedar[\s\S]*?-25\.00\s+A01\s+Alpha[\s\S]*?100\.00\s+75\.00\s+2(?:\.00)?\s+37\.50\s+Key\s+B02\s+Birch[\s\S]*?50\.00\s+50\.00\s+1(?:\.00)?\s+50\.00\s*$/);
    } else if (nested) {
      assert.match(text, /Strategic\s+C03\s+Cedar[\s\S]*?-25\.00\s+A01\s+Alpha[\s\S]*?100\.00\s+75\.00\s+Key\s+B02\s+Birch[\s\S]*?50\.00\s+50\.00\s*$/);
    } else assertCustomerGroups(text, 'Descending');
    if (exportPdf) {
      const output = path.join(workspace, summaries ? 'Customer group summaries.pdf' : nested ? 'Nested customer groups.pdf' : 'BasicSyntax.pdf');
      await preview.getByRole('button',{name:'Save PDF…'}).click();
      const destination = page.locator('.quick-input-widget:visible input').first();
      await until(async () => /\.pdf$/i.test(await destination.inputValue()), 'Missing customer PDF filename');
      await destination.fill(output); await destination.press('Enter');
      await until(async () => (await fs.stat(output)).size > 1000, 'Missing customer PDF');
      assert.equal((await run('print-page',await fs.readFile(output),1)).text, text);
    }
    await preview.getByRole('button',{name:'Return to design'}).press('Enter');
  }
}
module.exports = {testInsertGroup, assertCustomerGroups};
