const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');
const {exportPdf} = require('./printing.cjs');

async function componentTree(dialog, name) {
  const picker = dialog.getByRole('group', {name:'Formula components',exact:true});
  if (await picker.isVisible()) await picker.getByRole('button', {name,exact:true}).click();
  return dialog.getByRole('tree', {name,exact:true});
}

async function testScripts(session, workspace) {
  const {page, openFile, closeFile, saveFile, history} = session;
  const file = path.join(workspace, 'Workshop report.rpt');
  await fs.copyFile(path.join(workspace, 'BasicSyntax.rpt'), file);
  let view = await openFile(file);
  const workshop = () => view.getByRole('button', {name:'Formula Workshop', exact:true}).click();
  await workshop();
  const functions = view.getByRole('dialog', {name:'Formula Workshop'});
  await functions.getByLabel('Script', {exact:true}).selectOption('function');
  assert.equal(await functions.getByLabel('Null treatment', {exact:true}).isVisible(), false);
  assert.equal(await (await componentTree(functions,'Report Fields')).getByRole('treeitem').count(), 0);
  await functions.getByLabel('Name', {exact:true}).fill('  ReviewLabel  ');
  const rangeFunctions = await componentTree(functions, 'Functions');
  await rangeFunctions.getByRole('treeitem', {name:'Ranges',exact:true}).press('ArrowRight');
  await rangeFunctions.getByRole('treeitem', {name:'IncludesUpperBound',exact:true}).waitFor();
  const functionSource = functions.getByLabel('Formula', {exact:true});
  await functionSource.fill('Function (StringVar value)\n"First " & value');
  await functions.getByRole('button', {name:'Save',exact:true}).press('Enter');
  await until(async () => (await functions.locator('output').textContent()).includes('Saved'), 'Save did not keep the custom function open');
  assert.equal(await functions.getByLabel('Name', {exact:true}).inputValue(),'ReviewLabel');
  assert.equal(await functions.getByLabel('Name', {exact:true}).getAttribute('readonly'),'');
  assert.equal((await run('inspect',await fs.readFile(file))).scripts.some(s=>s.name==='ReviewLabel'),false);
  await functionSource.fill('Function (StringVar value, NumberVar Range band)\nIf HasUpperBound(band) And Not IncludesUpperBound(band) Then "Workshop " & value Else "Unexpected endpoint"');
  await functionSource.press('Control+s');
  await until(async () => (await functions.locator('output').textContent()).includes('Saved'), 'Ctrl+S did not save the current function');
  await functionSource.fill('Function (StringVar value)\n"Discard this" & value');
  await functions.getByRole('button',{name:'Cancel',exact:true}).press('Enter');
  await functions.waitFor({state:'hidden'});
  await saveFile(file);
  await workshop();
  let dialog = view.getByRole('dialog', {name:'Formula Workshop'});
  await dialog.getByLabel('Name', {exact:true}).fill('WorkshopCredit');
  await dialog.getByLabel('Syntax', {exact:true}).selectOption('Basic');
  const nulls = dialog.getByLabel('Null treatment', {exact:true});
  assert.equal(await nulls.inputValue(), 'exception');
  await nulls.selectOption('default');
  let source = dialog.getByLabel('Formula', {exact:true});
  await source.fill('Formula = (');
  await dialog.getByRole('button', {name:'Check formula'}).press('Enter');
  await until(async () => (await dialog.locator('output').textContent()).includes('Line 1'), 'Missing source diagnostic');
  const functionTree = await componentTree(dialog,'Functions');
  await functionTree.getByRole('treeitem', {name:'Custom functions', exact:true}).press('ArrowRight');
  await source.fill('Formula = placeholder');
  await source.press('Control+Shift+ArrowLeft');
  await functionTree.getByRole('treeitem', {name:'ReviewLabel',exact:true}).dblclick();
  assert.equal(await source.inputValue(), 'Formula = ReviewLabel()');
  await page.keyboard.insertText('"approved", 2 To_ 8');
  assert.equal(await source.inputValue(), 'Formula = ReviewLabel("approved", 2 To_ 8)');
  await source.press('End');
  await page.keyboard.insertText(' & Left({customer.name},0)');
  const creditSource = [
    'Dim level As Number : level = 2',
    'If ((level = 9) Or _',
    '    (level = 2)) Then',
    '    ' + await source.inputValue(),
    'Else',
    '    Formula = "Unexpected branch"',
    'End If'
  ].join('\n');
  await source.fill(creditSource);
  await dialog.getByRole('button', {name:'Check formula'}).press('Enter');
  await until(async () => (await dialog.locator('output').textContent()) === 'Formula checked.', 'Valid script was not checked');
  // A new field takes the slot before the selection formulas. Both drafts
  // must follow their own scripts when the native ordinals change.
  const scriptList = dialog.getByLabel('Script', {exact:true});
  const drafts = [['Record selection', '{customer.credit_limit} > 25'], ['Group selection', 'True']];
  for (const [label, text] of drafts) {
    await scriptList.selectOption({label});
    await source.fill(text);
  }
  await scriptList.selectOption('new');
  await dialog.getByRole('button', {name:'Save',exact:true}).press('Enter');
  await until(async () => (await dialog.locator('output').textContent()).includes('Saved'), 'Save did not keep the field open');
  assert.equal(await dialog.getByLabel('Name', {exact:true}).inputValue(), 'WorkshopCredit');
  assert.equal(await source.inputValue(), creditSource);
  for (const [label, text] of drafts) {
    await scriptList.selectOption({label});
    assert.equal(await source.inputValue(), text);
  }
  await scriptList.selectOption({label:'@WorkshopCredit'});
  await dialog.getByRole('button', {name:'Save and close'}).press('Enter');
  await dialog.waitFor({state:'hidden'});
  await history('Undo');
  await workshop();
  assert.equal(await dialog.locator('option').filter({hasText:'@WorkshopCredit'}).count(),0);
  await dialog.getByRole('button', {name:'Cancel'}).press('Enter');
  await history('Redo');
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  await workshop();
  dialog = view.getByRole('dialog', {name:'Formula Workshop'});
  source = dialog.getByLabel('Formula', {exact:true});
  await dialog.getByLabel('Script', {exact:true}).selectOption({label:'@WorkshopCredit'});
  assert.equal(await source.inputValue(), creditSource);
  assert.equal(await dialog.getByLabel('Null treatment', {exact:true}).inputValue(), 'default');
  await dialog.getByRole('button', {name:'Cancel',exact:true}).press('Enter');
  const field = name => view.locator('#sheet').getByRole('button', {name:'Select '+name,exact:true});
  const editFormula = view.getByRole('menuitem', {name:'Edit Formula…',exact:true});
  await field('DetName').press('Shift+F10');
  assert.equal(await editFormula.isVisible(),false);
  await view.getByRole('menuitem', {name:'Format Object',exact:true}).press('Enter');
  const fieldFormat = view.getByRole('dialog',{name:'Format Editor',exact:true});
  await fieldFormat.getByRole('tab',{name:'Common',exact:true}).waitFor();
  assert.deepEqual(await fieldFormat.getByRole('tab').allTextContents(),['Common','Border','Font','Paragraph','Hyperlink']);
  await fieldFormat.getByRole('button',{name:'Cancel',exact:true}).press('Enter');
  await field('HeadBasicHello').click({button:'right'});
  await editFormula.click();
  assert.equal(await dialog.getByLabel('Name', {exact:true}).inputValue(),'LblBasicHello');
  await dialog.getByRole('button', {name:'Cancel',exact:true}).press('Enter');
  await until(() => field('HeadBasicHello').evaluate(e => e === document.activeElement), 'Focus did not return to the header formula');
  await field('DetBasicHello').press('Shift+F10');
  assert.equal(await editFormula.evaluate(e => e === document.activeElement),true);
  await editFormula.press('ArrowDown');
  const format = view.getByRole('menuitem', {name:'Format Object',exact:true});
  assert.equal(await format.evaluate(e => e === document.activeElement),true);
  await format.press('ArrowUp');
  await editFormula.press('Enter');
  assert.equal(await dialog.getByLabel('Name', {exact:true}).inputValue(),'BasicHello');
  assert.equal(await source.evaluate(e => e === document.activeElement),true);
  await dialog.getByLabel('Syntax', {exact:true}).selectOption('Crystal');
  await source.fill('');
  const fields = await componentTree(dialog,'Report Fields');
  await fields.getByRole('treeitem', {name:'Formula fields',exact:true}).press('ArrowRight');
  assert.equal(await fields.getByRole('treeitem', {name:'@BasicHello',exact:true}).count(), 0);
  await fields.getByRole('treeitem', {name:'@WorkshopCredit',exact:true}).press('Enter');
  const operators = await componentTree(dialog,'Operators');
  await operators.getByRole('treeitem', {name:'Strings',exact:true}).click();
  await operators.getByRole('treeitem', {name:'&',exact:true}).click();
  await dialog.getByRole('button', {name:'Insert',exact:true}).click();
  assert.equal(await source.inputValue(), '{@WorkshopCredit} & ');
  await page.keyboard.insertText('" " & ToText(Date(2024, 2, 29) + Time(13,45,7), "HH:mm:ss")');
  await dialog.getByRole('button', {name:'Save and close'}).press('Enter');
  await dialog.waitFor({state:'hidden'});
  await saveFile(file);
  await closeFile(file);
  const bytes = await fs.readFile(file);
  const layout = await run('inspect', bytes);
  assert.equal(layout.scripts.find(s => s.name === 'ReviewLabel').kind,'Custom function');
  assert.equal(layout.scripts.find(s => s.name === 'LblBasicHello').syntax,'Crystal');
  const credit = layout.scripts.find(s => s.name === 'WorkshopCredit');
  assert.equal(credit.syntax,'Basic');
  assert.equal(credit.defaultValuesForNulls,true);
  assert.equal(layout.scripts.find(s => s.name === 'BasicHello').syntax,'Crystal');
  view = await openFile(file);
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const print = view.getByRole('dialog',{name:'Print preview'});
  await until(async () => /^Page 1 of/.test(await print.locator('.print-position').textContent()), 'Initial script print preview did not finish');
  await print.getByText('Preview data',{exact:true}).click();
  await print.getByLabel('JSON preview data').fill(JSON.stringify({rows:[{'customer.name':null,'customer.tier':'Strategic','customer.credit_limit':90000}]}));
  await print.getByRole('button',{name:'Apply data'}).click();
  await until(async () => (await print.locator('pre').textContent()).includes('Workshop approved 13:45:07'), 'Expected saved formula on the printed page');
  await print.getByRole('button',{name:'Return to design'}).click();
  await closeFile(file);
  console.log('Installed VS Code checked, applied, undid, redid, reopened and printed cross-dialect scripts.');
  await testConditionalNulls(session, workspace);
  await testObjectLinks(session, workspace);
  await testDuplicateField(session, workspace);
  await require("./conditional-decimals.cjs")(session, workspace);
  await testSharedFields(session, workspace);
  await testSharedInvoices(session, workspace);
}

async function testDuplicateField({openFile, closeFile, saveFile}, workspace) {
  const file = path.join(workspace, 'Repeated customer names.rpt');
  // The group editor has already saved group headers and sorting into the workspace copy.
  await fs.copyFile(path.resolve(__dirname, '../../../tests/fixtures/meridian/BasicSyntax.rpt'), file);
  let view = await openFile(file);
  const format = () => view.getByRole('dialog',{name:'Format Editor',exact:true});
  async function openField() {
    await view.getByRole('button',{name:'Select DetName',exact:true}).click({button:'right'});
    await view.getByRole('menuitem',{name:'Format Object',exact:true}).click();
  }
  await openField();
  await format().getByRole('button',{name:'Add Suppress if duplicated formula',exact:true}).click();
  const formula = view.getByRole('dialog',{name:'Suppress if duplicated formula',exact:true});
  await formula.getByLabel('Syntax',{exact:true}).selectOption('Basic');
  await formula.getByRole('textbox',{name:'Suppress if duplicated formula',exact:true}).fill('Formula = {customer.tier} = "A"');
  await formula.getByRole('button',{name:'OK',exact:true}).click();
  await formula.waitFor({state:'hidden'});
  await format().getByRole('button',{name:'OK',exact:true}).click();
  await format().waitFor({state:'hidden'});
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  await openField();
  await format().getByRole('button',{name:'Edit Suppress if duplicated formula',exact:true}).waitFor();
  await format().getByRole('button',{name:'Cancel',exact:true}).click();
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const print = view.getByRole('dialog',{name:'Print preview',exact:true});
  await until(async () => /^Page 1 of/.test(await print.locator('.print-position').textContent()), 'Duplicate field preview did not open');
  await print.getByText('Preview data',{exact:true}).click();
  const rows = ['A','A','B'].map((tier,index) => ({'customer.name':'Alder','customer.tier':tier,'customer.account_code':'C'+(index+1)}));
  await print.getByLabel('JSON preview data').fill(JSON.stringify({rows}));
  await print.getByRole('button',{name:'Apply data'}).click();
  await until(async () => (await print.locator('pre').textContent()).includes('C3'), 'Third customer row did not print');
  const output = await print.locator('pre').textContent();
  assert.deepEqual(output.match(/Alder|C[123]/g), ['Alder','C1','C2','Alder','C3']);
  await print.getByRole('button',{name:'Return to design'}).click();
  await closeFile(file);
  console.log('Installed Format Editor reopened a Basic duplicate condition and suppressed the second customer name.');
}

async function testObjectLinks({openFile, closeFile, saveFile}, workspace) {
  const file = path.join(workspace, 'Customer link fields.rpt');
  await fs.copyFile(path.join(workspace, 'BasicSyntax.rpt'), file);
  let view = await openFile(file);
  const format = () => view.getByRole('dialog',{name:'Format Editor',exact:true});
  async function open() {
    await view.getByRole('button',{name:'Select DetName',exact:true}).click({button:'right'});
    await view.getByRole('menuitem',{name:'Format Object',exact:true}).click();
  }
  async function setRule(label, syntax, source) {
    await format().getByRole('button',{name:'Add '+label+' formula',exact:true}).click();
    const editor = view.getByRole('dialog',{name:label+' formula',exact:true});
    await editor.getByLabel('Syntax',{exact:true}).selectOption(syntax);
    await editor.getByRole('textbox',{name:label+' formula',exact:true}).fill(source);
    await editor.getByRole('button',{name:'OK',exact:true}).click();
    await editor.waitFor({state:'hidden'});
  }
  await open();
  await format().getByLabel('Tool tip text',{exact:true}).fill('Customer information');
  await setRule('Tool tip text', 'Crystal', '"Customer " & CurrentFieldValue');
  await format().getByLabel('Can grow',{exact:true}).uncheck();
  await setRule('Can grow', 'Basic', 'Formula = {customer.tier} = "A"');
  await setRule('Keep object together', 'Crystal', 'OnFirstRecord');
  await format().getByRole('tab',{name:'Hyperlink',exact:true}).click();
  assert.equal(await format().getByLabel('Link target',{exact:true}).isDisabled(), true);
  await format().getByLabel('Link type',{exact:true}).selectOption('0');
  await format().getByLabel('Link target',{exact:true}).fill('https://example.invalid/all');
  await setRule('Link target', 'Basic', 'Formula = "https://example.invalid/" & {customer.account_code}');
  await format().getByRole('button',{name:'OK',exact:true}).click();
  await format().waitFor({state:'hidden'});
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  await open();
  assert.equal(await format().getByLabel('Tool tip text',{exact:true}).inputValue(), 'Customer information');
  await format().getByRole('button',{name:'Edit Tool tip text formula',exact:true}).waitFor();
  assert.equal(await format().getByLabel('Can grow',{exact:true}).isChecked(), false);
  await format().getByRole('button',{name:'Edit Can grow formula',exact:true}).click();
  const grow = view.getByRole('dialog',{name:'Can grow formula',exact:true});
  assert.equal(await grow.getByLabel('Syntax',{exact:true}).inputValue(), 'Basic');
  assert.equal(await grow.getByRole('textbox',{name:'Can grow formula',exact:true}).inputValue(), 'Formula = {customer.tier} = "A"');
  await grow.getByRole('button',{name:'Cancel',exact:true}).click();
  await format().getByRole('button',{name:'Edit Keep object together formula',exact:true}).waitFor();
  await format().getByRole('tab',{name:'Hyperlink',exact:true}).click();
  assert.equal(await format().getByLabel('Link target',{exact:true}).inputValue(), 'https://example.invalid/all');
  await format().getByRole('button',{name:'Edit Link target formula',exact:true}).waitFor();
  await format().getByLabel('Link type',{exact:true}).selectOption('5');
  assert.equal(await format().getByLabel('Link target',{exact:true}).isDisabled(), true);
  await format().getByRole('button',{name:'Cancel',exact:true}).click();
  await view.locator('#row-preview').click();
  await view.getByLabel('JSON row').fill('{"customer.name":"Alder","customer.account_code":"A1"}');
  await view.getByRole('button',{name:'Calculate row'}).click();
  await view.locator('#sheet .item[title="Customer Alder"]').waitFor();
  await closeFile(file);
  console.log('Installed Format Editor saved and reopened both conditional link properties and showed the calculated customer tooltip.');
}

async function testSharedFields({openFile, closeFile, saveFile}, workspace) {
  const file = path.join(workspace, 'Shared fields.rpt');
  const template = await fs.readFile(path.resolve(__dirname, '../../../tests/fixtures/meridian/BasicSyntax.rpt'));
  const layout = await run('inspect', template);
  const section = layout.sections.findIndex(s => s.name === 'Details');
  await fs.writeFile(file, await run('edit-v1', template, {revision:layout.revision, insert:{
    scope:'', section, kind:'Field', name:'SecondWriter', bindingKind:'Formula', binding:'@BasicHello',
    bounds:{left:0, top:280, width:2000, height:200}
  }}));
  let view = await openFile(file);
  const fields = [
    ['SecondWriter', 'Basic', 'Shared visits As Number\nvisits = visits + 1\nFormula = "Write" & ToText(visits,0)'],
    ['DetBasicTierLabel', 'Crystal', 'Shared NumberVar visits; "Read" & ToText(visits,0)']
  ];
  for (const [name, syntax, text] of fields) {
    await view.getByRole('button',{name:'Select '+name,exact:true}).click({button:'right'});
    await view.getByRole('menuitem',{name:'Edit Formula…',exact:true}).click();
    const dialog = view.getByRole('dialog',{name:'Formula Workshop',exact:true});
    await dialog.getByLabel('Syntax',{exact:true}).selectOption(syntax);
    await dialog.getByLabel('Formula',{exact:true}).fill(text);
    await dialog.getByRole('button',{name:'Save and close',exact:true}).click();
    await dialog.waitFor({state:'hidden'});
  }
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  await view.getByRole('button',{name:'Select DetBasicHello',exact:true}).click({button:'right'});
  await view.getByRole('menuitem',{name:'Edit Formula…',exact:true}).click();
  const reopened = view.getByRole('dialog',{name:'Formula Workshop',exact:true});
  assert.equal((await reopened.getByLabel('Formula',{exact:true}).inputValue()).replaceAll('\r\n','\n'), fields[0][2]);
  await reopened.getByRole('button',{name:'Cancel',exact:true}).click();
  await view.getByRole('button',{name:'Print preview',exact:true}).click();
  const print = view.getByRole('dialog',{name:'Print preview',exact:true});
  await until(async () => /^Page 1 of/.test(await print.locator('.print-position').textContent()), 'Shared fields preview did not open');
  await print.getByText('Preview data',{exact:true}).click();
  await print.getByLabel('JSON preview data').fill(JSON.stringify({rows:[{'customer.name':'First'},{'customer.name':'Second'}]}));
  await print.getByRole('button',{name:'Apply data'}).click();
  await until(async () => (await print.locator('pre').textContent()).includes('Second'), 'Second customer did not print');
  assert.deepEqual((await print.locator('pre').textContent()).match(/(?:Write|Read)\d+/g), ['Write1','Read1','Write1','Write2','Read2','Write2']);
  await print.getByRole('button',{name:'Return to design'}).click();
  await closeFile(file);
  console.log('Installed VS Code reopened the source from the other placement and printed each shared counter twice without incrementing it again.');
}

async function testConditionalNulls({openFile, closeFile, saveFile, history}, workspace) {
  const file = path.join(workspace, 'Conditional nulls.rpt');
  await fs.copyFile(path.join(workspace, 'BasicSyntax.rpt'), file);
  let view = await openFile(file);
  const format = () => view.getByRole('dialog', {name:'Format Editor', exact:true});
  const formula = () => view.getByRole('dialog', {name:'Suppress formula'});
  const nulls = () => formula().getByRole('combobox', {name:'Null treatment',exact:true});
  async function openCondition(action) {
    await view.getByRole('button', {name:'Select DetName',exact:true}).click({button:'right'});
    await view.getByRole('menuitem', {name:/^Format /}).click();
    await format().getByRole('button', {name:action+' Suppress formula',exact:true}).press('Enter');
  }
  async function finish(child, parent) {
    await formula().getByRole('button', {name:child,exact:true}).press('Enter');
    await formula().waitFor({state:'hidden'});
    await format().getByRole('button', {name:parent,exact:true}).press('Enter');
    await format().waitFor({state:'hidden'});
  }
  async function expectPrint(showNullRow) {
    await view.getByRole('button', {name:'Print preview',exact:true}).click();
    const print = view.getByRole('dialog', {name:'Print preview'});
    await until(async () => /^Page 1 of/.test(await print.locator('.print-position').textContent()), 'Condition preview did not open');
    await print.getByText('Preview data', {exact:true}).click();
    await print.getByLabel('JSON preview data').fill(JSON.stringify({rows:[
      {name:'Alder',tier:'Silver',credit_limit:null}, {name:'Birch',tier:'Gold',credit_limit:5}
    ]}));
    await print.getByRole('button', {name:'Apply data'}).click();
    await until(async () => (await print.locator('pre').textContent()).includes('Birch'), 'Populated row did not print');
    assert.equal((await print.locator('pre').textContent()).includes('Alder'),showNullRow);
    await print.getByRole('button', {name:'Return to design'}).click();
  }
  await openCondition('Add');
  assert.equal(await nulls().inputValue(),'exception');
  const condition = '{customer.credit_limit} = 0';
  await formula().getByRole('textbox').fill(condition);
  await finish('OK','OK');
  await saveFile(file);
  await expectPrint(true);
  await openCondition('Edit');
  await nulls().selectOption('default');
  await finish('OK','Cancel');
  await openCondition('Edit');
  assert.equal(await nulls().inputValue(),'exception');
  await nulls().selectOption('default');
  await finish('OK','OK');
  await history('Undo');
  await openCondition('Edit');
  assert.equal(await nulls().inputValue(),'exception');
  await finish('Cancel','Cancel');
  await history('Redo');
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  await openCondition('Edit');
  assert.equal(await nulls().inputValue(),'default');
  assert.equal(await formula().getByRole('textbox').inputValue(),condition);
  await finish('Cancel','Cancel');
  await expectPrint(false);
  await closeFile(file);
  console.log('Installed Format Editor saved a mode-only change, honored Cancel and Undo/Redo, and changed which row printed after reopening.');
}

async function testSharedInvoices({page, openFile, closeFile, saveFile}, workspace) {
  const file = path.join(workspace, 'SharedInvoices.rpt');
  let view = await openFile(file);
  await view.getByRole('button', {name:'Formula Workshop', exact:true}).click();
  const workshop = view.getByRole('dialog', {name:'Formula Workshop'});
  await workshop.getByLabel('Script', {exact:true}).selectOption({label:'@SharedRead'});
  await workshop.getByLabel('Syntax', {exact:true}).selectOption('Basic');
  await workshop.getByLabel('Formula', {exact:true}).fill('WhileReadingRecords\nShared acc As Number\nFormula = acc');
  await workshop.getByRole('button', {name:'Check formula'}).click();
  await workshop.getByText(/shared variable can only be used while printing/i).waitFor();
  await workshop.getByLabel('Formula', {exact:true}).fill('WhilePrintingRecords\nShared acc As Number\nFormula = acc + IIf(OnLastRecord, RecordNumber, 0)');
  await workshop.getByRole('button', {name:'Save and close'}).press('Enter');
  await workshop.waitFor({state:'hidden'});
  const label = view.getByRole('button', {name:'Select SharedReadLbl', exact:true});
  await label.click({button:'right'});
  await view.getByRole('menuitem', {name:/^Format /}).click();
  const format = view.getByRole('dialog', {name:'Format Editor', exact:true});
  await format.getByRole('button', {name:'Add Suppress formula'}).press('Enter');
  const condition = view.getByRole('dialog', {name:'Suppress formula'});
  const source = condition.getByRole('textbox');
  await source.fill('WhilePrintingRecords; Shared NumberVar acc; acc >= 85 And Not PreviousIsNull()');
  await source.press('End'); await source.press('ArrowLeft');
  const database = await componentTree(condition,'Report Fields');
  await database.getByRole('treeitem', {name:'customer',exact:true}).press('ArrowRight');
  await database.getByRole('treeitem', {name:'customer_id',exact:true}).press('Enter');
  assert.equal(await source.inputValue(), 'WhilePrintingRecords; Shared NumberVar acc; acc >= 85 And Not PreviousIsNull({customer.customer_id})');
  await condition.getByRole('button', {name:'OK', exact:true}).press('Enter');
  await condition.waitFor({state:'hidden'});
  await format.getByRole('button', {name:'OK', exact:true}).press('Enter');
  await format.waitFor({state:'hidden'});
  await saveFile(file);
  await closeFile(file);
  const saved = await run('inspect', await fs.readFile(file));
  assert.match(saved.scripts.find(s => s.name === 'SharedRead').text, /IIf\(OnLastRecord, RecordNumber, 0\)/);
  const footerLabel = saved.sections.flatMap(s => s.objects).find(o => o.name === 'SharedReadLbl');
  const sheet = await run('inspect-format', await fs.readFile(file), {scope:'', index:footerLabel.formatIndex});
  assert.match(sheet.properties.find(p => p.key === 'Suppress').formula, /Not PreviousIsNull\(\{customer\.customer_id\}\)/);
  view = await openFile(file);
  await view.getByRole('button', {name:'Print preview', exact:true}).click();
  const preview = view.getByRole('dialog', {name:'Print preview'});
  await until(async () => /^Page 1 of/.test(await preview.locator('.print-position').textContent()), 'Shared report did not open');
  await preview.getByText('Preview data', {exact:true}).click();
  await preview.getByLabel('JSON preview data').fill(await fs.readFile(path.join(workspace, 'SharedInvoices.json'), 'utf8'));
  await preview.getByRole('button', {name:'Apply data'}).click();
  await until(async () => (await preview.locator('pre').textContent()).includes('89.00'), 'Parent did not receive the linked invoices');
  const target = path.join(workspace, 'Shared invoices verified.pdf');
  const pdf = await exportPdf(preview, page.locator('.quick-input-widget:visible'), target);
  const printed = await run('print-page', pdf, 1);
  assert.match(printed.text, /11 17\.00 17\.00/);
  assert.match(printed.text, /12 29\.00 46\.00/);
  assert.match(printed.text, /21 41\.00 87\.00/);
  assert.match(printed.text, /89\.00/);
  assert.doesNotMatch(printed.text, /Grand total|Filtered Workshop|900\.00|520\.00/);
  await preview.getByRole('button', {name:'Return to design'}).click();
  await view.getByRole('button', {name:'Select Subreport1',exact:true}).click({button:'right'});
  await view.getByRole('menuitem', {name:'Edit Subreport',exact:true}).click();
  await view.getByRole('button', {name:'Select SubRunningAcc',exact:true}).click({button:'right'});
  await view.getByRole('menuitem', {name:'Edit Formula…',exact:true}).click();
  const child = view.getByRole('dialog', {name:'Formula Workshop'});
  await child.getByLabel('Syntax', {exact:true}).selectOption('Basic');
  const counter = 'WhileReadingRecords\nGlobal v As Number\nv = v + 1\nFormula = 10 * {?Pm-customer.customer_id} + v';
  await child.getByLabel('Formula', {exact:true}).fill(counter);
  await child.getByRole('button', {name:'Save and close'}).click();
  await child.waitFor({state:'hidden'});
  await saveFile(file);
  await closeFile(file);
  view = await openFile(file);
  const embedded = (await run('inspect', await fs.readFile(file))).subreports[0].layout;
  assert.equal(embedded.scripts.find(s => s.name === 'SharedAccumulate').text.replace(/\r\n/g,'\n'), counter);
  await view.getByRole('button', {name:'Print preview',exact:true}).click();
  const childPrint = view.getByRole('dialog', {name:'Print preview'});
  await until(async () => /^Page 1 of/.test(await childPrint.locator('.print-position').textContent()), 'Child preview did not display');
  await childPrint.getByText('Preview data', {exact:true}).click();
  await childPrint.getByLabel('JSON preview data').fill(await fs.readFile(path.join(workspace, 'SharedInvoices.json'), 'utf8'));
  await childPrint.getByRole('button', {name:'Apply data'}).click();
  await until(async () => (await childPrint.locator('pre').textContent()).includes('21 41.00 21.00'), 'The child did not reset its read counter');
  const childPdf = await exportPdf(childPrint, page.locator('.quick-input-widget:visible'), path.join(workspace, 'Child record numbers.pdf'));
  assert.match((await run('print-page', childPdf, 1)).text, /12 29\.00 12\.00/);
  await childPrint.getByRole('button', {name:'Return to design'}).click();
  await closeFile(file);
  console.log('Installed VS Code checked the shared-variable phase, reopened a Basic linked child formula and exported both child counters.');
}
module.exports = {testScripts, testSharedInvoices, testConditionalNulls};
