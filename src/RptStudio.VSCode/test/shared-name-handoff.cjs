'use strict';
// VS Code's half of tools/Test-SharedNameHandoff.ps1. A label called SharedNote sits in the parent
// invoice and in its child report. Visual Studio changes the parent's font, this script changes the
// child's caption, and neither edit may reach the other label.
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {withWorkbench, until} = require('./desktop.cjs');
const {exportPdf} = require('./printing.cjs');

const fixtures = path.resolve(__dirname, '../../../tests/fixtures/meridian');
const SHARED = 'SharedNote';
const CAPTION = 'Shared caption';
const CHILD_CAPTION = 'Child caption only';
// The parent field that Visual Studio adds and the child field added here also share a name.
const FIELD = 'Field1';
const FIELD_BOUNDS = {left: 7000, top: 10, width: 700, height: 200};
// Name, rows, pages and total. The 120 rows fill seven pages in the starting report. Placing a field
// in the child's Details section makes that section 20 twips taller, which adds the eighth.
const INVOICES = [['Empty', 0, 2, ''], ['Two', 2, 3, '$174.75'], ['Many', 120, 8, '$8,340.00']];

const objects = layout => layout.sections.flatMap((section, index) => section.objects.map(o => ({...o, section: index})));
const named = (layout, name) => {
  const matches = objects(layout).filter(o => o.name === name);
  assert.equal(matches.length, 1, 'Expected one object named ' + name);
  return matches[0];
};
const summary = o => ({id: o.id, kind: o.kind, text: o.text, font: o.font, bounds: o.bounds, binding: o.binding, section: o.section});

// Writes the starting report and three invoices: no rows, two rows and one that breaks across pages.
async function prepare(folder) {
  let report = await fs.readFile(path.join(fixtures, 'CustomerStatement.rpt'));
  for (const [scope, section, bounds] of [['', 3, {left: 2100, top: 40, width: 4600, height: 380}],
    ['/1', 1, {left: 1400, top: 20, width: 1500, height: 220}]]) {
    const {revision} = await run('inspect', report);
    report = await run('edit-v1', report, {revision, insert: {scope, section, kind: 'Text', name: SHARED, bounds, text: CAPTION}});
  }
  await fs.writeFile(path.join(folder, 'Start.rpt'), report);
  const invoice = JSON.parse(await fs.readFile(path.join(fixtures, 'InvoiceHandoff.json'), 'utf8'));
  for (const [name, count] of INVOICES) {
    const rows = source => count === 2 ? source : Array.from({length: count}, (_, i) =>
      ({...source[0], 'invoice.invoice_id': 1000 + i, 'invoice.amount_gross': 10 + i}));
    // One row on each line keeps the data readable in both preview panels.
    const list = source => '[\n' + rows(source).map(row => JSON.stringify(row)).join(',\n') + '\n]';
    await fs.writeFile(path.join(folder, name + '.json'), '{"reportDate":' + JSON.stringify(invoice.reportDate) +
      ',\n"parameters":' + JSON.stringify(invoice.parameters) + ',\n"rows":' + list(invoice.rows) +
      ',\n"subreports":{"/1":' + list(invoice.subreports['/1']) + '}}\n');
  }
}

async function edit(folder, input, output) {
  const original = await fs.readFile(input);
  const before = await run('inspect', original);
  assert.equal(before.subreports.length, 1);
  assert.equal(named(before, SHARED).font.size, 14, 'Visual Studio did not save the parent font');
  assert.equal(named(before, FIELD).binding, 'customer.account_code');

  await withWorkbench(input, async ({page, editor, history, palette, report, openFile, closeFile}) => {
    const picker = page.locator('.quick-input-widget:visible');
    const isDirty = file => page.getByRole('tab', {name: path.basename(file), exact: true}).evaluate(tab => tab.classList.contains('dirty'));
    async function select(view, kind, name) {
      const entry = view.locator('#tree').getByTitle(kind + ' · ' + name, {exact: true});
      if (await entry.isVisible()) await entry.click();
      else await view.locator('#object-picker').selectOption({label: await entry.getAttribute('aria-label')});
      await until(async () => await view.locator('#properties h3').textContent() === name, name + ' was not selected');
    }
    async function checkNote(view, caption, size) {
      await select(view, 'Text', SHARED);
      assert.equal(await view.getByLabel('Label text').inputValue(), caption);
      assert.equal(await view.getByLabel('Font family').inputValue(), 'Arial');
      assert.equal(Number(await view.getByLabel('Size in points').inputValue()), size);
    }
    async function openChild(view) {
      await select(view, 'Subreport', 'Subreport1');
      await view.getByRole('button', {name: 'Open subreport', exact: true}).click();
      await until(async () => await view.locator('#scope').inputValue() === '/1', 'The child report did not open');
    }
    async function saveAs(source, target) {
      await page.getByRole('tab', {name: path.basename(source), exact: true}).click();
      await page.keyboard.press((process.platform === 'darwin' ? 'Meta' : 'Control') + '+Shift+s');
      const name = page.getByRole('textbox', {name: /Save As/i});
      await until(async () => path.basename(await name.inputValue()) === path.basename(source), 'Save As did not suggest the source filename');
      await name.fill(target);
      await name.press('Enter');
      await name.waitFor({state: 'hidden'});
      await until(() => fs.access(target).then(() => true), 'Save As did not write ' + path.basename(target));
      await page.getByRole('tab', {name: path.basename(target), exact: true, selected: true}).waitFor();
    }

    let view = await editor(path.basename(report));
    await checkNote(view, CAPTION, 14);
    await openChild(view);
    await checkNote(view, CAPTION, 10);
    await view.getByLabel('Label text').fill(CHILD_CAPTION);
    await view.locator('#filename').click();
    await until(() => isDirty(report), 'The child caption did not mark the report dirty');

    const toolbar = view.getByRole('group', {name: 'Report controls'});
    await toolbar.getByRole('button', {name: 'Field', exact: true}).click();
    await toolbar.getByLabel('Field source').selectOption('payment_status.code');
    await view.getByLabel('Details section', {exact: true}).press('Enter');
    const heading = view.locator('#properties h3');
    const entry = view.locator('#tree').getByTitle('Field · ' + FIELD, {exact: true});
    await until(async () => await heading.textContent() === FIELD, 'The child field was not placed');
    await history('Undo');
    await until(async () => await entry.count() === 0, 'Undo did not remove the child field');
    await checkNote(view, CHILD_CAPTION, 10);
    await history('Redo');
    await until(async () => await entry.count() === 1, 'Redo did not restore the child field');
    await select(view, 'Field', FIELD);
    if (!await view.getByLabel('Left in twips').isVisible()) await view.getByText('Position and size', {exact: true}).click();
    for (const [label, value] of [['Left', FIELD_BOUNDS.left], ['Top', FIELD_BOUNDS.top], ['Width', FIELD_BOUNDS.width], ['Height', FIELD_BOUNDS.height]])
      await view.getByLabel(label + ' in twips').fill(String(value));
    await view.getByRole('button', {name: 'Apply bounds (twips)'}).click();

    // The file cannot be written. The last valid report stays on disk and the edits stay in the editor.
    await fs.chmod(report, 0o444);
    try {
      await page.getByRole('tab', {name: path.basename(report), exact: true}).click();
      await page.keyboard.press((process.platform === 'darwin' ? 'Meta' : 'Control') + '+s');
      await page.locator('.notifications-toasts').getByText(/EACCES|EPERM|permission|not permitted/i).first().waitFor();
      assert.equal(await isDirty(report), true, 'The failed save marked the report clean');
      assert.deepEqual(await fs.readFile(report), original);
    } finally { await fs.chmod(report, 0o644); }
    await palette('Notifications: Clear All Notifications');
    const copy = path.join(path.dirname(report), 'Shared names from VS Code.rpt');
    await saveAs(report, copy);
    assert.deepEqual(await fs.readFile(report), original, 'Save As changed the report from Visual Studio');
    await closeFile(copy);

    const saved = await fs.readFile(copy);
    const after = await run('inspect', saved);
    const [child, previousChild] = [after.subreports[0].layout, before.subreports[0].layout];
    // Every parent object is as Visual Studio left it. The child has one new caption and one new field.
    assert.deepEqual(objects(after).map(summary), objects(before).map(summary));
    assert.deepEqual(objects(child).filter(o => o.name !== FIELD).map(o => ({...summary(o), id: o.name})),
      objects(previousChild).map(o => ({...summary(o), id: o.name, text: o.name === SHARED ? CHILD_CAPTION : o.text})));
    const field = named(child, FIELD);
    assert.equal(field.binding, 'payment_status.code');
    assert.equal(child.sections[field.section].name, 'Details');
    for (const [key, value] of Object.entries(FIELD_BOUNDS)) assert.equal(field.bounds[key], value);

    view = await openFile(copy);
    await checkNote(view, CAPTION, 14);
    await openChild(view);
    await checkNote(view, CHILD_CAPTION, 10);
    const unedited = path.join(path.dirname(report), 'No edits.rpt');
    await saveAs(copy, unedited);
    assert.deepEqual(await fs.readFile(unedited), saved, 'Saving without edits changed the report');

    view = await editor(path.basename(unedited));
    await view.locator('#scope').selectOption({label: 'Main report'});
    await view.getByRole('button', {name: 'Print preview', exact: true}).click();
    const preview = view.getByRole('dialog', {name: 'Print preview'});
    const json = preview.getByLabel('JSON preview data');
    const message = preview.locator('.print-message'), position = preview.locator('.print-position'), text = preview.locator('.print-text pre');
    await until(async () => (await message.textContent()).includes("Supply 'Customer'") && await json.isVisible(), 'Missing Customer prompt');
    for (const [name, , count, total] of INVOICES) {
      await json.fill(await fs.readFile(path.join(folder, name + '.json'), 'utf8'));
      await preview.getByRole('button', {name: 'Apply data', exact: true}).click();
      await until(async () => await position.textContent() === 'Page 1 of ' + count, name + ' did not print ' + count + ' pages');
      assert.equal(await message.textContent(), '');
      const pages = [await text.textContent()];
      for (let number = 2; number <= count; number++) {
        await preview.getByRole('button', {name: 'Next page'}).click();
        await until(async () => await position.textContent() === 'Page ' + number + ' of ' + count, 'Page ' + number + ' did not open');
        pages.push(await text.textContent());
      }
      // The parent label prints once on page 1. The child label prints once on a later page.
      const times = (page, caption) => page.split(caption).length - 1;
      const rest = pages.slice(1).join('\n');
      assert.deepEqual([times(pages[0], CAPTION), times(pages[0], CHILD_CAPTION)], [1, 0], name + ' has the wrong parent caption');
      assert.deepEqual([times(rest, CAPTION), times(rest, CHILD_CAPTION)], [0, 1], name + ' has the wrong child caption');
      assert.ok(pages.at(-1).includes(total));
      const pdf = await exportPdf(preview, picker, path.join(path.dirname(report), name + '.pdf'));
      for (let number = 1; number <= count; number++) {
        const exported = await run('print-page', pdf, number);
        assert.deepEqual([exported.count, exported.text], [count, pages[number - 1]]);
      }
      await fs.writeFile(path.join(folder, 'VS Code ' + name + '.pdf'), pdf);
    }
    await preview.getByRole('button', {name: 'Return to design'}).press('Enter');
    await closeFile(unedited);
    await fs.writeFile(output, saved);
  });
  assert.deepEqual(await fs.readFile(input), original);
  console.log('VS Code changed only the child label, kept the last valid file after a failed save and printed all three invoices.');
}

const [mode, folder, ...files] = process.argv.slice(2);
const work = mode === 'prepare' && files.length === 0 ? prepare : mode === 'edit' && files.length === 2 ? edit : undefined;
if (!folder || !work) {
  console.error('Usage: node test/shared-name-handoff.cjs prepare <folder>\n       node test/shared-name-handoff.cjs edit <folder> <input.rpt> <output.rpt>');
  process.exitCode = 2;
} else work(path.resolve(folder), ...files.map(file => path.resolve(file))).catch(error => {
  console.error(error);
  process.exitCode = 1;
});
