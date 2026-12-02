const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs/promises'), os = require('node:os'), path = require('node:path');
const {Report} = require('../document');
const {run} = require('../engine');
const sample = path.resolve(__dirname, '../../../samples/ReportCustomer.rpt');
const heading = layout => layout.sections.flatMap(s => s.objects).find(o => o.name === 'Text1');
async function fixture(t) {
  const dir = await fs.mkdtemp(path.join(os.tmpdir(), 'rptstudio-code-'));
  t.after(() => fs.rm(dir, {recursive:true,force:true}));
  const uri = {fsPath:path.join(dir,'report.rpt')};
  await fs.copyFile(sample, uri.fsPath);
  return {uri, doc:await Report.open(uri)};
}
test('native Save, undo after saving, redo, Save As and external changes', async t => {
  const {doc,uri} = await fixture(t);
  const item = heading(doc.layout);
  const change = doc.change([{group:'labels',id:item.id,value:'Saved in Code'}],doc.epoch);
  await doc.save(uri,true);
  assert.equal(heading(await run('inspect', await fs.readFile(uri.fsPath))).text,'Saved in Code');
  change.undo();
  const clone = {fsPath:uri.fsPath+'.copy.rpt'};
  await doc.save(clone,false);
  assert.deepEqual(await fs.readFile(clone.fsPath), await fs.readFile(sample));
  change.redo();
  await fs.writeFile(uri.fsPath,'Concurrent change');
  await assert.rejects(doc.save(uri,true),/changed on disk/);
  assert.equal(await fs.readFile(uri.fsPath,'utf8'),'Concurrent change');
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
test('revert invalidates stale undo and edit messages', async t => {
  const {doc} = await fixture(t);
  const previous = doc.epoch, patch = [{group:'labels', id:heading(doc.layout).id, value:'Old edit'}];
  const change=doc.change(patch,previous);
  await doc.revert(); change.redo();
  assert.equal(doc.change(patch,previous),undefined);
  assert.equal(Object.keys(doc.edits.labels).length,0);
});
