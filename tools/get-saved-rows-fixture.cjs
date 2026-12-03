const {createHash, randomUUID} = require('node:crypto');
const fs = require('node:fs/promises');
const path = require('node:path');

const file = path.resolve(__dirname, '../artifacts/test-inputs/SavedOrders.rpt');
const revision = '3f5beb51dd34d36c4a4326280d25f473b44889d1';
const url = 'https://raw.githubusercontent.com/MrSrsen/rpt-rs/'+revision+'/tests/fixtures/reports/synthetic/paging_records_per_page.rpt';
const expected = '8876747db9b30141c2f1d7c45d940bf11facf50b7e8af933983d31af6f353ca1';

function verify(bytes) {
  if (createHash('sha256').update(bytes).digest('hex') !== expected)
    throw new Error('Unexpected SHA-256 for the public synthetic saved-row test fixture.');
}

async function getSavedRowsFixture() {
  try {
    verify(await fs.readFile(file));
    return file;
  } catch (error) {
    if (error.code !== 'ENOENT') throw error;
  }
  const response = await fetch(url, {signal:AbortSignal.timeout(30000)});
  if (!response.ok) throw new Error('The public saved-row test fixture returned HTTP '+response.status);
  const bytes = Buffer.from(await response.arrayBuffer());
  verify(bytes);
  await fs.mkdir(path.dirname(file), {recursive:true});
  const staged = file+'.'+randomUUID()+'.tmp';
  try {
    await fs.writeFile(staged,bytes,{flag:'wx'});
    await fs.rename(staged,file);
  } finally { await fs.rm(staged,{force:true}); }
  return file;
}

module.exports = {getSavedRowsFixture};
if (require.main === module) getSavedRowsFixture().then(console.log).catch(error => {console.error(error.message); process.exitCode = 1;});
