const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs/promises'), os = require('node:os'), path = require('node:path');
const {Report, resolveTarget, subreportRequest} = require('../document');
const {run} = require('../engine');
const sample = path.resolve(__dirname, '../../../samples/ReportCustomer.rpt');
async function assertOnlyClockChanged(file, original) {
  const written = await fs.readFile(file);
  assert.deepEqual(written, await run('preview-clocks',original,written));
}
const heading = layout => layout.sections.flatMap(s => s.objects).find(o => o.name === 'Text1');

test('drill-down checks the encoded route separately and retains exact parent numbers', () => {
  const route = value => [{section:1, placement:0, parameters:{region:value}}];
  const room = 250 * 1024 - Buffer.byteLength(JSON.stringify(route('')));
  const key = 'ø'.repeat(Math.floor(room / 2)) + 'x'.repeat(room % 2);
  const data = '[{"id":9223372036854775807}]'.padEnd(8 * 1024 * 1024);
  const bytes = subreportRequest(data, route(key), true);
  assert.ok(bytes.length <= 8 * 1024 * 1024 + 256 * 1024);
  assert.ok(bytes.includes('9223372036854775807'));
  const message = JSON.parse(bytes);
  assert.deepEqual(message.path, route(key));
  assert.equal(message.savedSelection, true);
  assert.throws(() => subreportRequest('[]', route(key + 'x'), false), /subreport preview data/);
  assert.throws(() => subreportRequest(data + ' ', route('x'), false), /subreport preview data/);
});

test('Number tab recognizes the worker presets, drafts, formulas and mixed values', async () => {
  const bytes = await fs.readFile(path.resolve(__dirname,'../../../tests/fixtures/meridian/BasicSyntax.rpt'));
  const field = (await run('inspect',bytes)).sections.flatMap(s => s.objects).find(o => o.name === 'DetCreditLimit');
  const {numberStyles, properties} = await run('inspect-format',bytes,{scope:'',index:field.formatIndex,formatDialog:true});
  const rules = path.resolve(__dirname, '../../RptStudio.Web/wwwroot/format-editor.js');
  const {classifyNumberStyle, numberStyleValues} = await import(require('node:url').pathToFileURL(rules).href);
  const props = properties.filter(p => p.tab === 'Number');
  function style(values, mixed = [], drafts = {}) {
    const items = props.map(p => ({...p, value:values[p.key] ?? null, mixed:mixed.includes(p.key)}));
    return classifyNumberStyle(numberStyles, items.find(p => p.key === 'SystemDefaults'),
      items.filter(p => p.key !== 'SystemDefaults'), new Map(Object.entries(drafts)));
  }
  assert.equal(numberStyles.length, 13);
  for (const preset of numberStyles) assert.equal(style(numberStyleValues(preset)), preset.id);
  const system = numberStyleValues(numberStyles.find(p => p.systemDefaults));
  const grouped = numberStyleValues(numberStyles.find(p => p.id === 'minus-grouped-2'));
  assert.deepEqual(system, {SystemDefaults:'true'});
  assert.deepEqual(grouped, {
    SystemDefaults:'false', Negative:'1', Thousands:'true', DecimalPlaces:'2', Rounding:'9',
    Zero:'false', LeadingZero:'true', ThousandsSymbol:',', DecimalSymbol:'.',
    DisplayReverseSign:'false', ZeroValueString:'<Default Format>'
  });
  assert.equal(style({SystemDefaults:'false', Negative:'1', Thousands:'false', DecimalPlaces:'4', Rounding:'7'}), 'minus-plain-4');
  assert.equal(style({SystemDefaults:'false'}), 'custom');
  for (const change of [{DecimalPlaces:'3'}, {Rounding:'12'}, {ThousandsSymbol:' '}, {ZeroValueString:'NIL'}])
    assert.equal(style({...grouped,...change}), 'custom');
  assert.equal(style(grouped, ['DecimalPlaces','Rounding'], {DecimalPlaces:{value:'4'},Rounding:{value:'7'}}), 'minus-grouped-4');
  for (const key of ['SystemDefaults','Rounding','ZeroValueString']) assert.equal(style(grouped, [key]), '');
  assert.equal(style(system, ['DecimalPlaces','Rounding']), 'system');
  assert.equal(style(grouped, ['CurrencySymbolType']), 'minus-grouped-2');
  for (const values of [system,grouped]) assert.equal(style(values, [], {Rounding:{formula:'7'}}), 'custom');

  // Both editors treat an unset system flag as indeterminate and ignore formulas without a result type.
  assert.equal(style({...grouped,SystemDefaults:null}), '');
  assert.equal(style(grouped, [], {ZeroValueString:{formula:'"NIL"'}}), 'minus-grouped-2');
});

test('a failed refresh blocks export across report tabs until a new preview succeeds', async t => {
  const fixtures = path.resolve(__dirname,'../../../tests/fixtures/meridian');
  const file = fsPath => ({scheme:'file',fsPath});
  const doc = await Report.open(file(path.join(fixtures,'SharedInvoices.rpt')));
  const data = await fs.readFile(path.join(fixtures,'SharedInvoices.json'),'utf8');
  const child = doc.layout.sections.flatMap(s => s.objects).find(o => o.name === 'Subreport1');
  await doc.setObjectFormat({target:{scope:'',index:child.formatIndex},
    properties:[{key:'OnDemand',value:'true'}]},doc.epoch);

  const folder = await fs.mkdtemp(path.join(os.tmpdir(),'rptstudio-preview-'));
  t.after(() => fs.rm(folder,{recursive:true,force:true}));
  const {printPreview} = require('../print-preview');
  let saves = 0;
  const output = () => path.join(folder,saves+'.pdf');
  const preview = printPreview(doc, {
    CancellationTokenSource:class { cancel() {} dispose() {} },
    Uri:{file},
    window:{showSaveDialog:async () => { saves++; return file(output()); }}
  });
  t.after(() => preview('close'));
  async function checkExport(page) {
    await preview('export');
    assert.equal((await run('print-page',await fs.readFile(output()),1)).text,page.text);
  }

  const main = await preview('render',data);
  const failure = /Saved rows for data-bound subreports are incomplete/;
  // A worker failure arriving after Cancel must not invalidate the good PDF.
  const cancelled = preview('saved',data);
  await preview('cancel');
  await assert.rejects(cancelled,failure);
  await checkExport(main);
  const original = await fs.readFile(output());
  // Cancel can also arrive after the worker has failed, before the view handles the reply.
  const ignored = await preview('saved',data);
  assert.equal(await preview('cancel'),undefined);
  await assert.rejects(preview('accept-refresh',ignored.refreshId),/no longer available/);
  await preview('export');
  assert.deepEqual(await fs.readFile(output()),original);
  await assert.rejects(preview('print-job'),/Choose a printer/);
  const failed = await preview('saved',data);
  await assert.rejects(preview('accept-refresh',failed.refreshId),failure);
  async function blocked() {
    await assert.rejects(preview('export'),/refresh/i);
    await assert.rejects(preview('print-job'),/refresh/i);
  }
  await blocked();
  const drill = await preview('drill',main.links[0].index);
  assert.match(drill.refreshError,failure);
  await blocked();
  assert.match((await preview('tab','main')).refreshError,failure);
  assert.match((await preview('tab',drill.activeTab)).refreshError,failure);
  assert.match((await preview('close-tab')).refreshError,failure);
  assert.match((await preview('page',1)).refreshError,failure);
  // Cancelling a later attempt cannot clear an already accepted failure.
  const pending = await preview('saved',data);
  assert.match(await preview('cancel'),failure);
  await assert.rejects(preview('accept-refresh',pending.refreshId),/no longer available/);
  await blocked();
  assert.equal(saves,2);

  const retry = await preview('render',data);
  assert.equal(retry.refreshError,undefined);
  await checkExport(retry);
  await checkExport(await preview('drill',retry.links[0].index));
  assert.equal(saves,4);
});

test('a failed refresh when opening JSON blocks export, but dismissing the picker keeps the current state', async t => {
  const {printPreview} = require('../print-preview');
  const file = fsPath => ({scheme:'file',fsPath});
  const doc = await Report.open(file(sample));
  let choice, saves = 0;
  const source = {stat:async () => ({size:1}),readFile:async () => Buffer.from([0xff])};
  const preview = printPreview(doc, {
    CancellationTokenSource:class { cancel() {} dispose() {} },
    Uri:{file},workspace:{fs:source},
    window:{showOpenDialog:async () => choice,showSaveDialog:async () => { saves++; }}
  });
  t.after(() => preview('close'));
  await preview('render','[]');
  await preview('load');
  await preview('export');
  assert.equal(saves,1);

  choice = [file('rows.json')];
  await assert.rejects(preview('load'),/utf-8/i);
  await assert.rejects(preview('export'),/refresh/i);
  source.readFile = async () => { throw new Error('File unavailable'); };
  await assert.rejects(preview('load'),/File unavailable/);
  source.stat = async () => ({size:8*1024*1024+1});
  await assert.rejects(preview('load'),/8 MiB/);
  source.stat = async () => { throw new Error(''); };
  await assert.rejects(preview('load'),/refresh/i);
  choice = undefined;
  await preview('load');
  await assert.rejects(preview('export'),/refresh/i);
  assert.equal(saves,1);
  await preview('render','[]');
  await preview('export');
  assert.equal(saves,2);
});

test('a cancelled SQLite reply cannot replace the PDF before the view accepts it', async t => {
  const folder = await fs.mkdtemp(path.join(os.tmpdir(),'rptstudio-refresh-'));
  t.after(() => fs.rm(folder,{recursive:true,force:true}));
  const fixtures = path.resolve(__dirname,'../../../tests/fixtures/meridian');
  const file = fsPath => ({scheme:'file',fsPath});
  const doc = await Report.open(file(path.join(fixtures,'GroupDrawings.rpt')));
  const {printPreview} = require('../print-preview');
  let output;
  const preview = printPreview(doc, {
    CancellationTokenSource:class { cancel() {} dispose() {} },
    Uri:{file},
    window:{
      showOpenDialog:async () => [file(path.join(fixtures,'PreviewCustomers.sqlite'))],
      showSaveDialog:async () => file(output)
    }
  });
  async function exported(name) {
    output = path.join(folder,name+'.pdf');
    await preview('export');
    return fs.readFile(output);
  }
  const shown = await preview('render','[]');
  const original = await exported('original');
  const ignored = await preview('sqlite','[]');
  assert.notEqual(ignored.text,shown.text);
  await preview('cancel');
  assert.ok(original.equals(await exported('cancelled')), 'The unseen refresh replaced the exported PDF');
  const retry = await preview('sqlite','[]');
  await assert.rejects(preview('accept-refresh',ignored.refreshId),/no longer available/);
  await preview('accept-refresh',retry.refreshId);
  assert.equal((await run('print-page',await exported('retry'),1)).text,retry.text);
  await preview('close');
});

test('SQL Server commands reject connection options and do not accept a report-supplied endpoint', async t => {
  const folder = await fs.mkdtemp(path.join(os.tmpdir(),'rptstudio-sqlserver-'));
  t.after(() => fs.rm(folder,{recursive:true,force:true}));
  const target = path.join(folder,'Entries.rpt');
  const database = 'Sample Books', server = 'invalid;UID=NeverConnect';
  const connection = {server,database};
  const table = {id:42, schema:'Sales', name:'Entries', isView:false, columns:[{name:'Code',type:'Text',sqlType:'nvarchar'}],skipped:0};
  const selection = {connection, table, orderBy:'Code'};
  for (const request of [connection,{Server:server,Database:database}]) {
    await assert.rejects(run('sqlserver-schema',Buffer.alloc(0),request),/Enter a SQL Server name/);
  }
  await assert.rejects(run('sqlserver-schema',Buffer.alloc(0),{...connection,password:'NeverSend'}),/mapped|unknown/i);
  await assert.rejects(run('new-sqlserver-report',Buffer.alloc(0),{target,selection}),/Enter a SQL Server name/);
  await assert.rejects(run('new-sqlserver-report',Buffer.alloc(0),{target:'relative.rpt',selection}),/full path/);
  assert.deepEqual(await fs.readdir(folder),[]);
  const doc = await Report.open({fsPath:sample});
  await assert.rejects(doc.print('[],"selection":{}',{},null,null,false,null,selection),/valid JSON/);
  const report = await fs.readFile(sample);
  await assert.rejects(run('print-sqlserver',report,Buffer.from('{"selection":{},"ranges":{},"data":[],"Selection":{}}')),/duplicate/i);
  await assert.rejects(run('print-sqlserver',report,{selection,ranges:{},data:{server}}),/matches every field|single table/);
  assert.deepEqual(report,await fs.readFile(sample));
});

test('both platforms have the SQL Server provider implementation available to the packaged worker', async () => {
  for (const rid of ['unix','win']) {
    await fs.access(path.join(__dirname,'../engine/runtimes',rid,'lib/net10.0/System.Data.Odbc.dll'));
  }
  await fs.access(path.join(__dirname,'../engine/ODBC-NOTICES.txt'));
});

test('new SQLite reports use only checked fields and protect existing documents', async t => {
  const folder = await fs.mkdtemp(path.join(os.tmpdir(),'rptstudio-source-'));
  t.after(() => fs.rm(folder,{recursive:true,force:true}));
  const database = path.resolve(__dirname,'../../../tests/fixtures/meridian/PreviewCustomers.sqlite');
  const original = await fs.readFile(database);
  const schema = await run('sqlite-schema',Buffer.alloc(0),database);
  const table = schema.tables.find(t => t.name === 'customer');
  assert.equal(table.skipped,1);
  const columns = table.columns.filter(c => ['name','credit_limit','tier'].includes(c.name));
  const target = path.join(folder,'Credit.rpt');
  const create = data => run('new-sqlite-report',Buffer.alloc(0),{target,database,table:table.name,columns,...data});
  await assert.rejects(create({columns:[{name:'name',type:'Number'}]}),/changed/);
  await assert.rejects(create({target:path.join(folder,'Credit.pdf')}),/ending in/);
  await assert.rejects(create({unknown:true}));
  await assert.rejects(create({columns:[]}),/Select/);
  assert.deepEqual(await fs.readdir(folder),[]);
  assert.equal(await create(),true);
  const bytes = await fs.readFile(target);
  const doc = await Report.open({fsPath:target});
  assert.deepEqual([...doc.layout.databaseFields].sort(),['customer.credit_limit','customer.name','customer.tier']);
  assert.ok(doc.layout.sections.every(s => s.canInsert && !s.objects.length));
  await assert.rejects(create(),/unused report filename/);
  assert.deepEqual(await fs.readFile(target),bytes);
  assert.deepEqual(await fs.readFile(database),original);
});

test('new reports require an unused native filename and open in the document editor', async t => {
  const folder = await fs.mkdtemp(path.join(os.tmpdir(),'rptstudio-new-'));
  t.after(() => fs.rm(folder,{recursive:true,force:true}));
  const uri = {fsPath:path.join(folder,'My report.RPT')};
  const create = target => run('new-report', Buffer.alloc(0), target);
  assert.equal(await create(uri.fsPath), true);
  const report = await Report.open(uri);
  assert.equal(report.layout.sections.length, 5);
  assert.ok(report.layout.sections.every(s => s.canInsert && s.objects.length === 0));
  const original = await fs.readFile(uri.fsPath);
  await assert.rejects(create(uri.fsPath), /unused report filename/);
  await assert.rejects(create(path.join(folder,'report.pdf')), /ending in .rpt/);
  await assert.rejects(create('relative.rpt'), /full path/);
  assert.deepEqual(await fs.readFile(uri.fsPath), original);
  assert.deepEqual(await fs.readdir(folder), ['My report.RPT']);
});

test('both editor request formats insert a group against the inspected revision', async () => {
  const bytes = await fs.readFile(path.resolve(__dirname, '../../../tests/fixtures/meridian/BasicSyntax.rpt'));
  const {revision} = await run('inspect', bytes);
  const group = {scope:'', field:'customer.tier', order:'Descending', sumField:'customer.credit_limit'};
  const requests = [
    {revision, insertGroup:group},
    {Revision:revision, InsertGroup:{Scope:'', Field:group.field, Order:group.order, SumField:group.sumField}}
  ];
  for (const request of requests) {
    const edited = await run('edit-v1', bytes, request);
    const layout = await run('inspect', edited);
    assert.deepEqual(layout.groups.map(g => [g.field, g.order]), [[group.field, group.order]]);
    await assert.rejects(run('edit-v1', edited, request), /different report revision/i);
  }
  const insert = {scope:'', section:0, kind:'Text', name:'NewLabel', bounds:{left:0, top:0, width:120, height:120}};
  await assert.rejects(run('edit-v1', bytes, {revision, insert, insertGroup:group}));
});

test('both editor request formats insert a cross-tab against the inspected revision', async () => {
  const bytes = await fs.readFile(path.resolve(__dirname, '../../../tests/fixtures/CrossTabSales.rpt'));
  const layout = await run('inspect', bytes);
  assert.deepEqual(layout.crossTabFields.numbers, ['Sales.Amount', 'Sales.Year']);
  const section = layout.sections.findIndex(s => s.name === 'Report header');
  const crossTab = {scope:'', section, name:'', left:0, top:0, rows:['Sales.Region','Sales.City'], columns:['Sales.Year'],
    summarized:'Sales.Amount', function:'Sum'};
  for (const spec of [crossTab, {...crossTab, columns:['Sales.Quarter'], summarized:'Sales.Year', function:'Maximum'}]) {
    const requests = [
      {revision:layout.revision, insertCrossTab:spec},
      {Revision:layout.revision, InsertCrossTab:{Scope:'', Section:section, Name:'', Left:0, Top:0, Rows:spec.rows,
        Columns:spec.columns, Summarized:spec.summarized, Function:spec.function}}
    ];
    for (const request of requests) {
      const edited = await run('edit-v1', bytes, request);
      const grid = (await run('inspect', edited)).sections[section].objects.find(o => o.kind === 'Cross-tab');
      assert.equal(grid.name, 'CrossTab1');
      assert.deepEqual(grid.crossTab.rows.map(a => a.field), spec.rows);
      assert.deepEqual(grid.crossTab.columns.map(a => a.field), spec.columns);
      assert.deepEqual(grid.crossTab.measures.map(m => [m.field, m.function]), [[spec.summarized, spec.function]]);
      await assert.rejects(run('edit-v1', edited, request), /different report revision/i);
    }
  }
  await assert.rejects(run('edit-v1', bytes, {revision:layout.revision, insertCrossTab:{...crossTab, columns:['Sales.Region']}}));
});

test('cross-tab preview selects a summary or all summaries after pending grid changes', async () => {
  const dir = path.resolve(__dirname,'../../../tests/fixtures/meridian');
  const report = await Report.open({fsPath:path.join(dir,'InvoiceAging.rpt')});
  const grid = report.layout.sections.flatMap(s => s.objects).find(o => o.crossTab);
  const data = await fs.readFile(path.join(dir,'AgingInvoices.json'),'utf8');
  const original = Buffer.from(report.bytes);
  const change = report.change([{group:'grids', id:grid.id, value:{...grid.crossTab.options,rowGrandTotals:false}}], report.epoch);
  const table = await report.preview(grid.id,data,'preview-grid',null);
  assert.deepEqual(table.headers,['@AgingBucket','Summary','East','West']);
  assert.deepEqual(table.rows.at(-1),['Total','Distinct count of invoice.invoice_id','1','1']);
  await change.undo();
  assert.deepEqual((await report.preview(grid.id,data,'preview-grid',1)).rows.at(-1),['Total','1','1','2']);
  assert.deepEqual((await report.preview(grid.id,data)).rows.at(-1),['Total','-2.25','1,234.50','1,232.25']);
  const exact = data + ' '.repeat(1024*1024 - Buffer.byteLength(data));
  assert.deepEqual((await report.preview(grid.id,exact)).rows.at(-1),['Total','-2.25','1,234.50','1,232.25']);
  await assert.rejects(report.preview(grid.id,exact+' '), /1 MiB/);
  await assert.rejects(report.preview(grid.id,'["'+'ø'.repeat(512*1024)+'"]'), /1 MiB/);
  await assert.rejects(report.preview(grid.id,data,'preview-grid',5), /available cross-tab measure/);
  assert.deepEqual(report.bytes,original);
});

test('a cross-tab preview follows its placement after an earlier caption gains paragraphs', async t => {
  const {doc,uri} = await fixture(t, path.resolve(__dirname, '../../../tests/fixtures/ComponentGallery.rpt'));
  const items = model => model.layout.sections.flatMap(s => s.objects);
  const grid = items(doc).find(o => o.name === 'Pivot');
  const caption = items(doc).find(o => o.name === 'Text1');
  const data = JSON.stringify([
    {'Work.Team':'Red','Work.Date':'2026-09-01','Work.Hours':3},
    {'Work.Team':'Red','Work.Date':'2026-09-02','Work.Hours':9}
  ]);
  const expected = await doc.preview(grid.id,data,'preview-grid',null);
  assert.deepEqual(expected.rows.at(-1),['Total','12','12']);
  const change = doc.change([{group:'labels',id:caption.id,value:'One\nTwo\nThree'}],doc.epoch);
  assert.deepEqual(await doc.preview(grid.id,data,'preview-grid',null),expected);
  assert.ok(change.undo());
  assert.deepEqual(await doc.preview(grid.id,data),expected);
  assert.ok(change.redo());
  await doc.save(uri,true);
  const reopened = await Report.open(uri);
  const current = items(reopened).find(o => o.name === grid.name);
  assert.notEqual(current.id,grid.id);
  assert.deepEqual(await doc.preview(grid.id,data),expected);
  assert.deepEqual(await reopened.preview(current.id,data),expected);
  await assert.rejects(reopened.preview(grid.id,data),/cross-tab/);
});

test('a cross-tab calculation survives rejection, undo, redo, save and reopen', async t => {
  const dir = await fs.mkdtemp(path.join(os.tmpdir(),'rptstudio-calculation-'));
  t.after(() => fs.rm(dir,{recursive:true,force:true}));
  const uri = {fsPath:path.join(dir,'InvoiceAging.rpt')};
  await fs.copyFile(path.resolve(__dirname,'../../../tests/fixtures/meridian/InvoiceAging.rpt'),uri.fsPath);
  const report = await Report.open(uri), original = Buffer.from(report.bytes);
  const grid = doc => doc.layout.sections.flatMap(s => s.objects).find(o => o.crossTab);
  const target = {scope:'',index:grid(report).formatIndex,crossTabExpert:true};
  const choice = async doc => (await doc.queryFormat('inspect-format',target)).properties.find(p => p.key === 'SummaryOperation0');
  const data = JSON.stringify([
    {'@AgingBucket':'Current',name:'East',invoice_id:1,amount_gross:10},
    {'@AgingBucket':'Current',name:'East',invoice_id:2,amount_gross:2}
  ]);
  const total = async doc => (await doc.preview(grid(doc).id,data)).rows.at(-1).at(-1);
  assert.equal((await choice(report)).value,'Sum');
  const edit = await report.setObjectFormat({target,properties:[{key:'SummaryOperation0',value:'Average'}]},report.epoch);
  assert.equal(await total(report),'6.00');
  const rejected = [{key:'SummaryOperation0',value:'Percentile'},{key:'SummaryPercentile0',value:'101'}];
  await assert.rejects(report.setObjectFormat({target,properties:rejected},report.epoch),/percentile from 0 to 100/);
  assert.equal((await choice(report)).value,'Average');
  await edit.undo();
  assert.deepEqual(report.bytes,original);
  assert.equal(await total(report),'12.00');
  await edit.redo();
  assert.deepEqual(await fs.readFile(uri.fsPath),original);
  await report.save(uri,true);
  const reopened = await Report.open(uri);
  assert.equal((await choice(reopened)).value,'Average');
  assert.equal(await total(reopened),'6.00');
  assert.equal(grid(reopened).crossTab.measures[1].function,'DistinctCount');
});

test('record sorts list each scope\'s design keys in priority order and toggle database sort directions with undo', async t => {
  const meridian = name => fs.readFile(path.resolve(__dirname, '../../../tests/fixtures/meridian', name));
  const aging = await meridian('InvoiceAgingRecordSort.rpt');
  assert.deepEqual((await run('inspect',aging)).recordSorts, {keys:[{kind:'Database',field:'invoice.amount_net',direction:'Descending',id:':s0',canEditDirection:true}],unreadable:0});
  assert.deepEqual(await run('save-design',aging,{}), aging);
  await assert.rejects(run('save-design',aging,{recordSorts:{}}));
  const statement = await run('inspect',await meridian('CustomerStatement.rpt'));
  assert.equal(statement.recordSorts, undefined);
  const openInvoices = statement.subreports.find(s => s.name === 'OpenInvoicesSub');
  assert.deepEqual(openInvoices.layout.recordSorts.keys,
    [{kind:'Database',field:'invoice.due_date',direction:'Ascending',id:openInvoices.id + ':s0',canEditDirection:true}]);
  const formula = await run('inspect',await meridian('RecordFormulaConsumers.rpt'));
  assert.deepEqual(formula.recordSorts.keys, [{kind:'Group',field:'@GroupDigit',direction:'Ascending'},{kind:'Formula',field:'@SortDigit',direction:'Ascending'}]);
  assert.equal((await run('inspect',await meridian('TransitTime.rpt'))).recordSorts, undefined);

  const dir = await fs.mkdtemp(path.join(os.tmpdir(), 'rptstudio-sort-'));
  t.after(() => fs.rm(dir, {recursive:true, force:true}));
  const uri = {fsPath:path.join(dir, 'Aging.rpt')};
  await fs.writeFile(uri.fsPath, aging);
  const doc = await Report.open(uri);
  assert.throws(() => doc.change([{group:'recordSortOrders', id:':s0', value:'Specified'}], doc.epoch), /Invalid report edit/);
  assert.throws(() => doc.change([{group:'recordSortOrders', id:':s9', value:'Ascending'}], doc.epoch), /Unknown report edit target/);
  const step = doc.change([{group:'recordSortOrders', id:':s0', value:'Ascending'}], doc.epoch);
  assert.equal(doc.edits.recordSortOrders[':s0'], 'Ascending');
  step.undo();
  assert.equal(doc.edits.recordSortOrders[':s0'], undefined);
  await doc.save(uri, false);
  assert.deepEqual(await fs.readFile(uri.fsPath), aging);
  step.redo();
  assert.equal(doc.edits.recordSortOrders[':s0'], 'Ascending');
  await doc.save(uri, false);
  const reopened = await Report.open(uri);
  assert.equal(reopened.layout.recordSorts.keys[0].direction, 'Ascending');
  reopened.change([{group:'recordSortOrders', id:':s0', value:'Descending'}], reopened.epoch);
  await reopened.save(uri, false);
  assert.equal((await Report.open(uri)).layout.recordSorts.keys[0].direction, 'Descending');
});
test('pending directions survive a new sort and removal cannot reuse a stale id', async t => {
  const dir = await fs.mkdtemp(path.join(os.tmpdir(), 'rptstudio-sort-'));
  t.after(() => fs.rm(dir, {recursive:true, force:true}));
  const uri = {fsPath:path.join(dir, 'Order.rpt')};
  await fs.copyFile(path.resolve(__dirname, '../../../tests/fixtures/meridian/InvoiceAgingRecordSort.rpt'), uri.fsPath);
  const doc = await Report.open(uri);
  const epoch = doc.epoch;
  doc.change([{group:'recordSortOrders', id:':s0', value:'Ascending'}], epoch);
  const add = await doc.setRecordSort({action:'Add', scope:'', field:'invoice.due_date'}, epoch);
  const order = () => doc.layout.recordSorts.keys.map(k => [k.field,k.direction]);
  assert.deepEqual(order(), [['invoice.amount_net','Ascending'],['invoice.due_date','Ascending']]);
  await add.undo();
  assert.equal(doc.edits.recordSortOrders[':s0'],'Ascending');
  await add.redo();
  const remove = {action:'Remove', scope:'', field:'invoice.amount_net', id:':s0'};
  await assert.rejects(doc.setRecordSort(remove, epoch), /report changed/i);
  await doc.setRecordSort(remove, doc.epoch);
  await assert.rejects(doc.setRecordSort(remove, doc.epoch), /choose a record sort/i);
  await doc.save(uri,true);
  const saved = await Report.open(uri);
  assert.deepEqual(saved.layout.recordSorts.keys.map(k => [k.id,k.field]), [[':s0','invoice.due_date']]);
});
// The same report, rows and orders as the Windows hand-over in tools/Test-RecordSorts.ps1, without the editors.
test('VS Code reorders the detail sorts of a Visual Studio save and the rows print in each order', async t => {
  const {CODE, NAME, ROWS, VISUAL_STUDIO, VS_CODE, printedMarks, sortKeys} = require('./record-sort-handoff.cjs');
  const dir = await fs.mkdtemp(path.join(os.tmpdir(), 'rptstudio-sort-'));
  t.after(() => fs.rm(dir, {recursive:true, force:true}));
  const uri = {fsPath:path.join(dir, 'Handoff.rpt')};
  async function prints(bytes, marks) {
    const printed = await run('print-report', bytes, {rows:ROWS});
    assert.deepEqual(printed.warnings, []);
    const page = await run('print-page', Buffer.from(printed.pdf,'base64'), 1);
    assert.deepEqual([page.count, printedMarks(page.text)], [1, marks]);
  }
  let bytes = await fs.readFile(path.resolve(__dirname, '../../../tests/fixtures/meridian/BasicSyntax.rpt'));
  await prints(bytes, 'A B C D E');
  for (const edit of [{SetRecordSort:{Scope:'', Action:'Add', Field:CODE}}, {SetRecordSort:{Scope:'', Action:'Add', Field:NAME}},
    {Changes:{RecordSortOrders:{':s1':'Descending'}}}])
    bytes = await run('edit-v1', bytes, {Revision:(await run('inspect',bytes)).revision, ...edit});
  await prints(bytes, VISUAL_STUDIO.marks);
  await fs.writeFile(uri.fsPath, bytes);

  const doc = await Report.open(uri);
  assert.deepEqual(sortKeys(doc.layout), VISUAL_STUDIO.keys);
  await doc.setRecordSort({action:'Up', scope:'', field:NAME, id:':s1'}, doc.epoch);
  await doc.save(uri, true);
  assert.deepEqual(sortKeys((await Report.open(uri)).layout), VS_CODE.keys);
  await prints(await fs.readFile(uri.fsPath), VS_CODE.marks);
});

test('native writes reject unknown edit properties without producing a saved report', async () => {
  const bytes = await fs.readFile(sample);
  const id = heading(await run('inspect',bytes)).id;
  await assert.rejects(run('save-design',bytes,{captions:{[id]:'Lost edit'}}), /captions/i);
  const bounds = {left:20,top:30,width:200,height:100,rotation:90};
  await assert.rejects(run('save-design',bytes,{bounds:{[id]:bounds}}), /rotation/i);
});

test('a rejected save keeps the pending label and supports recovery with Save As', async t => {
  const {doc,uri} = await fixture(t);
  const item = heading(doc.layout);
  doc.change([{group:'labels',id:item.id,value:'Recovered heading'}],doc.epoch);
  const original = await fs.readFile(uri.fsPath);
  const {left,top,width,height} = item.bounds;
  const bad = doc.change([{group:'bounds',id:item.id,value:{left,top,width,height,rotation:90}}],doc.epoch);
  await assert.rejects(doc.save(uri,true), /rotation/i);
  assert.deepEqual(await fs.readFile(uri.fsPath),original);
  assert.equal(doc.edits.labels[item.id],'Recovered heading');
  bad.undo();
  const copy = {fsPath:uri.fsPath+'.recovered.rpt'};
  await doc.save(copy,false);
  assert.equal(heading((await Report.open(copy)).layout).text,'Recovered heading');
  assert.deepEqual(await fs.readFile(uri.fsPath),original);
});

test('an incompatible worker or an obsolete layout cannot apply a pending edit', async t => {
  const {doc,uri} = await fixture(t);
  const item = heading(doc.layout);
  const changed = await run('save-design',doc.bytes,{labels:{[item.id]:'New revision'}});
  const request = {revision:doc.layout.revision,changes:{labels:{[item.id]:'Stale edit'}}};
  await assert.rejects(run('edit-v1',changed,request),/different report revision/);
  await assert.rejects(run('edit-v2',doc.bytes,request),/protocol version/);
  doc.change([{group:'labels',id:item.id,value:'Keep this edit'}],doc.epoch);
  doc.layout.writeVersion = 2;
  await assert.rejects(doc.save(uri,true),/different save protocols/);
  assert.deepEqual(await fs.readFile(uri.fsPath),await fs.readFile(sample));
  assert.equal(doc.edits.labels[item.id],'Keep this edit');
});

async function fixture(t, source = sample) {
  const dir = await fs.mkdtemp(path.join(os.tmpdir(), 'rptstudio-code-'));
  t.after(() => fs.rm(dir, {recursive:true,force:true}));
  const uri = {fsPath:path.join(dir,'report.rpt')};
  await fs.copyFile(source, uri.fsPath);
  return {uri, doc:await Report.open(uri)};
}
test('report print date has one undo step and survives native save and reopen', async t => {
  const {doc, uri} = await fixture(t);
  const original = doc.layout.printDateAndTime;
  const label = heading(doc.layout);
  const selected = doc.layout.sections.flatMap(s => s.objects).find(o => o.formatIndex > label.formatIndex);
  doc.change([{group:'labels',id:label.id,value:'A caption with multiple lines\nNew paragraph'}],doc.epoch);
  const target = {scope:'',id:selected.id,index:selected.formatIndex};
  const fixed = {current:false,date:'2000-02-29',time:'23:59:58'};
  const edit = await doc.setPrintDateAndTime(fixed, target, doc.epoch);
  assert.deepEqual(edit.selection, {scope:'',id:doc.layout.sections.flatMap(s => s.objects).find(o => o.formatIndex === selected.formatIndex).id});
  assert.deepEqual(edit.undoSelection, {scope:'',id:selected.id});
  assert.deepEqual(doc.layout.printDateAndTime, fixed);
  await edit.undo();
  assert.deepEqual(doc.layout.printDateAndTime, original);
  await edit.redo();
  await assert.rejects(doc.setPrintDateAndTime({...fixed, time:'24:00:12'}, target, doc.epoch), /print time/i);
  await doc.save(uri, true);
  assert.deepEqual((await Report.open(uri)).layout.printDateAndTime, fixed);
});
test('a running total has its own undo step, can be placed and survives save and reopen', async t => {
  const ledger = path.resolve(__dirname, '../../../tests/fixtures/ledger/Ledger.rpt');
  const {doc, uri} = await fixture(t, ledger);
  const before = doc.layout.runningTotals, epoch = doc.epoch;
  const total = {scope:'', name:'Minimum per branch', field:'Entry.Amount', function:'Percentile',
    parameter:0, reset:{group:1}};
  const added = await doc.insertRunningTotal(total, {}, epoch);
  const created = doc.layout.runningTotals.at(-1);
  assert.deepEqual(doc.layout.runningTotals.slice(0,-1), before);
  assert.equal(created.parameter, 0);
  assert.equal(created.resetOn, 'OnChangeOfGroup');
  assert.deepEqual(added.selection, {scope:'',id:undefined});
  assert.ok(doc.layout.reportFields.some(f => f.source === '#Minimum per branch' && f.kind === 'Running total'));
  await assert.rejects(doc.insertRunningTotal(total, {}, epoch), /report changed/);
  await added.undo();
  assert.deepEqual(doc.layout.runningTotals, before);
  await added.redo();
  await assert.rejects(doc.insertRunningTotal({...total,name:'MINIMUM PER BRANCH'}, {}, doc.epoch), /already exists/);
  assert.deepEqual(doc.layout.runningTotals.at(-1), created);
  const section = doc.layout.sections.findIndex(s => s.name === 'Details');
  const placement = await doc.insert({scope:'', section, kind:'Field', name:'BranchLow', binding:'#Minimum per branch',
    bindingKind:'Running total', bounds:{left:30,top:480,width:1400,height:240}}, doc.epoch);
  function placed(report) { return report.layout.sections[section].objects.find(o => o.name === 'BranchLow'); }
  assert.equal(placed(doc).binding, '#Minimum per branch');
  await placement.undo();
  assert.equal(placed(doc), undefined);
  assert.deepEqual(doc.layout.runningTotals.at(-1), created);
  await placement.redo();
  assert.deepEqual(await fs.readFile(uri.fsPath), await fs.readFile(ledger));
  await doc.save(uri,true);
  const reopened = await Report.open(uri);
  assert.deepEqual(reopened.layout.runningTotals.at(-1), created);
  assert.equal(placed(reopened).detail, 'Running 0th percentile of {Entry.Amount} · Evaluate every record · Reset on change of group 1');
});

test('running totals can be edited, renamed and deleted with undo, and reject in-use deletion', async t => {
  const ledger = path.resolve(__dirname, '../../../tests/fixtures/ledger/Ledger.rpt');
  const {doc, uri} = await fixture(t, ledger);
  await doc.insertRunningTotal({scope:'', name:'Branch total', field:'Entry.Amount', function:'Sum', reset:{group:1}}, {}, doc.epoch);
  const section = doc.layout.sections.findIndex(s => s.name === 'Details');
  await doc.insert({scope:'', section, kind:'Field', name:'NewTotal', binding:'#Branch total',
    bindingKind:'Running total', bounds:{left:30,top:480,width:1400,height:240}}, doc.epoch);

  // Edit with undo/redo
  const editStep = await doc.setRunningTotal({scope:'', action:'Edit', name:'Branch total',
    definition:{scope:'', name:'Branch total', field:'Entry.Price', function:'Average', reset:{group:1}}}, {scope:''}, doc.epoch);
  assert.equal(doc.layout.runningTotals.at(-1).function, 'Average');
  await editStep.undo();
  assert.equal(doc.layout.runningTotals.at(-1).function, 'Sum');
  await editStep.redo();
  assert.equal(doc.layout.runningTotals.at(-1).function, 'Average');

  // No-op edit returns undefined instead of recording an empty undo step
  const noopEdit = await doc.setRunningTotal({scope:'', action:'Edit', name:'Branch total',
    definition:{scope:'', name:'Branch total', field:'Entry.Price', function:'Average', reset:{group:1}}}, {scope:''}, doc.epoch);
  assert.equal(noopEdit, undefined);

  // Rename with undo/redo rewrites placement
  const renameStep = await doc.setRunningTotal({scope:'', action:'Rename', name:'Branch total', newName:'Renamed total'}, {scope:''}, doc.epoch);
  assert.equal(doc.layout.runningTotals.at(-1).name, 'Renamed total');
  assert.equal(doc.layout.sections[section].objects.find(o => o.name === 'NewTotal').binding, '#Renamed total');
  await renameStep.undo();
  assert.equal(doc.layout.runningTotals.at(-1).name, 'Branch total');
  await renameStep.redo();
  assert.equal(doc.layout.runningTotals.at(-1).name, 'Renamed total');

  // In-use refusal when a conditional formatting formula references the running total
  const amount = doc.layout.sections[section].objects.find(o => o.binding === 'Entry.Amount' && o.formatIndex != null);
  const fmtStep = await doc.setObjectFormat({target:{scope:'', index:amount.formatIndex},
    properties:[{key:'FontColor', formula:'If {#Renamed total} > 0 Then crRed Else crBlack', syntax:'Crystal'}]}, doc.epoch);
  await assert.rejects(doc.setRunningTotal({scope:'', action:'Delete', name:'Renamed total'}, {scope:''}, doc.epoch), /Field is in use\./);
  await fmtStep.undo();

  // Delete removes placement and definition with undo/redo, and survives save/reopen
  const deleteStep = await doc.setRunningTotal({scope:'', action:'Delete', name:'Renamed total'}, {scope:''}, doc.epoch);
  assert.equal(doc.layout.runningTotals.some(x => x.name === 'Renamed total'), false);
  assert.equal(doc.layout.sections[section].objects.find(o => o.name === 'NewTotal'), undefined);
  await deleteStep.undo();
  assert.equal(doc.layout.runningTotals.some(x => x.name === 'Renamed total'), true);
  await deleteStep.redo();
  await doc.save(uri, true);
  const reopened = await Report.open(uri);
  assert.equal(reopened.layout.runningTotals.some(x => x.name === 'Renamed total'), false);
});

test('parameter fields are created, edited, renamed and deleted with undo, and survive save and reopen', async t => {
  const {doc, uri} = await fixture(t);
  const definitions = layout => layout.parameterDefinitions.map(p => p.definition);
  const label = heading(doc.layout);
  doc.change([{group:'labels',id:label.id,value:'Pending caption'}],doc.epoch);
  const region = {name:'Region', type:'String', promptText:'Choose a region', descriptionOnly:false, optional:false,
    allowCustomValues:false, allowMultipleValues:true, valueKind:'Discrete', values:[{value:'N',description:'North'},{value:'S',description:null}],
    defaultValue:'N', minLength:null, maxLength:null, editMask:'', minValue:null, maxValue:null, showOnPanel:'Editable'};
  const selection = {id:label.id};
  const created = await doc.setParameter({scope:'', action:'Create', definition:region}, selection, doc.epoch);
  assert.deepEqual(definitions(doc.layout), [region]);
  assert.equal(heading(doc.layout).text, 'Pending caption');
  await created.undo();
  assert.deepEqual(definitions(doc.layout), []);
  await created.redo();
  const edited = {...region, promptText:'Pick regions', valueKind:'DiscreteAndRange'};
  const edit = await doc.setParameter({scope:'', action:'Edit', name:'Region', definition:edited}, selection, doc.epoch);
  assert.deepEqual(definitions(doc.layout), [edited]);
  await edit.undo();
  assert.deepEqual(definitions(doc.layout), [region]);
  await edit.redo();
  await doc.setParameter({scope:'', action:'Rename', name:'Region', newName:'Sales region'}, selection, doc.epoch);
  assert.deepEqual(definitions(doc.layout), [{...edited, name:'Sales region'}]);
  await assert.rejects(doc.setParameter({scope:'', action:'Create', definition:{...region, name:'sales REGION'}}, selection, doc.epoch), /already exists/);
  await assert.rejects(doc.setParameter({scope:'', action:'Create', definition:{...region, name:'Limit', type:'Number',
    values:[{value:'abc', description:null}], defaultValue:null}}, selection, doc.epoch), /as a number/);
  assert.deepEqual(definitions(doc.layout), [{...edited, name:'Sales region'}]);
  await doc.save(uri, true);
  const reopened = await Report.open(uri);
  assert.deepEqual(definitions(reopened.layout), [{...edited, name:'Sales region'}]);
  assert.equal(heading(reopened.layout).text, 'Pending caption');
  const removed = await doc.setParameter({scope:'', action:'Delete', name:'Sales region'}, selection, doc.epoch);
  assert.deepEqual(definitions(doc.layout), []);
  await removed.undo();
  assert.deepEqual(definitions(doc.layout).map(d => d.name), ['Sales region']);
});
test('the file path field prints the path of the open file and stays blank without one', async t => {
  const {uri} = await fixture(t);
  await fs.copyFile(path.resolve(__dirname,'../../../tests/fixtures/meridian/BasicSyntax.rpt'),uri.fsPath);
  const doc = await Report.open(uri);
  await doc.insert({scope:'',section:0,kind:'Field',name:'FilePath',bindingKind:'Special',binding:'File Path and Name',
    bounds:{left:0,top:0,width:9000,height:300}},doc.epoch);
  const row = {'customer.name':'Example'}, invented = '/reports/Invented "Q4" & more.rpt';
  const texts = async () => {
    const printed = await doc.print(JSON.stringify({rows:[row]}),{});
    const preview = await doc.preview('',JSON.stringify(row),'preview-row');
    return {page:(await run('print-page',Buffer.from(printed.pdf,'base64'),1)).text, warnings:printed.warnings.join(' '),
      row:preview.sections.flatMap(s => s.objects).map(o => o.text).join('\n')};
  };
  const blank = await texts();
  assert.match(blank.warnings,/File Path and Name prints nothing/);
  assert.ok(!blank.page.includes('Invented') && !blank.row.includes('Invented'));
  doc.uri = {scheme:'file',fsPath:invented};
  const named = await texts();
  assert.equal(named.warnings,'');
  assert.ok(named.page.includes(invented), named.page);
  assert.ok(named.row.includes(invented), named.row);
});
test('native Save, undo after saving, redo, Save As and external changes', async t => {
  const {doc,uri} = await fixture(t);
  const item = heading(doc.layout);
  const change = doc.change([{group:'labels',id:item.id,value:'Saved in Code'}],doc.epoch);
  await doc.save(uri,true);
  assert.equal(heading(await run('inspect', await fs.readFile(uri.fsPath))).text,'Saved in Code');
  change.undo();
  const clone = {fsPath:uri.fsPath+'.copy.rpt'};
  await doc.save(clone,false);
  await assertOnlyClockChanged(clone.fsPath, await fs.readFile(sample));
  change.redo();
  await fs.writeFile(uri.fsPath,'Concurrent change');
  await assert.rejects(doc.save(uri,true),/changed on disk/);
  assert.equal(await fs.readFile(uri.fsPath,'utf8'),'Concurrent change');
});
test('saved clocks follow edited Save and Save As while caption and structural history keep the last durable clock', async t => {
  const {uri} = await fixture(t);
  const base = await fs.readFile(path.resolve(__dirname,'../../../tests/fixtures/meridian/BasicSyntax.rpt'));
  const model = await run('inspect',base);
  const field = model.scripts.find(s => s.name === 'BasicHello');
  const source = '"Clock" & ToText(Year(ModificationDate),0,"") & "x" & ToText(Month(ModificationDate),0,"") & "x" & ToText(Day(ModificationDate),0,"") & "x" & ToText(Hour(ModificationTime),0,"") & "x" & ToText(Minute(ModificationTime),0,"") & "x" & ToText(Second(ModificationTime),0,"")';
  const original = await run('edit-v1',base,{revision:model.revision,setScript:{scope:'',kind:field.kind,name:field.name,ordinal:field.ordinal,syntax:'Crystal',resultType:'String',text:source}});
  await fs.writeFile(uri.fsPath,original);
  const doc = await Report.open(uri);
  const copy = {fsPath:uri.fsPath+'.copy.rpt'};
  await doc.save(copy,false);
  assert.deepEqual(await fs.readFile(copy.fsPath),original);
  const row = JSON.stringify({'customer.name':'Example'});
  const read = async bytes => {
    const preview = await run('preview-row',bytes,{id:'',data:row});
    return preview.sections.flatMap(s => s.objects).find(o => /^Clock[\d,]+x\d+x\d+x\d+x\d+x\d+$/.test(o.text)).text;
  };
  const clock = async report => {
    let snapshot;
    await report.print(JSON.stringify({rows:[JSON.parse(row)]}),{},undefined,undefined,false,bytes => {snapshot=bytes;});
    return read(snapshot);
  };
  const entered = await read(original);
  const insert = await doc.insert({scope:'',section:0,kind:'Text',name:'ClockCaption',text:'One',
    bounds:{left:30,top:30,width:1400,height:300}},doc.epoch);
  assert.equal(await clock(doc),entered);
  await doc.save(copy,false);
  assert.deepEqual(await fs.readFile(uri.fsPath),original);
  assert.notEqual(await read(await fs.readFile(copy.fsPath)),entered);
  assert.equal(await clock(doc),entered);
  await doc.save(uri,true);
  const disk = await fs.readFile(uri.fsPath), savedTime = await read(disk);
  assert.notEqual(savedTime,entered);
  assert.equal(await clock(doc),savedTime);
  await insert.undo();
  assert.equal(await clock(doc),savedTime);
  assert.ok(!doc.layout.sections.flatMap(s => s.objects).some(o => o.name==='ClockCaption'));
  await insert.redo();
  await doc.save(uri,true);
  assert.deepEqual(await fs.readFile(uri.fsPath),disk);
  const caption = doc.layout.sections.flatMap(s => s.objects).find(o => o.name==='ClockCaption');
  const text = doc.change([{group:'labels',id:caption.id,value:'Two'}],doc.epoch);
  assert.equal(await clock(await Report.open(uri,await doc.backup())),savedTime);
  text.undo();
  await doc.save(uri,true);
  assert.deepEqual(await fs.readFile(uri.fsPath),disk);
});
test('hot-exit backup restores unsaved bytes and its original conflict check', async t => {
  const {doc,uri} = await fixture(t);
  doc.change([{group:'labels', id:heading(doc.layout).id, value:'Recovered'}],doc.epoch);
  const copy = await doc.backup();
  const restored = await Report.open(uri,copy);
  assert.equal(heading(restored.layout).text,'Recovered');
  await restored.save(uri,true);
  await doc.revert();
  assert.equal(heading(doc.layout).text,'Recovered');
  await fs.writeFile(uri.fsPath,'External');
  const stale=await Report.open(uri,copy);
  await assert.rejects(stale.save(uri,true),/changed on disk/);
});

test('a recovered edited child dates its Save As when the external report was replaced', async t => {
  const {uri} = await fixture(t);
  const baseline = await fs.readFile(path.resolve(__dirname,'../../../tests/fixtures/meridian/SharedInvoices.rpt'));
  await fs.writeFile(uri.fsPath,baseline);
  const doc = await Report.open(uri);
  const field = doc.layout.subreports[0].layout.scripts.find(s => s.name === 'SharedAccumulate');
  await doc.setScript({scope:'/1',kind:field.kind,ordinal:field.ordinal,name:field.name,syntax:'Crystal',resultType:'String',text:'"Child after recovery"'},doc.epoch);
  const backup = await doc.backup();
  const replacement = await fs.readFile(sample);
  await fs.writeFile(uri.fsPath,replacement);
  const recovered = await Report.open(uri,backup);
  const readClock = async bytes => {
    const clock = await run('new-subreport-clock',bytes,{scope:'/1',created:false});
    return [clock.day,clock.seconds];
  };
  const initial = await readClock(baseline);
  assert.deepEqual(await readClock(await recovered.previewBytes()),initial);
  await assert.rejects(recovered.save(uri,true),/changed on disk/);
  const copy = {fsPath:uri.fsPath+'.recovered.rpt'};
  await recovered.save(copy,false);
  assert.notDeepEqual(await readClock(await fs.readFile(copy.fsPath)),initial);
  assert.deepEqual(await fs.readFile(uri.fsPath),replacement);
});

test('group order edits survive backup and native save, and support undo back to the original file', async t => {
  const {uri} = await fixture(t);
  const original = await fs.readFile(path.resolve(__dirname, '../../../tests/fixtures/meridian/TransitTime.rpt'));
  await fs.writeFile(uri.fsPath, original);
  const doc = await Report.open(uri);
  const group = doc.layout.groups.find(g => g.field === '@TransitDays');
  assert.equal(group.order, 'Ascending');
  const patch = {group:'groupOrders', id:group.id, value:'Descending'};
  const edit = doc.change([patch], doc.epoch);
  assert.throws(() => doc.change([{...patch, value:'Specified'}],doc.epoch), /Invalid report edit/);
  const control = doc.layout.sections.flatMap(s=>s.objects).find(o=>o.id);
  assert.throws(() => doc.change([{...patch, id:control.id}],doc.epoch), /Unknown report edit target/);
  assert.throws(() => doc.change([{...patch, group:'labels'}],doc.epoch), /Unknown report edit target/);
  assert.equal((await Report.open(uri, await doc.backup())).layout.groups[0].order, 'Descending');
  edit.undo();
  await doc.save(uri, true);
  assert.deepEqual(await fs.readFile(uri.fsPath), original);
  edit.redo();
  await doc.save(uri, true);
  assert.equal((await Report.open(uri)).layout.groups[0].order, 'Descending');
});
test('named groups and an order formula are one undo step each and keep the pending edits', async t => {
  const {uri} = await fixture(t);
  const original = await fs.readFile(path.resolve(__dirname, '../../../tests/fixtures/meridian/TransitTime.rpt'));
  await fs.writeFile(uri.fsPath, original);
  const doc = await Report.open(uri);
  const field = () => doc.layout.sections.flatMap(s => s.objects).find(o => o.name === 'DetShipId');
  const group = doc.layout.groups[0].id, {id} = field(), bounds = twips(field().bounds), moved = {...bounds, left:bounds.left + 20};
  doc.change([{group:'bounds', id, value:moved}], doc.epoch);
  const named = [{name:'Slow', operator:'GreaterOrEqual', value:'5'}, {name:'Quick', operator:'Between', value:'0', to:'2'}];
  const change = {scope:'', group, order:'Specified', details:{named, others:'Together', othersName:'Others'}};
  await assert.rejects(doc.setGroupOrder({...change, details:{...change.details, named:[{...named[0], value:'five'}]}}, doc.epoch),
    /Enter a number for the group "Slow"/);
  const step = await doc.setGroupOrder(change, doc.epoch);
  assert.deepEqual(step.selection, {scope:'', id:group});
  const details = () => doc.layout.groups[0].orderDetails;
  assert.deepEqual(details(), {named:[{...named[0], value:'5.00'}, {...named[1], value:'0.00', to:'2.00'}], others:'Together', othersName:'Others'});
  assert.deepEqual(twips(field().bounds), moved);
  // The radio buttons belong to the two ordinary orders.
  assert.throws(() => doc.change([{group:'groupOrders', id:group, value:'Descending'}], doc.epoch), /Unknown report edit target/);
  assert.ok(await doc.setGroupOrder({...change, details:details()}, doc.epoch) === undefined, 'The same named groups made an undo step');
  await step.undo();
  assert.equal(doc.layout.groups[0].order, 'Ascending');
  assert.deepEqual(doc.edits.bounds[id], moved);
  await step.redo();
  await doc.setGroupOrder({scope:'', group, order:'Formula', details:{formula:'crDescendingOrder', syntax:'Crystal'}}, doc.epoch);
  // The records before the field grew, so it has another ID now.
  doc.change([{group:'bounds', id:field().id, value:bounds}], doc.epoch);
  const back = await doc.setGroupOrder({scope:'', group, order:'Ascending'}, doc.epoch);
  assert.deepEqual([doc.layout.groups[0].order, details(), twips(field().bounds)], ['Ascending', undefined, bounds]);
  await back.undo();
  await doc.save(uri, true);
  assert.deepEqual((await Report.open(uri)).layout.groups[0].orderDetails, {formula:'crDescendingOrder', syntax:'Crystal'});
});
test('calendar interval edits validate the selected group and survive undo, backup and native save', async t => {
  const {uri} = await fixture(t);
  const source = await fs.readFile(path.resolve(__dirname,'../../../tests/fixtures/meridian/CarrierScorecard.rpt'));
  const {revision} = await run('inspect',source);
  const monthly = await run('edit-v1',source,{revision,insertGroup:{
    scope:'',field:'carrier_scorecard.period_month',order:'Descending',interval:'Monthly'
  }});
  await fs.writeFile(uri.fsPath,monthly);
  const doc = await Report.open(uri);
  const [outer, dated] = doc.layout.groups;
  const patch = {group:'groupIntervals', id:dated.id, value:'Quarterly'};
  assert.throws(() => doc.change([{...patch,id:outer.id}],doc.epoch),/Unknown report edit target/);
  assert.throws(() => doc.change([{...patch,value:'Hourly'}],doc.epoch),/Invalid report edit/);
  const edit = doc.change([patch,{group:'groupOrders',id:dated.id,value:'Ascending'}],doc.epoch);
  const savedGroup = (await Report.open(uri,await doc.backup())).layout.groups[1];
  assert.deepEqual([savedGroup.interval,savedGroup.order],['Quarterly','Ascending']);
  edit.undo();
  await doc.save(uri,true);
  assert.deepEqual(await fs.readFile(uri.fsPath),monthly);
  edit.redo();
  await doc.save(uri,true);
  assert.deepEqual((await Report.open(uri)).layout.groups,[outer,savedGroup]);
});
test('independent editors saving the same revision keep the winner and can recover the other edit', async t => {
  const {doc, uri} = await fixture(t);
  const documents = [doc, await Report.open(uri), await Report.open(uri)];
  const labels = ['First revision', 'Second revision', 'Third revision'];
  const recovered = await Promise.all(documents.map(async (editor, index) => {
    editor.change([{group:'labels', id:heading(editor.layout).id, value:labels[index]}], editor.epoch);
    return Report.open(uri, await editor.backup());
  }));
  const saves = await Promise.allSettled(recovered.map(editor => editor.save(uri, true)));
  const winner = saves.findIndex(result => result.status === 'fulfilled');
  assert.equal(saves.filter(result => result.status === 'fulfilled').length, 1);
  for (const [index, result] of saves.entries()) {
    if (index === winner) continue;
    assert.match(result.reason.message, /changed on disk/);
    const copy = {fsPath:uri.fsPath + '.' + index + '.rpt'};
    await recovered[index].save(copy, false);
    assert.equal(heading((await Report.open(copy)).layout).text, labels[index]);
  }
  assert.equal(heading((await Report.open(uri)).layout).text, labels[winner]);
  assert.equal((await fs.readdir(path.dirname(uri.fsPath))).length, 3);
});
test('Save As to another spelling of the original path checks its revision', async t => {
  const {doc, uri} = await fixture(t);
  const alias = {fsPath:path.dirname(uri.fsPath) + path.sep + '.' + path.sep + path.basename(uri.fsPath)};
  await fs.writeFile(uri.fsPath, 'Changed outside the editor');
  await assert.rejects(doc.save(alias, false), /changed on disk/);
  assert.equal(await fs.readFile(uri.fsPath, 'utf8'), 'Changed outside the editor');
});
test('Save As tracks the saved undo position through an alias but leaves a copy independent', async t => {
  const {uri} = await fixture(t);
  const dir = path.dirname(uri.fsPath);
  const link = path.join(dir, 'linked');
  const physical = path.join(dir, 'physical');
  await fs.mkdir(physical);
  await fs.symlink(physical, link, 'junction');
  const source = {fsPath:path.join(physical, 'invoice.rpt')};
  await fs.copyFile(sample, source.fsPath);
  const doc = await Report.open({fsPath:path.join(link, 'invoice.rpt')});
  const caption = heading(doc.layout).id;
  const edit = value => {
    doc.newest = doc.change([{group:'labels', id:caption, value}], doc.epoch);
    doc.inlineDirty = true;
  };
  edit('Replacement');
  doc.fromBackup = true;
  await doc.saveLatest(source, false, undefined, () => {});
  assert.equal(doc.savedNewest, doc.newest);
  assert.equal(doc.inlineDirty, false);
  assert.equal(doc.fromBackup, false);
  assert.equal(heading((await Report.open(source)).layout).text, 'Replacement');

  const saved = doc.savedNewest;
  edit('Copy');
  await doc.saveLatest(uri, false, undefined, () => {});
  assert.equal(doc.savedNewest, saved);
  assert.equal(doc.inlineDirty, true);
  assert.equal(heading((await Report.open(uri)).layout).text, 'Copy');
  assert.equal(heading((await Report.open(source)).layout).text, 'Replacement');
});

test('Save As through a directory link protects a changed or deleted original', async t => {
  const {uri} = await fixture(t);
  const parent = path.dirname(uri.fsPath);
  const link = path.join(parent,'linked');
  const physical = path.join(parent,'physical');
  await fs.mkdir(physical);
  await fs.symlink(physical,link,'junction');
  const source = {fsPath:path.join(physical,'invoice.rpt')};
  const alternate = {fsPath:path.join(link,'invoice.rpt')};
  await fs.copyFile(sample,source.fsPath);
  const doc = await Report.open(alternate);
  await fs.writeFile(source.fsPath,'Another editor saved this');
  await assert.rejects(doc.save(source,false),/changed on disk/);
  assert.equal(await fs.readFile(source.fsPath,'utf8'),'Another editor saved this');
  await fs.unlink(source.fsPath);
  await assert.rejects(doc.save(source,false),/changed on disk/);
  await assert.rejects(fs.stat(source.fsPath),{code:'ENOENT'});
});
test('an Edit Text Object session is one undo step that backup, save and reopen keep', async t => {
  const {doc,uri} = await fixture(t);
  const item = heading(doc.layout);
  const type = value => doc.change([{group:'labels',id:item.id,value}],doc.epoch,'session-1');
  // The first keystroke on a clean report returns the undo step that marks it dirty.
  const step = type('C');
  assert.ok(step);
  assert.equal(type('Cu'), undefined);
  assert.equal(type('Customers typed inline'), undefined);
  assert.equal(doc.edits.labels[item.id], 'Customers typed inline');
  // A backup while the box is open has the text typed so far.
  assert.equal(heading((await Report.open(uri,await doc.backup())).layout).text, 'Customers typed inline');
  // So does a save, which also ends the joining: the next keystroke is a new step.
  assert.equal(await doc.save(uri,true), false);
  assert.equal(heading((await Report.open(uri)).layout).text, 'Customers typed inline');
  const afterSave = type('Customers typed inline, then saved');
  assert.ok(afterSave && afterSave !== step);
  assert.equal(type('Customers typed inline, then saved twice'), undefined);
  assert.deepEqual(doc.endGesture('session-1'), {entry:afterSave, unchanged:false});
  assert.equal(doc.endGesture('session-1'), undefined);
  // Each step takes back its part of the session, and redo puts the last text back.
  assert.equal(afterSave.undo(), true);
  assert.equal(doc.edits.labels[item.id], 'Customers typed inline');
  assert.equal(step.undo(), true);
  assert.equal(doc.edits.labels[item.id], undefined);
  assert.equal(step.redo(), true);
  assert.equal(afterSave.redo(), true);
  assert.equal(doc.edits.labels[item.id], 'Customers typed inline, then saved twice');
  // Another edit (here the sidebar field) or an undo between two keystrokes also starts a new step.
  assert.ok(doc.change([{group:'labels',id:item.id,value:'Session two'}],doc.epoch,'session-2'));
  assert.ok(doc.change([{group:'labels',id:item.id,value:'Sidebar edit'}],doc.epoch));
  assert.ok(doc.change([{group:'labels',id:item.id,value:'Session two again'}],doc.epoch,'session-2'));
  const undone = doc.change([{group:'labels',id:item.id,value:'Session three'}],doc.epoch,'session-3');
  assert.equal(undone.undo(), true);
  assert.equal(doc.edits.labels[item.id], 'Session two again');
  assert.ok(doc.change([{group:'labels',id:item.id,value:'Session three again'}],doc.epoch,'session-3'));
  assert.equal(await doc.save(uri,true), false);
  assert.equal(heading((await Report.open(uri)).layout).text, 'Session three again');
});

test('an Edit Text Object session that ends at its starting caption is no change, also for CRLF and blank captions', async t => {
  const {doc,uri} = await fixture(t);
  const item = heading(doc.layout);
  const original = await fs.readFile(uri.fsPath);
  // Escape as the only change: the session typed a caption and then put the stored one back.
  const step = doc.change([{group:'labels',id:item.id,value:'Typed, then cancelled'}],doc.epoch,'escape');
  assert.ok(step);
  assert.equal(doc.change([{group:'labels',id:item.id,value:null}],doc.epoch,'escape'), undefined);
  assert.deepEqual(Object.keys(doc.edits.labels), []);
  assert.deepEqual(doc.endGesture('escape'), {entry:step, unchanged:true});
  // The host takes the empty step off the workbench stack. Its undo and redo change nothing,
  // so they neither rerender the view nor bring back the cancelled text.
  const version = doc.editVersion;
  assert.equal(step.undo(), false);
  assert.equal(step.redo(), false);
  assert.equal(doc.editVersion, version);
  assert.deepEqual(Object.keys(doc.edits.labels), []);
  // A session that starts on a pending CRLF caption or a pending blank caption, and is edited
  // back to it, ends with exactly that caption.
  for (const start of ['First line\r\nSecond line', '']) {
    const pending = doc.change([{group:'labels',id:item.id,value:start}],doc.epoch);
    const session = 'back to ' + JSON.stringify(start);
    assert.ok(doc.change([{group:'labels',id:item.id,value:'Other text'}],doc.epoch,session));
    assert.equal(doc.change([{group:'labels',id:item.id,value:start}],doc.epoch,session), undefined);
    assert.equal(doc.edits.labels[item.id], start);
    assert.equal(doc.endGesture(session).unchanged, true);
    assert.equal(pending.undo(), true);
  }
  assert.deepEqual(Object.keys(doc.edits.labels), []);
  // A blank caption is a real edit of a caption that has text.
  const blank = doc.change([{group:'labels',id:item.id,value:''}],doc.epoch,'blank');
  assert.ok(blank);
  assert.equal(doc.endGesture('blank').unchanged, false);
  assert.equal(blank.undo(), true);
  await doc.save(uri,true);
  assert.deepEqual(await fs.readFile(uri.fsPath), original);
});

test('a keystroke that arrives while the report is written is reported and written by the next save', async t => {
  const {doc,uri} = await fixture(t);
  const item = heading(doc.layout);
  assert.ok(doc.change([{group:'labels',id:item.id,value:'Before the write'}],doc.epoch,'typing'));
  const saving = doc.save(uri,true);
  await new Promise(resolve => setImmediate(resolve));
  // The save ended the joining when it started, so this keystroke is a step of its own.
  assert.ok(doc.change([{group:'labels',id:item.id,value:'During the write'}],doc.epoch,'typing'));
  assert.equal(await saving, true);
  assert.equal(heading((await Report.open(uri)).layout).text, 'Before the write');
  assert.equal(await doc.save(uri,true), false);
  assert.equal(heading((await Report.open(uri)).layout).text, 'During the write');
});

test('undo after the first caption write lets Save finish with the same caption on disk and in the editor', async t => {
  const {doc,uri} = await fixture(t);
  const id = heading(doc.layout).id;
  const original = await fs.readFile(uri.fsPath);
  const caption = doc.change([{group:'labels',id,value:'Caption at Ctrl+S'}], doc.epoch, 'typing');
  doc.endGesture('typing');
  doc.newest = caption;
  doc.inlineDirty = true;

  // File publication has finished by the time writeReport removes the temporary file.
  // Hold it there so the undo always lands between publication and the save-version check.
  const committed = Promise.withResolvers(), resume = Promise.withResolvers();
  const remove = fs.rm.bind(fs);
  const stagingDirectory = path.dirname(await fs.realpath(uri.fsPath));
  let firstWrite = true;
  t.mock.method(fs, 'rm', async (file, options) => {
    await remove(file, options);
    if (firstWrite && path.relative(stagingDirectory, path.dirname(file)) === '' && path.basename(file).startsWith('.rptstudio-')) {
      firstWrite = false;
      committed.resolve();
      await resume.promise;
    }
  });
  const token = {isCancellationRequested:false, onCancellationRequested:() => ({dispose() {}})};
  const saving = doc.saveLatest(uri, true, token, () => doc.endGesture(doc.gesture?.id));
  await Promise.race([committed.promise, saving.then(() => { throw new Error('Save finished before the staged write was observed.'); })]);
  try {
    assert.equal(heading((await Report.open(uri)).layout).text, 'Caption at Ctrl+S');
    doc.newest = undefined;
    assert.equal(caption.undo(), true);
    // A programmatic clean request here would cancel the save in VS Code.
    token.isCancellationRequested = doc.canClearCaption;
  } finally { resume.resolve(); }
  await saving;
  assert.equal(token.isCancellationRequested, false);
  assert.equal(doc.edits.labels[id], undefined);
  assert.equal(doc.inlineDirty, false);
  await assertOnlyClockChanged(uri.fsPath, original);
});

test('revert and structural edits end an open Edit Text Object session', async t => {
  const {doc} = await fixture(t);
  const item = heading(doc.layout);
  assert.ok(doc.change([{group:'labels',id:item.id,value:'Typed before a revert'}],doc.epoch,'session'));
  await doc.revert();
  assert.equal(doc.endGesture('session'), undefined);
  assert.ok(doc.change([{group:'labels',id:heading(doc.layout).id,value:'Typed after the revert'}],doc.epoch,'session'));
  await doc.insert({kind:'Box', name:'SessionBreak', scope:'', section:0, bounds:{left:90, top:60, width:900, height:240}},doc.epoch);
  assert.equal(doc.endGesture('session'), undefined);
  assert.ok(doc.change([{group:'labels',id:heading(doc.layout).id,value:'Typed after an insertion'}],doc.epoch,'session'));
});

test('revert invalidates stale undo and edit messages', async t => {
  const {doc} = await fixture(t);
  const previous = doc.epoch, patch = [{group:'labels', id:heading(doc.layout).id, value:'Old edit'}];
  const change=doc.change(patch,previous);
  await doc.revert(); change.redo();
  assert.equal(doc.change(patch,previous),undefined);
  assert.equal(Object.keys(doc.edits.labels).length,0);
});
test('undo gives an OLE object its stored bytes again, also when another edit has written its new size', async t => {
  const {doc} = await fixture(t, path.resolve(__dirname,'../../../tests/fixtures/OleObjects.rpt'));
  const original = await doc.previewBytes(), object = doc.layout.sections.flatMap(s => s.objects).find(o => o.name === 'Budget');
  const {left, top} = object.bounds;
  const small = doc.change([{group:'bounds',id:object.id,value:{left,top,width:1000,height:777}}],doc.epoch);
  const text = await doc.insert({kind:'Text', name:'Note', scope:'', section:0, bounds:{left:360, top:4000, width:2000, height:300}, text:'Note'},doc.epoch);
  assert.equal(doc.layout.sections.flatMap(s => s.objects).find(o => o.name === 'Budget').bounds.width,1000);
  await text.undo(); small.undo();
  assert.ok(original.equals(await doc.previewBytes()));
});
test('the path of a report that another editor replaces is not used', async t => {
  const {uri} = await fixture(t);
  const file = await fs.realpath(uri.fsPath), link = path.join(path.dirname(file),'link.rpt'), old = 'C:\\$Extend\\$Deleted\\0015';
  // Windows names the file that was opened, which can have been replaced since.
  for (const [asked, answers] of [[file,[file]],[link,[file,file]],[file,[old,file,file]],[link,[file,old,file,file]]]) {
    const left = [...answers];
    const realpath = t.mock.method(fs,'realpath',async () => left.shift());
    assert.equal(await resolveTarget(asked),file);
    assert.deepEqual(left,[]);
    realpath.mock.restore();
  }
  let count = 0;
  const realpath = t.mock.method(fs,'realpath',async () => old+count++);
  await assert.rejects(resolveTarget(file),/Another editor is saving this file\./);
  realpath.mock.restore();
});
test('a readable share without final-path lookup can open, save and recover a backup', async t => {
  const {uri} = await fixture(t);
  t.mock.method(fs,'realpath',async () => { throw Object.assign(new Error('Unsupported share lookup'),{code:'EPERM'}); });
  const doc = await Report.open(uri);
  doc.change([{group:'labels',id:heading(doc.layout).id,value:'Edited on share'}],doc.epoch);
  const recovered = await Report.open(uri,await doc.backup());
  await doc.save(uri,true);
  assert.equal(heading((await Report.open(uri)).layout).text,'Edited on share');
  await assert.rejects(recovered.save(uri,true),/changed on disk/);
});

const insertion = (kind, name, scope = '') => ({kind, name, scope, section:0,
  bounds:{left:90, top:60, width:900, height:kind === 'Line' ? 0 : 240}});

test('new and imported subreports retain their own clock through dirty preview, backup and undo before first save', async t => {
  const blank = await fs.readFile(path.resolve(__dirname,'../../RptStudio.Core/BlankReport.rpt'));
  const imported = await fs.readFile(sample);
  const stored = async bytes => {
    const {day,seconds} = await run('new-subreport-clock',bytes,{scope:'/1',created:false});
    return day * 86400 + seconds;
  };
  for (const create of [true, false]) {
    const {uri} = await fixture(t);
    await fs.writeFile(uri.fsPath,blank);
    const doc = await Report.open(uri);
    const input = create ? {createSubreport:true} : {report:imported.toString('base64')};
    await doc.insert({...insertion('Subreport','NewChild'),reportName:'Clock child',...input},doc.epoch);
    const originalClock = await stored(await doc.previewBytes());
    const edit = await doc.insert({...insertion('Text','NewCaption','/1'),text:'Edited child'},doc.epoch);
    assert.equal(await stored(await doc.previewBytes()),originalClock);
    const backup = await doc.backup();
    assert.equal(backup.toString('ascii',0,4),'RPS2');
    const recovered = await Report.open(uri,backup);
    assert.equal(await stored(await recovered.previewBytes()),originalClock);
    // A captured clock has one-second precision. Cross a second before comparing an edited save to creation.
    if (create) await new Promise(resolve => setTimeout(resolve, 1010));
    const copy = {fsPath:uri.fsPath+'.copy.rpt'};
    await recovered.save(copy,false);
    assert.notEqual(await stored(await fs.readFile(copy.fsPath)),originalClock);
    assert.deepEqual(await fs.readFile(uri.fsPath),blank);
    await edit.undo();
    await doc.save(uri,true);
    assert.equal(await stored(await fs.readFile(uri.fsPath)),originalClock);
    await edit.redo();
    await doc.save(uri,true);
    assert.notEqual(await stored(await fs.readFile(uri.fsPath)),originalClock);
  }
});

test('insertion keeps edits on the correct revision through undo, redo, queued save and recovery', async t => {
  const {doc,uri} = await fixture(t);
  const label = heading(doc.layout);
  const before = doc.change([{group:'labels', id:label.id, value:'Before insertion'}],doc.epoch);
  const pending = doc.insert(insertion('Text','AddedText'), doc.epoch);
  const saving = doc.save(uri, true);
  const add = await pending;
  await saving;
  const objects = layout => layout.sections.flatMap(s => s.objects);
  const disk = (await Report.open(uri)).layout;
  assert.equal(heading(disk).text, 'Before insertion');
  assert.ok(objects(disk).some(o => o.name === 'AddedText'));
  const newLabel = objects(doc.layout).find(o => o.name === 'AddedText');
  const after = doc.change([{group:'labels', id:newLabel.id, value:'After insertion'}], doc.epoch);
  const recovery = await Report.open(uri, await doc.backup());
  assert.equal(objects(recovery.layout).find(o => o.name === 'AddedText').text, 'After insertion');
  after.undo(); await add.undo(); before.undo();
  const pristine = {fsPath:uri.fsPath + '.original'};
  await doc.save(pristine, false);
  await assertOnlyClockChanged(pristine.fsPath, await fs.readFile(sample));
  before.redo(); await add.redo(); after.redo();
  await doc.save(uri,true);
  assert.equal(objects((await Report.open(uri)).layout).find(o => o.name === 'AddedText').text, 'After insertion');
  await doc.revert(); await add.undo();
  assert.ok(objects(doc.layout).some(o => o.name === 'AddedText'));
});

test('native field insertion is scoped, validates its source and keeps both joined names distinct', async t => {
  const {doc,uri} = await fixture(t);
  await fs.copyFile(path.resolve(__dirname,'../../../tests/fixtures/meridian/ProductCatalog.rpt'),uri.fsPath);
  await doc.revert();
  const epoch = doc.epoch;
  await assert.rejects(doc.insert({...insertion('Field','Bad'),binding:'name'},epoch),/scalar database field/);
  assert.equal(doc.epoch,epoch);
  for (const [i, source] of ['product.name','supplier.name','product.hs_code'].entries())
    await doc.insert({...insertion('Field','NewField'+i),binding:source},doc.epoch);
  await assert.rejects(doc.insert(insertion('Text','Stale'),epoch),/changed before placement/);
  await doc.save(uri,true);
  const fresh = await Report.open(uri);
  assert.deepEqual(fresh.layout.sections[0].objects.filter(o => o.name.startsWith('NewField')).map(o => o.binding),
    ['product.name','supplier.name','product.hs_code']);
  await fs.copyFile(path.resolve(__dirname,'../../../tests/fixtures/ComponentGallery.rpt'),uri.fsPath);
  await doc.revert();
  const child = doc.layout.subreports[0];
  await doc.insert({...insertion('Field','ChildField',child.id), binding:child.layout.databaseFields[0]},doc.epoch);
  const layout = (await Report.open(uri, await doc.backup())).layout;
  assert.equal(layout.sections.flatMap(s=>s.objects).some(o=>o.name==='ChildField'), false);
  assert.equal(layout.subreports[0].layout.sections[0].objects.find(o=>o.name==='ChildField').binding,child.layout.databaseFields[0]);
});

test('pointer moves respect native twips, page edges, pending shape resizing and cross-section endpoints', () => {
  const {movedBounds} = require('../canvas');
  const start = {left:75, top:150, width:90, height:30};
  const track = (dx,dy,end=null,fixed=false) => movedBounds(start,start,end,fixed,40,20,dx,dy);
  assert.deepEqual(track(10,5), {...start,left:225,top:225});
  assert.deepEqual(track(500,500), {...start,left:510,top:270});
  assert.deepEqual(track(-500,-500), {...start,left:0,top:0});
  assert.equal(track(20,10,null,true).top,150);
  assert.deepEqual(track(-30,50,{x:5,y:32762}), {...start,left:70,top:155});
  const resized = {...start, width:100};
  const b = movedBounds(start,resized,{x:18,y:150,reversedWidth:true},false,100,40,-10,0);
  assert.equal(b.left,67);
});

test('an oversized shape can be dragged by its origin within native endpoint limits', () => {
  const {movedBounds} = require('../canvas');
  const original = {left:0,top:0,width:50000,height:300};
  const end = {x:50000,y:300,maxX:2147483647,maxY:2147483647};
  assert.deepEqual(movedBounds(original,original,end,true,700,40,16,30), {...original,left:240});
  assert.equal(movedBounds(original,original,end,true,700,40,2000,0).left,10499);
  const resized = {...original,width:50006};
  assert.equal(movedBounds(original,resized,{...end,x:2147483640},true,700,40,16,0).left,1);
  assert.equal(movedBounds(original,original,{x:32766,y:300},true,700,40,16,0).left,1);
});

test('arrow-key nudges share drag clamping, shift steps, horizontal-only limits and undo/redo', async t => {
  const {nudgeBounds} = require('../canvas');
  const start = {left:75, top:150, width:90, height:30};
  const nudge = (key, large = false, end = null, fixed = false, cur = start) =>
    nudgeBounds(start, cur, end, fixed, 40, 20, key, large);
  assert.equal(nudge('Enter'), null);
  assert.deepEqual(nudge('ArrowRight'), {...start, left:90, top:150});
  assert.deepEqual(nudge('ArrowLeft'), {...start, left:60, top:150});
  assert.deepEqual(nudge('ArrowDown'), {...start, left:75, top:165});
  assert.deepEqual(nudge('ArrowUp'), {...start, left:75, top:135});
  assert.deepEqual(nudge('ArrowRight', true), {...start, left:225, top:150});
  assert.deepEqual(nudge('ArrowDown', true), {...start, left:75, top:270});
  assert.deepEqual(nudge('ArrowLeft', true), {...start, left:0, top:150});
  assert.deepEqual(nudge('ArrowUp', true), {...start, left:75, top:0});
  // Spanning shape ignores vertical nudges while still moving horizontally.
  assert.deepEqual(nudge('ArrowDown', false, null, true), start);
  assert.deepEqual(nudge('ArrowUp', true, null, true), start);
  assert.deepEqual(nudge('ArrowRight', false, null, true), {...start, left:90, top:150});
  // Endpoint limits clamp arrow moves just like drags.
  assert.deepEqual(nudge('ArrowLeft', true, {x:5, y:32762}), {...start, left:70, top:150});
  assert.deepEqual(nudge('ArrowDown', true, {x:5, y:32762}), {...start, left:75, top:155});

  const {doc, uri} = await fixture(t);
  const target = heading(doc.layout);
  const section = doc.layout.sections.find(s => s.objects.includes(target));
  const next = nudgeBounds(target.bounds, target.bounds, target.endpoint, target.verticalBoundsReadOnly,
    doc.layout.widthTwips / 15, section.heightTwips / 15, 'ArrowRight', false);
  assert.equal(next.left, target.bounds.left + 15);
  const step = doc.change([{group:'bounds', id:target.id, value:next}], doc.epoch);
  assert.ok(step, 'Arrow move should record one undo step');
  assert.equal(step.undo(), true);
  assert.equal(doc.edits.bounds[target.id], undefined);
  assert.equal(step.redo(), true);
  assert.deepEqual(doc.edits.bounds[target.id], next);
  await doc.save(uri, true);
  const reopened = heading((await Report.open(uri)).layout);
  assert.deepEqual({left:reopened.bounds.left, top:reopened.bounds.top, width:reopened.bounds.width, height:reopened.bounds.height},
    {left:next.left, top:next.top, width:next.width, height:next.height});
});

test('Align with Object calculates in twips, rounds a half twip up and refuses results off the page', () => {
  const {alignBounds} = require('../canvas');
  const target = {left:300, top:40, width:1000, height:240}, reference = {left:1440, top:900, width:2001, height:200};
  const align = (edge, ref = reference, t = target, page = 12000) => alignBounds(t, ref, edge, page);
  assert.deepEqual(align('left').bounds, {...target, left:1440});
  assert.deepEqual(align('right').bounds, {...target, left:2441});
  assert.deepEqual(align('center').bounds, {...target, left:1941}, '1940.5 twips rounds up');
  assert.equal(align('center', reference, {...target, width:1001}).bounds.left, 1940);
  assert.deepEqual(align('width').bounds, {...target, width:2001});
  // The page edge is allowed; one twip past it, or past the native origin limit, is refused.
  assert.equal(align('left', {...reference, left:11000}).bounds.left, 11000);
  assert.match(align('left', {...reference, left:11001}).error, /right edge of the page/);
  assert.match(align('width', reference, {...target, left:10000}).error, /right edge of the page/);
  assert.match(align('left', {...reference, left:32768, width:1}, target, 70000).error, /right edge of the page/);
  // A negative result is refused, also when it is only half a twip below zero.
  assert.match(align('right', {...reference, left:0, width:500}).error, /left of the page/);
  assert.match(align('center', {...reference, left:0, width:500}, {...target, width:501}).error, /left of the page/);
  assert.equal(align('center', {...reference, left:0, width:500}, {...target, width:500}).bounds.left, 0);
  for (const bad of [{...reference, width:0}, {...reference, height:0}, {...reference, left:-1}, {...reference, left:1.5}, null])
    assert.match(align('left', bad).error, /real size/);
  assert.match(align('left', reference, {...target, width:0}).error, /real size/);
  assert.match(align('top').error, /Choose how/);
  assert.match(align('left', reference, target, NaN).error, /page width/);
  assert.deepEqual(target, {left:300, top:40, width:1000, height:240});
});

test('an alignment is one bounds edit that keeps pending edits and survives undo, redo, save and reopen', async t => {
  const {alignBounds} = require('../canvas');
  const {doc, uri} = await fixture(t);
  const movable = o => ['Text','Field heading','Field'].includes(o.kind) && o.canSetBounds && !o.endpoint && o.bounds.width > 0 && o.bounds.height > 0;
  const home = doc.layout.sections.find(s => s.objects.some(o => movable(o) && o.kind !== 'Field'));
  const target = home.objects.find(o => movable(o) && o.kind !== 'Field');
  const reference = doc.layout.sections.filter(s => s !== home).flatMap(s => s.objects).find(o => movable(o) && o.kind === 'Field');
  const twips = ({left, top, width, height}) => ({left, top, width, height});
  // A pending caption on the target and a pending drag of the reference stay; the pending
  // reference position, not the saved one, is the one the target lines up with.
  doc.change([{group:'labels', id:target.id, value:'Aligned heading'}], doc.epoch);
  const dragged = {...twips(reference.bounds), left:reference.bounds.left + (reference.bounds.left >= 15 ? -15 : 15)};
  doc.change([{group:'bounds', id:reference.id, value:dragged}], doc.epoch);
  const {bounds} = alignBounds(target.bounds, dragged, 'left', doc.layout.widthTwips);
  assert.deepEqual(bounds, {...twips(target.bounds), left:dragged.left});
  const align = doc.change([{group:'bounds', id:target.id, value:bounds}], doc.epoch);
  await align.undo();
  assert.equal(doc.edits.bounds[target.id], undefined);
  assert.equal(doc.edits.labels[target.id], 'Aligned heading');
  assert.deepEqual(doc.edits.bounds[reference.id], dragged);
  await align.redo();
  await doc.save(uri, true);
  const saved = (await Report.open(uri)).layout.sections.flatMap(s => s.objects);
  assert.deepEqual(twips(saved.find(o => o.name === target.name).bounds), bounds);
  assert.equal(saved.find(o => o.name === target.name).text, 'Aligned heading');
  assert.deepEqual(twips(saved.find(o => o.name === reference.name).bounds), dragged);
});

test('an edit made while a native insertion runs survives a rejected placement', async t => {
  const {doc} = await fixture(t);
  const pending = doc.insert(insertion('Box','InsertRace'),doc.epoch);
  await Promise.resolve();
  doc.change([{group:'labels',id:heading(doc.layout).id,value:'Still editing'}],doc.epoch);
  await assert.rejects(pending,/changed during placement/);
  assert.equal(heading((await Report.open(doc.uri,await doc.backup())).layout).text,'Still editing');
  assert.equal(doc.layout.sections[0].objects.some(o=>o.name==='InsertRace'),false);
});

test('taking a pointer for a drag suppresses native gestures and keeps the workbench scroll position', () => {
  const {captureControl} = require('../canvas');
  const calls = [];
  const event = {pointerId:7, clientX:120, clientY:45, preventDefault:()=>calls.push('prevent')};
  const item = {focus:options=>calls.push(options), setPointerCapture:id=>calls.push(id)};
  const band = {offsetWidth:400, offsetHeight:80, getBoundingClientRect:()=>({width:240})};
  const drag = captureControl(event,item,band,{left:90,top:60,width:900,height:240});
  assert.deepEqual(calls,['prevent',{preventScroll:true},7]);
  assert.equal(drag.scale,.6);
  assert.equal(drag.moved,false);
});

test('undo interrupts a second placement and redo restores just the original control', async t => {
  const {doc,uri} = await fixture(t);
  const first = await doc.insert(insertion('Text','First'),doc.epoch);
  const pending = doc.insert(insertion('Box','Second'),doc.epoch);
  await Promise.resolve();
  const undone = first.undo();
  await assert.rejects(pending, /changed during placement/);
  await undone;
  await doc.save(uri,true);
  assert.deepEqual(await fs.readFile(uri.fsPath), await fs.readFile(sample));
  await first.redo();
  const recovered = (await Report.open(uri,await doc.backup())).layout.sections[0].objects;
  assert.ok(recovered.some(o => o.name === 'First'));
  assert.equal(recovered.some(o => o.name === 'Second'),false);
});

test('a pending structural undo rejects property edits from the outgoing view', async t => {
  const {doc} = await fixture(t);
  const first = await doc.insert(insertion('Text','Outgoing'),doc.epoch);
  const label = heading(doc.layout);
  let release;
  const gate = new Promise(resolve => { release = resolve; });
  const previous = doc.serial(() => gate);
  const undo = first.undo();
  try {
    assert.throws(() => doc.change([{group:'labels',id:label.id,value:'Late edit'}],doc.epoch),/undo or redo/i);
  } finally {
    release();
    await previous;
    await undo;
  }
  assert.equal(doc.layout.sections[0].objects.some(o => o.name === 'Outgoing'),false);
});

test('group insertion atomically preserves pending edits through rejection, undo, backup, redo and save', async t => {
  const {doc, uri} = await fixture(t);
  const source = path.resolve(__dirname, '../../../tests/fixtures/meridian/BasicSyntax.rpt');
  await fs.copyFile(source, uri.fsPath);
  await doc.revert();
  assert.deepEqual(doc.layout.groups, []);
  assert.ok(doc.layout.groupFields.includes('customer.tier'));
  assert.ok(doc.layout.groupSumFields.includes('customer.credit_limit'));
  assert.ok(!doc.layout.groupSumFields.includes('customer.tier'));

  await doc.insert(insertion('Text','ReviewCaption'), doc.epoch);
  const label = layout => layout.sections.flatMap(s => s.objects).find(o => o.name === 'ReviewCaption');
  const id = label(doc.layout).id;
  doc.change([{group:'labels',id,value:'Tier balances'}], doc.epoch);
  const initial = doc.bytes, epoch = doc.epoch;
  const request = {scope:'',field:'customer.tier', order:'Descending', sumField:'customer.credit_limit'};
  await assert.rejects(doc.insertGroup({...request,sumField:'customer.tier'}, epoch));
  assert.equal(doc.epoch, epoch);
  assert.deepEqual(doc.bytes, initial);
  assert.equal(doc.edits.labels[id], 'Tier balances');

  const edit = await doc.insertGroup(request, epoch);
  assert.equal(doc.layout.groups.length, 1);
  assert.deepEqual(edit.selection, {scope:'',id:doc.layout.groups[0].id});
  assert.equal(doc.layout.groups[0].field, request.field);
  assert.equal(doc.layout.groups[0].order, request.order);
  assert.equal(label(doc.layout).text, 'Tier balances');
  const backup = await Report.open(uri, await doc.backup());
  assert.deepEqual(backup.layout.groups, doc.layout.groups);
  assert.equal(label(backup.layout).text, 'Tier balances');
  await edit.undo();
  assert.deepEqual(doc.layout.groups, []);
  assert.equal(doc.bytes, initial);
  assert.equal(doc.edits.labels[id], 'Tier balances');
  await edit.redo();
  await doc.save(uri, true);
  const saved = await Report.open(uri);
  assert.deepEqual(saved.layout.groups, backup.layout.groups);
  assert.equal(label(saved.layout).text, 'Tier balances');
});

test('group summaries preserve selection, pending order and disk bytes across rejection, undo and redo', async t => {
  const {doc, uri} = await fixture(t);
  await fs.copyFile(path.resolve(__dirname, '../../../tests/fixtures/meridian/GroupDrawings.rpt'), uri.fsPath);
  await doc.revert();
  const {id} = doc.layout.groups[0];
  doc.change([{group:'groupOrders',id,value:'Descending'}], doc.epoch);
  const initial = await fs.readFile(uri.fsPath);
  await assert.rejects(doc.insertSummary({groupId:id,field:'customer.name',function:'Average'},doc.epoch));
  const edit = await doc.insertSummary({groupId:id,field:'customer.name',function:'Count'},doc.epoch);
  assert.deepEqual(edit.selection,{scope:'',id});
  const total = layout => layout.sections.flatMap(s => s.objects).find(o => o.name === 'GroupSummary1');
  assert.equal(total(doc.layout).detail, 'Count of customer.name');
  assert.equal(doc.layout.groups[0].order, 'Descending');
  await edit.undo();
  assert.equal(total(doc.layout), undefined);
  assert.equal(doc.edits.groupOrders[id], 'Descending');
  assert.deepEqual(await fs.readFile(uri.fsPath), initial);
  await edit.redo();
  await doc.save(uri, true);
  assert.equal(total((await Report.open(uri)).layout).detail, 'Count of customer.name');
});

test('a group percentage names the total it divides by and follows undo and redo', async t => {
  const {doc, uri} = await fixture(t, path.resolve(__dirname, '../../../tests/fixtures/meridian/GroupDrawings.rpt'));
  const {id, level} = doc.layout.groups[0];
  assert.equal(level, 0);
  assert.deepEqual(doc.layout.summaryFunctions.filter(f => f.canBePercentage).map(f => f.name), ['Sum']);
  const summary = {groupId:id,field:'customer.credit_limit',function:'Sum',percentageOf:'Report'};
  // A group is not a share of itself, and no stored report shows a percentage of an average.
  await assert.rejects(doc.insertSummary({...summary,percentageOf:id},doc.epoch), /outside this one/);
  await assert.rejects(doc.insertSummary({...summary,function:'Average'},doc.epoch), /a percentage of the average/);
  const edit = await doc.insertSummary(summary,doc.epoch);
  const share = layout => layout.sections.flatMap(s => s.objects).find(o => o.name === 'GroupSummary1')?.detail;
  const detail = 'Percentage of Sum of customer.credit_limit · Share of the report total';
  assert.equal(share(doc.layout), detail);
  await edit.undo();
  assert.equal(share(doc.layout), undefined);
  await edit.redo();
  await doc.save(uri, true);
  assert.equal(share((await Report.open(uri)).layout), detail);
});

for (const action of ['undo','redo']) for (const saveAs of [false,true]) {
  test(`group summary ${action} during ${saveAs ? 'Save As' : 'Save'} reaches the reopened report`, async t => {
    const source = path.resolve(__dirname, '../../../tests/fixtures/meridian/GroupDrawings.rpt');
    const {doc,uri} = await fixture(t,source);
    const target = saveAs ? {fsPath:path.join(path.dirname(uri.fsPath),'copy.rpt')} : uri;
    const {id} = doc.layout.groups[0];
    const order = doc.change([{group:'groupOrders',id,value:'Descending'}],doc.epoch);
    const summary = await doc.insertSummary({groupId:id,field:'customer.name',function:'Count'},doc.epoch);
    if (action === 'redo') await summary.undo();
    doc.newest = action === 'undo' ? summary : order;

    // Trigger history after the first file is published, while the save still owns the queue.
    const remove = fs.rm.bind(fs);
    const directory = await fs.realpath(path.dirname(target.fsPath));
    let history;
    t.mock.method(fs,'rm',async (file,options) => {
      await remove(file,options);
      if (!history && path.relative(directory,path.dirname(file)) === '' && path.basename(file).startsWith('.rptstudio-')) {
        doc.newest = action === 'undo' ? order : summary;
        history = summary[action]();
      }
    });
    await doc.saveLatest(target,!saveAs,undefined,() => {});
    assert.ok(history);
    await history;
    const hasSummary = layout => layout.sections.some(s => s.objects.some(o => o.name === 'GroupSummary1'));
    const reopened = await Report.open(target);
    assert.equal(hasSummary(doc.layout),action === 'redo');
    assert.equal(hasSummary(reopened.layout),hasSummary(doc.layout));
    assert.equal(reopened.layout.groups[0].order,'Descending');
    if (saveAs) assert.deepEqual(await fs.readFile(uri.fsPath),await fs.readFile(source));
    else assert.equal(doc.savedNewest,doc.newest);
  });
}

test('suppression formulas validate in their stored dialect, support undo/redo and save cleanly', async t => {
  const {doc, uri} = await fixture(t);
  const source = path.resolve(__dirname, '../../../tests/fixtures/meridian/SuppressionDialects.rpt');
  await fs.copyFile(source, uri.fsPath);
  await doc.revert();
  const byName = (layout, name) => layout.sections.flatMap(s => s.objects).find(o => o.name === name);
  const hazard = byName(doc.layout, 'Text9'), band = byName(doc.layout, 'Box1');
  assert.equal(hazard.suppressSyntax, 'Crystal');
  assert.equal(band.suppressSyntax, 'Basic');

  await assert.rejects(doc.checkSuppress(hazard.id, '{product.is_hazardous} ='), /Crystal formula is not valid/i);
  await assert.rejects(doc.checkSuppress(band.id, 'formula = ('), /Basic formula is not valid/i);
  await assert.rejects(doc.checkSuppress(hazard.id, '{product.name} = "x"'), /not used by another formula/i);

  const nextHazard = await doc.checkSuppress(hazard.id, '{product.is_hazardous} = "1"');
  const nextBand = await doc.checkSuppress(band.id, 'formula = {product.unit_price} > 100');
  const edit = doc.change([
    {group:'suppressFormulas', id:hazard.id, value:nextHazard},
    {group:'suppressFormulas', id:band.id, value:nextBand}
  ], doc.epoch);
  assert.ok(edit);
  edit.undo();
  assert.deepEqual(Object.keys(doc.edits.suppressFormulas), []);
  edit.redo();
  await doc.save(uri, true);

  const reopened = await Report.open(uri);
  assert.equal(byName(reopened.layout, 'Text9').suppressFormula, '{product.is_hazardous} = "1"');
  assert.equal(byName(reopened.layout, 'Text9').suppressSyntax, 'Crystal');
  assert.equal(byName(reopened.layout, 'Box1').suppressFormula, 'formula = {product.unit_price} > 100');
  assert.equal(byName(reopened.layout, 'Box1').suppressSyntax, 'Basic');
});

test('conditional font and section color rules validate in their stored dialect, support undo/redo and save cleanly', async t => {
  const {doc, uri} = await fixture(t);
  const source = path.resolve(__dirname, '../../../tests/fixtures/meridian/ConditionalFormatDialects.rpt');
  await fs.copyFile(source, uri.fsPath);
  await doc.revert();
  const findRule = (layout, id) => layout.sections
    .flatMap(s => [...(s.formatRules ?? []), ...s.objects.flatMap(o => o.formatRules ?? [])])
    .find(r => r.id === id);
  const fontRule = findRule(doc.layout, ':385#FontColor');
  const secRule = findRule(doc.layout, 's:5#SectionBackColor');
  assert.equal(fontRule.syntax, 'Crystal');
  assert.equal(secRule.syntax, 'Basic');

  await assert.rejects(doc.checkFormat(fontRule.id, 'if {@IsUnderperformer} then'), /Crystal formula is not valid/i);
  await assert.rejects(doc.checkFormat(secRule.id, 'formula = ('), /Basic formula is not valid/i);

  const nextFont = await doc.checkFormat(fontRule.id, 'if {@IsUnderperformer} then crBlue else RGB(0, 128, 0)');
  const nextSec = await doc.checkFormat(secRule.id, 'formula = IIf({@IsUnderperformer}, RGB(220, 235, 255), RGB(255, 250, 200))');
  const edit = doc.change([
    {group:'formatFormulas', id:fontRule.id, value:nextFont},
    {group:'formatFormulas', id:secRule.id, value:nextSec}
  ], doc.epoch);
  assert.ok(edit);
  edit.undo();
  assert.deepEqual(Object.keys(doc.edits.formatFormulas), []);
  edit.redo();
  await doc.save(uri, true);

  const reopened = await Report.open(uri);
  assert.equal(findRule(reopened.layout, fontRule.id).formula, 'if {@IsUnderperformer} then crBlue else RGB(0, 128, 0)');
  assert.equal(findRule(reopened.layout, fontRule.id).syntax, 'Crystal');
  assert.equal(findRule(reopened.layout, secRule.id).formula, 'formula = IIf({@IsUnderperformer}, RGB(220, 235, 255), RGB(255, 250, 200))');
  assert.equal(findRule(reopened.layout, secRule.id).syntax, 'Basic');
});

test('changing a box endpoint follows the selected box across a pending multiline caption', async t => {
  const {doc,uri} = await fixture(t, path.resolve(__dirname, '../../../tests/fixtures/ComponentGallery.rpt'));
  const shape = report => report.layout.sections.flatMap(s => s.objects).find(o => o.name === 'Frame');
  const original = shape(doc);
  doc.change([{group:'labels',id:heading(doc.layout).id,value:'Heading\nLine two\nLine three'}],doc.epoch);
  const change = await doc.setDrawingDestination({id:original.id,section:0,bottomTwips:200},doc.epoch);
  const current = shape(doc);
  assert.notEqual(current.id,original.id);
  assert.equal(current.endpoint.y,200);
  assert.deepEqual(change.selection,{scope:'',id:current.id});
  await change.undo();
  assert.deepEqual(change.undoSelection,{scope:'',id:shape(doc).id});
  assert.equal(shape(doc).endpoint.y,original.endpoint.y);
  await change.redo();
  await doc.save(uri,true);
  const reopened = await Report.open(uri);
  assert.equal(shape(reopened).endpoint.y,200);
  assert.equal(shape(reopened).id,change.selection.id);
});

test('editing one link follows the placement even when both use the same child and source', async t => {
  const {doc} = await fixture(t, path.resolve(__dirname, '../../../tests/fixtures/LinkedSubreport.rpt'));
  const byName = name => doc.layout.sections.flatMap(s => s.objects).find(o => o.name === name);
  const initial = byName('ByName');
  const source = byName('ByCity').subreportLinks[0].source;
  doc.change([{group:'labels',id:heading(doc.layout).id,value:'Heading\nLine two'}],doc.epoch);
  const change = await doc.setSubreportLink({id:initial.id,parameter:initial.subreportLinks[0].parameter,source},doc.epoch);
  assert.notEqual(byName('ByName').id,initial.id);
  assert.deepEqual(change.selection,{scope:'',id:byName('ByName').id});
  assert.equal(byName('ByName').subreportLinks[0].source,source);
  await change.undo();
  assert.deepEqual(change.undoSelection,{scope:'',id:initial.id});
  assert.equal(byName('ByName').subreportLinks[0].source,initial.subreportLinks[0].source);
});

test('deleting a control preserves pending edits on other controls, supports undo/redo and saves cleanly', async t => {
  const {doc, uri} = await fixture(t);
  const source = path.resolve(__dirname, '../../../tests/fixtures/ComponentGallery.rpt');
  await fs.copyFile(source, uri.fsPath);
  await doc.revert();
  const byName = (layout, name) => layout.sections.flatMap(s => s.objects).find(o => o.name === name);
  const title = byName(doc.layout, 'Text1');
  const heading = byName(doc.layout, 'HoursHeading');
  assert.equal(heading.canDelete, true);
  const cell = doc.layout.sections.flatMap(s => s.objects).find(o => o.gridId);
  assert.equal(cell.canDelete, false);

  doc.change([{group:'labels', id:title.id, value:'Kept title'}], doc.epoch);
  const del = await doc.deleteControl(heading.id, '', doc.epoch);
  assert.equal(byName(doc.layout, 'HoursHeading'), undefined);
  assert.equal(byName(doc.layout, 'Text1').text, 'Kept title');

  await del.undo();
  assert.ok(byName(doc.layout, 'HoursHeading'));
  assert.equal(del.undoSelection?.id, heading.id);
  assert.equal(del.undoSelection?.scope, '');
  assert.equal(doc.edits.labels[title.id], 'Kept title');

  await del.redo();
  assert.equal(byName(doc.layout, 'HoursHeading'), undefined);
  await doc.save(uri, true);

  const reopened = await Report.open(uri);
  assert.equal(byName(reopened.layout, 'HoursHeading'), undefined);
  assert.equal(byName(reopened.layout, 'Text1').text, 'Kept title');
});

test('undo after deleting and saving a child control selects it in its original subreport', async t => {
  const {doc,uri} = await fixture(t, path.resolve(__dirname, '../../../tests/fixtures/ComponentGallery.rpt'));
  const scope = doc.layout.subreports[0].id;
  await doc.insert(insertion('Box','ChildBox',scope),doc.epoch);
  const box = () => doc.layout.subreports.find(sub => sub.id === scope).layout.sections[0].objects.find(o => o.name === 'ChildBox');
  const id = box().id;
  const del = await doc.deleteControl(id,scope,doc.epoch);
  assert.equal(box(),undefined);
  await doc.save(uri,true);
  await del.undo();
  assert.equal(box().id,id);
  assert.equal(del.undoSelection?.id,id);
  assert.equal(del.undoSelection?.scope,scope);
  await del.redo();
  assert.equal(box(),undefined);
  assert.deepEqual(del.selection,{scope});
});

test('Extended accepts only supported diagonals, including when converting a straight line', async () => {
  const rules = path.resolve(__dirname, '../../RptStudio.Web/wwwroot/drawing-rules.js');
  const {drawingRefusal} = await import(require('node:url').pathToFileURL(rules).href);
  const obj = {kind:'Line',canDrawDiagonal:true,bounds:{width:720,height:0},drawingStyle:{pattern:1}};
  const size = {width:720,height:150};
  assert.match(drawingRefusal(obj,size), /Only vertical or horizontal/);
  assert.equal(drawingRefusal(obj,size,true), '');
  assert.equal(drawingRefusal(obj,{...size,top:10},false,size), '');
  assert.match(drawingRefusal(obj,{...size,height:170},false,size), /Only vertical or horizontal/);
  assert.match(drawingRefusal(obj,{...size,height:-1},true), /top left to bottom right/);
  assert.match(drawingRefusal({...obj,canDrawDiagonal:false},size,true), /cannot be made diagonal/);
  assert.match(drawingRefusal({...obj,verticalBoundsReadOnly:true},size,true), /own section/);
  for (const pattern of [0,2]) assert.match(drawingRefusal(obj,size,true,obj.bounds,{pattern}), /Single, Dashed or Dotted/);
  for (const pattern of [1,3,4]) assert.equal(drawingRefusal(obj,size,true,obj.bounds,{pattern}), '');
  const stored = {...obj,bounds:size,isDiagonal:true};
  assert.equal(drawingRefusal(stored,size,false,obj.bounds), '');
  assert.match(drawingRefusal(stored,size,false,obj.bounds,{pattern:2}), /Single, Dashed or Dotted/);
});

test('pending diagonal edits survive an opt-out and undo without enabling new resizes', async t => {
  const folder = await fs.mkdtemp(path.join(os.tmpdir(),'rptstudio-diagonal-'));
  t.after(() => fs.rm(folder,{recursive:true,force:true}));
  const uri = {fsPath:path.join(folder,'Lines.rpt')};
  await run('new-report',Buffer.alloc(0),uri.fsPath);
  const doc = await Report.open(uri);
  const control = {scope:'',section:0,kind:'Line',name:'Slope',bounds:{left:90,top:0,width:720,height:200}};
  await assert.rejects(doc.insert(control,doc.epoch), /Only vertical or horizontal/);
  await doc.insert({...control,bounds:{...control.bounds,height:0}},doc.epoch);
  const obj = doc.layout.sections[0].objects[0];
  const edit = (value,mode) => doc.change([{group:'bounds',id:obj.id,value}],doc.epoch,undefined,mode);
  assert.throws(() => edit(control.bounds), /Only vertical or horizontal/);
  const change = edit(control.bounds,true);
  assert.ok(change.undo());
  assert.throws(() => edit(control.bounds), /Only vertical or horizontal/);
  assert.ok(change.redo());
  assert.throws(() => edit({...control.bounds,height:180}), /Only vertical or horizontal/);
  edit({...control.bounds,top:10});
  await doc.save(uri,true);
  const reopened = await Report.open(uri);
  const line = reopened.layout.sections[0].objects[0];
  assert.equal(line.isDiagonal,true);
  assert.equal(line.bounds.height,200);
  assert.equal(line.bounds.top,10);
  assert.equal(reopened.edits.allowDiagonalLines,undefined);
  assert.throws(() => reopened.change([{group:'bounds',id:line.id,value:{...control.bounds,height:170}}],reopened.epoch),
    /Only vertical or horizontal/);
});

test('the editors refuse the drawing sizes the engine refuses, with the engine messages', async () => {
  const rules = path.resolve(__dirname, '../../RptStudio.Web/wwwroot/drawing-rules.js');
  const {drawingRefusal} = await import(require('node:url').pathToFileURL(rules).href);
  const groups = ['labels', 'bindings', 'bounds', 'grids', 'fonts', 'drawingStyles', 'groupOrders', 'groupIntervals', 'recordSortOrders', 'suppressFormulas', 'formatFormulas'];
  const edit = (bytes, revision, id, bounds) => run('edit-v1', bytes, {revision,
    changes:{...Object.fromEntries(groups.map(g => [g, {}])), bounds:{[id]:bounds}}});
  const fixture = await fs.readFile(path.resolve(__dirname, '../../../tests/fixtures/meridian/GroupDrawings.rpt'));
  const inserted = await run('edit-v1', fixture, {revision:(await run('inspect', fixture)).revision,
    insert:{scope:'', section:2, kind:'Line', name:'Rule', bounds:{left:3000, top:100, width:1000, height:0}}});
  const layout = await run('inspect', inserted);
  const drawing = name => layout.sections.flatMap(s => s.objects).find(o => o.name === name);
  const straight = 'Only vertical or horizontal lines are supported. ';
  // GroupGuide ends in the group footer; Rule is a horizontal line and ColHeadBar a box in their own sections.
  const cases = [
    [drawing('GroupGuide'), {width:300}, straight + 'A line that ends in another section must have a width of 0.'],
    [drawing('Rule'), {height:160}, straight + 'Give the line a width of 0 or a height of 0.'],
    [drawing('Rule'), {width:0}, 'Give the drawing a nonzero width or height.'],
    [drawing('ColHeadBar'), {width:0, height:0}, 'Give the drawing a nonzero width or height.'],
    [drawing('Rule'), {left:3200, top:60}, ''],
    [drawing('GroupGuide'), {left:900}, '']];
  for (const [obj, change, message] of cases) {
    const bounds = {...twips(obj.bounds), ...change};
    assert.equal(drawingRefusal(obj, bounds), message);
    if (message) await assert.rejects(edit(inserted, layout.revision, obj.id, bounds), error => error.message.includes(message));
    else if (obj.kind === 'Line') assert.deepEqual(byBounds(await run('inspect', await edit(inserted, layout.revision, obj.id, bounds)), obj.name), bounds);
  }
  // Forms only SAP or main write: a line that ends in another section with a width (RAS's horizontal span,
  // and main's line with a height), and a line stored with both a width and a height. A line with a width
  // that ends in another section moves its end back first, as its end move names (the engine's
  // SpanningDrawingRecordTests pin both messages for main's form).
  const spanning = (height) => ({kind:'Line', verticalBoundsReadOnly:true, bounds:{left:4900, top:100, width:1000, height}});
  assert.equal(drawingRefusal(spanning(0), {left:4900, top:100, width:800, height:0}),
    straight + 'A horizontal line ends in its own section, level with its start.');
  assert.equal(drawingRefusal(spanning(0), {left:4900, top:100, width:0, height:0}), 'Give the drawing a nonzero width or height.');
  assert.equal(drawingRefusal(spanning(160), {left:4900, top:100, width:800, height:160}),
    straight + 'A horizontal line ends in its own section, level with its start.');
  assert.equal(drawingRefusal(spanning(160), {left:5000, top:100, width:1000, height:160}), '');
  const diagonal = {kind:'Line', verticalBoundsReadOnly:false, bounds:{left:1500, top:40, width:800, height:200}};
  assert.equal(drawingRefusal(diagonal, {left:1700, top:60, width:800, height:200}), '');
  assert.equal(drawingRefusal(diagonal, {left:1500, top:40, width:800, height:100}), straight + 'Give the line a width of 0 or a height of 0.');
});

test('historical horizontal lines with a later end section render flat at their stored top without spanning fragments', async () => {
  const bytes = await fs.readFile(path.resolve(__dirname, '../../../tests/fixtures/SpanningLines.rpt'));
  const layout = await run('inspect', bytes);
  const hSpan = layout.sections[0].objects.find(o => o.name === 'HSpan');
  assert.equal(hSpan.stroke.endSection, 2);
  assert.equal(hSpan.stroke.endsAtTop, true);
  assert.equal(hSpan.stroke.rising, false);

  const renderUrl = require('node:url').pathToFileURL(path.resolve(__dirname, '../../RptStudio.Web/wwwroot/studio-render.js')).href;
  const {createReportRenderer} = await import(renderUrl);
  function makeEl(tag, text) {
    const el = {
      tagName: tag.toUpperCase(), textContent: text ?? '', style: {}, dataset: {}, attributes: new Map(), children: [],
      classList: {
        items: new Set(),
        add(...names) { for (const n of names) for (const part of String(n).split(/\s+/).filter(Boolean)) this.items.add(part); },
        toggle(name, force) { if (force) this.items.add(name); else this.items.delete(name); },
        contains(name) { return this.items.has(name); }
      },
      setAttribute(k, v) { this.attributes.set(k, String(v)); },
      getAttribute(k) { return this.attributes.get(k); },
      removeAttribute(k) { this.attributes.delete(k); },
      append(...nodes) { this.children.push(...nodes); },
      prepend(...nodes) { this.children.unshift(...nodes); },
      replaceChildren(...nodes) { this.children = [...nodes]; },
      cloneNode() { return makeEl(tag); }
    };
    return el;
  }
  const byIdMap = {
    scroll: Object.assign(makeEl('div'), {clientWidth: 800}),
    sheet: Object.assign(makeEl('div'), {offsetWidth: 600, offsetHeight: 400}),
    sizer: makeEl('div'),
    zoom: Object.assign(makeEl('select'), {value: '1'}),
    tree: makeEl('div'),
    'object-picker': makeEl('select')
  };
  const savedGlobals = {document: global.document, getComputedStyle: global.getComputedStyle, ResizeObserver: global.ResizeObserver, Option: global.Option};
  global.document = {createElement: t => makeEl(t), createElementNS: (_ns, t) => makeEl(t)};
  global.getComputedStyle = () => ({paddingLeft: '0', paddingRight: '0'});
  global.ResizeObserver = class { observe() {} };
  global.Option = class { constructor(text, value) { this.text = text; this.value = value; } };
  try {
    const withHeight = structuredClone(layout);
    withHeight.sections[0].objects[0].bounds.height = 160;
    const canvasItems = new Map();
    const renderer = createReportRenderer({
      state: {layout: withHeight, preview: false, previewRow: null},
      byId: id => byIdMap[id],
      element: (tag, text, cls) => { const el = makeEl(tag, text); if (cls) el.classList.add(cls); return el; },
      clamp: (v, lo, hi) => Math.min(hi, Math.max(lo, v)),
      authoring: null, fonts: new Map(), grids: new Map(), drawingStyles: new Map(),
      canvasItems, outlineItems: new Map(), sectionsByObject: new Map(), formatTargets: new Map(),
      parameterItems: new Map(), databaseFieldItems: new Map(), objectList: [],
      boundsOf: o => o.bounds, isDiagonal: o => !!o.isDiagonal,
      currentText: o => o.text || '', outlineText: o => o.name, objectLabel: o => o.name,
      singleLine: () => false, select: () => {}, bindPropertyMenu: () => {}, textElementMenu: () => {},
      endTextEdit: () => {},
      outlineBuilders: {
        databaseFieldOutline: () => makeEl('div'),
        parameterOutline: () => makeEl('div'),
        runningTotalOutline: () => makeEl('div'),
        recordSortOutline: () => makeEl('div')
      }
    });
    renderer.renderReport();
    const item = canvasItems.get(withHeight.sections[0].objects[0]);
    assert.equal(item.style.top, (120 / 15) + 'px');
    assert.equal(item.style.height, '1px');
    const svg = item.children.find(c => c.tagName === 'SVG');
    assert.ok(svg, 'Expected inline SVG on the historical horizontal line');
    const line = svg.children.find(c => c.tagName === 'LINE' && c.getAttribute('stroke') !== 'transparent');
    assert.deepEqual([line.getAttribute('x1'), line.getAttribute('x2'), line.getAttribute('y1'), line.getAttribute('y2')], ['0', '100%', '0', '0']);
    const fragments = byIdMap.sheet.children.flatMap(b => b.children).filter(c => c.classList.contains('shape-fragment'));
    assert.equal(fragments.length, 0);
  } finally {
    Object.assign(global, savedGlobals);
  }
});

function twips({left, top, width, height}) {
  return {left, top, width, height};
}

function byBounds(layout, name) {
  return twips(layout.sections.flatMap(s => s.objects).find(o => o.name === name).bounds);
}

test('Section Expert inspect-format separates read-only inherited area paging from stored section flags', async () => {
  const bytes = await fs.readFile(path.resolve(__dirname, '../../../tests/fixtures/meridian/CustomerStatement.rpt'));
  const sheet = await run('inspect-format', bytes, {scope:'', section:0, includeSections:true});
  const ghA = sheet.sections.find(s => s.name === 'Group header 0 a');
  const ghB = sheet.sections.find(s => s.name === 'Group header 0 b');
  const ghC = sheet.sections.find(s => s.name === 'Group header 0 c');
  assert.equal(ghA.properties.find(p => p.key === 'NewPageBefore').value, 'false');
  const areaBefore = ghA.properties.find(p => p.key === 'AreaNewPageBefore');
  assert.equal(areaBefore.tab, 'Paging');
  assert.equal(areaBefore.input, 'readonly');
  assert.match(areaBefore.value, /Enabled on area \(read-only\)/);
  assert.equal(ghB.properties.find(p => p.key === 'AreaNewPageBefore'), undefined);
  assert.equal(ghC.properties.find(p => p.key === 'AreaNewPageBefore'), undefined);
  for (const name of ['Report header', 'Report footer', 'Page footer']) {
    const sec = sheet.sections.find(s => s.name === name);
    assert.equal(sec.properties.find(p => p.key === 'AreaNewPageBefore' || p.key === 'AreaNewPageAfter'), undefined, name);
  }
  await assert.rejects(run('check-object-format', bytes, {
    target:{scope:'', section:ghA.section},
    properties:[{key:'AreaNewPageBefore', value:'false'}]
  }));
});

function syntheticReport() {
  const layout = {
    sections: [{
      id: 's:0',
      formatRules: [{id: 's:0#SectionBackColor'}],
      objects: [
        {id: ':1', kind: 'Text', bounds: {left: 100, top: 40, width: 800, height: 200}, formatRules: [{id: ':1#FontColor'}]},
        {id: ':2', kind: 'Field', bounds: {left: 100, top: 260, width: 900, height: 200}},
        {id: ':3', kind: 'Line', bounds: {left: 120, top: 60, width: 600, height: 0}},
        {id: ':4', kind: 'Line', bounds: {left: 120, top: 100, width: 500, height: 150}},
        {id: ':5', kind: 'Box', bounds: {left: 200, top: 120, width: 400, height: 220}}
      ]
    }],
    groups: [
      {id: ':g0', canEditOrder: true, canEditInterval: true, intervals: ['Daily', 'Monthly', 'Quarterly']},
      {id: ':g1', canEditOrder: true, canEditInterval: false}
    ],
    subreports: [{
      id: '/1',
      layout: {
        sections: [{
          id: '/1:s0',
          objects: [
            {id: '/1:10', kind: 'Line', bounds: {left: 60, top: 30, width: 300, height: 0}}
          ]
        }],
        groups: [],
        subreports: []
      }
    }]
  };
  return new Report({fsPath: '/synthetic/report.rpt'}, '/synthetic/report.rpt', Buffer.alloc(0), layout, '', Buffer.alloc(0), []);
}

test('a batch that restores a pending edit creates no history and preserves the open gesture', () => {
  const doc = syntheticReport();
  const label = value => ({group:'labels', id:':1', value});
  assert.equal(doc.change([label('Draft'), label(null)], doc.epoch), undefined);
  assert.equal(doc.editVersion, 0);
  const first = doc.change([label('Title')], doc.epoch, 'typing');
  assert.equal(doc.change([label('New'), label('Title')], doc.epoch), undefined);
  assert.equal(doc.editVersion, 1);
  assert.equal(doc.edits.labels[':1'], 'Title');
  assert.deepEqual(doc.endGesture('typing'), {entry:first, unchanged:false});
});

test('only final line sizes can allow diagonals on the document', () => {
  const doc = syntheticReport();
  const bounds = (height, id = ':3') => ({group:'bounds', id,
    value:height === null ? null : {left:0, top:0, width:600, height}});
  assert.equal(doc.change([bounds(140), bounds(null)], doc.epoch, undefined, true), undefined);
  assert.equal(doc.edits.allowDiagonalLines, undefined);
  const straight = doc.change([bounds(140), bounds(0)], doc.epoch, undefined, true);
  assert.equal(doc.edits.allowDiagonalLines, undefined);
  assert.equal(doc.edits.bounds[':3'].height, 0);
  assert.equal(straight.undo(), true);
  assert.equal(straight.redo(), true);
  assert.throws(() => doc.change([bounds(170), bounds(0)], doc.epoch), /Only vertical or horizontal/);
  doc.change([bounds(90), bounds(30, '/1:10'), bounds(0)], doc.epoch, undefined, true);
  assert.equal(doc.edits.allowDiagonalLines, true);
  assert.equal(doc.edits.bounds['/1:10'].height, 30);
});

test('a standalone change ends an open gesture without joining its undo step', () => {
  const doc = syntheticReport();
  const caption = doc.change([{group:'labels', id:':1', value:'New'}], doc.epoch, 'caption');
  const change = doc.change([{group:'bindings', id:':2', value:'items.code'}], doc.epoch);
  assert.equal(doc.endGesture('caption'), undefined);
  assert.equal(change.undo(), true);
  assert.equal(doc.edits.labels[':1'], 'New');
  assert.equal(caption.undo(), true);
});

test('pure edit gesture planning coalesces repeated updates, handles no-ops and preserves rejection order', () => {
  const {
    planEditUpdates,
    coalesceGestureSteps,
    planEditGesture,
    planStepApplication,
    isGestureUnchanged
  } = require('../document-edits');
  const doc = syntheticReport();

  // Empty, non-array, and matching-value patches are pure no-ops.
  assert.equal(planEditGesture(doc, []), null);
  assert.equal(planEditGesture(doc, null), null);
  assert.equal(planEditGesture(doc, [{group: 'labels', id: ':1', value: null}]), null);
  assert.equal(planEditGesture(doc, [{group: 'labels', id: ':1', value: undefined}]), null);

  // Repeated updates to the same target in one batch coalesce to the latest value without mutating state.
  const first = planEditGesture(doc, [
    {group: 'labels', id: ':1', value: 'Draft 1'},
    {group: 'labels', id: ':1', value: 'Draft 2'}
  ], {gesture: 'g1'});
  assert.equal(first.mode, 'create');
  assert.equal(first.openGestureId, 'g1');
  assert.equal(first.acceptedDiagonal, false);
  assert.deepEqual([...first.steps.values()], [{group: 'labels', id: ':1', before: null, after: 'Draft 2'}]);
  assert.equal(doc.edits.labels[':1'], undefined);

  // Coalescing into an open gesture keeps the original before value and leaves the previous step map intact.
  doc.edits.labels[':1'] = 'Draft 2';
  const joined = planEditGesture(doc, [
    {group: 'labels', id: ':1', value: 'Draft 3'},
    {group: 'bindings', id: ':2', value: 'invoice.code'}
  ], {gesture: 'g1', openGesture: {id: 'g1', steps: first.steps}});
  assert.equal(joined.mode, 'join');
  assert.deepEqual([...joined.steps.values()], [
    {group: 'labels', id: ':1', before: null, after: 'Draft 3'},
    {group: 'bindings', id: ':2', before: null, after: 'invoice.code'}
  ]);
  assert.deepEqual([...first.steps.values()], [{group: 'labels', id: ':1', before: null, after: 'Draft 2'}]);
  assert.equal(isGestureUnchanged(joined.steps), false);

  // A different gesture id or an unnamed edit starts a fresh plan rather than joining.
  const separate = planEditGesture(doc, [{group: 'labels', id: ':1', value: 'Other'}], {
    gesture: 'g2', openGesture: {id: 'g1', steps: joined.steps}
  });
  assert.equal(separate.mode, 'create');
  assert.equal(separate.openGestureId, 'g2');
  const unnamed = planEditGesture(doc, [{group: 'labels', id: ':1', value: 'Other'}], {
    openGesture: {id: 'g1', steps: joined.steps}
  });
  assert.equal(unnamed.mode, 'create');
  assert.equal(unnamed.openGestureId, undefined);

  // Returning every coalesced target to its initial value marks the gesture unchanged.
  const reverted = coalesceGestureSteps(joined.steps, [
    {group: 'labels', id: ':1', before: 'Draft 3', after: null},
    {group: 'bindings', id: ':2', before: 'invoice.code', after: null}
  ]);
  assert.equal(isGestureUnchanged(reverted), true);
  assert.deepEqual(planStepApplication(doc.edits, joined.steps, 'after'), [
    {group: 'labels', id: ':1', value: 'Draft 3'},
    {group: 'bindings', id: ':2', value: 'invoice.code'}
  ]);
  assert.deepEqual(planStepApplication(doc.edits, joined.steps, 'before'), [
    {group: 'labels', id: ':1', value: null}
  ]);

  // Rejection order: unknown group -> unknown target -> invalid value -> diagonal refusal.
  assert.throws(() => planEditUpdates(doc, [null]), /Unknown report edit target/);
  assert.throws(() => planEditUpdates(doc, [{group: '__proto__', id: ':1', value: 42}]), /Unknown report edit target/);
  assert.throws(() => planEditUpdates(doc, [{group: 'groupIntervals', id: ':g1', value: 'Hourly'}]), /Unknown report edit target/);
  assert.throws(() => planEditUpdates(doc, [{group: 'formatFormulas', id: ':1', value: 42}]), /Unknown report edit target/);
  assert.throws(() => planEditUpdates(doc, [{group: 'bounds', id: ':3', value: [1, 2]}]), /Invalid report edit/);
  assert.throws(() => planEditUpdates(doc, [{group: 'groupOrders', id: ':g0', value: 'Specified'}]), /Invalid report edit/);
  assert.throws(() => planEditUpdates(doc, [{group: 'groupIntervals', id: ':g0', value: 'Hourly'}]), /Invalid report edit/);
  assert.throws(() => planEditUpdates(doc, [{group: 'labels', id: ':1', value: 99}]), /Invalid report edit/);
  assert.throws(() => planEditUpdates(doc, [
    {group: 'labels', id: ':1', value: 'Draft 2'},
    {group: 'bounds', id: ':3', value: {left: 120, top: 60, width: 600, height: 140}}
  ], false), /Only vertical or horizontal/);
  assert.equal(doc.edits.labels[':1'], 'Draft 2');
  assert.equal(doc.edits.bounds[':3'], undefined);
});

test('multi-update gestures coalesce into one Undo/Redo step and preserve null removal and no-ops', () => {
  const doc = syntheticReport();
  const epoch = doc.epoch;

  const step = doc.change([{group: 'labels', id: ':1', value: 'Alpha'}], epoch, 'g-multi');
  assert.ok(step);
  assert.equal(doc.editVersion, 1);

  // Repeated updates to :1 and a second target :2 join the same undo step.
  assert.equal(doc.change([
    {group: 'labels', id: ':1', value: 'Alpha Beta'},
    {group: 'bindings', id: ':2', value: 'order.code'},
    {group: 'labels', id: ':1', value: 'Final Title'}
  ], epoch, 'g-multi'), undefined);
  assert.equal(doc.editVersion, 2);
  assert.equal(doc.edits.labels[':1'], 'Final Title');
  assert.equal(doc.edits.bindings[':2'], 'order.code');

  // A no-op inside the gesture does not bump editVersion or break joining.
  assert.equal(doc.change([{group: 'labels', id: ':1', value: 'Final Title'}], epoch, 'g-multi'), undefined);
  assert.equal(doc.editVersion, 2);

  // Null removal inside the gesture deletes the key while another target joins the same step.
  assert.equal(doc.change([
    {group: 'bindings', id: ':2', value: null},
    {group: 'groupOrders', id: ':g0', value: 'Descending'},
    {group: 'formatFormulas', id: 's:0#SectionBackColor', value: 'crWhite'}
  ], epoch, 'g-multi'), undefined);
  assert.equal(doc.editVersion, 3);
  assert.equal(Object.hasOwn(doc.edits.bindings, ':2'), false);
  assert.equal(doc.edits.groupOrders[':g0'], 'Descending');
  assert.equal(doc.edits.formatFormulas['s:0#SectionBackColor'], 'crWhite');

  assert.deepEqual(doc.endGesture('g-multi'), {entry: step, unchanged: false});
  assert.equal(doc.endGesture('g-multi'), undefined);

  // One Undo reverts every coalesced edit; repeating Undo is a no-op.
  assert.equal(step.undo(), true);
  assert.equal(doc.editVersion, 4);
  assert.equal(Object.hasOwn(doc.edits.labels, ':1'), false);
  assert.equal(Object.hasOwn(doc.edits.bindings, ':2'), false);
  assert.equal(Object.hasOwn(doc.edits.groupOrders, ':g0'), false);
  assert.equal(Object.hasOwn(doc.edits.formatFormulas, 's:0#SectionBackColor'), false);
  assert.equal(step.undo(), false);
  assert.equal(doc.editVersion, 4);

  // One Redo restores the final coalesced values; repeating Redo is a no-op.
  assert.equal(step.redo(), true);
  assert.equal(doc.editVersion, 5);
  assert.equal(doc.edits.labels[':1'], 'Final Title');
  assert.equal(Object.hasOwn(doc.edits.bindings, ':2'), false);
  assert.equal(doc.edits.groupOrders[':g0'], 'Descending');
  assert.equal(doc.edits.formatFormulas['s:0#SectionBackColor'], 'crWhite');
  assert.equal(step.redo(), false);
  assert.equal(doc.editVersion, 5);

  // Standalone null removal (including undefined normalized to null) removes the key and supports Undo/Redo.
  const removal = doc.change([{group: 'labels', id: ':1', value: undefined}], epoch);
  assert.ok(removal);
  assert.equal(Object.hasOwn(doc.edits.labels, ':1'), false);
  assert.equal(removal.undo(), true);
  assert.equal(doc.edits.labels[':1'], 'Final Title');
  assert.equal(removal.redo(), true);
  assert.equal(Object.hasOwn(doc.edits.labels, ':1'), false);

  // A multi-update gesture edited back to its starting state ends unchanged and its Undo/Redo are no-ops.
  const roundTrip = doc.change([
    {group: 'labels', id: ':1', value: 'Temporary'},
    {group: 'groupOrders', id: ':g0', value: 'Ascending'}
  ], epoch, 'g-roundtrip');
  assert.ok(roundTrip);
  assert.equal(doc.change([
    {group: 'labels', id: ':1', value: null},
    {group: 'groupOrders', id: ':g0', value: 'Descending'}
  ], epoch, 'g-roundtrip'), undefined);
  assert.deepEqual(doc.endGesture('g-roundtrip'), {entry: roundTrip, unchanged: true});
  const stableVersion = doc.editVersion;
  assert.equal(roundTrip.undo(), false);
  assert.equal(roundTrip.redo(), false);
  assert.equal(doc.editVersion, stableVersion);
  assert.equal(Object.hasOwn(doc.edits.labels, ':1'), false);
  assert.equal(doc.edits.groupOrders[':g0'], 'Descending');
});

test('document change preserves epoch refusal, pending-history rejection order, atomic failure and stale undo', () => {
  const doc = syntheticReport();
  const epoch = doc.epoch;

  // Stale epoch and empty/non-array patches return undefined before pendingHistory or patch validation.
  doc.pendingHistory = 1;
  assert.equal(doc.change([{group: 'bad', id: 'missing', value: 1}], epoch - 1), undefined);
  assert.equal(doc.change([], epoch), undefined);
  assert.equal(doc.change(null, epoch), undefined);
  assert.throws(() => doc.change([{group: 'bad', id: 'missing', value: 1}], epoch), /Undo or redo is in progress/);
  doc.pendingHistory = 0;

  // A failing patch later in a batch leaves edits, version and the open gesture intact.
  const openStep = doc.change([{group: 'labels', id: ':1', value: 'Start'}], epoch, 'g-keep');
  assert.ok(openStep);
  const versionBeforeFail = doc.editVersion;
  assert.throws(() => doc.change([
    {group: 'bindings', id: ':2', value: 'customer.id'},
    {group: 'groupOrders', id: ':g0', value: 'Invalid'}
  ], epoch, 'g-keep'), /Invalid report edit/);
  assert.equal(doc.edits.bindings[':2'], undefined);
  assert.equal(doc.editVersion, versionBeforeFail);
  assert.equal(doc.change([{group: 'labels', id: ':1', value: 'Continued'}], epoch, 'g-keep'), undefined);
  assert.deepEqual(doc.endGesture('g-keep'), {entry: openStep, unchanged: false});

  // Resetting replaces edits and bumps epoch, making earlier undo/redo stale until that snapshot is restored.
  const beforeReset = doc.snapshot();
  doc.reset(Buffer.alloc(0), doc.layout);
  const versionAfterReset = doc.editVersion;
  assert.notEqual(doc.epoch, epoch);
  assert.equal(doc.change([{group: 'labels', id: ':1', value: 'Stale epoch'}], epoch), undefined);
  assert.equal(openStep.undo(), false);
  assert.equal(openStep.redo(), false);
  assert.equal(doc.editVersion, versionAfterReset);
  assert.equal(doc.edits.labels[':1'], undefined);

  // Restoring the previous snapshot reactivates undo for that edits bag even at a newer epoch.
  doc.restore(beforeReset);
  assert.equal(doc.edits.labels[':1'], 'Continued');
  assert.equal(openStep.undo(), true);
  assert.equal(Object.hasOwn(doc.edits.labels, ':1'), false);
});

test('diagonal line bounds obey mode switches across main report, subreport and stored diagonals', () => {
  const doc = syntheticReport();
  const diagonal = {left: 120, top: 60, width: 600, height: 140};

  // SAP mode refuses a new diagonal resize; a rejected extended batch must not leak allowDiagonalLines.
  assert.throws(() => doc.change([{group: 'bounds', id: ':3', value: diagonal}], doc.epoch, undefined, false),
    /Only vertical or horizontal/);
  assert.equal(doc.edits.allowDiagonalLines, undefined);
  assert.throws(() => doc.change([
    {group: 'bounds', id: ':3', value: diagonal},
    {group: 'labels', id: ':missing', value: 'Bad'}
  ], doc.epoch, undefined, true), /Unknown report edit target/);
  assert.equal(doc.edits.allowDiagonalLines, undefined);

  // Extended mode accepts the diagonal and marks allowDiagonalLines on edits.
  const created = doc.change([{group: 'bounds', id: ':3', value: diagonal}], doc.epoch, undefined, true);
  assert.ok(created);
  assert.equal(doc.edits.allowDiagonalLines, true);

  // Switching back to SAP mode allows no-op and moves keeping the pending size, but refuses new resizes.
  assert.equal(doc.change([{group: 'bounds', id: ':3', value: {...diagonal}}], doc.epoch, undefined, false), undefined);
  const moved = doc.change([{group: 'bounds', id: ':3', value: {...diagonal, top: 90}}], doc.epoch, undefined, false);
  assert.ok(moved);
  assert.throws(() => doc.change([{group: 'bounds', id: ':3', value: {...diagonal, height: 180}}], doc.epoch, undefined, false),
    /Only vertical or horizontal/);

  // After undoing back to straight, SAP mode refuses a fresh diagonal even though allowDiagonalLines stayed true.
  assert.equal(moved.undo(), true);
  assert.equal(created.undo(), true);
  assert.equal(doc.edits.allowDiagonalLines, true);
  assert.throws(() => doc.change([{group: 'bounds', id: ':3', value: diagonal}], doc.epoch, undefined, false),
    /Only vertical or horizontal/);
  // Redo of the accepted diagonal still works after switching to SAP mode.
  assert.equal(created.redo(), true);
  assert.deepEqual(doc.edits.bounds[':3'], diagonal);

  // On a fresh report, moving a stored diagonal or resizing a box in SAP mode does not set allowDiagonalLines.
  const fresh = syntheticReport();
  const storedMove = fresh.change([{group: 'bounds', id: ':4', value: {left: 160, top: 100, width: 500, height: 150}}], fresh.epoch, undefined, false);
  assert.ok(storedMove);
  assert.equal(fresh.edits.allowDiagonalLines, undefined);
  assert.throws(() => fresh.change([{group: 'bounds', id: ':4', value: {left: 160, top: 100, width: 500, height: 180}}], fresh.epoch, undefined, false),
    /Only vertical or horizontal/);
  assert.ok(fresh.change([{group: 'bounds', id: ':4', value: {left: 160, top: 100, width: 500, height: 0}}], fresh.epoch, undefined, false));
  assert.ok(fresh.change([{group: 'bounds', id: ':4', value: {left: 180, top: 100, width: 500, height: 150}}], fresh.epoch, undefined, false));
  assert.ok(fresh.change([{group: 'bounds', id: ':5', value: {left: 200, top: 120, width: 450, height: 260}}], fresh.epoch, undefined, false));
  assert.equal(fresh.edits.allowDiagonalLines, undefined);

  // Subreport lines resolve their scope for diagonal checks too.
  const subDiagonal = {left: 60, top: 30, width: 300, height: 90};
  assert.throws(() => fresh.change([{group: 'bounds', id: '/1:10', value: subDiagonal}], fresh.epoch, undefined, false),
    /Only vertical or horizontal/);
  assert.ok(fresh.change([{group: 'bounds', id: '/1:10', value: subDiagonal}], fresh.epoch, undefined, true));
  assert.equal(fresh.edits.allowDiagonalLines, true);
  assert.ok(fresh.change([{group: 'bounds', id: '/1:10', value: {...subDiagonal, left: 75}}], fresh.epoch, undefined, false));
});
