const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until, withWorkbench} = require('./desktop.cjs');

async function ensureOutlineVisible(page, palette, view) {
  const tree = view.locator('#tree');
  if (await tree.isVisible()) return;
  await page.evaluate(() => window.resizeTo(1360, 900)).catch(() => {});
  const activeTab = page.getByRole('tab', {selected: true}).last();
  await activeTab.focus();
  if (await page.locator('.part.sidebar').isVisible().catch(() => false)) {
    await page.keyboard.press((process.platform === 'darwin' ? 'Meta' : 'Control') + '+b');
  }
  if (await page.locator('.part.auxiliarybar').isVisible().catch(() => false)) {
    await activeTab.focus();
    await palette('View: Toggle Secondary Side Bar Visibility').catch(() => {});
  }
  await until(() => tree.isVisible(), 'Report outline remained hidden after widening the window', 15000);
}

async function testDatabaseFields({page, palette, openFile, closeFile, saveFile, history}, workspace) {
  const source = path.join(workspace, 'CustomerStatement.rpt');
  const file = path.join(workspace, 'DatabaseFieldsOutline.rpt');
  const original = await fs.readFile(source);
  await fs.copyFile(source, file);

  let view = await openFile(file);
  await ensureOutlineVisible(page, palette, view);

  const tab = page.getByRole('tab', {name: path.basename(file), exact: true});
  const isDirty = () => tab.evaluate(node => node.classList.contains('dirty'));
  const toolbar = view.getByRole('group', {name: 'Report controls'});
  const fieldButton = toolbar.getByRole('button', {name: 'Field', exact: true});
  const selectButton = toolbar.getByRole('button', {name: 'Select', exact: true});
  const picker = toolbar.getByLabel('Field source');
  const tree = view.locator('#tree');
  const dbBranch = tree.locator('.database-outline');

  // Root Database Fields branch exists near Parameter Fields and starts collapsed.
  assert.equal(await dbBranch.count(), 1);
  assert.equal(await dbBranch.evaluate(el => el.open), false);
  assert.equal(await dbBranch.evaluate(el => el.nextElementSibling?.classList.contains('parameter-outline')), true);
  assert.equal(await isDirty(), false, 'Opening the report marked it dirty');

  // Preserve current section/group selection and parameter nodes when browsing/arming Database Fields.
  const groupNode = tree.getByTitle('Group by customer.customer_id', {exact: true});
  await groupNode.click();
  await until(async () => (await view.locator('#properties h3').textContent())?.includes('customer.customer_id'),
    'Selecting the group did not update Object properties');
  const propertiesHeadingBefore = await view.locator('#properties h3').textContent();
  assert.equal(await tree.locator('.parameter-outline').count(), 1);

  // Expand Database Fields and verify multi-table grouping starts collapsed per table.
  await dbBranch.locator('> summary').click();
  assert.equal(await dbBranch.evaluate(el => el.open), true);
  const tableSummaries = await dbBranch.locator('.database-table > summary').allTextContents();
  assert.ok(tableSummaries.some(t => t.startsWith('city')) && tableSummaries.some(t => t.startsWith('province')),
    'Expected multi-table grouping in Database Fields: ' + JSON.stringify(tableSummaries));
  assert.equal(await dbBranch.locator('.database-table[open]').count(), 0,
    'Multi-table groups should start collapsed');
  assert.equal(await isDirty(), false, 'Expanding Database Fields dirtied the report');

  // Click a same-suffix leaf (city.name), verify visible picker, preserved selection, clean doc, then cancel with Escape.
  const cityTable = dbBranch.locator('.database-table').filter({has: view.locator('> summary', {hasText: /^city\d+$/})});
  await cityTable.locator('> summary').click();
  const cityNameLeaf = cityTable.getByRole('button', {name: 'city.name', exact: true});
  await cityNameLeaf.click();
  await until(async () => await picker.isVisible() && await picker.inputValue() === 'city.name',
    'Clicking city.name did not arm the Field tool with city.name');
  assert.equal(await fieldButton.getAttribute('aria-pressed'), 'true');
  assert.equal(await cityNameLeaf.getAttribute('aria-pressed'), 'true');
  assert.equal(await view.locator('#properties h3').textContent(), propertiesHeadingBefore);
  assert.equal(await isDirty(), false, 'Arming a database field dirtied the report');

  await picker.press('Escape');
  await until(async () => !await picker.isVisible() && await selectButton.getAttribute('aria-pressed') === 'true',
    'Escape did not cancel the armed Field tool');
  assert.equal(await cityNameLeaf.getAttribute('aria-pressed'), 'false');
  assert.equal(await isDirty(), false, 'Cancelling an armed database field dirtied the report');

  // Activate a non-first same-suffix field (province.name) with keyboard Enter, verify exact binding and clean doc.
  await cityTable.locator('> summary').click();
  const provinceTable = dbBranch.locator('.database-table').filter({has: view.locator('> summary', {hasText: /^province\d+$/})});
  await provinceTable.locator('> summary').click();
  const provinceNameLeaf = provinceTable.getByRole('button', {name: 'province.name', exact: true});
  await provinceNameLeaf.focus();
  await provinceNameLeaf.press('Enter');
  await until(async () => await picker.isVisible() && await picker.inputValue() === 'province.name',
    'Keyboard Enter on province.name did not arm the Field tool with exact source province.name');
  assert.equal(await provinceNameLeaf.getAttribute('aria-pressed'), 'true');
  assert.equal(await cityTable.locator('[data-source="city.name"]').getAttribute('aria-pressed'), 'false');
  assert.equal(await isDirty(), false, 'Keyboard activation dirtied the report before placement');

  // Verify table rows stay single-line without horizontal overflow at normal and narrow outline widths.
  const checkTableLayout = () => dbBranch.evaluate(el => [...el.querySelectorAll('.database-table > summary')]
    .some(s => s.scrollWidth > s.clientWidth + 1 || s.getBoundingClientRect().height > 34));
  assert.equal(await checkTableLayout(), false, 'Long table summaries wrapped or overflowed at normal width');
  await page.evaluate(() => window.resizeTo(1060, 900)).catch(() => {});
  await until(() => tree.isVisible(), 'Outline disappeared at narrow desktop width', 5000);
  assert.equal(await checkTableLayout(), false, 'Long table summaries wrapped or overflowed at narrow width');
  await page.evaluate(() => window.resizeTo(1360, 900)).catch(() => {});

  if (process.env.RPTSTUDIO_DB_FIELDS_SCREENSHOT) {
    await dbBranch.locator('> summary').scrollIntoViewIfNeeded();
    await fs.mkdir(path.dirname(process.env.RPTSTUDIO_DB_FIELDS_SCREENSHOT), {recursive: true});
    await page.screenshot({path: process.env.RPTSTUDIO_DB_FIELDS_SCREENSHOT});
  }

  // Click a section to place province.name, verify dirty state, exact binding, undo, and redo.
  const detailsBand = view.locator('#sheet .band[data-section="Details"]').first();
  await detailsBand.click({position: {x: 18, y: 4}});
  await until(isDirty, 'Placing the field did not mark the report dirty');
  await until(async () => (await view.locator('#properties').innerText()).includes('province.name'),
    'Placed field did not keep exact binding province.name');
  const placedMainName = await view.locator('#properties h3').textContent();
  assert.equal(await picker.isVisible(), false, 'Field picker remained open after placement');

  await history('Undo');
  await until(async () => !await isDirty(), 'Undo did not return the report to clean after removing the placed field');
  await history('Redo');
  await until(async () => await isDirty() && await view.locator('#properties h3').textContent() === placedMainName,
    'Redo did not restore the placed province.name field');

  // Subreport scope: switch to OpenInvoicesSub, verify only its tables appear, no stale selection, arm and place payment_status.name.
  const scopeSelect = view.locator('#scope');
  await scopeSelect.selectOption('/1');
  await until(async () => await dbBranch.count() === 1 && !(await dbBranch.evaluate(el => el.open)),
    'Subreport did not show a fresh collapsed Database Fields branch');
  assert.equal(await picker.isVisible(), false, 'Switching to subreport left the Field tool armed');
  await dbBranch.locator('> summary').click();
  const subTables = await dbBranch.locator('.database-table > summary').allTextContents();
  assert.ok(subTables.some(t => t.startsWith('invoice')) && subTables.some(t => t.startsWith('payment_status')),
    'Unexpected subreport tables: ' + JSON.stringify(subTables));
  assert.equal(subTables.some(t => t.startsWith('province') || t.startsWith('city')), false,
    'Main report tables leaked into subreport outline: ' + JSON.stringify(subTables));

  const statusTable = dbBranch.locator('.database-table').filter({has: view.locator('> summary', {hasText: /^payment_status\d+$/})});
  await statusTable.locator('> summary').click();
  await statusTable.getByRole('button', {name: 'payment_status.name', exact: true}).click();
  await until(async () => await picker.isVisible() && await picker.inputValue() === 'payment_status.name',
    'Subreport Database Fields did not arm payment_status.name');

  // Switch back to main report without placing: must not leave stale subreport selection.
  await scopeSelect.selectOption('');
  await until(async () => !await picker.isVisible() && !(await dbBranch.evaluate(el => el.open)),
    'Switching back to main report did not reset armed Field tool');
  assert.equal(await fieldButton.getAttribute('aria-pressed'), 'false');

  // Switch back to subreport and place payment_status.name in its Details section.
  await scopeSelect.selectOption('/1');
  await dbBranch.locator('> summary').click();
  await statusTable.locator('> summary').click();
  await statusTable.getByRole('button', {name: 'payment_status.name', exact: true}).click();
  await until(async () => await picker.isVisible() && await picker.inputValue() === 'payment_status.name',
    'Re-arming payment_status.name in subreport failed');
  const subDetails = view.locator('#sheet .band[data-section="Details"]').first();
  await subDetails.click({position: {x: 18, y: 4}});
  await until(async () => (await view.locator('#properties').innerText()).includes('payment_status.name'),
    'Placed subreport field did not keep exact binding payment_status.name');
  const placedSubName = await view.locator('#properties h3').textContent();

  // Preview mode must show no Database Fields affordance; returning to Design restores it.
  await view.getByRole('button', {name: 'Layout preview', exact: true}).click();
  await until(async () => await dbBranch.count() === 0, 'Database Fields remained visible in Layout preview');
  await view.getByRole('button', {name: 'Design', exact: true}).click();
  await until(async () => await dbBranch.count() === 1 && !(await dbBranch.evaluate(el => el.open)),
    'Returning to Design did not restore collapsed Database Fields');

  // Save, close, reopen and verify persisted bindings in both main report and subreport.
  await saveFile(file);
  await closeFile(file);

  const saved = await run('inspect', await fs.readFile(file));
  const savedMain = saved.sections.find(s => s.name === 'Details').objects.find(o => o.name === placedMainName);
  assert.equal(savedMain?.binding, 'province.name');
  const savedSub = saved.subreports.find(s => s.id === '/1').layout.sections.find(s => s.name === 'Details').objects.find(o => o.name === placedSubName);
  assert.equal(savedSub?.binding, 'payment_status.name');

  view = await openFile(file);
  assert.equal(await isDirty(), false, 'Reopened saved report is dirty');
  await closeFile(file);

  // Legacy and unsupported reports (no database fields) must not show Database Fields.
  for (const name of ['Legacy85Layout.rpt', 'OlapGrid.rpt']) {
    const unsupportedFile = path.join(workspace, name);
    const otherView = await openFile(unsupportedFile);
    await ensureOutlineVisible(page, palette, otherView);
    assert.equal(await otherView.locator('#tree .database-outline').count(), 0,
      name + ' should not show a Database Fields outline branch');
    await closeFile(unsupportedFile);
  }

  assert.deepEqual(await fs.readFile(source), original);
  console.log('Installed VS Code verified Database Fields outline browsing, exact same-suffix selection, keyboard activation, cancellation, subreport scoping, preview/unsupported guards, undo/redo, and save/reopen.');
}

if (require.main === module) {
  const root = path.resolve(__dirname, '../../..');
  const sample = path.join(root, 'samples/ReportCustomer.rpt');
  const fixtures = [
    path.join(root, 'tests/fixtures/meridian/CustomerStatement.rpt'),
    path.join(root, 'tests/fixtures/Legacy85Layout.rpt'),
    path.join(root, 'tests/fixtures/OlapGrid.rpt')
  ];
  withWorkbench(sample, async session => {
    await testDatabaseFields(session, path.dirname(session.report));
  }, fixtures).catch(err => {
    console.error(err);
    process.exitCode = 1;
  });
}

module.exports = {testDatabaseFields};
