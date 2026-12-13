// Keep the public reports out of source control. Download exactly the
// revision and content hashes in the manifest, even on the fallback mirror.
const {createHash, randomUUID} = require('node:crypto');
const fs = require('node:fs/promises');
const path = require('node:path');
const {revision, reports} = require('../tests/fixtures/legacy85/manifest.json');
const directory = path.resolve(__dirname, '../artifacts/test-inputs/legacy85');
const owners = ['jorgerodriguesdev', 'bravesoftdz'];

function verify(report, data) {
  if (data.length !== report.bytes || createHash('sha256').update(data).digest('hex') !== report.sha256)
    throw new Error('Unexpected content for ' + report.id);
}

async function download(report) {
  const source = report.source.split('/').map(encodeURIComponent).join('/');
  const failures = [];
  for (const owner of owners) {
    try {
      const url = 'https://raw.githubusercontent.com/' + owner + '/RelatoriosCrystalReports02/' + revision + '/' + source;
      const response = await fetch(url, {signal: AbortSignal.timeout(30000)});
      if (!response.ok) throw new Error('HTTP ' + response.status);
      const data = Buffer.from(await response.arrayBuffer());
      verify(report, data);
      return data;
    } catch (error) {
      failures.push(owner + ' ' + error.message);
    }
  }
  throw new Error('Could not fetch ' + report.id + ' (' + failures.join(', ') + ')');
}

async function get(report) {
  if (!/^[A-Z]{2}[0-9]{2}$/.test(report.id)) throw new Error('Invalid fixture ID');
  const file = path.join(directory, report.id + '.rpt');
  try {
    verify(report, await fs.readFile(file));
    return;
  } catch (error) {
    if (error.code !== 'ENOENT') throw error;
  }
  const data = await download(report);
  const staged = file + '.' + randomUUID() + '.tmp';
  try {
    await fs.writeFile(staged, data, {flag: 'wx'});
    await fs.rename(staged, file);
  } finally {
    await fs.rm(staged, {force: true});
  }
}

async function main() {
  if (reports.length !== 23 || new Set(reports.map(r => r.id)).size !== 23)
    throw new Error('Incomplete Crystal 8.5 test manifest');
  await fs.mkdir(directory, {recursive: true});
  for (let i = 0; i < reports.length; i += 4)
    await Promise.all(reports.slice(i, i + 4).map(get));
  console.log('Verified ' + reports.length + ' Crystal 8.5 test reports at ' + revision);
}

main().catch(error => {
  console.error(error.message);
  process.exitCode = 1;
});
