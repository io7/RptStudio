const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');
const {pathToFileURL} = require('node:url');
const {createAuthoringCanvas} = require('../canvas');

async function loadDatabaseFields() {
  return import(pathToFileURL(path.resolve(__dirname, '../../RptStudio.Web/wwwroot/database-fields.js')).href);
}

class FakeElement {
  constructor(tag) {
    this.tagName = tag.toUpperCase();
    this.children = [];
    this.attributes = new Map();
    this.dataset = {};
    this.listeners = new Map();
    this.classList = {
      set: new Set(),
      toggle(name, force) {
        const next = force === undefined ? !this.set.has(name) : Boolean(force);
        if (next) this.set.add(name); else this.set.delete(name);
        return next;
      }
    };
    this.style = {};
    this.hidden = false;
    this.disabled = false;
    this.textContent = '';
    this.value = '';
    this.parentElement = null;
    this._focused = false;
  }
  append(...nodes) {
    for (const node of nodes) {
      if (typeof node === 'string') continue;
      node.parentElement = this;
      this.children.push(node);
    }
  }
  before() {}
  replaceChildren(...nodes) {
    this.children = [];
    this.append(...nodes);
  }
  setAttribute(name, value) { this.attributes.set(name, String(value)); }
  getAttribute(name) { return this.attributes.get(name) ?? null; }
  addEventListener(type, fn) {
    if (!this.listeners.has(type)) this.listeners.set(type, []);
    this.listeners.get(type).push(fn);
  }
  dispatchEvent(event) {
    for (const fn of this.listeners.get(event.type) ?? []) fn(event);
  }
  querySelector() { return new FakeElement('button'); }
  contains() { return false; }
  focus() { this._focused = true; this._doc.activeElement = this; }
}

class FakeOption extends FakeElement {
  constructor(text, value) {
    super('option');
    this.text = text;
    this.textContent = text;
    this.value = value ?? text;
    this._selected = false;
  }
  get selected() { return this._selected; }
  set selected(val) {
    const select = this._select();
    if (val && select) for (const opt of select.options) opt._selected = false;
    this._selected = Boolean(val);
  }
  _select() {
    let cur = this.parentElement;
    while (cur && cur.tagName !== 'SELECT') cur = cur.parentElement;
    return cur;
  }
}

class FakeSelect extends FakeElement {
  constructor() { super('select'); }
  get options() {
    const out = [];
    const walk = node => {
      for (const child of node.children) {
        if (child.tagName === 'OPTION') out.push(child);
        else walk(child);
      }
    };
    walk(this);
    return out;
  }
  get selectedOptions() {
    const opts = this.options;
    const explicit = opts.filter(o => o._selected);
    if (explicit.length) return explicit;
    return opts.length ? [opts[0]] : [];
  }
  get value() { return this.selectedOptions[0]?.value ?? ''; }
  set value(v) {
    for (const opt of this.options) opt._selected = opt.value === v;
  }
  add(opt) { this.append(opt); }
}

function createFakeDom() {
  const listeners = new Map();
  const scroll = new FakeElement('div');
  const title = new FakeElement('div');
  const scopeSelect = new FakeSelect();
  scopeSelect.add(new FakeOption('Main report', ''));
  scopeSelect.add(new FakeOption('Subreport 1', '/1'));
  const body = new FakeElement('body');
  const doc = {
    body,
    activeElement: null,
    createElement(tag) {
      const el = tag === 'select' ? new FakeSelect() : new FakeElement(tag);
      el._doc = doc;
      if (tag === 'form') {
        el.elements = {
          field: new FakeSelect(),
          interval: Object.assign(new FakeSelect(), {parentElement: new FakeElement('label')}),
          order: new FakeSelect(),
          sum: new FakeSelect()
        };
      }
      return el;
    },
    getElementById(id) {
      if (id === 'scroll') return scroll;
      if (id === 'scope') return scopeSelect;
      return new FakeElement('div');
    },
    querySelector(sel) { return sel === '.document-title' ? title : new FakeElement('div'); },
    addEventListener(type, fn) {
      if (!listeners.has(type)) listeners.set(type, []);
      listeners.get(type).push(fn);
    },
    dispatchEvent(event) {
      for (const fn of listeners.get(event.type) ?? []) fn(event);
    }
  };
  scroll._doc = doc;
  return {doc, scroll};
}

function withFakeDom(fn) {
  const prevDoc = globalThis.document;
  const prevOpt = globalThis.Option;
  const dom = createFakeDom();
  globalThis.document = dom.doc;
  globalThis.Option = function Option(text, value) {
    const opt = new FakeOption(text, value);
    opt._doc = dom.doc;
    return opt;
  };
  try {
    return fn(dom);
  } finally {
    globalThis.document = prevDoc;
    globalThis.Option = prevOpt;
  }
}

test('groupDatabaseFields groups by table and preserves exact qualified sources with spaces, periods and same-suffix names', async () => {
  const {splitDatabaseField, groupDatabaseFields} = await loadDatabaseFields();

  assert.deepEqual(splitDatabaseField('Customer.Name'), {table: 'Customer', field: 'Name', source: 'Customer.Name'});
  assert.deepEqual(splitDatabaseField('Order Details.Unit Price'), {table: 'Order Details', field: 'Unit Price', source: 'Order Details.Unit Price'});
  assert.deepEqual(splitDatabaseField('dbo.Orders.Order Date'), {table: 'dbo.Orders', field: 'Order Date', source: 'dbo.Orders.Order Date'});
  assert.deepEqual(splitDatabaseField('BareField'), {table: '', field: 'BareField', source: 'BareField'});
  assert.deepEqual(splitDatabaseField('.Leading'), {table: '', field: '.Leading', source: '.Leading'});
  assert.deepEqual(splitDatabaseField('Trailing.'), {table: '', field: 'Trailing.', source: 'Trailing.'});

  const grouped = groupDatabaseFields([
    'Customer.Customer ID',
    'Customer.Name',
    'Order Details.Unit Price',
    'Sales Rep.Name',
    'dbo.Orders.Name',
    'dbo.Orders.Order Date',
    'Orders.Name',
    'BareField'
  ]);

  assert.deepEqual(grouped.tables.map(t => t.table), ['Customer', 'Order Details', 'Sales Rep', 'dbo.Orders', 'Orders']);
  assert.deepEqual(grouped.tables[0].fields.map(f => [f.field, f.source]), [
    ['Customer ID', 'Customer.Customer ID'],
    ['Name', 'Customer.Name']
  ]);
  assert.deepEqual(grouped.tables[1].fields.map(f => [f.field, f.source]), [
    ['Unit Price', 'Order Details.Unit Price']
  ]);
  assert.deepEqual(grouped.tables[2].fields.map(f => [f.field, f.source]), [
    ['Name', 'Sales Rep.Name']
  ]);
  assert.deepEqual(grouped.tables[3].fields.map(f => [f.field, f.source]), [
    ['Name', 'dbo.Orders.Name'],
    ['Order Date', 'dbo.Orders.Order Date']
  ]);
  assert.deepEqual(grouped.tables[4].fields.map(f => [f.field, f.source]), [
    ['Name', 'Orders.Name']
  ]);
  assert.deepEqual(grouped.ungrouped, [{table: '', field: 'BareField', source: 'BareField'}]);
});

test('canvas databaseFields and selectDatabaseField enforce exact matching, scope resets, cancellation, and preview/unsupported guards', () => {
  withFakeDom(({doc}) => {
    let armed = null;
    let toolsEl;
    const origBefore = doc.getElementById('scroll').before;
    doc.getElementById('scroll').before = el => { if (!toolsEl) toolsEl = el; origBefore(el); };

    const docs = new Map();
    const canvas = createAuthoringCanvas({
      boundsOf: o => o.bounds,
      select: () => {},
      move: () => {},
      insert: () => {},
      insertGroup: () => {},
      deleteControl: () => {},
      properties: () => {},
      editText: () => {},
      editFormula: () => {},
      editSubreport: () => {},
      subreportLinks: () => {},
      formatCaption: () => 'Format',
      navigateMenu: () => {},
      reportMenu: () => () => {},
      notify: () => {},
      isDiagonal: () => false,
      docs,
      showScope: () => {},
      requestMode: () => {},
      onFieldToolChange: source => { armed = source; }
    });

    const picker = toolsEl.children.find(c => c.getAttribute('aria-label') === 'Field source');
    const fieldBtn = toolsEl.children.find(c => c.textContent === 'Field');
    const selectBtn = toolsEl.children.find(c => c.textContent === 'Select');

    const mainLayout = {
      sections: [{name: 'Details', canInsert: true, objects: []}],
      databaseFields: ['Customer.Name', 'Order Details.Unit Price', 'Sales Rep.Name', 'dbo.Orders.Name'],
      reportFields: [{kind: 'Running total', source: '#Sales Rep.Name'}, {kind: 'Formula', source: '@Name'}]
    };
    const subLayout = {
      sections: [{name: 'Details', canInsert: true, objects: []}],
      databaseFields: ['Invoice.Amount', 'Invoice.Name'],
      reportFields: []
    };
    const unsupportedLayout = {
      sections: [{name: 'Details', canInsert: false, objects: []}],
      databaseFields: ['Customer.Name'],
      groupFields: ['Customer.Name'],
      reportFields: []
    };

    docs.set('', mainLayout);
    docs.set('/1', subLayout);

    // Main report exposes only ordinary database fields.
    canvas.reset(mainLayout, '', false);
    assert.deepEqual(canvas.databaseFields(), ['Customer.Name', 'Order Details.Unit Price', 'Sales Rep.Name', 'dbo.Orders.Name']);
    assert.equal(picker.hidden, true);
    assert.equal(armed, null);

    // Selecting exact qualified names with spaces, periods, and same-suffix leaves works without guessing.
    assert.equal(canvas.selectDatabaseField('Name'), false);
    assert.equal(canvas.selectDatabaseField('#Sales Rep.Name'), false);
    assert.equal(canvas.selectDatabaseField('Sales Rep.Name'), true);
    assert.equal(picker.hidden, false);
    assert.equal(picker.value, 'Sales Rep.Name');
    assert.equal(picker.selectedOptions[0].dataset.kind, undefined);
    assert.equal(fieldBtn.getAttribute('aria-pressed'), 'true');
    assert.equal(armed, 'Sales Rep.Name');
    assert.equal(doc.activeElement, picker);

    assert.equal(canvas.selectDatabaseField('Order Details.Unit Price'), true);
    assert.equal(picker.value, 'Order Details.Unit Price');
    assert.equal(armed, 'Order Details.Unit Price');

    assert.equal(canvas.selectDatabaseField('dbo.Orders.Name'), true);
    assert.equal(picker.value, 'dbo.Orders.Name');
    assert.equal(armed, 'dbo.Orders.Name');

    // Escape cancels placement and disarms the outline state.
    doc.dispatchEvent({type: 'keydown', key: 'Escape', preventDefault() {}});
    assert.equal(picker.hidden, true);
    assert.equal(selectBtn.getAttribute('aria-pressed'), 'true');
    assert.equal(fieldBtn.getAttribute('aria-pressed'), 'false');
    assert.equal(armed, null);

    // Switching to subreport clears stale selection and scopes databaseFields to the subreport.
    assert.equal(canvas.selectDatabaseField('Sales Rep.Name'), true);
    canvas.reset(subLayout, '/1', false);
    assert.deepEqual(canvas.databaseFields(), ['Invoice.Amount', 'Invoice.Name']);
    assert.equal(picker.hidden, true);
    assert.equal(picker.value, 'Invoice.Amount');
    assert.equal(armed, null);
    assert.equal(canvas.selectDatabaseField('Sales Rep.Name'), false);
    assert.equal(canvas.selectDatabaseField('Invoice.Name'), true);
    assert.equal(picker.value, 'Invoice.Name');

    // Preview mode hides affordance and refuses selection.
    canvas.reset(mainLayout, '', true);
    assert.deepEqual(canvas.databaseFields(), []);
    assert.equal(canvas.selectDatabaseField('Customer.Name'), false);

    // Unsupported report (canInsert === false, even if groupFields non-empty) hides affordance and disables Field tool.
    canvas.reset(unsupportedLayout, '', false);
    assert.deepEqual(canvas.databaseFields(), []);
    assert.equal(fieldBtn.disabled, true);
    assert.equal(canvas.selectDatabaseField('Customer.Name'), false);
  });
});
