const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

// The panel is plain DOM code concatenated into the webview. This covers what it sends.
class Element {
  constructor(tag) { this.tag = tag; this.children = []; this.attributes = {}; this.value = ''; this.className = ''; }
  append(...nodes) { this.children.push(...nodes); }
  replaceChildren(...nodes) { this.children = nodes; }
  setAttribute(name, value) { this.attributes[name] = value; }
  focus() {}
  all() { return this.children.flatMap(child => child instanceof Element ? [child, ...child.all()] : []); }
  querySelectorAll() { return this.all().filter(node => node.className === 'range-row'); }
  querySelector() { return this.all().find(node => node.tag === 'input' && node.type !== 'checkbox'); }
}

function panel(prompts) {
  const form = new Element('div');
  const root = {querySelector: () => form};
  const context = {document: {createElement: tag => new Element(tag)}};
  const source = fs.readFileSync(path.resolve(__dirname, '../print-ranges.js'), 'utf8');
  const ranges = vm.runInNewContext(source + ';createRangeInputs', context)(root);
  ranges.display(prompts);
  const find = label => form.all().filter(node => node.attributes['aria-label'] === label);
  return {
    find,
    one(label) { const found = find(label); assert.equal(found.length, 1, label); return found[0]; },
    type(input, value) { input.value = value; input.oninput(); },
    sent: () => JSON.parse(JSON.stringify(ranges.edits()))
  };
}

const bounds = (lower, upper) => ({lower, upper, includeLower: true, includeUpper: true});
const names = () => [{name: 'Names', prompt: '', type: 'String', multiple: true, discrete: true,
  values: [bounds('Bea', 'Cia'), bounds('Ada', 'Ada')]}];

test('a single value edits both ends and keeps its place beside a range', () => {
  const view = panel(names());
  assert.equal(view.find('Names lower bound').length, 1);
  assert.deepEqual(view.sent(), {});
  view.type(view.one('Names value'), 'Eva');
  assert.deepEqual(view.sent(), {Names: [bounds('Bea', 'Cia'), bounds('Eva', 'Eva')]});
});

test('entries can be added and removed in order', () => {
  const view = panel(names());
  view.one('Names add value').onclick();
  view.type(view.find('Names value')[1], 'Eva');
  view.one('Names add range').onclick();
  view.type(view.find('Names lower bound')[1], 'Dag');
  view.one('Names remove entry 2').onclick();
  assert.deepEqual(view.sent(), {Names: [bounds('Bea', 'Cia'), bounds('Eva', 'Eva'), bounds('Dag', '')]});
});

test('a range with equal ends stays a range while it is edited, and the last entry stays', () => {
  const view = panel([{...names()[0], values: [bounds('Bea', 'Cia')]}]);
  assert.equal(view.find('Names remove entry 1').length, 0);
  view.type(view.one('Names upper bound'), 'Bea');
  view.one('Names add value').onclick();
  assert.equal(view.find('Names upper bound').length, 1);
});

test('a new number range is open and a new number value is required', () => {
  const view = panel([{name: 'Keys', prompt: '', type: 'Number', multiple: true, discrete: true, values: [bounds('1', '1')]}]);
  view.one('Keys add range').onclick();
  assert.deepEqual(view.sent().Keys[1], bounds(null, null));
  view.one('Keys add value').onclick();
  assert.equal(view.find('Keys value')[1].required, true);
});

test('a single range offers no entries and takes no values', () => {
  const view = panel([{name: 'Span', prompt: '', type: 'String', multiple: false, discrete: false, values: [bounds('A', 'A')]}]);
  for (const label of ['Span value', 'Span add value', 'Span add range', 'Span remove entry 1']) assert.equal(view.find(label).length, 0, label);
  assert.equal(view.find('Span lower bound').length, 1);
});
