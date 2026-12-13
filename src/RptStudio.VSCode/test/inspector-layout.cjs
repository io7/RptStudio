const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {until, withWorkbench} = require('./desktop.cjs');

async function assertInspectorFits(view, label) {
  const result = await view.locator('.inspector').evaluate(inspector => {
    const ir = inspector.getBoundingClientRect();
    const visibleLeft = ir.left;
    const visibleRight = ir.left + inspector.clientWidth;
    const cs = getComputedStyle(inspector);
    const controls = Array.from(inspector.querySelectorAll(
      '#properties fieldset, #properties legend, #properties label, #properties select, #properties input, #properties textarea, #properties button, #properties summary, #properties dl'
    ));
    const clipped = [];
    for (const el of controls) {
      const style = getComputedStyle(el);
      if (style.display === 'none' || style.visibility === 'hidden' || el.hidden) continue;
      const r = el.getBoundingClientRect();
      if (r.width === 0 && r.height === 0) continue;
      if (r.right - visibleRight > 1 || visibleLeft - r.left > 1) {
        clipped.push({
          tag: el.tagName.toLowerCase(),
          text: (el.getAttribute('aria-label') || el.textContent || el.value || '').trim().slice(0, 40),
          overflowRight: Math.round((r.right - visibleRight) * 10) / 10,
          overflowLeft: Math.round((visibleLeft - r.left) * 10) / 10,
        });
      }
    }
    const canvas = document.querySelector('.canvas-panel');
    return {
      clientWidth: inspector.clientWidth,
      scrollWidth: inspector.scrollWidth,
      overflowX: cs.overflowX,
      canvasWidth: canvas ? Math.round(canvas.getBoundingClientRect().width) : 0,
      clipped,
    };
  });
  assert.notEqual(result.overflowX, 'hidden', label + ': inspector must not hide overflow');
  assert.ok(result.canvasWidth > 0, label + ': canvas panel lost width');
  assert.ok(result.scrollWidth <= result.clientWidth + 1,
    `${label}: horizontal overflow ${result.scrollWidth} > ${result.clientWidth} (${JSON.stringify(result.clipped)})`);
  assert.deepEqual(result.clipped, [], `${label}: clipped inspector controls`);
}

async function selectObject(view, title) {
  const entry = view.locator('#tree').getByTitle(title, {exact: true});
  if (await entry.count() && await entry.first().isVisible()) {
    await entry.first().click();
  } else {
    const label = (await entry.count() ? await entry.first().getAttribute('aria-label') : null) || title;
    await view.locator('#object-picker').selectOption({label}, {force: true});
  }
}

async function testInspectorLayout({page, openFile, closeFile, history}, workspace) {
  const originalViewport = page.viewportSize();
  const file = path.join(workspace, 'InspectorLayoutStatement.rpt');
  await fs.copyFile(path.join(workspace, 'CustomerStatement.rpt'), file);
  try {
    await page.setViewportSize({width: 1360, height: 900});
    let view = await openFile(file);
    await selectObject(view, 'Group by customer.customer_id');
    await until(async () => await view.locator('#properties h3').textContent() === 'Group by customer.customer_id',
      'CustomerStatement group was not selected');
    await assertInspectorFits(view, 'CustomerStatement group @ 1360x900');

    for (const [width, height] of [[1040, 860], [720, 820]]) {
      await page.setViewportSize({width, height});
      await assertInspectorFits(view, `CustomerStatement group @ ${width}x${height}`);
    }

    await page.setViewportSize({width: 1040, height: 860});
    const summary = view.getByRole('group', {name: 'Group summary', exact: true});
    const fnSelect = summary.getByLabel('Summary function');
    const fieldSelect = summary.getByLabel('Summary field');
    const addButton = summary.getByRole('button', {name: 'Add summary', exact: true});

    // Comparable long field name must stay within the inspector width.
    await fieldSelect.evaluate(sel => {
      const opt = new Option('enterprise_billing_ledger_detail.consolidated_net_settlement_amount_usd');
      opt.dataset.syntheticLong = '1';
      sel.add(opt);
      sel.value = opt.value;
    });
    await assertInspectorFits(view, 'CustomerStatement group with long field @ 1040x860');
    await fieldSelect.evaluate(sel => {
      for (const opt of Array.from(sel.options)) if (opt.dataset.syntheticLong) opt.remove();
      sel.selectedIndex = 0;
    });

    // Keyboard navigation and operation across Group summary controls.
    await fnSelect.focus();
    await fnSelect.selectOption('Average');
    await page.keyboard.press('Tab');
    assert.equal(await fieldSelect.evaluate(el => document.activeElement === el), true,
      'Tab from Summary function did not focus Summary field');
    await fieldSelect.selectOption('customer.credit_limit');
    await page.keyboard.press('Tab');
    assert.equal(await addButton.evaluate(el => document.activeElement === el), true,
      'Tab from Summary field did not focus Add summary');
    const beforeCount = await view.locator('#tree button[title^="Field · GroupSummary"]').count();
    await page.keyboard.press('Enter');
    await until(async () => await view.locator('#tree button[title^="Field · GroupSummary"]').count() === beforeCount + 1,
      'Keyboard Enter on Add summary did not insert a group summary');
    await history('Undo');
    await until(async () => await view.locator('#tree button[title^="Field · GroupSummary"]').count() === beforeCount,
      'Undo did not remove the keyboard-inserted group summary');
    await closeFile(file);

    // Other inspector groups at narrower width: Drawing style + destination, Font, Database field select.
    const gdPath = path.join(workspace, 'GroupDrawings.rpt');
    view = await openFile(gdPath);
    await selectObject(view, 'Box · GroupFrame');
    await assertInspectorFits(view, 'GroupDrawings Box @ 1040x860');
    await selectObject(view, 'Line · GroupGuide');
    await assertInspectorFits(view, 'GroupDrawings Line @ 1040x860');
    await closeFile(gdPath);

    const cgPath = path.join(workspace, 'ComponentGallery.rpt');
    view = await openFile(cgPath);
    await selectObject(view, 'Text · Text1');
    await assertInspectorFits(view, 'ComponentGallery Text1 @ 1040x860');
    await selectObject(view, 'Field · CustomerCity1');
    await assertInspectorFits(view, 'ComponentGallery CustomerCity1 @ 1040x860');
    await closeFile(cgPath);

    console.log('Installed VS Code kept Group summary, Drawing, Font and Database field controls within the inspector at normal and narrower widths.');
  } finally {
    if (originalViewport) await page.setViewportSize(originalViewport);
    await fs.rm(file, {force: true});
  }
}

module.exports = {testInspectorLayout};

if (require.main === module) {
  const root = path.resolve(__dirname, '../../..');
  const sample = path.join(root, 'samples/ReportCustomer.rpt');
  const extras = [
    'tests/fixtures/meridian/CustomerStatement.rpt',
    'tests/fixtures/meridian/GroupDrawings.rpt',
    'tests/fixtures/ComponentGallery.rpt',
  ].map(rel => path.join(root, rel));
  withWorkbench(sample, session => testInspectorLayout(session, path.dirname(session.report)), extras)
    .catch(err => { console.error(err); process.exitCode = 1; });
}
