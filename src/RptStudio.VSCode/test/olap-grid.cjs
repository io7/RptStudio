const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {until} = require('./desktop.cjs');

async function testOlapGrid({openFile,closeFile,saveFile}, workspace) {
  const file = path.join(workspace,'Inspect cube.rpt');
  await fs.copyFile(path.join(workspace,'OlapGrid.rpt'),file);
  let view = await openFile(file);
  async function select(kind,name) {
    const node = view.locator('#tree').getByTitle(kind+' · '+name,{exact:true});
    await view.locator('#object-picker').selectOption({label:await node.getAttribute('aria-label')});
  }
  async function inspect(objectName, rename) {
    await select('OLAP grid',objectName);
    const cube = view.locator('#sheet').getByRole('button',{name:'Select '+objectName,exact:true});
    await cube.click({button:'right'});
    await view.getByRole('menuitem',{name:'Format OLAP Grid…',exact:true}).click();
    const sheet = view.getByRole('dialog',{name:'Format Editor',exact:true});
    const name = sheet.getByLabel('Object name',{exact:true});
    assert.equal(await name.inputValue(),objectName);
    if (rename) await name.fill(rename);
    await sheet.getByRole('tab',{name:'OLAP grid',exact:true}).click();
    assert.match(await sheet.getByLabel('Filters',{exact:true}).textContent(), /Scenario.*Budget/);
    assert.equal(await sheet.getByLabel('Data cell definitions').textContent(),'1');
    await sheet.getByRole('button',{name:rename ? 'OK' : 'Cancel',exact:true}).click();
    if (rename) await until(async()=>await view.locator('#properties h3').textContent() === rename,'The renamed cube lost selection');
    const detail = await view.locator('#properties .binding-detail').textContent();
    for (const name of ['Sales region','Fiscal year','Quarter','Scenario = [Scenario].[Budget]','Data cell definitions · 1'])
      assert.ok(detail.includes(name),name);
    assert.equal(await view.locator('#object-picker option').filter({hasText:'Budget only'}).count(),0);
    assert.equal(await view.getByRole('button',{name:'Delete control'}).count(),0);
    assert.equal(await view.getByRole('button',{name:'Apply bounds (twips)'}).count(),0);
  }
  await inspect('SalesCube','Regional cube');
  await select('Text','Footnote');
  await view.getByLabel('Label text').fill('Reviewed beside the cube');
  await view.locator('#filename').click();
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  await select('Text','Footnote');
  assert.equal(await view.getByLabel('Label text').inputValue(),'Reviewed beside the cube');
  await inspect('Regional cube');
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const preview = view.getByRole('dialog',{name:'Print preview'});
  await until(async () => (await preview.locator('.print-message').textContent()).includes('OLAP grid'),'Missing cube print status');
  assert.equal(await preview.getByRole('button',{name:'Save PDF…'}).isDisabled(),true);
  await preview.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Installed VS Code inspected the cube dimensions, saved a neighboring heading and reopened the grid.');
}

module.exports = {testOlapGrid};
