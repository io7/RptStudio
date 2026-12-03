const assert = require('node:assert/strict');
const path = require('node:path');
const fs = require('node:fs/promises');
const {run} = require('../engine');
const {smoke, until} = require('./desktop.cjs');
const {testCanvas} = require('./authoring.cjs');
const {testPrinting,testLinkedPrinting,testRangePrinting} = require('./printing.cjs');

const fixtures = ['RangeCustomers.rpt','RangeCustomers.json','PrintPreview.json','LinkedProducts.json','ComponentGallery.rpt','meridian/ProductCatalog.rpt','meridian/BasicSyntax.rpt','LegacyArchive.rpt']
  .map(name=>path.resolve(__dirname, '../../../tests/fixtures',name));
const families = ['Bar', 'Line', 'Area', 'Pie', 'Doughnut', '3D riser', '3D surface', 'Scatter', 'Radar',
  'Bubble', 'Stock', 'Numeric axis', 'Gauge', 'Gantt', 'Funnel', 'Histogram'];

async function exercise(session) {
  const {page, report:sample, openFile, closeFile} = session;
  const workspace = path.dirname(sample);
  const report = path.join(workspace, 'ComponentGallery.rpt');
  await testPrinting(session, report, path.join(workspace, 'PrintPreview.json'));
  await testRangePrinting(session,path.join(workspace,'RangeCustomers.rpt'),path.join(workspace,'RangeCustomers.json'));
  await testLinkedPrinting(session,path.join(workspace,'ProductCatalog.rpt'),path.join(workspace,'LinkedProducts.json'));
  let view = await openFile(report);
  async function select(kind, name) {
    const entry = view.locator('#tree').getByTitle(kind + ' · ' + name, {exact:true});
    if (await entry.isVisible()) await entry.click();
    else await view.locator('#object-picker').selectOption({label:await entry.getAttribute('aria-label')});
    assert.equal(await view.locator('#properties h3').textContent(), name);
  }
  const moved = new Map();
  await select('Text','Text1');
  await view.getByLabel('Font family').fill('Courier New');
  await view.getByLabel('Size in points').fill('12.35');
  for (const style of ['Bold','Italic','Underline','Strikethrough']) await view.getByLabel(style, {exact:true}).check();
  await view.getByRole('button', {name:'Apply font'}).click();
  const labelStyle = await view.getByRole('button', {name:'Select Text1',exact:true}).evaluate(el =>
    [el.style.fontFamily, el.style.fontSize, el.style.fontWeight, el.style.fontStyle, el.style.textDecorationLine]);
  assert.match(labelStyle[0], /Courier New/);
  assert.deepEqual(labelStyle.slice(1), ['12.35pt','bold','italic','underline line-through']);
  for (const [kind, name] of [['Text','Text1'], ['Field','CustomerCity1'], ['Line','Rule'], ['Box','Frame'],
    ['Subreport','Subreport1'], ['BLOB field','CustomerPhoto'], ['Picture','Logo'], ['OLE object','EmbeddedSheet']]) {
    await select(kind, name);
    if (kind === 'Picture' || kind === 'OLE object') {
      const image = view.getByRole('img', {name, exact:true});
      await until(() => image.evaluate(el => el.complete && el.naturalWidth === 2 && el.naturalHeight === 1), 'Missing bitmap for ' + name);
    }
    if (kind === 'BLOB field') assert.match(await view.locator('#properties').innerText(), /Customer\.Photo/);
    if (kind === 'Line' || kind === 'Box')
      assert.ok(await view.locator('#sheet .drawn-shape svg ' + (kind === 'Line' ? 'line' : 'rect')).count() > 0);
    const left = view.getByLabel('Left in twips');
    if (!await left.isVisible()) await view.getByText('Position and size', {exact:true}).click();
    const value = Number(await left.inputValue()) + 16;
    await left.fill(String(value)); await view.getByRole('button',{name:'Apply bounds (twips)'}).click();
    moved.set(name, value);
  }
  await select('Field heading','HoursHeading');
  await view.getByLabel('Label text').fill('Revised heading');
  await select('Cross-tab','Pivot');
  await view.getByLabel('Row totals').uncheck();
  for (const [index, family] of families.entries()) {
    await select('Chart','Chart' + index);
    assert.match(await view.locator('#properties .binding-detail').textContent(), new RegExp(family + ' chart'));
    assert.equal(await view.getByLabel('Chart title').inputValue(), family + ' example');
    await view.getByLabel('Chart title').fill('Edited ' + family);
  }
  await select('Map','RegionMap');
  assert.match(await view.locator('#properties').innerText(), /Customer\.Region/);
  await view.getByLabel('Map title').fill('Revised geography');
  await select('Subreport','Subreport1');
  await view.getByRole('button',{name:'Open subreport'}).click();
  await select('Text','Text1');
  await view.getByLabel('Label text').fill('Edited inside subreport');
  await view.locator('#filename').click();
  await session.saveFile(report);
  await until(async () => {
    const disk = await run('inspect', await fs.readFile(report));
    return disk.subreports[0].layout.sections.flatMap(s=>s.objects).some(o=>o.text==='Edited inside subreport');
  }, 'The report and its subreport did not save');
  await closeFile(report);
  view = await openFile(report);
  const model = await run('inspect', await fs.readFile(report));
  const objects = model.sections.flatMap(s=>s.objects);
  for (const [name, expected] of moved) {
    const object = objects.find(o=>o.name===name);
    await select(object.kind, name);
    assert.equal(Number(await view.getByLabel('Left in twips').inputValue()), expected, name);
  }
  await select('Text','Text1');
  assert.equal(await view.getByLabel('Font family').inputValue(), 'Courier New');
  assert.equal(await view.getByLabel('Size in points').inputValue(), '12.35');
  for (const style of ['Bold','Italic','Underline','Strikethrough']) assert.equal(await view.getByLabel(style, {exact:true}).isChecked(), true);
  for (const [index, family] of families.entries()) {
    await select('Chart','Chart' + index);
    assert.equal(await view.getByLabel('Chart title').inputValue(), 'Edited ' + family);
  }
  await select('Map','RegionMap');
  assert.equal(await view.getByLabel('Map title').inputValue(), 'Revised geography');
  await select('Field heading','HoursHeading');
  assert.equal(await view.getByLabel('Label text').inputValue(), 'Revised heading');
  await select('Cross-tab','Pivot');
  assert.equal(await view.getByLabel('Row totals').isChecked(), false);
  view = await openFile(path.join(workspace, 'ProductCatalog.rpt'));
  const warning = view.locator('#sheet .item[title^="Text9 ·"]');
  for (const [value, visible] of [['1',true], ['0',false]]) {
    await view.locator('#row-preview').click();
    await view.getByLabel('JSON row').fill(JSON.stringify({'product.is_hazardous':value, RecordNumber:2}));
    await view.getByRole('button', {name:'Calculate row'}).click();
    await view.getByRole('dialog').waitFor({state:'detached'});
    assert.equal(await warning.isVisible(), visible, 'Stored hazardous-product label condition');
    assert.equal(await view.locator('#sheet .box[title="Box1"]').isVisible(), true);
    assert.match(await view.locator('#notice').textContent(), /Box1 visibility:.*recordnumber.*needs print\/record context/i);
  }
  await view.locator('#design').click();
  assert.equal(await warning.isVisible(), true);
  view = await testCanvas(session,path.join(workspace, 'ProductCatalog.rpt'),'product.hs_code');
  view = await openFile(path.join(workspace, 'BasicSyntax.rpt'));
  await view.locator('#row-preview').click();
  await view.getByLabel('JSON row').fill('{"customer.tier":"Strategic","customer.credit_limit":90000}');
  await view.getByRole('button', {name:'Calculate row'}).click();
  await view.getByRole('dialog').waitFor({state:'detached'});
  assert.equal(await view.locator('#sheet .item[title^="DetBasicCreditBand ·"]').textContent(), 'Medium');
  assert.equal(await view.locator('#sheet .item[title^="DetBasicTierLabel ·"]').textContent(), 'Top tier');
  view = await openFile(path.join(workspace, 'LegacyArchive.rpt'));
  assert.match(await view.locator('#summary').innerText(), /Read-only/);
  assert.match(await view.locator('#tree').innerText(), /RDCrossTabObject/);
  assert.equal(await view.locator('#row-preview').isDisabled(), true);
  console.log('Installed designer saved and reopened the component gallery, persisted a font, and evaluated a native visibility formula for two rows.');
}
smoke(exercise, fixtures).catch(error => { console.error(error); process.exitCode = 1; });
