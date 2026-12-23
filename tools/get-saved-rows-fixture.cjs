const {createHash, randomUUID} = require('node:crypto');
const {execFile} = require('node:child_process');
const {promisify} = require('node:util');
const fs = require('node:fs/promises');
const path = require('node:path');

const directory = path.resolve(__dirname, '../artifacts/test-inputs');
const revision = '3f5beb51dd34d36c4a4326280d25f473b44889d1';
const upstream = 'https://raw.githubusercontent.com/MrSrsen/rpt-rs/'+revision+'/tests/fixtures/reports/synthetic/';
const orders = ['SavedOrders.rpt','paging_records_per_page.rpt','8876747db9b30141c2f1d7c45d940bf11facf50b7e8af933983d31af6f353ca1'];
const lines = ['SavedChildLines.rpt','underlay_span_group.rpt','6903f800ba12a18a827c031f3cc9ddc71a5181051da3452c3721e065d054b9cd'];
const percentage = ['PercentageOfCountry.rpt','pct_base_innergroup.rpt','22c65b58c6f0857c329e20b20237c992982c17e7a9d5080c64ef61b833b1bcbf'];

async function getInput([localName, sourceName, expected]) {
  const file = path.join(directory,localName);
  function verify(bytes) {
    if (createHash('sha256').update(bytes).digest('hex') !== expected)
      throw new Error('Unexpected SHA-256 for '+localName+'.');
  }
  try {
    verify(await fs.readFile(file));
    return file;
  } catch (error) {
    if (error.code !== 'ENOENT') throw error;
  }
  const response = await fetch(upstream+sourceName, {signal:AbortSignal.timeout(30000)});
  if (!response.ok) throw new Error(sourceName+' returned HTTP '+response.status);
  const bytes = Buffer.from(await response.arrayBuffer());
  verify(bytes);
  await fs.mkdir(directory, {recursive:true});
  const staged = file+'.'+randomUUID()+'.tmp';
  try {
    await fs.writeFile(staged,bytes,{flag:'wx'});
    await fs.rename(staged,file);
  } finally { await fs.rm(staged,{force:true}); }
  return file;
}

async function getSavedRowsFixture() { return getInput(orders); }

async function getSavedSubreportFixture() {
  const inputs = await Promise.all([getInput(orders),getInput(lines)]);
  const file = path.join(directory,'SavedSubreport.rpt');
  const staged = file+'.'+randomUUID()+'.tmp';
  try {
    await promisify(execFile)('dotnet',['run','--configuration','Release','--file',
      path.join(__dirname,'Generate-SavedSubreport.cs'),'--',...inputs,staged]);
    await fs.rename(staged,file);
  } finally { await fs.rm(staged,{force:true}); }
  return file;
}

module.exports = {getSavedRowsFixture,getSavedSubreportFixture};
if (require.main === module) {
  const task = process.argv[2] === '--subreport' ? getSavedSubreportFixture() :
    process.argv[2] === '--inputs' ? Promise.all([orders,lines,percentage].map(getInput)).then(paths => paths.join('\n')) : getSavedRowsFixture();
  task.then(console.log).catch(error => {console.error(error.message); process.exitCode = 1;});
}
