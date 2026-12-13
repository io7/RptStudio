// Group ordinary qualified database fields (Table.Column) by table for the outline while
// preserving each exact source string unchanged for exact matching in the Field tool.
export function splitDatabaseField(source) {
  const dot = source.lastIndexOf(".");
  if (dot <= 0 || dot === source.length - 1) return {table: "", field: source, source};
  return {table: source.slice(0, dot), field: source.slice(dot + 1), source};
}

export function groupDatabaseFields(sources) {
  const tables = new Map();
  const ungrouped = [];
  for (const source of sources ?? []) {
    if (typeof source !== "string" || !source) continue;
    const entry = splitDatabaseField(source);
    if (!entry.table) {
      ungrouped.push(entry);
      continue;
    }
    const key = entry.table.toLowerCase();
    let group = tables.get(key);
    if (!group) {
      group = {table: entry.table, fields: []};
      tables.set(key, group);
    }
    group.fields.push(entry);
  }
  return {tables: [...tables.values()], ungrouped};
}
