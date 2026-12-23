const assert = require('node:assert/strict');
const fs = require('node:fs/promises'), os = require('node:os'), path = require('node:path');
const {Report} = require('../document');
const {run} = require('../engine');

function fixtureServer() {
  const server = process.env.RPTSTUDIO_TEST_LOCALDB;
  assert.ok(process.platform === 'win32' && process.env.RUNNER_ENVIRONMENT === 'github-hosted' &&
    /^\(localdb\)\\RptStudioTest[a-f0-9]{32}$/.test(server), 'This test needs its own temporary Windows LocalDB.');
  return server;
}

async function exercise(folder) {
  const connection = {server:fixtureServer(), database:'tempdb'};
  console.log('Reading the private LocalDB catalog through the packaged worker.');
  const tables = await run('sqlserver-schema',Buffer.alloc(0),connection);
  const table = tables.find(t => t.schema === 'dbo' && t.name === 'Entries');
  assert.equal(table.isView,false);
  assert.deepEqual(table.columns.map(c => [c.name,c.type]), [
    ['SequenceNo','Integer'],['Label','Text'],['Credit','Decimal'],['ReferenceNo','Integer'],
    ['Sent','Text'],['Posted','Integer'],['Notes','Text']
  ]);
  assert.equal(table.skipped,1);
  async function create(name, orderBy) {
    const source = tables.find(t => t.name === name && t.schema === 'dbo');
    assert.equal(source.isView, name !== 'Entries');
    const selection = {connection,table:source,orderBy};
    const target = path.join(folder,name+'.rpt');
    const create = () => run('new-sqlserver-report',Buffer.alloc(0),{target,selection});
    assert.equal(await create(),true);
    const original = await fs.readFile(target);
    await assert.rejects(create(), /unused report filename/);
    assert.deepEqual(await fs.readFile(target),original);
    const doc = await Report.open({fsPath:target});
    const print = change => doc.print('{"rows":[{"Old":123}],"reportDate":"2026-10-10"}',{},null,null,false,null,{...selection,...change});
    return {doc,target,selection,print};
  }
  console.log('Found seven supported columns and one skipped binary column. Creating the report.');
  const {doc,target,print} = await create('Entries','SequenceNo');
  await doc.insert({scope:'', section:2, kind:'Field', name:'Code', binding:'Entries.Label',
    bounds:{left:30, top:0, width:3200, height:240}},doc.epoch);
  await doc.save({fsPath:target},true);
  const design = await fs.readFile(target);
  console.log('Refreshing the saved report through the packaged worker.');
  const result = await print();
  assert.equal(result.refreshMessage,'Loaded 3 rows from SQL Server.');
  assert.match(result.refreshedData,/"ReferenceNo":9223372036854775807/);
  assert.match(result.refreshedData,/"ReferenceNo":9007199254740993/);
  const data = JSON.parse(result.refreshedData);
  assert.equal(data.reportDate,'2026-10-10');
  assert.equal(data.rows,undefined);
  const rows = data.tables.Entries;
  assert.deepEqual(rows.map(c => [c.SequenceNo,c.Label,c.Credit,c.Sent,c.Posted]),[
    [10,'North Studio',120.2,'2026-10-07',1],[20,'South Studio',null,null,0],[30,'Birch West',-30.125,'2026-10-09',1]
  ]);
  assert.equal(rows[0].Notes,'Oslo Ø');
  assert.equal(rows[2].Notes,'x'.repeat(12345));
  const page = await run('print-page',Buffer.from(result.pdf,'base64'),1);
  assert.match(page.text,/North Studio\s+South Studio\s+Birch West/);
  const another = await print({orderBy:'Label'});
  assert.deepEqual(JSON.parse(another.refreshedData).tables.Entries.map(x => x.SequenceNo),[30,10,20]);
  await assert.rejects(print({orderBy:'Details'}), /selected field/);
  await assert.rejects(print({table:{...table,id:0}}), /source or its fields changed/);
  assert.deepEqual(await fs.readFile(target),design);
  for (const marker of [connection.server,connection.database,'North Studio','9223372036854775807']) {
    for (const encoding of ['utf8','utf16le']) assert.ok(!design.includes(Buffer.from(marker,encoding)));
  }
  console.log('Saved the selected fields, refreshed twice and read exact IDs, null, currency, dates and multi-part text.');
  const view = await create('Posted entries','SequenceNo');
  const entries = await view.print();
  assert.deepEqual(JSON.parse(entries.refreshedData).tables['Posted entries'].map(r => r.SequenceNo),[10,30]);
  console.log('Read both posted entries from the filtered view.');
  const dates = await create('Moments','SequenceNo');
  const moments = JSON.parse((await dates.print()).refreshedData).tables.Moments;
  assert.deepEqual(moments.map(r => r.Midnight),['2026-10-07T00:00:00',null,'2026-10-09T00:00:00']);
  for (const column of ['OnDate','Midnight','Stamp','Short','Later','Fraction','Clock','Zoned']) {
    const list = await run('parameter-list',Buffer.alloc(0),{type:'String',current:[],replace:false,
      source:{sqlServer:connection,object:dates.selection.table,valueColumn:column}});
    assert.deepEqual(list.values.map(v => v.value),[...new Set(moments.map(r => r[column]).filter(v => v != null))].sort(),column);
  }
  const typed = await run('parameter-list',Buffer.alloc(0),{type:'Date',current:[],replace:false,
    source:{sqlServer:connection,object:dates.selection.table,valueColumn:'Midnight'}});
  assert.deepEqual(typed.values.map(v => v.value),['2026-10-07','2026-10-09']);
  console.log('A text parameter offers each date and time as the report reads it.');
  const empty = await create('Zero entries','Label');
  const cleared = await empty.print();
  assert.equal(cleared.refreshMessage,'Loaded 0 rows from SQL Server.');
  const fresh = JSON.parse(cleared.refreshedData);
  assert.deepEqual(fresh.tables['Zero entries'],[]);
  assert.equal(fresh.rows,undefined);
  assert.equal(fresh.reportDate,'2026-10-10');
  console.log('Replaced the old data with zero rows and kept the report date.');
  const many = await create('Too many','Digit');
  await assert.rejects(many.print(),/10,000 rows/);
  console.log('Verified a filtered view, a zero-row view and a refused 10,001-row refresh.');
}

module.exports = {fixtureServer};
if (require.main === module) (async () => {
  const folder = await fs.mkdtemp(path.join(os.tmpdir(),'rptstudio-localdb-'));
  try { await exercise(folder); }
  finally { await fs.rm(folder,{recursive:true,force:true}); }
})().catch(error => { console.error(error); process.exitCode = 1; });
