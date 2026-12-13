'use strict';
const fs = require('node:fs/promises');
const path = require('node:path');
const {createHash, randomUUID} = require('node:crypto');
const {run, MAX_FILE, MAX_CLOCKS} = require('./engine');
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
  constructor(uri, sourcePath, bytes, layout, expected, committed, newClocks) {
    this.uri = uri; this.sourcePath = sourcePath; this.expected = expected; this.epoch = 0; this.editVersion = 0; this.queue = Promise.resolve();
    this.savedDesign = this.committed = committed;
    this.savedNewClocks = [];
    this.pendingHistory = 0;
    this.savesInProgress = 0;
    this.reset(bytes, layout, newClocks);
  }
  static async open(uri, backup, token) {
    const sourcePath = await resolveTarget(uri.fsPath);
    let bytes, expected, committed, newClocks = [];
    if (backup) {
      const format = backup.toString('ascii', 0, 4);
      if (backup.length < 37 || !['RPS1','RPS2'].includes(format)) throw new Error('Invalid report backup.');
      let start = 36;
      if (format === 'RPS2') {
        if (backup.length <= 44) throw new Error('Invalid report backup.');
        const size = backup.readUInt32LE(36), previousSize = backup.readUInt32LE(40);
        start = 44 + size + previousSize;
        if (size > MAX_CLOCKS || previousSize > MAX_FILE || start >= backup.length) throw new Error('Invalid report backup.');
        if (size) newClocks = JSON.parse(backup.toString('utf8', 44, 44 + size));
        if (!Array.isArray(newClocks) || !newClocks.every(c => typeof c?.scope === 'string' && /^[0-9a-f]{64}$/i.test(c.design) &&
            Number.isInteger(c.day) && Number.isInteger(c.seconds))) throw new Error('Invalid report backup.');
        if (previousSize) committed = backup.subarray(44 + size, start);
      }
      bytes = backup.subarray(start); expected = backup.subarray(4,36).toString('hex');
      if (committed && hash(committed) !== expected) throw new Error('Invalid report backup.');
      if (hash(bytes) === expected) committed = bytes;
      else if (!committed) {
        // An external edit still conflicts on Save. The recovered copy can be saved elsewhere.
        const disk = await readReport(sourcePath).catch(() => undefined);
        if (disk && hash(disk) === expected) committed = disk;
      }
    } else { bytes = committed = await readReport(sourcePath); expected = hash(bytes); }
    return new Report(uri, sourcePath, bytes, await run('inspect', bytes, undefined, token), expected, committed, newClocks);
  }
  reset(bytes, layout, newClocks = []) {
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
    this.restore({bytes, layout, edits:empty(), ids, editableGroups, calendarGroups, formatRuleIds, newClocks});
  }
  restore(state) {
    Object.assign(this, state);
    this.gesture = undefined;
    this.epoch++;
  }
  snapshot() {
    return {bytes:this.bytes, layout:this.layout, edits:this.edits, ids:this.ids, editableGroups:this.editableGroups, calendarGroups:this.calendarGroups, formatRuleIds:this.formatRuleIds, newClocks:this.newClocks};
  }
  serial(operation) {
    const result = this.queue.then(operation);
    this.queue = result.catch(() => {});
    return result;
  }
  // Applies property edits and returns a new undo step, or undefined when no new step is needed.
  // gesture names an Edit Text Object session. Its first change returns the step; later changes
  // of the same session join that step while it is still the newest change. A save, an undo or
  // redo, or any other edit ends the joining, so the next change is a new step and the workbench
  // sees the report dirty again. Undo and redo return whether the edits changed.
  change(patches, epoch, gesture, extended = false) {
    if (epoch !== this.epoch || !Array.isArray(patches) || !patches.length) return;
    if (this.pendingHistory) throw new Error('Undo or redo is in progress. Try the edit again.');
    const changes = this.edits;
    let acceptedDiagonal = false;
    const updates = [];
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
      if (patch.group === 'bounds' && value?.width && value.height) {
        const layout = layoutInScope(this.layout, patch.id.slice(0, patch.id.lastIndexOf(':')));
        const obj = layout.sections.flatMap(s => s.objects).find(o => o.id === patch.id);
        const sameSize = b => value.width === b?.width && value.height === b?.height;
        if (obj?.kind === 'Line' && !sameSize(obj.bounds) && !sameSize(previous)) {
          if (!extended) throw new Error('Only vertical or horizontal lines are supported. Give the line a width of 0 or a height of 0.');
          acceptedDiagonal = true;
        }
      }
      updates.push({group:patch.group, id:patch.id, before:previous, after:value});
    }
    if (!updates.length) return;
    // A pending resize can still be saved, moved or redone after a mode change. The check
    // above uses the current setting on each new resize, even within this batch.
    if (acceptedDiagonal) changes.allowDiagonalLines = true;
    const open = this.gesture;
    if (typeof gesture === 'string' && open?.id === gesture && open.edits === changes && open.version === this.editVersion) {
      for (const update of updates) {
        const key = JSON.stringify([update.group, update.id]);
        if (open.steps.has(key)) open.steps.get(key).after = update.after; else open.steps.set(key, update);
      }
      open.apply('after');
      open.version = this.editVersion;
      return;
    }
    const steps = new Map(updates.map(update => [JSON.stringify([update.group, update.id]), update]));
    const apply = side => {
      if (changes !== this.edits) return false;
      let changed = false;
      for (const step of steps.values()) {
        const {group, id} = step, value = step[side];
        if (JSON.stringify(value) === JSON.stringify(this.edits[group][id] ?? null)) continue;
        if (value === null) delete this.edits[group][id]; else this.edits[group][id] = value;
        changed = true;
      }
      if (changed) this.editVersion++;
      return changed;
    };
    const entry = {
      undo: () => { this.gesture = undefined; return apply('before'); },
      redo: () => { this.gesture = undefined; return apply('after'); }
    };
    apply('after');
    if (typeof gesture === 'string') this.gesture = {id:gesture, entry, steps, apply, edits:changes, version:this.editVersion};
    return entry;
  }
  // Ends an Edit Text Object session. unchanged tells that its undo step ends where it started
  // (Escape, or text edited back to the caption it had), so the step changes nothing.
  endGesture(gesture) {
    const open = this.gesture;
    if (typeof gesture !== 'string' || open?.id !== gesture) return;
    this.gesture = undefined;
    const unchanged = [...open.steps.values()].every(step => JSON.stringify(step.before) === JSON.stringify(step.after));
    return {entry:open.entry, unchanged};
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
  setPrintDateAndTime(setting, selection, epoch, token) {
    return this.structuralEdit({setPrintDateAndTime:setting}, epoch, token, selection.scope, selection);
  }
  // One definition and any pending edits share a revision and an undo step.
  // Adding a field keeps the current control selected.
  insertRunningTotal(total, selection, epoch, token) {
    return this.structuralEdit({insertRunningTotal:total}, epoch, token, total.scope, {...selection, scope:total.scope});
  }
  // A Parameter Fields command (Create, Edit, Rename or Delete) in change.scope. The selection is
  // the object selected in that scope, which stays selected when the command keeps it.
  setParameter(change, selection, epoch, token) {
    return this.structuralEdit({setParameter:change}, epoch, token, change.scope, {...selection, scope:change.scope});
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
      let newClocks = before.newClocks.filter(c => layout.subreports.some(s => s.id === c.scope));
      if (operation.insert?.kind === 'Subreport') {
        const child = layout.subreports.find(s => !before.layout.subreports.some(previous => previous.id === s.id));
        if (child) {
          const origin = await run('new-subreport-clock', bytes, {scope:child.id, created:!!operation.insert.createSubreport}, token);
          if (origin) newClocks = [...newClocks.filter(c => c.scope !== child.id), origin];
        }
      }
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
        const {scope,index,group,section,placement,textElement} = focusTarget ?? operation.setObjectFormat.target;
        const idIn = model => {
          const sections = layoutInScope(model, scope).sections;
          return group ?? (section != null ? (placement == null ? sections[section]?.id : sections[section]?.objects[placement]?.id) :
            (index == null ? focusTarget?.id : sections.flatMap(s => s.objects).find(o => o.formatIndex === index)?.id));
        };
        selection = {scope,id:idIn(layout)};
        undoSelection = {scope,id:idIn(before.layout)};
        if (textElement != null) selection.textElement = undoSelection.textElement = textElement;
      } else if (operation.setScript) {
        selection = {scope:operation.setScript.scope};
      } else if (operation.setDatabasePictureField) {
        const {scope, pictureIndex} = operation.setDatabasePictureField;
        selection = {scope, pictureIndex};
      } else if (operation.setDrawingDestination || operation.setSubreportLink || operation.insertSummary) {
        const id = operation.setDrawingDestination?.id ?? operation.setSubreportLink?.id ?? operation.insertSummary.groupId;
        selection = {scope:id.slice(0, id.lastIndexOf(':')), id};
      } else selection = {scope:operation.insert.scope, name:operation.insert.name};
      this.reset(bytes, layout, newClocks);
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
  async withSavedClocks(bytes, save, token) {
    const pending = this.newClocks.filter(c => !this.savedNewClocks.includes(c));
    if (!pending.length && this.savedDesign && bytes.equals(this.savedDesign)) return this.committed;
    if (!save && this.savedDesign === this.committed && !pending.length) return bytes;
    return run(save ? 'save-clocks' : 'preview-clocks', bytes, this.committed ?? Buffer.alloc(0), token, pending);
  }
  async previewBytes(token) {
    return this.withSavedClocks(await this.materialize(structuredClone(this.edits), token), false, token);
  }
  get canClearCaption() {
    return !!this.inlineDirty && !this.gesture && this.newest === this.savedNewest && !this.fromBackup && !this.savesInProgress;
  }
  async saveLatest(target, sameFile, token, finishGesture) {
    // VS Code cancels an earlier save when another starts for the same document. Undo must
    // let this write and any retry finish before it can request a clean working copy.
    this.savesInProgress++;
    try {
      for (let attempt = 0; attempt < 3; attempt++) {
        finishGesture();
        if (!await this.save(target, sameFile, token)) {
          if (sameFile) { this.savedNewest = this.newest; this.inlineDirty = false; this.fromBackup = false; }
          return;
        }
      }
      throw new Error('The report changed while it was being saved. Save again to write the latest text.');
    } catch (error) {
      // A cancelled or failed retry may already have changed the file. The next explicit
      // save or revert establishes a known saved history position again.
      if (sameFile) this.savedNewest = Symbol('unconfirmed save');
      throw error;
    } finally { this.savesInProgress--; }
  }
  // Resolves true when an edit arrived while the report was written. The file then lacks it,
  // so the caller writes again before the workbench marks the document saved.
  save(destination, sameFile, token) {
    // Text typed after a save starts a new undo step, so the workbench sees it as unsaved.
    this.gesture = undefined;
    return this.serial(async () => {
      const edits = this.edits, version = this.editVersion;
      const bytes = await this.materialize(structuredClone(edits), token);
      const target = await resolveTarget(destination.fsPath);
      const replacesSource = sameFile || path.relative(destination.fsPath, this.uri.fsPath) === '' ||
        path.relative(target, this.sourcePath) === '';
      const file = await this.withSavedClocks(bytes, true, token);
      await writeReport(target, file, replacesSource ? this.expected : null, token);
      if (replacesSource) {
        this.expected = hash(file); this.savedDesign = bytes; this.committed = file; this.savedNewClocks = this.newClocks;
      }
      return edits !== this.edits || version !== this.editVersion;
    });
  }
  revert(token) {
    return this.serial(async () => {
      const sourcePath = await resolveTarget(this.uri.fsPath);
      const bytes = await readReport(sourcePath);
      const layout = await run('inspect', bytes, undefined, token);
      this.sourcePath = sourcePath; this.expected = hash(bytes); this.savedDesign = this.committed = bytes; this.savedNewClocks = []; this.reset(bytes, layout);
    });
  }
  backup(token) {
    return this.serial(async () => {
      const checksum = Buffer.from(this.expected, 'hex');
      const bytes = await this.previewBytes(token);
      const pending = this.newClocks.filter(c => !this.savedNewClocks.includes(c));
      // A restored document must still distinguish changed and untouched children if the source was moved or replaced.
      const previous = this.layout.subreports.length && this.committed && !bytes.equals(this.committed) ? this.committed : Buffer.alloc(0);
      if (!pending.length && !previous.length) return Buffer.concat([Buffer.from('RPS1'), checksum, bytes]);
      const origins = pending.length ? Buffer.from(JSON.stringify(pending)) : Buffer.alloc(0);
      const lengths = Buffer.alloc(8); lengths.writeUInt32LE(origins.length); lengths.writeUInt32LE(previous.length,4);
      return Buffer.concat([Buffer.from('RPS2'), checksum, lengths, origins, previous, bytes]);
    });
  }
  print(rawJson, ranges = {}, sqlitePath, token, useSavedRows = false, capture, sqlServer) {
    return this.serial(async () => {
      const bytes = await this.previewBytes(token);
      capture?.(bytes);
      if (!sqlServer && !sqlitePath && !useSavedRows && Object.keys(ranges).length === 0) return run('print-report', bytes, Buffer.from(rawJson, 'utf8'), token);
      const edits = JSON.stringify(ranges);
      if (Buffer.byteLength(edits) > 250*1024) throw new Error('Choose fewer range values.');
      if (sqlServer) {
        // Validate a single JSON value before framing it beside host-only connection data.
        // Keep the original text so signed 64-bit account numbers survive unchanged.
        try { JSON.parse(rawJson); } catch { throw new Error('Enter valid JSON preview data.'); }
        const request = Buffer.from('{"selection":'+JSON.stringify(sqlServer)+',"ranges":'+edits+',"data":'+rawJson+'}');
        return run('print-sqlserver', bytes, request, token);
      }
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
    return this.serial(async () => run(command, await this.previewBytes(), {id, data, measure}));
  }
  dispose() { this.panel = undefined; }
}
module.exports = {Report, groups, writeReport};
