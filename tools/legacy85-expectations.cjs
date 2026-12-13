// Regenerate from an existing local collection of 23 Crystal inspection JSON
// files. No report names, captions, field names or formula text in the output.
const fs = require('node:fs');
const path = require('node:path');
const {createHash} = require('node:crypto');
const assert = require('node:assert/strict');
const directory = path.resolve(__dirname, '../tests/fixtures/legacy85');
const {reports} = require(path.join(directory, 'manifest.json'));
const hash = text => createHash('sha256').update(text, 'utf8').digest('hex');
const digest = lines => hash(lines.sort().join('\n'));
const enumeration = {
  crAlignmentDefault: 0, crAlignmentLeft: 1, crAlignmentHorizontalCenter: 2, crAlignmentRight: 3,
  crAlignmentTop: 6, crLineStyleNoLine: 0, crLineStyleSingle: 1, crLineStyleDouble: 2,
  crCurrencySymbolTypeNoSymbol: 0, crCurrencySymbolTypeFloatingSymbol: 2,
  Int32sField: 4, NumberField: 6, DateField: 9, StringField: 11, PersistentMemoField: 13
};
function code(x) {
  if (typeof x === 'number') return x;
  assert.ok(Object.hasOwn(enumeration, x));
  return enumeration[x];
}
function flags(...values) {
  assert.ok(values.every(x => typeof x === 'boolean'));
  return values.map(Number).join('');
}
function band(f) {
  return flags(f.EnableSuppress, f.EnableNewPageBefore, f.EnableNewPageAfter, f.EnableKeepTogether,
    f.EnableResetPageNumberAfter, f.EnablePrintAtBottomOfPage);
}
function objectLine(section, o) {
  const f = o.Format, b = o.Border;
  const facts = [section, o.Kind, o.Left, o.Top, o.Width, o.Height, code(f.HorizontalAlignment), code(f.VerticalAlignment),
    flags(f.EnableSuppress, f.EnableKeepTogether, f.EnableCloseAtPageBreak, f.EnableCanGrow),
    code(b.LeftLineStyle), code(b.RightLineStyle), code(b.TopLineStyle), code(b.BottomLineStyle),
    flags(b.EnableTightHorizontal, b.HasDropShadow), b.BackgroundColor];
  if (+o.Kind === 1) {
    facts.push(flags(o.FieldFormat.CommonFormat.EnableSystemDefault),
      code(o.FieldFormat.NumericFormat.CurrencySymbolFormat));
  }
  if (+o.Kind === 2) {
    for (const paragraph of o.Paragraphs) {
      facts.push('P', paragraph.alignment);
      for (const element of paragraph.elements) {
        if (+element.kind === 1) facts.push('F');
        else {
          assert.equal(+element.kind, 2);
          facts.push(hash(element.text));
        }
      }
    }
  }
  return facts.join('|');
}
function selection(s) {
  // Some inspections added redundant parentheses and changed spacing in
  // simple field comparisons. Restrict normalization to this one grammar.
  const stripped = s.replace(/[()]/g, '').trim();
  if (!/^\{[^{}()]+\}\s*=\s*\{[^{}()]+\}(?:\s+and\s+\{[^{}()]+\}\s*=\s*\{[^{}()]+\})+$/i.test(stripped))
    return hash(s);
  return hash('and:' + stripped.match(/\{[^{}()]+\}/g).join(''));
}
function facts(id) {
  const file = path.join(process.argv[2], id + '-orig.json');
  const {ras, data} = JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, ''));
  const areas = [], sections = [], objects = [], tables = [], columns = [], links = [];
  for (const a of ras) {
    const area = a.kind + '.' + Number(a.name.match(/\d+$/)[0]);
    areas.push([area, band(a.format), flags(a.format.EnableHideForDrillDown)].join('|'));
    for (const [i, s] of a.sections.entries()) {
      const section = area + '.' + i;
      sections.push([section, s.height, band(s.format),
        flags(s.format.EnableSuppressIfBlank, s.format.EnableUnderlaySection), s.format.BackgroundColor].join('|'));
      for (const o of s.objects) objects.push(objectLine(section, o));
    }
  }
  for (const t of data.tables) {
    tables.push(hash(t.name) + '|' + hash(t.location));
    for (const f of t.fields) columns.push([hash(t.name), hash(f.name), code(f.type), f.len].join('|'));
  }
  for (const link of data.links) {
    const keys = link.fromFields.map((x, i) => hash(x) + '=' + hash(link.toFields[i]));
    links.push([hash(link.from), hash(link.to), link.join, ...keys].join('|'));
  }
  return {
    id, areas: areas.length, sections: sections.length, objects: objects.length,
    bands: digest(areas), heights: digest(sections), placements: digest(objects),
    tables: digest(tables), columns: digest(columns), links: digest(links),
    formulas: digest(data.formulas.map(f => hash(f.name) + '|' + hash(f.text))),
    parameters: digest(data.parameters.map(p => hash(p.name))),
    groups: digest(data.groups.map((g, i) => [i, hash(g.field), g.condition].join('|'))),
    sorts: digest(data.sorts.map(s => hash(s.field))),
    recordSelection: selection(data.recordSelection), groupSelection: hash(data.groupSelection)
  };
}
if (process.argv.length !== 3) throw new Error('Pass the directory with archived *-orig.json inspection results.');
const output = reports.map(report => facts(report.id));
const totals = ['areas', 'sections', 'objects'].map(k => output.reduce((a, r) => a + r[k], 0));
assert.deepEqual(totals, [189, 189, 703]);
fs.writeFileSync(path.join(directory, 'expected.json'), JSON.stringify(output, null, 2) + '\n');
