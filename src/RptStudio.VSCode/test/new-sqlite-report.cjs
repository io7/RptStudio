const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');
const {exportPdf} = require('./printing.cjs');

async function testNewSqliteReport({page, palette, editor, history, saveFile, closeFile, openFile}, workspace) {
  const database = path.join(workspace, 'PreviewCustomers.sqlite');
  const before = await fs.readFile(database);
  const file = path.join(workspace, 'Credit review.rpt');
  const picker = page.locator('.quick-input-widget:visible');
  const input = picker.locator('input:not([type=checkbox])').first();
  async function chooseTable() {
    await palette('RptStudio: New Report from SQLite…');
    await until(async () => /^[A-Za-z]:|^\//.test(await input.inputValue()), 'Missing SQLite filename');
    await input.fill(database);
    await input.press('Enter');
    await picker.getByText('customer', {exact:true}).click();
    await picker.getByText('credit_limit', {exact:true}).waitFor();
  }

  await chooseTable();
  await input.press('Escape');
  await picker.waitFor({state:'hidden'});
  await assert.rejects(fs.access(file), {code:'ENOENT'});
  await chooseTable();
  const keep = ['credit_limit', 'name', 'tier'];
  // The fixture has eleven supported columns and one BLOB.
  const rows = picker.locator('.monaco-list-row');
  const fields = await rows.evaluateAll(items => items.map(row => row.getAttribute('aria-label').split(',')[0]));
  assert.equal(fields.length, 11);
  assert.ok(!fields.includes('logo'));
  for (const field of fields) {
    if (!keep.includes(field)) await rows.filter({has:page.getByText(field, {exact:true})}).click();
  }
  await input.press('Enter');
  await until(async () => /Report\.rpt$/i.test(await input.inputValue()), 'Missing report filename');
  await input.fill(file);
  await input.press('Enter');
  let view = await editor(path.basename(file));
  const initial = await run('inspect', await fs.readFile(file));
  assert.deepEqual(initial.databaseFields.sort(), keep.map(field => 'customer.' + field));
  assert.equal(initial.sections.length, 5);
  assert.ok(initial.sections.every(s => s.canInsert && !s.objects.length));

  const tools = view.getByRole('group', {name:'Report controls'});
  for (const [index, field] of ['customer.name', 'customer.credit_limit'].entries()) {
    await tools.getByRole('button', {name:'Field', exact:true}).click();
    await tools.getByLabel('Field source').selectOption(field);
    await view.getByLabel('Details section', {exact:true}).press('Enter');
    await until(async () => await view.locator('#properties h3').textContent() === 'Field' + (index + 1), 'Missing new field');
    if (!await view.getByLabel('Left in twips').isVisible()) await view.getByText('Position and size', {exact:true}).click();
    for (const [label, value] of [['Left', index * 3600], ['Width', 2500]]) {
      const control = view.getByLabel(label + ' in twips');
      await control.fill(String(value));
      await control.press('Tab');
    }
    await view.getByRole('button', {name:'Apply bounds (twips)'}).click();
  }
  await tools.getByRole('button', {name:'Insert group…'}).click();
  const form = view.getByRole('form', {name:'Insert group'});
  await form.getByLabel('Group by').selectOption('customer.tier');
  await form.getByLabel('Sum').selectOption('customer.credit_limit');
  await form.getByRole('button', {name:'Insert', exact:true}).click();
  const group = view.locator('#tree').getByTitle('Group by customer.tier', {exact:true});
  await group.waitFor({state:'attached'});
  await history('Undo');
  await group.waitFor({state:'detached'});
  await history('Redo');
  await group.waitFor({state:'attached'});
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  const saved = await fs.readFile(file);
  const layout = await run('inspect', saved);
  assert.equal(layout.groups[0].field, 'customer.tier');
  const details = layout.sections.find(s => s.name === 'Details');
  assert.deepEqual(details.objects.map(o => [o.bounds.left, o.bounds.width]), [[0,2500],[3600,2500]]);

  await view.getByRole('button', {name:'Print preview', exact:true}).click();
  const preview = view.getByRole('dialog', {name:'Print preview'});
  await preview.getByText('Preview data', {exact:true}).click();
  await preview.getByRole('button', {name:'Refresh from SQLite…'}).click();
  await picker.getByText(path.basename(database), {exact:true}).click();
  await picker.waitFor({state:'hidden'});
  const text = preview.locator('pre');
  await until(async () => (await text.textContent()).trimEnd().endsWith('75.00'), 'Missing SQLite group subtotal');
  const pdf = await exportPdf(preview, picker, path.join(workspace, 'Credit review.pdf'));
  const printed = await run('print-page', pdf, 1);
  assert.equal(printed.count, 1);
  assert.equal(printed.text, await text.textContent());
  assert.match(printed.text, /Key\s+Birch\s+50\.00\s+50\.00\s+Strategic\s+Alpha\s+100\.00\s+Cedar\s+-25\.00\s+75\.00/);
  assert.deepEqual(await fs.readFile(database), before);
  assert.deepEqual(await fs.readFile(file), saved);
  await preview.getByRole('button', {name:'Return to design'}).click();
  await preview.waitFor({state:'detached'});
  await testGroupRanking({view, history, saveFile, closeFile, openFile}, file, layout, database);
  assert.deepEqual(await fs.readFile(database), before);
}

async function testGroupRanking({view, history, saveFile, closeFile, openFile}, file, original, database) {
  const field = 'customer.tier', sum = 'customer.credit_limit';
  const selectGroup = () => view.locator('#object-picker').selectOption({label:'Group by ' + field});
  const button = name => view.getByRole('button', {name, exact:true});
  const dialog = () => view.getByRole('dialog', {name:'Top N or Bottom N of the group on ' + field, exact:true});
  const direction = () => dialog().getByRole('combobox', {name:'Print the groups'});
  const count = () => dialog().getByLabel('Number of groups (N)', {exact:true});
  async function apply() {
    await dialog().getByRole('button', {name:'OK', exact:true}).click();
    await dialog().waitFor({state:'detached'});
  }
  async function ordinary() {
    await button('Rank groups…').waitFor();
    assert.ok(await view.getByRole('radio', {name:'Ascending', exact:true}).isChecked());
    assert.ok(await button('Specified order or formula…').isEnabled());
  }
  async function ranked(order) {
    await view.locator('#properties').getByText('Group order: ' + order, {exact:true}).waitFor();
    assert.ok(await button('Change Top N or Bottom N…').isEnabled());
    assert.equal(await button('Rank groups…').count(), 0);
  }
  async function saveRank(direction, count) {
    await saveFile(file);
    await closeFile(file);
    const bytes = await fs.readFile(file);
    const layout = await run('inspect', bytes);
    const [group] = layout.groups;
    const order = direction + ' ' + count;
    assert.equal(group.order, order);
    assert.equal(group.editableRankCount, count);
    assert.equal(group.canRemoveRank, true);
    assert.equal(group.rankField, undefined);
    assert.ok(!group.canSetOrder && !group.canEditOrder);
    assert.deepEqual(layout.recordSorts, {
      keys:[{kind:'Summary', field, direction:order, rankedBy:'Sum of ' + sum}], unreadable:0
    });
    return bytes;
  }
  async function printed(report, sqlitePath) {
    const result = sqlitePath
      ? await run('print-sqlite', report, {path:sqlitePath, ranges:{}, data:{rows}})
      : await run('print-report', report, {rows});
    assert.deepEqual(result.warnings, []);
    const page = await run('print-page', Buffer.from(result.pdf, 'base64'), 1);
    assert.equal(page.count, 1);
    return page.text.trim().replace(/\s+/g, ' ');
  }

  // Six tiers make the default Top 5 omit one. Gold has the smallest individual credit,
  // but its two rows together outrank Silver, the group with the smallest sum.
  const rows = [['Gold','Ash',12], ['Silver','Elm',18], ['Gold','Oak',13], ['Bronze','Pine',30],
    ['Amber','Fir',22], ['Pearl','Yew',19], ['Jade','Beech',27]]
    .map(([tier, name, credit]) => ({[field]:tier, 'customer.name':name, [sum]:credit}));
  const amber = 'Amber Fir 22.00 22.00', bronze = 'Bronze Pine 30.00 30.00';
  const gold = 'Gold Ash 12.00 Oak 13.00 25.00', jade = 'Jade Beech 27.00 27.00';
  const pearl = 'Pearl Yew 19.00 19.00', silver = 'Silver Elm 18.00 18.00';

  assert.equal(original.groups[0].rankField, sum);
  assert.ok(!original.groups[0].canRemoveRank);
  await selectGroup();
  await ordinary();
  await button('Rank groups…').click();
  assert.equal(await direction().inputValue(), 'Top');
  assert.equal(await count().inputValue(), '5');
  assert.ok((await dialog().innerText()).includes('Sum of ' + sum));
  assert.deepEqual(await direction().locator('option').allTextContents(), ['Top N', 'Bottom N']);
  await apply();
  await ranked('Top 5');
  await history('Undo');
  await ordinary();
  await history('Redo');
  await ranked('Top 5');
  const top = await saveRank('Top', 5);
  assert.equal(await printed(top), [bronze, jade, gold, amber, pearl].join(' '));
  // Refresh replaces the supplied rows. Both SQLite tiers fit, in descending subtotal order.
  assert.equal(await printed(top, database), 'Strategic Alpha 100.00 Cedar -25.00 75.00 Key Birch 50.00 50.00');

  view = await openFile(file);
  await selectGroup();
  await ranked('Top 5');
  await button('Change Top N or Bottom N…').click();
  await direction().selectOption({label:'Bottom N'});
  await count().fill('1');
  await apply();
  await ranked('Bottom 1');
  await history('Undo');
  await ranked('Top 5');
  await history('Redo');
  await ranked('Bottom 1');
  const bottom = await saveRank('Bottom', 1);
  assert.equal(await printed(bottom), silver);

  view = await openFile(file);
  await selectGroup();
  await ranked('Bottom 1');
  await button('Change Top N or Bottom N…').click();
  assert.equal(await direction().inputValue(), 'Bottom');
  assert.equal(await count().inputValue(), '1');
  // Removal must ignore an unfinished edit to the count.
  await count().fill('');
  await direction().selectOption({label:'Remove ranking'});
  assert.ok(!await count().isVisible() || await count().isDisabled());
  await apply();
  await ordinary();
  await history('Undo');
  await ranked('Bottom 1');
  await history('Redo');
  await ordinary();
  await saveFile(file);
  await closeFile(file);
  const restored = await fs.readFile(file);
  const unranked = await run('inspect', restored);
  assert.deepEqual(unranked.groups, original.groups);
  assert.deepEqual(unranked.recordSorts, original.recordSorts);
  assert.equal(await printed(restored), [amber, bronze, gold, jade, pearl, silver].join(' '));
  view = await openFile(file);
  await selectGroup();
  await ordinary();
  await closeFile(file);
  console.log('Installed VS Code ranked a new group by its sum, reopened Bottom 1 and restored all groups after removal.');
}

module.exports = {testNewSqliteReport};
