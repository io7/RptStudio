const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testLinkedSubreport({page, openFile, closeFile, saveFile, history}, template, input, sourceTemplate) {
  let file = path.join(path.dirname(template), 'Linked placements.rpt');
  await fs.copyFile(template, file);
  let view = await openFile(file);

  async function select(kind, name) {
    const entry = view.locator('#tree').getByTitle(kind + ' · ' + name, {exact:true});
    if (await entry.isVisible()) await entry.click();
    else await view.locator('#object-picker').selectOption({label:await entry.getAttribute('aria-label')});
  }
  async function openChild(placement) {
    await select('Subreport', placement);
    await view.getByRole('button', {name:'Open subreport'}).click();
    await select('Text', 'Text1');
  }
  await openChild('ByName');
  assert.equal(await view.getByLabel('Label text').inputValue(), 'Customers List');
  await view.getByLabel('Label text').fill('Order lines');
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  await select('Text', 'Text1');
  assert.equal(await view.getByLabel('Label text').inputValue(), 'Customers List');
  await openChild('ByCity');
  assert.equal(await view.getByLabel('Label text').inputValue(), 'Order lines');
  await view.locator('#scope').selectOption({label:'Main report'});

  await view.getByRole('button', {name:'Print preview', exact:true}).click();
  const preview = view.getByRole('dialog', {name:'Print preview'});
  await preview.getByText('Preview data', {exact:true}).click();
  await preview.getByLabel('JSON preview data').fill(await fs.readFile(input, 'utf8'));
  await preview.getByRole('button', {name:'Apply data'}).click();
  const pageText = preview.locator('.print-text pre');
  await until(async () => (await pageText.textContent()).includes('ParentB'), 'The linked orders did not print');
  assert.equal(await preview.locator('.print-position').textContent(), 'Page 1 of 1');
  const text = await pageText.textContent();
  const sections = text.split('Order lines');
  assert.equal(sections.length, 5);
  assert.match(sections[0], /ParentA/);
  assert.match(sections[1], /LineOne[\s\S]*LineTwo/);
  assert.match(sections[2], /LineAlt[\s\S]*ParentB/);
  assert.doesNotMatch(sections.slice(3).join('\n'), /LineOne|LineTwo|LineAlt/);
  assert.doesNotMatch(text, /Orphan/);
  assert.deepEqual([...text.matchAll(/^[ \t]*(\d+)[ \t]*\r?$/gm)].map(m => m[1]), ['2','1','0','0']);

  async function exportPage(dialog, expectedText, filename) {
    const pdf = path.join(path.dirname(file), filename);
    await dialog.getByRole('button', {name:'Save PDF…'}).click();
    const destination = page.locator('.quick-input-widget:visible input').first();
    await until(async () => path.basename(await destination.inputValue()) === path.parse(file).name + '.pdf', 'Missing PDF filename');
    await destination.fill(pdf);
    await destination.press('Enter');
    await until(async () => (await fs.stat(pdf)).size > 1000, 'Missing export '+filename);
    assert.equal((await run('print-page', await fs.readFile(pdf), 1)).text, expectedText);
  }
  await exportPage(preview, text, 'Linked placements.pdf');
  await preview.getByRole('button', {name:'Return to design'}).press('Enter');

  const name = 'CReport_Models_Customer.CustomerName', city = 'CReport_Models_Customer.CustomerCity';
  const links = () => view.getByRole('dialog',{name:'Subreport Links',exact:true});
  const parentField = () => links().getByLabel('Available fields',{exact:true});
  const linkedFields = () => links().getByLabel('Fields to link to',{exact:true});
  const action = name => links().getByRole('button',{name,exact:true});
  const placementButton = placement => view.locator('#sheet').getByRole('button',{name:'Select '+placement,exact:true});
  async function stepHistory(command) {
    const previous = await placementButton('ByName').elementHandle();
    await history(command);
    await until(() => previous.evaluate(node => !node.isConnected), command+' did not update the report design');
    await previous.dispose();
  }
  async function openLinks(placement = 'ByName', keyboard = false) {
    await view.locator('dialog.print-preview').waitFor({state:'detached'});
    const node = placementButton(placement);
    if (keyboard) await node.press('Shift+F10');
    else await node.click({button:'right'});
    await view.getByRole('menuitem',{name:'Change Subreport Links…',exact:true}).press('Enter');
    await links().waitFor();
  }
  async function closeLinks(button) {
    await action(button).click();
    await view.locator('dialog.subreport-links').waitFor({state:'detached'});
  }
  async function expectSource(expected,placement = 'ByName') {
    await openLinks(placement);
    assert.equal(await parentField().inputValue(),expected);
    assert.equal(await linkedFields().locator('option:checked').getAttribute('title'),expected);
    assert.equal(await action('Change link').isDisabled(),true);
    await closeLinks('Cancel');
  }
  async function chooseSource(source,button) {
    await openLinks();
    await parentField().selectOption(source);
    await action(button).click();
    await closeLinks('OK');
  }
  await openLinks('ByName',true);
  assert.equal(await links().getByLabel('Subreport parameter field to use').inputValue(),'Child key');
  assert.ok((await parentField().locator('option').allTextContents()).includes('CustomerCity'));
  assert.equal(await parentField().locator('option[value$=".CustomerID"]').count(),0);
  await parentField().selectOption(city);
  await action('Change link').click();
  await links().getByLabel('For subreport').selectOption({label:'OrderLines.rpt — ByCity'});
  await action('Remove link').click();
  await closeLinks('Cancel');
  await expectSource(name);
  await expectSource(city,'ByCity');
  await chooseSource(city,'Change link');
  await stepHistory('Undo');
  await expectSource(name);
  await stepHistory('Redo');
  await expectSource(city);
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  await expectSource(city);
  await expectSource(city,'ByCity');
  async function startPreview() {
    await view.getByRole('button', {name:'Print preview',exact:true}).click();
    const dialog = view.getByRole('dialog', {name:'Print preview'});
    await until(async () => (await dialog.locator('.print-position').textContent()) === 'Page 1 of 1', 'Missing initial preview');
    if (!await dialog.getByLabel('JSON preview data').isVisible())
      await dialog.getByText('Preview data',{exact:true}).click();
    return dialog;
  }
  async function applyRows(dialog, json) {
    await dialog.getByLabel('JSON preview data').fill(json);
    await dialog.getByRole('button', {name:'Apply data'}).click();
  }
  async function expectCounts(dialog, expected) {
    const output = dialog.locator('.print-text pre');
    await until(async () => {
      const matches = [...(await output.textContent()).matchAll(/^[ \t]*(\d+)[ \t]*\r?$/gm)];
      return matches.map(m => m[1]).join(',') === expected;
    }, 'The printed counts did not become '+expected);
    return output.textContent();
  }
  const rows = await fs.readFile(input, 'utf8');
  const updatedPreview = await startPreview();
  await applyRows(updatedPreview, rows);
  const updatedText = await expectCounts(updatedPreview, '1,1,0,0');
  assert.equal(updatedText.match(/LineAlt/g)?.length, 2);
  assert.doesNotMatch(updatedText, /LineOne|LineTwo|Orphan/);
  await exportPage(updatedPreview, updatedText, 'Changed link.pdf');
  await updatedPreview.getByRole('button', {name:'Return to design'}).press('Enter');

  async function expectUnlinked() {
    await openLinks();
    assert.equal(await parentField().inputValue(),'');
    assert.equal(await linkedFields().locator('option').count(),0);
    assert.equal(await action('Add link').isDisabled(),true);
    assert.equal(await action('Remove link').isDisabled(),true);
    await closeLinks('Cancel');
  }
  await expectSource(city);
  await openLinks();
  await action('Remove link').click();
  await closeLinks('OK');
  await expectUnlinked();
  await stepHistory('Undo');
  await expectSource(city);
  await stepHistory('Redo');
  await expectUnlinked();
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  await expectUnlinked();
  const unlinkedPreview = await startPreview();
  const previousText = await unlinkedPreview.locator('.print-text pre').textContent();
  await applyRows(unlinkedPreview, rows);
  await until(async () => (await unlinkedPreview.locator('.print-message').textContent()).includes("needs 'Child key'"), 'Missing child parameter diagnostic');
  assert.equal(await unlinkedPreview.locator('.print-text pre').textContent(), previousText);
  await applyRows(unlinkedPreview, JSON.stringify({...JSON.parse(rows),subreportParameters:{ByName:{'Child key':'ParentA'}}}));
  const supplied = await expectCounts(unlinkedPreview, '2,1,2,0');
  assert.doesNotMatch(supplied, /Orphan/);
  await exportPage(unlinkedPreview, supplied, 'Child parameter.pdf');
  await unlinkedPreview.getByRole('button', {name:'Return to design'}).press('Enter');

  await expectUnlinked();
  await chooseSource(name,'Add link');
  await expectSource(name);
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  await expectSource(name);
  await expectSource(city,'ByCity');
  const restored = await startPreview();
  await applyRows(restored, rows);
  assert.equal(await expectCounts(restored, '2,1,0,0'), text);
  await exportPage(restored, text, 'Restored link.pdf');
  await restored.getByRole('button', {name:'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Installed VS Code changed, removed and added a placement link, reopened each state and verified four exported PDFs including a scoped child parameter.');

  file = path.join(path.dirname(template), 'Formula and parameter links.rpt');
  await fs.copyFile(sourceTemplate, file);
  view = await openFile(file);
  await expectSource(name);
  const values = JSON.stringify({...JSON.parse(rows),parameters:{'Report key':'ParentA'}});
  let previous = name;
  for (const [source, counts, output] of [
    ['@Placement city','1,1,0,0','Formula link.pdf'],
    ['?Report key','2,1,2,0','Parameter link.pdf']
  ]) {
    await chooseSource(source,'Change link');
    await expectSource(source);
    await stepHistory('Undo');
    await expectSource(previous);
    await stepHistory('Redo');
    await expectSource(source);
    await saveFile(file);
    await closeFile(file);
    view = await openFile(file);
    await expectSource(source);
    await expectSource(city,'ByCity');
    const dialog = await startPreview();
    if (source === '?Report key') {
      const before = await dialog.locator('.print-text pre').textContent();
      await applyRows(dialog, rows);
      await until(async () => (await dialog.locator('.print-message').textContent()).includes("Supply the parent parameter 'Report key'"),
        'Missing parent parameter diagnostic');
      assert.equal(await dialog.locator('.print-text pre').textContent(), before);
    }
    await applyRows(dialog, values);
    const result = await expectCounts(dialog, counts);
    assert.doesNotMatch(result, /Orphan/);
    await exportPage(dialog, result, output);
    await dialog.getByRole('button', {name:'Return to design'}).press('Enter');
    await expectSource(source);
    previous = source;
  }
  await closeFile(file);
  console.log('Installed VS Code saved, undid and reopened native formula and parameter subreport links and verified both exported PDFs.');

  file = path.join(path.dirname(template), 'Child selection fields.rpt');
  await fs.copyFile(template, file);
  view = await openFile(file);
  const check = () => links().getByRole('checkbox',{name:'Select data in subreport based on field'});
  const field = () => links().getByLabel('Subreport field',{exact:true});
  const country = 'CReport_Models_Customer.CustomerCountry';
  await openLinks();
  assert.equal(await check().isChecked(),false);
  await check().check();
  await field().selectOption(country);
  await links().getByLabel('For subreport').selectOption({label:'OrderLines.rpt — ByCity'});
  assert.equal(await field().inputValue(),country);
  // Drop both drafts so neither can restore the other's pending selection.
  await action('Remove link').click();
  await links().getByLabel('For subreport').selectOption({label:'OrderLines.rpt — ByName'});
  await action('Remove link').click();
  await parentField().selectOption(name);
  await action('Add link').click();
  assert.equal(await check().isChecked(),false);
  await closeLinks('Cancel');
  await openLinks();
  assert.equal(await check().isChecked(),false);
  await check().check();
  await field().selectOption(country);
  assert.equal(await field().locator('option[value$=".CustomerID"]').count(),0);
  await closeLinks('OK');
  await stepHistory('Undo');
  await openLinks();
  assert.equal(await check().isChecked(),false);
  await closeLinks('Cancel');
  await stepHistory('Redo');
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  await openLinks('ByCity');
  assert.equal(await check().isChecked(),true);
  assert.equal(await field().inputValue(),country);
  await closeLinks('Cancel');
  const filteredRows = JSON.parse(rows);
  ['ParentA','Elsewhere','CityA','Absent'].forEach((value,index) => { filteredRows.subreports.OrderLines[index].CustomerCountry = value; });
  const filtered = await startPreview();
  await applyRows(filtered,JSON.stringify(filteredRows));
  const filteredText = await expectCounts(filtered,'1,1,0,0');
  assert.match(filteredText,/LineOne/);
  assert.doesNotMatch(filteredText,/LineTwo|Orphan/);
  await exportPage(filtered,filteredText,'Child selection.pdf');
  await filtered.getByRole('button',{name:'Return to design'}).press('Enter');
  await openLinks('ByCity');
  await check().uncheck();
  await closeLinks('OK');
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  const cleared = await startPreview();
  await applyRows(cleared,JSON.stringify(filteredRows));
  const clearedText = await expectCounts(cleared,'2,1,0,0');
  assert.match(clearedText,/LineOne[\s\S]*LineTwo/);
  await exportPage(cleared,clearedText,'Cleared selection.pdf');
  await cleared.getByRole('button',{name:'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Installed VS Code canceled and saved child selection fields, undid and redid the filter, reopened both states and verified both exported PDFs.');
}

module.exports = {testLinkedSubreport};
