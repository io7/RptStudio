'use strict';
const fs = require('node:fs/promises');
const path = require('node:path');
const {createHash, randomUUID} = require('node:crypto');
const {run, MAX_FILE, MAX_CLOCKS} = require('./engine');
const {
  groups,
  emptyEdits: empty,
  layoutInScope,
  checkGroupRank,
  planEditGesture,
  planStepApplication,
  isGestureUnchanged
} = require('./document-edits');
const hash = bytes => createHash('sha256').update(bytes).digest('hex');
const MAX_OPTION_BYTES = 250 * 1024;

// Match the Visual Studio host's separate budgets for linked values and row data.
// The data belongs to the already rendered parent. Keep its original numeric text.
function subreportRequest(data, targets, saved) {
  const route = JSON.stringify(targets);
  if (Buffer.byteLength(route) > MAX_OPTION_BYTES || Buffer.byteLength(data) > 8 * 1024 * 1024)
    throw new Error('The subreport preview data exceeds the supported size.');
  return Buffer.from('{"data":'+data+',"path":'+route+',"savedSelection":'+saved+'}');
}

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
// The rule of EditorFile.Settle: when another editor replaces the file during the question, Windows answers with
// the new place of the old file. A path counts when it is the one asked for, or when two answers in a row agree.
async function resolveTarget(file) {
  let known = path.resolve(file);
  for (let attempt = 0; attempt < 10; attempt++) {
    const answer = await finalPath(file);
    if (answer === known) return answer;
    known = answer;
  }
  throw new Error('Another editor is saving this file.');
}
async function finalPath(file) {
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
  get reportPath() { return this.uri.scheme === 'file' ? this.uri.fsPath : undefined; }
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
    const ids = new Set(), editableGroups = new Set(), calendarGroups = new Map(), editableRecordSorts = new Set(), formatRuleIds = new Set();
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
        if (group.canEditInterval) calendarGroups.set(group.id, group.intervals);
      }
      for (const key of doc.recordSorts?.keys ?? []) {
        if (key.canEditDirection && key.id) editableRecordSorts.add(key.id);
      }
      for (const sub of doc.subreports) collect(sub.layout);
    };
    collect(layout);
    this.restore({bytes, layout, edits:empty(), ids, editableGroups, calendarGroups, editableRecordSorts, formatRuleIds, newClocks});
  }
  restore(state) {
    Object.assign(this, state);
    this.gesture = undefined;
    this.epoch++;
  }
  snapshot() {
    return {bytes:this.bytes, layout:this.layout, edits:this.edits, ids:this.ids, editableGroups:this.editableGroups, calendarGroups:this.calendarGroups, editableRecordSorts:this.editableRecordSorts, formatRuleIds:this.formatRuleIds, newClocks:this.newClocks};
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
    const open = this.gesture;
    const activeGesture = open && open.edits === changes && open.version === this.editVersion ? open : null;
    const plan = planEditGesture(this, patches, {gesture, extended, openGesture: activeGesture});
    if (!plan) return;
    // A pending resize can still be saved, moved or redone after a mode change. The check
    // above uses the current setting on each new resize, even within this batch.
    if (plan.acceptedDiagonal) changes.allowDiagonalLines = true;
    if (plan.mode === 'join') {
      open.steps = plan.steps;
      open.apply('after');
      open.version = this.editVersion;
      return;
    }
    const record = {steps: plan.steps};
    const apply = side => {
      if (changes !== this.edits) return false;
      const mutations = planStepApplication(this.edits, record.steps, side);
      if (!mutations.length) return false;
      for (const {group, id, value} of mutations) {
        if (value === null) delete this.edits[group][id]; else this.edits[group][id] = value;
      }
      this.editVersion++;
      return true;
    };
    const entry = {
      undo: () => { this.gesture = undefined; return apply('before'); },
      redo: () => { this.gesture = undefined; return apply('after'); }
    };
    apply('after');
    this.gesture = undefined;
    if (plan.openGestureId !== undefined) {
      this.gesture = Object.assign(record, {id: plan.openGestureId, entry, apply, edits: changes, version: this.editVersion});
    }
    return entry;
  }
  // Ends an Edit Text Object session. unchanged tells that its undo step ends where it started
  // (Escape, or text edited back to the caption it had), so the step changes nothing.
  endGesture(gesture) {
    const open = this.gesture;
    if (typeof gesture !== 'string' || open?.id !== gesture) return;
    this.gesture = undefined;
    return {entry: open.entry, unchanged: isGestureUnchanged(open.steps)};
  }
  insert(control, epoch, token) {
    return this.structuralEdit({insert:control}, epoch, token);
  }
  insertGroup(group, epoch, token) {
    return this.structuralEdit({insertGroup:group}, epoch, token);
  }
  insertCrossTab(crossTab, epoch, token) {
    return this.structuralEdit({insertCrossTab:crossTab}, epoch, token);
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
  setRunningTotal(change, selection, epoch, token) {
    return this.structuralEdit({setRunningTotal:change}, epoch, token, change.scope, {...selection, scope:change.scope});
  }
  setRecordSort(change, epoch, token) {
    return this.structuralEdit({setRecordSort:change}, epoch, token, change.scope, {scope:change.scope});
  }
  async setGroupOrder(change, epoch, token) {
    checkGroupRank(this.layout, change);
    return this.structuralEdit({setGroupOrder:change}, epoch, token, change.scope, {scope:change.scope, group:change.group});
  }
  // A Parameter Fields command (Create, Edit, Rename or Delete) in change.scope. The selection is
  // the object selected in that scope, which stays selected when the command keeps it.
  setParameter(change, selection, epoch, token) {
    return this.structuralEdit({setParameter:change}, epoch, token, change.scope, {...selection, scope:change.scope});
  }
  setObjectFormat(format, epoch, token) {
    return this.structuralEdit({setObjectFormat:format}, epoch, token);
  }
  setTextContent(content, epoch, token) {
    return this.structuralEdit({setTextContent:content}, epoch, token, content.scope, {scope:content.scope, index:content.index});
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
      if ((operation.setRunningTotal || operation.setGroupOrder) && !groups.some(g => Object.keys(this.edits[g]).length) && bytes.equals(this.bytes))
        return undefined;
      let selection, undoSelection;
      // Applying a multiline caption can shift a later drawing or subreport's
      // record ID. Follow the original placement on each side of the edit.
      const control = operation.setDrawingDestination ?? operation.setSubreportLink;
      if (control) {
        const {id} = control;
        const scope = id.slice(0, id.lastIndexOf(':'));
        const item = layoutInScope(before.layout,scope).sections.flatMap(s => s.objects).find(o => o.id === id);
        focusTarget = {scope,id,index:item?.formatIndex};
      }
      if (operation.insertGroup) {
        const {scope} = operation.insertGroup;
        const oldIds = new Set(groupsInScope(before.layout, scope).map(group => group.id));
        const added = groupsInScope(layout, scope).filter(group => !oldIds.has(group.id));
        if (added.length !== 1) throw new Error('The report engine did not return the inserted group.');
        selection = {scope, id:added[0].id};
      } else if (operation.insertCrossTab) {
        // The report names the new grid. Select the one cross-tab that was not there before.
        const {scope} = operation.insertCrossTab;
        const grids = model => layoutInScope(model, scope).sections.flatMap(s => s.objects).filter(o => o.kind === 'Cross-tab').map(o => o.name);
        const old = new Set(grids(before.layout));
        const added = grids(layout).filter(name => !old.has(name));
        if (added.length !== 1) throw new Error('The report engine did not return the inserted cross-tab.');
        selection = {scope, name:added[0]};
      } else if (operation.deleteControl) {
        selection = {scope:targetScope};
        undoSelection = {scope:targetScope, id:operation.deleteControl, focusCanvas:true};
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
      } else if (operation.insertSummary) {
        const id = operation.insertSummary.groupId;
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
    let wroteSource = sameFile;
    try {
      for (let attempt = 0; attempt < 3; attempt++) {
        finishGesture();
        const {changed, replacesSource} = await this.writeSnapshot(target, sameFile, token);
        if (replacesSource) wroteSource = true;
        if (!changed) {
          if (replacesSource) { this.savedNewest = this.newest; this.inlineDirty = false; this.fromBackup = false; }
          else if (wroteSource) this.savedNewest = Symbol('unconfirmed save');
          return;
        }
      }
      throw new Error('The report changed while it was being saved. Save again to write the latest text.');
    } catch (error) {
      // A cancelled or failed retry may already have changed the file. The next explicit
      // save or revert establishes a known saved history position again.
      if (wroteSource) this.savedNewest = Symbol('unconfirmed save');
      throw error;
    } finally { this.savesInProgress--; }
  }
  // Resolves true when an edit arrived while the report was written. The file then lacks it,
  // so the caller writes again before the workbench marks the document saved.
  async save(destination, sameFile, token) {
    return (await this.writeSnapshot(destination, sameFile, token)).changed;
  }
  // The path used for revision checks also determines which history position was saved.
  writeSnapshot(destination, sameFile, token) {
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
      // A structural undo or redo waits behind this write. Retry after the queued restore.
      return {changed:edits !== this.edits || version !== this.editVersion || this.pendingHistory > 0, replacesSource};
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
      const edits = JSON.stringify(ranges);
      if (Buffer.byteLength(edits) > MAX_OPTION_BYTES) throw new Error('Choose fewer range values.');
      // The File Path and Name field prints it.
      const file = this.reportPath ? ',"file":'+JSON.stringify(this.reportPath) : '';
      if (sqlServer) {
        // Validate a single JSON value before framing it beside host-only connection data.
        // Keep the original text so signed 64-bit account numbers survive unchanged.
        try { JSON.parse(rawJson); } catch { throw new Error('Enter valid JSON preview data.'); }
        const request = Buffer.from('{"selection":'+JSON.stringify(sqlServer)+',"ranges":'+edits+file+',"data":'+rawJson+'}');
        return run('print-sqlserver', bytes, request, token);
      }
      const source = sqlitePath ? '"path":'+JSON.stringify(sqlitePath)+',' : '';
      const request = Buffer.from('{'+source+'"ranges":'+edits+file+',"data":'+rawJson+'}', 'utf8');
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
    if (command === 'preview-grid' && Buffer.byteLength(data) > 1024*1024)
      throw new Error('Choose a JSON file of 1 MiB or less.');
    return this.serial(async () => {
      let formatIndex;
      if (command === 'preview-grid') {
        const layout = layoutInScope(this.layout, id.slice(0, id.lastIndexOf(':')));
        const grid = layout.sections.flatMap(s => s.objects).find(o => o.id === id && o.crossTab);
        if (!grid) throw new Error('Choose a cross-tab to preview.');
        formatIndex = grid.formatIndex;
      }
      return run(command, await this.previewBytes(), {id, data, measure, formatIndex, file: command === 'preview-row' ? this.reportPath : undefined});
    });
  }
  dispose() { this.panel = undefined; }
}
module.exports = {Report, groups, writeReport, resolveTarget, subreportRequest};
