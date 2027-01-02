'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {pathToFileURL} = require('node:url');
const {Report} = require('../document');

const load = name => import(pathToFileURL(path.resolve(__dirname, '../../RptStudio.Web/wwwroot', name)).href);
const ranked = (order = 'Top 5', editableRankCount = 5) =>
  ({id:':g0', field:'harbor.region', order, editableRankCount, canEditOrder:false, headerSection:-1});
const plain = () =>
  ({id:':g0', field:'harbor.region', order:'Ascending', canEditOrder:true, canSetOrder:true, rankField:'ledger.amount', headerSection:-1});
const savedGlobals = {document:global.document, Option:global.Option};
const settled =() => new Promise(resolve => setImmediate(resolve));

// The few parts of a page that the dialog and the inspector use.
function makePage(t) {
  const page = {focused:undefined};
  const node = (tag, text = '') => ({
    tag, textContent:text, children:[], attributes:{}, value:'', open:false,
    append(...items) { this.children.push(...items); },
    add(option) { this.children.push(option); },
    replaceChildren(...items) { this.children = items; },
    setAttribute(name, value) { this.attributes[name] = value; },
    addEventListener() {},
    querySelector() { return null; },
    focus() { page.focused = this; },
    showModal() { this.open = true; },
    close() { this.open = false; this.onclose?.(); },
    remove() { this.removed = true; }
  });
  global.document ={createElement:tag => node(tag), createTextNode:text => node('#text', text), body:node('body')};
  global.Option = class { constructor(text, value) { this.tag = 'option'; this.textContent = text; this.value = value; } };
  t.after(() => Object.assign(global, savedGlobals));
  page.node = node;
  page.body = global.document.body;
  page.all = (root, tag) => [root, ...(root.children ?? []).flatMap(child => page.all(child))].filter(n => !tag || n.tag === tag);
  return page;
}

async function openDialog(t, group, save) {
  const page = makePage(t), {showGroupRank} = await load('group-order.js');
  const result = {page, restored:0};
  showGroupRank({group, save, restoreFocus:() => result.restored++});
  const dialog = page.body.children.at(-1), one = tag => page.all(dialog, tag)[0];
  const button = text => page.all(dialog, 'button').find(n => n.textContent === text);
  return Object.assign(result, {dialog, order:one('select'), count:one('input'), button,
    note:() => one('p').textContent, message:() => page.all(dialog).find(n => n.attributes?.role === 'alert').textContent,
    async submit() { one('form').onsubmit({preventDefault() {}}); await settled(); }});
}

test('only a ranking that the engine reports as editable can change', async () => {
  const {groupRank} = await load('group-order.js');
  assert.deepEqual(groupRank(ranked()), {order:'Top', count:5});
  assert.deepEqual(groupRank(ranked('Bottom 32767', 32767)), {order:'Bottom', count:32767});
  for (const group of [{...ranked(), editableRankCount:undefined}, ranked('Top 5', null), ranked('Top 5', 4), ranked('Top 0', 0), ranked('Top 32768', 32768),
    ranked('Ascending', 5), {...ranked(), canSetOrder:true}]) assert.equal(groupRank(group), null, JSON.stringify(group));
});

test('the dialog starts from the stored ranking and sends only the direction and the number of groups', async t => {
  const sent = [], dialog = await openDialog(t, ranked('Bottom 7', 7), async change => { sent.push(change); });
  assert.ok(dialog.dialog.open);
  assert.deepEqual([dialog.order.value, dialog.count.value], ['Bottom', '7']);
  assert.deepEqual(dialog.order.children.map(o => o.value), ['Top', 'Bottom']);
  for (const text of ['', '0', '-1', '2.5', '1e2', '32768']) {
    dialog.count.value = text;
    await dialog.submit();
    assert.equal(dialog.message(), 'Enter a whole number of groups from 1 to 32767.', text);
    assert.equal(dialog.page.focused, dialog.count);
    assert.ok(dialog.dialog.open);
  }
  assert.deepEqual(sent, []);
  dialog.order.value = 'Top';
  dialog.count.value = '32767';
  await dialog.submit();
  assert.deepEqual(sent, [{order:'Top', details:{rankCount:32767}}]);
  assert.deepEqual([dialog.dialog.open, dialog.restored], [false, 1]);
});

test('cancel and an unchanged ranking send no request', async t => {
  const save = () => assert.fail('The dialog sent a request');
  const cancelled = await openDialog(t, ranked(), save);
  cancelled.order.value = 'Bottom';
  cancelled.button('Cancel').onclick();
  assert.deepEqual([cancelled.dialog.open, cancelled.restored], [false, 1]);
  const unchanged = await openDialog(t, ranked(), save);
  await unchanged.submit();
  assert.deepEqual([unchanged.dialog.open, unchanged.message(), unchanged.restored], [false, '', 1]);
});

test('a refused ranking keeps the dialog open with the message and the new values', async t => {
  const dialog = await openDialog(t, ranked(), async () => { throw new Error('The report changed.'); });
  dialog.count.value = '9';
  await dialog.submit();
  assert.deepEqual([dialog.dialog.open, dialog.message(), dialog.count.value], [true, 'The report changed.', '9']);
});

test('a plain group starts at Top 5, names its sum and sends its first ranking without a change', async t => {
  const sent = [], dialog = await openDialog(t, plain(), async change => { sent.push(change); });
  assert.deepEqual([dialog.order.value, dialog.count.value], ['Top', '5']);
  assert.deepEqual(dialog.order.children.map(o => o.value), ['Top', 'Bottom']);
  assert.equal(dialog.note(), 'Sum of ledger.amount ranks the groups. All other groups are left out of the report.');
  dialog.count.value = '0';
  await dialog.submit();
  assert.equal(dialog.message(), 'Enter a whole number of groups from 1 to 32767.');
  assert.deepEqual(sent, []);
  dialog.count.value = '5';
  await dialog.submit();
  assert.deepEqual(sent, [{order:'Top', details:{rankCount:5}}]);
  assert.deepEqual([dialog.dialog.open, dialog.restored], [false, 1]);
});

test('removing a ranking hides the count, ignores its text and sends no details', async t => {
  const sent = [], dialog = await openDialog(t, {...ranked(), canRemoveRank:true}, async change => {
    sent.push(change);
    if (sent.length === 1) throw new Error('The report changed.');
  });
  const choose = order => { dialog.order.value = order; dialog.order.onchange(); };
  const countLabel = dialog.page.all(dialog.dialog, 'label').find(n => n.children.includes(dialog.count));
  assert.deepEqual(dialog.order.children.map(o => [o.value, o.textContent]),
    [['Top', 'Top N'], ['Bottom', 'Bottom N'], ['Unranked', 'Remove ranking']]);
  const kept = dialog.note();
  dialog.count.value = '';
  choose('Unranked');
  assert.deepEqual([countLabel.hidden, dialog.count.disabled, dialog.note()], [true, true, 'The report prints all groups again.']);
  choose('Bottom');
  assert.deepEqual([countLabel.hidden, dialog.count.disabled, dialog.note()], [false, false, kept]);
  choose('Unranked');
  dialog.page.focused = undefined;
  await dialog.submit();
  // The count is hidden, so a refused removal returns to the direction.
  assert.deepEqual([dialog.dialog.open, dialog.message(), dialog.page.focused], [true, 'The report changed.', dialog.order]);
  await dialog.submit();
  assert.deepEqual(sent, [{order:'Unranked'}, {order:'Unranked'}]);
  assert.equal(dialog.dialog.open, false);
});

test('the inspector keeps the order controls of a plain group and adds the ranking command', async t => {
  const page = makePage(t), {createInspector} = await load('studio-inspector.js'), {groupRank, groupOrderText} = await load('group-order.js');
  const show = (group, preview = false) => {
    const nodes = {properties:page.node('div'), 'object-picker':page.node('select')}, opened = [];
    createInspector({
      state:{layout:{groups:[group], sections:[]}, preview}, byId:id => nodes[id], element:(tag, text) => page.node(tag, text),
      canvasItems:new Map(), outlineItems:new Map(), objectList:[], groupOrders:new Map(), groupIntervals:new Map(),
      updateSave() {}, formatCaption:() => 'Format Group…', openGroupOrder:(...args) => opened.push(args), groupOrderText, groupRank
    }).select(group);
    const all = page.all(nodes.properties), button = text => all.find(n => n.tag === 'button' && n.textContent === text);
    return {opened, radios:all.filter(n => n.type === 'radio').length, order:button('Specified order or formula…'), create:button('Rank groups…')};
  };
  const group = plain(), shown = show(group);
  assert.equal(shown.radios, 2);
  shown.create.onclick();
  shown.order.onclick();
  assert.deepEqual(shown.opened, [[group, true], [group]]);
  assert.equal(show(group, true).create.disabled, true);
  const unsupported = show({...group, rankField:undefined});
  assert.deepEqual([unsupported.radios, !!unsupported.order, unsupported.create], [2, true, undefined]);
  assert.equal(show({...ranked(), canRemoveRank:true}).create, undefined);
});

test('the document creates and removes a ranking only where the engine allows it', async () => {
  const layout = {sections:[], subreports:[], groups:[plain(), {...plain(), id:':g1', rankField:undefined},
    {...ranked(), id:':g2', canRemoveRank:true}, {...ranked(), id:':g3'}]};
  const file = '/synthetic/plain.rpt';
  const doc = new Report({fsPath:file}, file, Buffer.alloc(0), layout, '', Buffer.alloc(0), []);
  const sent = [], written = await fs.readFile(path.resolve(__dirname, '../../../tests/fixtures/meridian/TransitTime.rpt'));
  doc.writeEdits = async (edits, token, operation) => { sent.push(operation); return written; };
  const create = (group, details = {rankCount:5}) => ({scope:'', group, order:'Top', details});
  const remove = (group, more = {}) => ({scope:'', group, order:'Unranked', ...more});

  await assert.rejects(doc.setGroupOrder(create(':g1'), doc.epoch), /a group that it can rank by a stored sum/);
  for (const details of [undefined, null, {}, {rankCount:0}, {rankCount:32768}])
    await assert.rejects(doc.setGroupOrder({...create(':g0'), details}, doc.epoch), /whole number of groups from 1 to 32767/);
  await assert.rejects(doc.setGroupOrder(create(':g0', {rankCount:5, others:'Discard'}), doc.epoch), /only the direction and the number/);
  for (const group of [':g0', ':g1', ':g3', ':g9'])
    await assert.rejects(doc.setGroupOrder(remove(group), doc.epoch), /that RptStudio can remove/);
  await assert.rejects(doc.setGroupOrder(remove(':g2', {details:{rankCount:5}}), doc.epoch), /takes no other settings/);
  assert.deepEqual(sent, []);

  // Each accepted request is one undo step. The engine has its own tests for the stored records.
  for (const request of [create(':g0'), remove(':g2'), remove(':g2', {details:null})]) {
    const step = await doc.setGroupOrder(request, doc.epoch);
    assert.deepEqual(sent.at(-1), {setGroupOrder:request});
    assert.deepEqual(step.selection, {scope:'', id:request.group});
    await step.undo();
    assert.equal(doc.layout, layout);
  }
});

test('the inspector offers the ranking edit only on an editable group outside preview', async t => {
  const page = makePage(t), {createInspector} = await load('studio-inspector.js'), {groupRank, groupOrderText} = await load('group-order.js');
  const show = (group, preview = false) => {
    const nodes = {properties:page.node('div'), 'object-picker':page.node('select')}, opened = [];
    createInspector({
      state:{layout:{groups:[group], sections:[]}, preview}, byId:id => nodes[id], element:(tag, text) => page.node(tag, text),
      canvasItems:new Map(), outlineItems:new Map(), objectList:[], groupOrders:new Map(), groupIntervals:new Map(),
      updateSave() {}, formatCaption:() => 'Format Group…', openGroupOrder:g => opened.push(g), groupOrderText, groupRank
    }).select(group);
    const all = page.all(nodes.properties);
    return {opened, text:all.find(n => n.tag === 'p')?.textContent, button:all.find(n => n.textContent === 'Change Top N or Bottom N…')};
  };
  const group = ranked(), editable = show(group);
  assert.equal(editable.text, 'Group order: Top 5');
  assert.equal(editable.button.disabled, false);
  editable.button.onclick();
  assert.deepEqual(editable.opened, [group]);
  assert.equal(show(group, true).button.disabled, true);
  const readOnly = show({...ranked(), editableRankCount:undefined});
  assert.deepEqual([readOnly.text, readOnly.button], ['Group order (read-only): Top 5', undefined]);
});

test('the document checks a ranking edit again and records it as one undo step', async () => {
  const child = {...ranked('Bottom 3', 3), id:'/1:g0'};
  const layout = {sections:[], groups:[ranked(), {...ranked(), editableRankCount:undefined, id:':g1'}, {id:':g2', order:'Ascending', canEditOrder:true, canSetOrder:true}],
    subreports:[{id:'/1', layout:{sections:[], groups:[child], subreports:[]}}]};
  const file = '/synthetic/ranked.rpt';
  const doc = new Report({fsPath:file}, file, Buffer.alloc(0), layout, '', Buffer.alloc(0), []);
  const sent = [];
  // This test covers the request and the history. The engine has its own tests for the stored ranking,
  // so a report with an ordinary group stands in for its answer.
  const written = await fs.readFile(path.resolve(__dirname, '../../../tests/fixtures/meridian/TransitTime.rpt'));
  doc.writeEdits = async (edits, token, operation) => { sent.push(operation); return written; };
  const change = (group, rankCount, more = {}) => ({scope:'', group, order:'Bottom', details:{rankCount}, ...more});

  for (const count of [undefined, null, 0, -1, 1.5, '5', 32768])
    await assert.rejects(doc.setGroupOrder(change(':g0', count), doc.epoch), /whole number of groups from 1 to 32767/);
  for (const group of [':g1', ':g2', ':g9'])
    await assert.rejects(doc.setGroupOrder(change(group, 2), doc.epoch), /Choose a group with a Top N or Bottom N/);
  await assert.rejects(doc.setGroupOrder(change(':g0', 2, {details:{rankCount:2, others:'Discard'}}), doc.epoch), /only the direction and the number/);
  await assert.rejects(doc.setGroupOrder(change('/1:g0', 2), doc.epoch), /Choose a group with a Top N or Bottom N/);
  assert.deepEqual(sent, []);

  const request = change(':g0', 2), step = await doc.setGroupOrder(request, doc.epoch);
  assert.deepEqual(sent, [{setGroupOrder:request}]);
  assert.deepEqual(step.selection, {scope:'', id:':g0'});
  assert.notEqual(doc.layout, layout);
  await step.undo();
  assert.equal(doc.layout, layout);
  const inner = change('/1:g0', 32767, {scope:'/1'});
  doc.writeEdits = async (edits, token, operation) => { sent.push(operation); throw new Error('The engine refused the edit.'); };
  await assert.rejects(doc.setGroupOrder(inner, doc.epoch), /The engine refused the edit/);
  assert.deepEqual(sent.at(-1), {setGroupOrder:inner});
  assert.equal(doc.layout, layout);
});
