'use strict';
// VS Code's half of tools/Test-SqlRefresh.ps1. "create" writes the report that both editors refresh.
const assert = require('node:assert/strict');
const {spawn} = require('node:child_process');
const fs = require('node:fs/promises');
const path = require('node:path');
const readline = require('node:readline');
const {Report} = require('../document');
const {run} = require('../engine');
const {withWorkbench, until} = require('./desktop.cjs');
const {exportPdf} = require('./printing.cjs');
const {fixtureServer} = require('./sql-server-worker.cjs');

const TABLE = 'Refresh lines';
const COLUMNS = ['RowNo', 'Label', 'Amount', 'Sent'];

async function create(target) {
  const connection = {server: fixtureServer(), database: 'tempdb'};
  const table = (await run('sqlserver-schema', Buffer.alloc(0), connection)).find(t => t.schema === 'dbo' && t.name === TABLE);
  assert.deepEqual(table.columns.map(c => [c.name, c.type]), [['RowNo', 'Integer'], ['Label', 'Text'], ['Amount', 'Decimal'], ['Sent', 'Text']]);
  assert.equal(await run('new-sqlserver-report', Buffer.alloc(0), {target, selection: {connection, table, orderBy: 'RowNo'}}), true);
  const report = await Report.open({fsPath: target});
  for (const [index, name] of COLUMNS.entries())
    await report.insert({scope: '', section: 2, kind: 'Field', name, binding: TABLE + '.' + name,
      bounds: {left: index * 2400, top: 0, width: 2300, height: 240}}, report.epoch);
  await report.save({fsPath: target}, true);
}

async function within(promise, description) {
  let timer;
  const late = new Promise((_, reject) => { timer = setTimeout(() => reject(new Error(description)), 60000); });
  try { return await Promise.race([promise, late]); } finally { clearTimeout(timer); }
}

// Starts tools/SqlRefreshRows.ps1. With hold, the rows stay uncommitted until commit().
async function rows(count, label, hold) {
  const child = spawn('powershell.exe', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', path.resolve(__dirname, '../../../tools/SqlRefreshRows.ps1'),
    '-Count', String(count), '-Label', label, ...(hold ? ['-Hold'] : [])], {stdio: ['pipe', 'pipe', 'inherit']});
  const exit = new Promise((resolve, reject) => { child.once('error', reject); child.once('exit', resolve); });
  const stop = () => child.kill();
  const finished = async () => assert.equal(await within(exit, 'SqlRefreshRows.ps1 did not finish'), 0);
  if (!hold) {
    try { return await finished(); } catch (error) { stop(); throw error; }
  }
  exit.catch(() => {}); // read() reports a child that did not start.
  const lines = readline.createInterface({input: child.stdout})[Symbol.asyncIterator]();
  const read = async () => (await within(lines.next(), 'SqlRefreshRows.ps1 did not answer')).value;
  const ask = text => { child.stdin.write(text + '\n'); return read(); };
  try { assert.equal(await read(), 'held'); } catch (error) { stop(); throw error; }
  return {
    waiting: () => ask('waiting'),
    commit: async () => { assert.equal(await ask('commit'), 'committed'); await finished(); },
    stop
  };
}

async function refresh(file, output) {
  const server = fixtureServer();
  const original = await fs.readFile(file);
  await withWorkbench(file, async ({page, editor, report}) => {
    const picker = page.locator('.quick-input-widget:visible');
    const input = picker.locator('input:not([type=checkbox])').first();
    const view = await editor(path.basename(report));
    await view.getByRole('button', {name: 'Print preview', exact: true}).click();
    const dialog = view.getByRole('dialog', {name: 'Print preview'});
    await dialog.getByText('Preview data', {exact: true}).click();
    const button = name => dialog.getByRole('button', {name, exact: true});
    const text = dialog.locator('.print-text pre'), position = dialog.locator('.print-position'), message = dialog.locator('.print-message');
    await until(async () => await position.textContent() === 'Page 1 of 1', 'The preview without rows did not open');

    let started;
    async function start(order, database = 'tempdb') {
      await button('Refresh from SQL Server…').click();
      for (const [label, value] of [['Server', server], ['Database', database]]) {
        await picker.getByText('SQL Server · ' + label, {exact: true}).waitFor();
        await input.fill(value);
        await input.press('Enter');
      }
      if (!order) return;
      // The widget keeps the rows of its last list. Wait for each new title before choosing a row.
      await picker.getByText('SQL Server · Choose a table or view', {exact: true}).waitFor({timeout: 45000});
      await picker.getByText('dbo.' + TABLE, {exact: true}).click();
      await picker.getByText('Refresh dbo.' + TABLE + ' · Order rows by', {exact: true}).waitFor();
      // The query starts after this moment, so its own timeout cannot come sooner than 20 seconds from here.
      started = Date.now();
      await picker.getByText(order, {exact: true}).click();
    }
    let exports = 0;
    const save = () => exportPdf(dialog, picker, path.join(path.dirname(report), 'Refresh ' + ++exports + '.pdf'));
    // Checks every value of the refreshed data, the labels on every page and the exported PDF.
    async function refreshed(count, label, byLabel) {
      await until(async () => await message.textContent() === 'Loaded ' + count + (count === 1 ? ' row' : ' rows') + ' from SQL Server.' &&
        await button('Save PDF…').isEnabled(), count + ' rows did not refresh', 45000);
      const expected = Array.from({length: count}, (_, index) => {
        const n = byLabel ? count - index : index + 1;
        return {RowNo: n, Label: label + ' ' + (1000 - n), Amount: n % 5 ? n + 0.25 : null,
          Sent: n % 7 ? new Date(Date.UTC(2026, 11, 20 + n)).toISOString().slice(0, 10) : null};
      });
      assert.deepEqual(JSON.parse(await dialog.getByLabel('JSON preview data').inputValue()).tables[TABLE], expected);
      const total = Number(/^Page 1 of (\d+)$/.exec(await position.textContent())[1]);
      assert.equal(total > 1, count > 100);
      const pages = [await text.textContent()];
      for (let number = 2; number <= total; number++) {
        await button('Next page').click();
        await until(async () => await position.textContent() === 'Page ' + number + ' of ' + total, 'Page ' + number + ' did not open');
        pages.push(await text.textContent());
      }
      assert.deepEqual(pages.join('\n').match(/(?:First|Later) \d{3}/g) ?? [], expected.map(row => row.Label));
      const pdf = await save();
      for (let number = 1; number <= total; number++) {
        const exported = await run('print-page', pdf, number);
        assert.deepEqual([exported.count, exported.text], [total, pages[number - 1]]);
      }
      return {pdf, pages, total};
    }
    async function blocked(error, {pages, total}) {
      await until(async () => error.test(await message.textContent()), 'Missing refresh error ' + error, 45000);
      for (const [name, number] of [[undefined, total], ['Previous page', total - 1], ['Next page', total]]) {
        if (name) await button(name).click();
        await until(async () => await position.textContent() === 'Previous preview · Page ' + number + ' of ' + total, 'Earlier page ' + number + ' did not open');
        assert.equal(await text.textContent(), pages[number - 1]);
        assert.equal(await button('Save PDF…').isDisabled(), true, 'Export offered earlier rows after a failed refresh');
      }
    }

    await rows(120, 'First');
    await start('RowNo');
    const byNumber = await refreshed(120, 'First');
    // The server has one new row, but the first connection fails.
    await rows(1, 'Later');
    await start(undefined, 'RptStudioMissing');
    await blocked(/^Refresh failed\.[^]*Cannot connect to SQL Server\..* ODBC [A-Z0-9]{5} \(/, byNumber);
    // Fewer rows, and then none, replace the 120 rows on every page.
    await start('RowNo');
    await refreshed(1, 'Later');
    await rows(0, 'First');
    await start('RowNo');
    await refreshed(0, 'First');
    await rows(120, 'First');
    await start('Label');
    const complete = await refreshed(120, 'First', true);

    const other = await rows(119, 'Later', true);
    try {
      await start('RowNo');
      await until(async () => await other.waiting() === '1', 'The refresh did not wait for the other transaction', 15000);
      assert.equal(await button('Save PDF…').isDisabled(), true, 'Export was available during a refresh');
      await button('Cancel refresh').click();
      await until(async () => await message.textContent() === 'Refresh cancelled.', 'The refresh did not cancel');
      await until(async () => await other.waiting() === '0', 'The cancelled query stayed on the server', 10000);
      assert.ok(Date.now() - started < 18000, 'The query ended too late to show that Cancel stopped it');
      assert.equal(await position.textContent(), 'Page ' + complete.total + ' of ' + complete.total);
      assert.equal(await text.textContent(), complete.pages.at(-1));
      assert.deepEqual(await save(), complete.pdf, 'Cancel changed the exported PDF');
      await start('RowNo');
      await blocked(/^Refresh failed\.[^]*SQL Server took too long\.[^]*HYT00/, complete);
      await other.commit();
    } finally { other.stop(); }
    await start('RowNo');
    await fs.writeFile(output, (await refreshed(119, 'Later')).pdf);
    await button('Return to design').press('Enter');
    assert.deepEqual(await fs.readFile(report), original, 'Refreshing changed the report file');
  });
  for (const marker of [server, server.split('\\')[1], 'tempdb', 'First ', 'Later ', '2026-12-2', '2027-01-'])
    for (const encoding of ['utf8', 'utf16le']) assert.ok(!original.includes(Buffer.from(marker, encoding)), 'The report contains ' + marker);
  console.log('VS Code refreshed 0, 1, 119 and 120 rows, kept a cancelled preview and blocked export after both failed refreshes.');
}

const [mode, ...files] = process.argv.slice(2).map((value, index) => index ? path.resolve(value) : value);
const work = mode === 'create' && files.length === 1 ? create : mode === 'refresh' && files.length === 2 ? refresh : undefined;
if (!work) {
  console.error('Usage: node test/sql-refresh.cjs create <report.rpt>\n       node test/sql-refresh.cjs refresh <report.rpt> <output.pdf>');
  process.exitCode = 2;
} else work(...files).catch(error => {
  console.error(error);
  process.exitCode = 1;
});
