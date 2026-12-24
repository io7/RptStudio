const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testReportFields({page, openFile, closeFile, saveFile, history}, workspace) {
  const file = path.join(workspace,'CustomerStatement.rpt');
  const original = await run('inspect',await fs.readFile(file));
  const used = new Set(original.sections.flatMap(s => s.objects).map(o => o.name.toLowerCase()));
  const fields = [['Formula','@Balance'],['Parameter','?ReportingCurrency'],['Group name','Group #1 Name'],
    ['Running total','#RTBalance'],['Special','Page N of M']];
  const names = [];
  let view = await openFile(file);
  for (const [index,[kind,source]] of fields.entries()) {
    let n = 1;
    while (used.has('field'+n)) n++;
    const name = 'Field'+n;
    names.push(name); used.add(name.toLowerCase());
    const toolbar = view.getByRole('group',{name:'Report controls'});
    await toolbar.getByRole('button',{name:'Field',exact:true}).click();
    const picker = toolbar.getByLabel('Field source');
    await picker.selectOption(source);
    assert.equal(await picker.evaluate(el => el.selectedOptions[0].parentElement.label), kind);
    if (kind === 'Special') {
      const offered = await picker.evaluate(el => [...el.selectedOptions[0].parentElement.children].map(o => o.value));
      for (const special of ['Group Number','File Author','File Path and Name','File Creation Date','Data Date','Data Time','Record Selection Formula'])
        assert.ok(offered.includes(special), special+' is missing from the field list');
      assert.ok(!offered.includes('Group Selection Formula') && !offered.includes('Template Field'));
    }
    await view.getByLabel('Details section',{exact:true}).press('Enter');
    await until(async () => await view.locator('#properties h3').textContent() === name, kind+' was not placed');
    const entry = view.locator('#tree').getByTitle('Field · '+name,{exact:true});
    if (index === fields.length-1) {
      const tab = page.getByRole('tab',{name:path.basename(file),exact:true});
      await until(() => tab.evaluate(t => t.classList.contains('dirty')), 'Workbench did not register the last placement');
      await history('Undo');
      await until(async () => await entry.count() === 0, 'Undo did not remove the page field');
      await history('Redo');
      await until(async () => await view.locator('#properties h3').textContent() === name, 'Redo did not restore the page field');
    }
    await saveFile(file);
    if (!await view.getByLabel('Left in twips').isVisible()) await view.getByText('Position and size',{exact:true}).click();
    await view.getByLabel('Left in twips').fill(String(index*1950));
    await view.getByLabel('Top in twips').fill('480');
    await view.getByLabel('Width in twips').fill('1800');
    await view.getByRole('button',{name:'Apply bounds (twips)'}).click();
    await saveFile(file);
  }
  await closeFile(file);
  view = await openFile(file);
  const layout = await run('inspect',await fs.readFile(file));
  const saved = layout.sections.find(s => s.name === 'Details').objects;
  assert.deepEqual(names.map(n => saved.find(o => o.name === n).binding), fields.map(f => f[1]));
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const preview = view.getByRole('dialog',{name:'Print preview'});
  await until(async () => (await preview.locator('.print-message').textContent()).includes("Supply 'Customer'"), 'Missing Customer prompt');
  assert.equal(await preview.getByLabel('JSON preview data').isVisible(), true);
  assert.deepEqual(JSON.parse(await preview.getByLabel('JSON preview data').inputValue()), {rows: [], parameters: {}});
  const data = JSON.parse(await fs.readFile(path.join(workspace,'StatementFields.json'),'utf8'));
  const input = preview.getByLabel('JSON preview data');
  const message = preview.locator('.print-message');
  await input.fill(JSON.stringify(data));
  await preview.getByRole('button',{name:'Apply data'}).click();
  const printed = preview.locator('.print-text pre');
  await until(async () => (await printed.textContent()).includes('93.50 12.34 417 174.75 Page 1 of 3'), 'The new running total, parameter and page fields did not print');
  const text = await printed.textContent();
  assert.ok(text.includes('81.25 12.34 417 81.25 Page 1 of 3'));
  assert.match(await message.textContent(), /Subreport1 \(\/1\).*subreports.*\[\]/);
  await input.fill(JSON.stringify({...data,subreports:{'/1':[]}}));
  const apply = preview.getByRole('button',{name:'Apply data'});
  await apply.click();
  await until(async () => await apply.isEnabled() && !(await message.textContent()), 'An explicit empty child should clear the warning');
  assert.equal(await printed.textContent(), text);
  await preview.getByRole('button',{name:'Save PDF…'}).click();
  const destination = page.locator('.quick-input-widget:visible input').first();
  await until(async () => /\.pdf$/i.test(await destination.inputValue()), 'Missing statement PDF filename');
  const output = path.join(workspace,'Statement field values.pdf');
  await destination.fill(output); await destination.press('Enter');
  await until(async () => (await fs.stat(output)).size > 1000, 'Missing statement PDF');
  assert.equal((await run('print-page',await fs.readFile(output),1)).text, text);
  await preview.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Installed VS Code placed five native field families and exported both rows with distinct balances and running totals.');
}
module.exports = {testReportFields};
