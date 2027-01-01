const assert = require('node:assert/strict');
const path = require('node:path');
const fs = require('node:fs/promises');
const os = require('node:os');
const {run} = require('../engine');
const {smoke, until} = require('./desktop.cjs');
const {testCanvas} = require('./authoring.cjs');
const {testLinkedSubreport} = require('./linked-subreport.cjs');
const {testSubreportNames} = require('./subreport-names.cjs');
const {testPrinting,testLinkedPrinting,testRangePrinting} = require('./printing.cjs');
const {testPrintJob} = require('./print-job.cjs');
const {installPrintService} = require('./print-service.cjs');
const {testCarrierGroups} = require('./carrier-groups.cjs');
const {testFormulaGroup} = require('./formula-group.cjs');
const {testGroupOrder} = require('./group-order.cjs');
const {testRecordSorts} = require('./record-sorts.cjs');
const {testInsertGroup} = require('./insert-group.cjs');
const {testCrossTabLevels} = require('./cross-tab-handoff.cjs');
const {testScripts} = require('./report-scripts.cjs');
const {testReportFields} = require('./report-fields.cjs');
const {testPlaceDatabasePicture} = require('./database-picture-placement.cjs');
const {testInsertPicture} = require('./insert-picture.cjs');
const {testImportSubreport} = require('./import-subreport.cjs');
const {testSectionExpert} = require('./section-expert.cjs');
const {testChartExpert} = require('./chart-expert.cjs');
const {testBlankReport, testBlankSubreport} = require('./blank-report.cjs');
const {testNewSqliteReport} = require('./new-sqlite-report.cjs');
const {testSqlServer} = require('./new-sqlserver-report.cjs');
const {testInvoiceAging} = require('./invoice-aging.cjs');
const {testSqlitePreview, testDatabasePictures} = require('./sqlite-preview.cjs');
const {testSavedRows} = require('./saved-rows.cjs');
const {testStringRange} = require('./string-range.cjs');
const {testMultiValueParameters} = require('./multi-value-parameters.cjs');
const {testLegacyFields, testUpgradeCopy} = require('./legacy-fields.cjs');
const {testOlapGrid} = require('./olap-grid.cjs');
const {testOleObjects} = require('./ole-objects.cjs');
const {testSummaryFunctions} = require('./summary-functions.cjs');
const {testInspectorLayout} = require('./inspector-layout.cjs');
const {getSavedRowsFixture,getSavedSubreportFixture} = require('../../../tools/get-saved-rows-fixture.cjs');
const {testWideShape} = require('./wide-shape.cjs');
const {testDrawingStyles} = require('./drawing-styles.cjs');
const {testExtendedLines} = require('./extended-lines.cjs');
const {testGroupDrawings} = require('./group-drawings.cjs');
const {testEmbeddedGroupDrawings} = require('./embedded-group-drawings.cjs');
const {testSuppressionFormulas} = require('./suppression-formulas.cjs');
const {testConditionalFormats} = require('./conditional-formats.cjs');
const {testTextElements} = require('./text-elements.cjs');
const {testFormattedText} = require('./formatted-text.cjs');
const {testDeleteControls} = require('./delete-controls.cjs');
const {testParameterFields} = require('./parameter-fields.cjs');
const {testParameterLists} = require('./parameter-lists.cjs');
const {testRunningTotal} = require('./running-totals.cjs');
const {testDatabaseFields} = require('./database-fields.cjs');
const {testAlignObjects} = require('./align-objects.cjs');
const {testKeyboardAndHistory} = require('./keyboard-history.cjs');
const {testObjectLooks} = require('./object-looks.cjs');

const fixtures = ['PaperEdgePortrait.rpt','PaperEdgeLandscape.rpt','PlacedPrompts.rpt','MultiValuePrompts.json','StringRangeCustomers.rpt','StringRangeCustomers.json','RangeCustomers.rpt','RangeCustomers.json','PrintPreview.json','LinkedProducts.json',
  'ObjectLooks.rpt','LinkedSubreport.rpt','LinkedSubreport.json','SubreportNames.rpt','LinkSources.rpt','MixedTextFields.rpt','EmbeddedPrintCounter.rpt','Legacy85Upgrade.rpt',
  'ComponentGallery.rpt','PictureMark.png','meridian/ProductCatalog.rpt','meridian/BasicSyntax.rpt','meridian/SharedInvoices.rpt','meridian/SharedInvoices.json','meridian/WideShape.rpt','LegacyArchive.rpt','LegacyFields.rpt','Legacy85Layout.rpt','OlapGrid.rpt','OleObjects.rpt',
  'meridian/TransitTime.rpt','meridian/TransitShipments.json','meridian/CustomerGroups.json','meridian/GroupDrawings.rpt',
  'meridian/EmbeddedGroupDrawings.rpt','meridian/EmbeddedGroupDrawings.json','ledger/Ledger.rpt',
  'meridian/SuppressionDialects.rpt','meridian/SuppressionDialects.json',
  'meridian/ConditionalFormatDialects.rpt','meridian/CarrierScorecard.rpt','meridian/FormulaScorecards.json','meridian/DateScorecards.json','meridian/CarrierScorecard.json','meridian/CustomerStatement.rpt','meridian/StatementFields.json',
  'CrossTabSales.rpt','meridian/InvoiceAging.rpt','meridian/AgingInvoices.json','meridian/PreviewCustomers.sqlite','meridian/ProductPictures.sqlite','meridian/SummaryCustomers.json']
  .map(name=>path.resolve(__dirname, '../../../tests/fixtures',name));
const families = ['Bar', 'Line', 'Area', 'Pie', 'Doughnut', '3D riser', '3D surface', 'Scatter', 'Radar',
  'Bubble', 'Stock', 'Numeric axis', 'Gauge', 'Gantt', 'Funnel', 'Histogram'];

// Every desktop run on Linux and macOS gets the stand-in print service, so that no test can reach a printer.
let service;

async function exercise(session) {
  const {page, report:sample, openFile, closeFile, saveFile} = session;
  const workspace = path.dirname(sample);
  const report = path.join(workspace, 'ComponentGallery.rpt');
  const shard = process.env.RPTSTUDIO_DESKTOP_SHARD || 'all';
  // A local run of one editor command: RPTSTUDIO_DESKTOP_SHARD=align.
  if (shard === 'align') return testAlignObjects(session, path.join(workspace, 'CustomerStatement.rpt'));
  if (shard === 'looks') return testObjectLooks(session, path.join(workspace, 'ObjectLooks.rpt'));
  if (shard === 'keyboard') return testKeyboardAndHistory(session, sample);
  if (shard === 'printing') return testPrinting(session, report, path.join(workspace, 'PrintPreview.json'));
  if (shard === 'printjob') return testPrintJob(session, workspace, service);
  if (shard === 'sqlite') return testSqlitePreview(session, workspace);
  if (shard === 'crosstab') return testCrossTabLevels(session, path.join(workspace, 'CrossTabSales.rpt'));
  if (shard === 'ole') return testOleObjects(session, workspace);
  if (shard === 'text') { await testTextElements(session, workspace); return testFormattedText(session, workspace); }
  if (shard === 'chart') return testChartExpert(session, report);
  if (shard === 'parameters') { await testParameterFields(session, sample); return testParameterLists(session, sample); }
  if (shard === 'all' || shard === '1/2') {
    await testTextElements(session, workspace);
    await testFormattedText(session, workspace);
    await testLegacyFields(session, workspace);
    await testUpgradeCopy(session, workspace);
    await testOlapGrid(session, workspace);
    await testOleObjects(session, workspace);
    await testBlankReport(session, workspace);
    await testNewSqliteReport(session, workspace);
    await testSqlServer(session, workspace);
    await testBlankSubreport(session, workspace);
    await testInsertPicture(session, workspace);
    await testImportSubreport(session, workspace);
    await testSectionExpert(session, workspace);
    await testChartExpert(session, report);
    await testSqlitePreview(session, workspace);
    await testDatabasePictures(session, workspace);
    await testPlaceDatabasePicture(session, workspace);
    await testSavedRows(session, workspace);
    await testStringRange(session, workspace);
    await testMultiValueParameters(session, workspace);
    await testSummaryFunctions(session, workspace);
    await testInspectorLayout(session, workspace);
    await testCarrierGroups(session,workspace);
    await testSubreportNames(session,path.join(workspace,'SubreportNames.rpt'),path.join(workspace,'LinkedSubreport.json'));
    await testEmbeddedGroupDrawings(session,path.join(workspace,'EmbeddedGroupDrawings.rpt'),path.join(workspace,'EmbeddedGroupDrawings.json'));
    await testSuppressionFormulas(session,path.join(workspace,'SuppressionDialects.rpt'),path.join(workspace,'SuppressionDialects.json'));
    await testConditionalFormats(session,path.join(workspace,'ConditionalFormatDialects.rpt'),path.join(workspace,'CarrierScorecard.json'));
    await testDeleteControls(session,report,path.join(workspace,'PrintPreview.json'));
  }
  if (shard !== 'all' && shard !== '2/2') return;
  await testExtendedLines(session,path.join(workspace,'GroupDrawings.rpt'));
  await testDrawingStyles(session,path.join(workspace,'GroupDrawings.rpt'));
  await testGroupDrawings(session,path.join(workspace,'GroupDrawings.rpt'));
  await testWideShape(session,path.join(workspace,'WideShape.rpt'));
  await testAlignObjects(session,path.join(workspace,'CustomerStatement.rpt'));
  await testObjectLooks(session,path.join(workspace,'ObjectLooks.rpt'));
  await testKeyboardAndHistory(session,sample);
  await testInsertGroup(session,workspace);
  await testCrossTabLevels(session,path.join(workspace,'CrossTabSales.rpt'));
  await testScripts(session,workspace);
  await testDatabaseFields(session,workspace);
  await testReportFields(session,workspace);
  await testParameterFields(session,sample);
  await testParameterLists(session,sample);
  await testRunningTotal(session,path.join(workspace,'Ledger.rpt'));
  await testFormulaGroup(session,workspace);
  await testGroupOrder(session,workspace);
  await testRecordSorts(session,workspace);
  await testPrinting(session, report, path.join(workspace, 'PrintPreview.json'));
  await testPrintJob(session, workspace, service);
  await testRangePrinting(session,path.join(workspace,'RangeCustomers.rpt'),path.join(workspace,'RangeCustomers.json'));
  await testLinkedPrinting(session,path.join(workspace,'ProductCatalog.rpt'),path.join(workspace,'LinkedProducts.json'));
  await testLinkedSubreport(session,path.join(workspace,'LinkedSubreport.rpt'),path.join(workspace,'LinkedSubreport.json'),path.join(workspace,'LinkSources.rpt'));
  let view = await openFile(report);
  async function select(kind, name) {
    const entry = view.locator('#tree').getByTitle(kind + ' · ' + name, {exact:true});
    if (await entry.isVisible()) await entry.click();
    else await view.locator('#object-picker').selectOption({label:await entry.getAttribute('aria-label')});
    assert.equal(await view.locator('#properties h3').textContent(), name);
  }
  const moved = new Map();
  const original = await run('inspect', await fs.readFile(report));
  const heading = layout => layout.sections.flatMap(s=>s.objects).find(o=>o.name==='Text1');
  const parent = heading(original);
  const child = heading(original.subreports[0].layout);
  assert.notEqual(parent.id, child.id);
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
  await saveFile(report);
  await closeFile(report);
  view = await openFile(report);
  const model = await run('inspect', await fs.readFile(report));
  const savedChild = heading(model.subreports[0].layout);
  assert.equal(heading(model).text, parent.text);
  assert.equal(savedChild.text, 'Edited inside subreport');
  assert.deepEqual(savedChild.font, child.font);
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
  await select('Subreport','Subreport1');
  await view.getByRole('button',{name:'Open subreport'}).click();
  await select('Text','Text1');
  assert.equal(await view.getByLabel('Label text').inputValue(), 'Edited inside subreport');
  assert.equal(await view.getByLabel('Font family').inputValue(), child.font.family);
  assert.equal(Number(await view.getByLabel('Size in points').inputValue()), child.font.size);
  await closeFile(report);
  const productCatalog = path.join(workspace,'ProductCatalog.rpt');
  view = await openFile(productCatalog);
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
  view = await testCanvas(session,productCatalog,'product.hs_code');
  await closeFile(productCatalog);
  await testInvoiceAging(session, workspace);
  const basic = path.join(workspace,'BasicSyntax.rpt');
  view = await openFile(basic);
  await require('./row-cancellation.cjs').testRowCancellation(view);
  await view.locator('#row-preview').click();
  await require('./row-preview.cjs').testRowInput(page, view);
  assert.equal(await view.locator('#sheet .item[title^="DetBasicCreditBand ·"]').textContent(), 'Medium');
  assert.equal(await view.locator('#sheet .item[title^="DetBasicTierLabel ·"]').textContent(), 'Top tier');
  await closeFile(basic);
  view = await openFile(path.join(workspace, 'LegacyArchive.rpt'));
  assert.match(await view.locator('#summary').innerText(), /Read-only/);
  assert.match(await view.locator('#tree').innerText(), /RDCrossTabObject/);
  assert.equal(await view.locator('#row-preview').isDisabled(), true);
  console.log('Installed designer saved and reopened the component gallery, persisted a font, and evaluated a native visibility formula for two rows.');
}
async function main() {
  const subreport = await getSavedSubreportFixture();
  const inputs = [...fixtures,await getSavedRowsFixture(),subreport];
  if (process.platform === 'win32') return smoke(exercise, inputs);
  service = await installPrintService(await fs.mkdtemp(path.join(os.tmpdir(),'rptstudio-print-service-')));
  Object.assign(process.env, service.env);
  try { await smoke(exercise, inputs); }
  finally { await fs.rm(service.folder, {recursive:true,force:true}); }
}
main().catch(error => { console.error(error); process.exitCode = 1; });
