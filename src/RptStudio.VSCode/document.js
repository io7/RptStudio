'use strict';
const fs = require('node:fs/promises');
const path = require('node:path');
const {createHash, randomUUID} = require('node:crypto');
const {run, MAX_FILE} = require('./engine');
const groups = ['labels', 'bindings', 'bounds', 'grids', 'fonts', 'drawingStyles', 'groupOrders', 'groupIntervals', 'suppressFormulas', 'formatFormulas'];
const empty = () => Object.fromEntries(groups.map(g => [g, Object.create(null)]));
const hash = bytes => createHash('sha256').update(bytes).digest('hex');
async function readReport(file) {
  const handle = await fs.open(file, 'r');
  try {
    const {size} = await handle.stat();
    if (size > MAX_FILE) throw new Error('Choose a report of 16 MiB or less.');
    const bytes = Buffer.alloc(size);
    let offset = 0;
    while (offset < size) {
      const {bytesRead} = await handle.read(bytes, offset, size - offset, offset);
      if (!bytesRead) throw new Error('The report changed while it was being read.');
      offset += bytesRead;
    }
    if ((await handle.stat()).size !== size) throw new Error('The report changed while it was being read.');
    return bytes;
  } finally { await handle.close(); }
}
async function resolveTarget(file) {
  try { return await fs.realpath(file); }
  catch (err) {
    // A readable network share or virtual disk may not implement final-path lookup.
    if (['EPERM','EACCES','EINVAL','ENOSYS','ENOTSUP','EISDIR'].includes(err.code)) return path.resolve(file);
    if (err.code !== 'ENOENT') throw err;
    const full = path.resolve(file), parent = path.dirname(full);
    return parent === full ? full : path.join(await resolveTarget(parent), path.basename(full));
  }
}
async function writeReport(target, bytes, expected, token) {
  target = await resolveTarget(target);
  let mode;
  try {
    mode = (await fs.stat(target)).mode & 0o777;
    await fs.access(target, require('node:fs').constants.W_OK);
  } catch (err) { if (err.code !== 'ENOENT') throw err; }
  const stagingId = randomUUID();
  const temp = path.join(path.dirname(target), '.rptstudio-' + stagingId + '.tmp');
  const handle = await fs.open(temp, 'wx', mode ?? 0o600);
  try {
    try { await handle.writeFile(bytes); await handle.sync(); } finally { await handle.close(); }
    if (token?.isCancellationRequested) throw new Error('Report operation cancelled.');
    // Once the commit starts, wait for its outcome even if the editor cancels.
    await run('commit-file', Buffer.alloc(0), {destination:target, stagingId, expectedHash:expected});
  } finally { await fs.rm(temp, {force: true}); }
}
function layoutInScope(layout, scope) {
  if (!scope) return layout;
  const children = [...layout.subreports];
  while (children.length) {
    const child = children.pop();
    if (child.id === scope) return child.layout;
    children.push(...child.layout.subreports);
  }
  throw new Error('The selected report could not be found.');
}
function groupsInScope(layout, scope) { return layoutInScope(layout, scope).groups ?? []; }
class Report {
  constructor(uri, sourcePath, bytes, layout, expected) {
    this.uri = uri; this.sourcePath = sourcePath; this.expected = expected; this.epoch = 0; this.editVersion = 0; this.queue = Promise.resolve();
    this.pendingHistory = 0;
    this.reset(bytes, layout);
  }
  static async open(uri, backup, token) {
    const sourcePath = await resolveTarget(uri.fsPath);
    let bytes, expected;
    if (backup) {
      if (backup.length < 37 || !backup.subarray(0,4).equals(Buffer.from('RPS1'))) throw new Error('Invalid report backup.');
      bytes = backup.subarray(36); expected = backup.subarray(4,36).toString('hex');
    } else { bytes = await readReport(sourcePath); expected = hash(bytes); }
    return new Report(uri, sourcePath, bytes, await run('inspect', bytes, undefined, token), expected);
  }
  reset(bytes, layout) {
    const ids = new Set(), editableGroups = new Set(), calendarGroups = new Map(), formatRuleIds = new Set();
    const collect = doc => {
      for (const section of doc.sections) {
        for (const rule of section.formatRules ?? []) formatRuleIds.add(rule.id);
        for (const obj of section.objects) {
          if (obj.id) ids.add(obj.id);
          for (const rule of obj.formatRules ?? []) formatRuleIds.add(rule.id);
        }
      }
      for (const group of doc.groups ?? []) {
        if (group.canEditOrder) editableGroups.add(group.id);
        if (group.canEditInterval) calendarGroups.set(group.id, doc.groupDateIntervals);
      }
      for (const sub of doc.subreports) collect(sub.layout);
    };
    collect(layout);
    this.restore({bytes, layout, edits:empty(), ids, editableGroups, calendarGroups, formatRuleIds});
  }
  restore(state) {
    Object.assign(this, state);
    this.epoch++;
  }
  snapshot() {
    return {bytes:this.bytes, layout:this.layout, edits:this.edits, ids:this.ids, editableGroups:this.editableGroups, calendarGroups:this.calendarGroups, formatRuleIds:this.formatRuleIds};
  }
  serial(operation) {
    const result = this.queue.then(operation);
    this.queue = result.catch(() => {});
    return result;
  }
  change(patches, epoch) {
    if (epoch !== this.epoch || !Array.isArray(patches) || !patches.length) return;
    if (this.pendingHistory) throw new Error('Undo or redo is in progress. Try the edit again.');
    const changes = this.edits;
    const before = [], after = [];
    for (const patch of patches) {
      if (!patch || !groups.includes(patch.group)) throw new Error('Unknown report edit target.');
      const targets = {groupOrders:this.editableGroups, groupIntervals:this.calendarGroups, formatFormulas:this.formatRuleIds}[patch.group] ?? this.ids;
      if (!targets.has(patch.id)) throw new Error('Unknown report edit target.');
      const value = patch.value ?? null;
      if (value !== null && ((['labels','bindings','suppressFormulas','formatFormulas'].includes(patch.group) && typeof value !== 'string') ||
          (patch.group === 'groupOrders' && !['Ascending','Descending'].includes(value)) ||
          (patch.group === 'groupIntervals' && !this.calendarGroups.get(patch.id).includes(value)) ||
          (['grids','bounds','fonts','drawingStyles'].includes(patch.group) && (typeof value !== 'object' || Array.isArray(value))))) throw new Error('Invalid report edit.');
      const previous = this.edits[patch.group][patch.id] ?? null;
      if (JSON.stringify(value) === JSON.stringify(previous)) continue;
      before.push({...patch, value: previous}); after.push({...patch, value});
    }
    if (!after.length) return;
    const apply = updates => {
      if (changes !== this.edits) return;
      this.editVersion++;
      for (const {group,id,value} of updates) {
        if (value === null) delete this.edits[group][id]; else this.edits[group][id] = value;
      }
    };
    apply(after);
    return {undo: () => apply(before), redo: () => apply(after)};
  }
  insert(control, epoch, token) {
    return this.structuralEdit({insert:control}, epoch, token);
  }
  insertGroup(group, epoch, token) {
    return this.structuralEdit({insertGroup:group}, epoch, token);
  }
  insertSummary(summary, epoch, token) {
    return this.structuralEdit({insertSummary:summary}, epoch, token);
  }
  deleteControl(id, scope, epoch, token) {
    return this.structuralEdit({deleteControl:id}, epoch, token, scope);
  }
  setDrawingDestination(destination, epoch, token) {
    return this.structuralEdit({setDrawingDestination:destination}, epoch, token);
  }
  setSubreportLink(link, epoch, token) {
    return this.structuralEdit({setSubreportLink:link}, epoch, token);
  }
  setSubreportLinks(links, target, epoch, token) {
    return this.structuralEdit({setSubreportLinks:links}, epoch, token, target.scope, target);
  }
  queryFormat(command, request) {
    return this.serial(async () => run(command, await this.materialize(structuredClone(this.edits)), request));
  }
  setObjectFormat(format, epoch, token) {
    return this.structuralEdit({setObjectFormat:format}, epoch, token);
  }
  setScript(script, epoch, token) {
    return this.structuralEdit({setScript:script}, epoch, token);
  }
  async checkScript(script) {
    await this.queue;
    return run('check-script', this.bytes, script);
  }
  setDatabasePictureField(binding, epoch, token) {
    return this.structuralEdit({setDatabasePictureField:binding}, epoch, token);
  }
  structuralEdit(operation, epoch, token, targetScope = '', focusTarget) {
    return this.serial(async () => {
      if (epoch !== this.epoch) throw new Error('The report changed before placement. Select the control again.');
      const before = this.snapshot(), version = this.editVersion;
      const bytes = await this.writeEdits(structuredClone(this.edits), token, operation);
      const layout = await run('inspect', bytes, undefined, token);
      if (epoch !== this.epoch || version !== this.editVersion)
        throw new Error('The report changed during placement. Your current edits have been kept.');
      let selection, undoSelection;
      if (operation.insertGroup) {
        const {scope} = operation.insertGroup;
        const oldIds = new Set(groupsInScope(before.layout, scope).map(group => group.id));
        const added = groupsInScope(layout, scope).filter(group => !oldIds.has(group.id));
        if (added.length !== 1) throw new Error('The report engine did not return the inserted group.');
        selection = {scope, id:added[0].id};
      } else if (operation.deleteControl) {
        selection = {scope:targetScope};
      } else if (operation.setObjectFormat || focusTarget) {
        const {scope,index,group,section,placement} = focusTarget ?? operation.setObjectFormat.target;
        const idIn = model => {
          const sections = layoutInScope(model, scope).sections;
          return group ?? (section != null ? (placement == null ? sections[section]?.id : sections[section]?.objects[placement]?.id) :
            sections.flatMap(s => s.objects).find(o => o.formatIndex === index)?.id);
        };
        selection = {scope,id:idIn(layout)};
        undoSelection = {scope,id:idIn(before.layout)};
      } else if (operation.setScript) {
        selection = {scope:operation.setScript.scope};
      } else if (operation.setDatabasePictureField) {
        const {scope, pictureIndex} = operation.setDatabasePictureField;
        selection = {scope, pictureIndex};
      } else if (operation.setDrawingDestination || operation.setSubreportLink || operation.insertSummary) {
        const id = operation.setDrawingDestination?.id ?? operation.setSubreportLink?.id ?? operation.insertSummary.groupId;
        selection = {scope:id.slice(0, id.lastIndexOf(':')), id};
      } else selection = {scope:operation.insert.scope, name:operation.insert.name};
      this.reset(bytes, layout);
      const after = this.snapshot();
      const switchState = (from, to) => {
        if (!this.pendingHistory && this.edits !== from.edits) return;
        // Undo belongs to the edit already registered with the workbench. A newer
        // placement still awaiting its native writer must not overtake that edit.
        this.epoch++;
        this.pendingHistory++;
        return this.serial(() => {
          if (this.edits === from.edits) this.restore(to);
        }).finally(() => { this.pendingHistory--; });
      };
      return {selection, undoSelection:undoSelection ?? (operation.setDatabasePictureField || operation.setScript ? selection : undefined),
        undo:() => switchState(after, before), redo:() => switchState(before, after)};
    });
  }
  writeEdits(edits, token, operation) {
    const {revision,writeVersion} = this.layout;
    if (writeVersion !== 1 || !revision) throw new Error('The report engine and editor use different save protocols. Reopen the report with matching versions.');
    const changes = operation && !groups.some(g => Object.keys(edits[g]).length) ? undefined : edits;
    return run('edit-v1', this.bytes, {revision,changes,...operation}, token);
  }
  async materialize(edits, token) {
    if (!groups.some(g => Object.keys(edits[g]).length)) return this.bytes;
    const saved = await this.writeEdits(edits, token);
    await run('inspect', saved, undefined, token);
    return saved;
  }
  save(destination, sameFile, token) {
    return this.serial(async () => {
      const bytes = await this.materialize(structuredClone(this.edits), token);
      const target = await resolveTarget(destination.fsPath);
      const replacesSource = sameFile || path.relative(destination.fsPath, this.uri.fsPath) === '' ||
        path.relative(target, this.sourcePath) === '';
      await writeReport(target, bytes, replacesSource ? this.expected : null, token);
      if (replacesSource) this.expected = hash(bytes);
    });
  }
  revert(token) {
    return this.serial(async () => {
      const sourcePath = await resolveTarget(this.uri.fsPath);
      const bytes = await readReport(sourcePath);
      const layout = await run('inspect', bytes, undefined, token);
      this.sourcePath = sourcePath; this.expected = hash(bytes); this.reset(bytes, layout);
    });
  }
  backup(token) {
    return this.serial(async () => Buffer.concat([Buffer.from('RPS1'), Buffer.from(this.expected, 'hex'),
      await this.materialize(structuredClone(this.edits), token)]));
  }
  print(rawJson, ranges = {}, sqlitePath, token, useSavedRows = false, capture) {
    return this.serial(async () => {
      const bytes = await this.materialize(structuredClone(this.edits), token);
      capture?.(bytes);
      if (!sqlitePath && !useSavedRows && Object.keys(ranges).length === 0) return run('print-report', bytes, Buffer.from(rawJson, 'utf8'), token);
      const edits = JSON.stringify(ranges);
      if (Buffer.byteLength(edits) > 250*1024) throw new Error('Choose fewer range values.');
      const source = sqlitePath ? '"path":'+JSON.stringify(sqlitePath)+',' : '';
      const request = Buffer.from('{'+source+'"ranges":'+edits+',"data":'+rawJson+'}', 'utf8');
      const command = useSavedRows ? 'print-saved' : sqlitePath ? 'print-sqlite' : 'print-with-ranges';
      return run(command, bytes, request, token);
    });
  }
  async checkSuppress(id, formula) {
    if (!this.ids.has(id) || typeof formula !== 'string') throw new Error('Choose an object with a stored Suppress formula that RptStudio can edit.');
    return run('check-suppress', this.bytes, {id, formula});
  }
  async checkFormat(id, formula) {
    if (!this.formatRuleIds.has(id) || typeof formula !== 'string') throw new Error('Choose a stored conditional formatting rule that RptStudio can edit.');
    return run('check-format', this.bytes, {id, formula});
  }
  async preview(id, data, command = 'preview-grid', measure = 0) {
    const bytes = await this.materialize(structuredClone(this.edits));
    return run(command, bytes, {id, data, measure});
  }
  dispose() { this.panel = undefined; }
}
module.exports = {Report, groups, writeReport};
