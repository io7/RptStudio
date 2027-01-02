'use strict';

const groups = [
  'labels',
  'bindings',
  'bounds',
  'grids',
  'fonts',
  'drawingStyles',
  'groupOrders',
  'groupIntervals',
  'recordSortOrders',
  'suppressFormulas',
  'formatFormulas'
];

const stringGroups = new Set(['labels', 'bindings', 'suppressFormulas', 'formatFormulas']);
const objectGroups = new Set(['grids', 'bounds', 'fonts', 'drawingStyles']);

const emptyEdits = () => Object.fromEntries(groups.map(g => [g, Object.create(null)]));
const stepKey = (group, id) => JSON.stringify([group, id]);
const sameValue = (a, b) => JSON.stringify(a) === JSON.stringify(b);

function layoutInScope(layout, scope) {
  if (!scope) return layout;
  const children = [...(layout.subreports ?? [])];
  while (children.length) {
    const child = children.pop();
    if (child.id === scope) return child.layout;
    children.push(...(child.layout.subreports ?? []));
  }
  throw new Error('The selected report could not be found.');
}

// A Top N or Bottom N edit changes a ranking that the engine reports as editable, or ranks a plain group by the
// sum that the engine names in rankField. Unranked removes a ranking that the engine reports as removable.
// The engine checks the other group orders.
function checkGroupRank(layout, {scope, group:id, order, details}) {
  if (!['Top', 'Bottom', 'Unranked'].includes(order)) return;
  const group = layoutInScope(layout, scope).groups?.find(g => g.id === id);
  const ranked = Number.isInteger(group?.editableRankCount);
  if (order === 'Unranked') {
    if (!ranked || group.canSetOrder || group.canRemoveRank !== true)
      throw new Error('Choose a group with a Top N or Bottom N that RptStudio can remove.');
    if (details != null) throw new Error('Removing a Top N or Bottom N takes no other settings.');
    return;
  }
  if (!(ranked ? !group.canSetOrder : group?.rankField))
    throw new Error('Choose a group with a Top N or Bottom N that RptStudio can change, or a group that it can rank by a stored sum.');
  const {rankCount, ...others} = details ?? {};
  if (Object.keys(others).length) throw new Error('A Top N or Bottom N edit can change only the direction and the number of groups.');
  if (!Number.isInteger(rankCount) || rankCount < 1 || rankCount > 32767)
    throw new Error('Enter a whole number of groups from 1 to 32767.');
}

function targetSetForGroup(state, group) {
  if (group === 'groupOrders') return state.editableGroups;
  if (group === 'groupIntervals') return state.calendarGroups;
  if (group === 'recordSortOrders') return state.editableRecordSorts;
  if (group === 'formatFormulas') return state.formatRuleIds;
  return state.ids;
}

function isValidPatchValue(state, group, id, value) {
  if (value === null) return true;
  if (stringGroups.has(group)) return typeof value === 'string';
  if (group === 'groupOrders' || group === 'recordSortOrders') return value === 'Ascending' || value === 'Descending';
  if (group === 'groupIntervals') return state.calendarGroups.get(id).includes(value);
  if (objectGroups.has(group)) return typeof value === 'object' && !Array.isArray(value);
  return false;
}

function isNewDiagonalResize(layout, id, value, previous) {
  if (!value?.width || !value.height) return false;
  const scopedLayout = layoutInScope(layout, id.slice(0, id.lastIndexOf(':')));
  const obj = scopedLayout.sections.flatMap(s => s.objects).find(o => o.id === id);
  const sameSize = b => value.width === b?.width && value.height === b?.height;
  return obj?.kind === 'Line' && !sameSize(obj.bounds) && !sameSize(previous);
}

// Validates patches against the current report snapshot and plans non-noop updates.
// Pure: does not mutate state, edits, or patches.
function planEditUpdates(state, patches, extended = false) {
  if (!Array.isArray(patches) || !patches.length) return null;
  const pending = new Map();
  for (const patch of patches) {
    if (!patch || !groups.includes(patch.group)) throw new Error('Unknown report edit target.');
    const targets = targetSetForGroup(state, patch.group);
    if (!targets.has(patch.id)) throw new Error('Unknown report edit target.');
    const value = patch.value ?? null;
    if (!isValidPatchValue(state, patch.group, patch.id, value)) throw new Error('Invalid report edit.');
    const previous = state.edits[patch.group][patch.id] ?? null;
    const key = stepKey(patch.group, patch.id);
    // Validate each patch in order. Only the last value for a target can change
    // the report or require permission to save a new diagonal.
    if (sameValue(value, previous)) {
      pending.delete(key);
      continue;
    }
    const diagonal = patch.group === 'bounds' && isNewDiagonalResize(state.layout, patch.id, value, previous);
    if (diagonal && !extended) throw new Error('Only vertical or horizontal lines are supported. Give the line a width of 0 or a height of 0.');
    pending.set(key, {diagonal, update:{group:patch.group, id:patch.id, before:previous, after:value}});
  }
  if (!pending.size) return null;
  const final = [...pending.values()];
  return {updates:final.map(p => p.update), acceptedDiagonal:final.some(p => p.diagonal)};
}

// Coalesces planned updates onto an optional existing gesture step map.
// Pure: returns a fresh Map without mutating existingSteps or update objects.
function coalesceGestureSteps(existingSteps, updates) {
  const steps = new Map();
  if (existingSteps) {
    for (const [key, step] of existingSteps) steps.set(key, {...step});
  }
  for (const update of updates) {
    const key = stepKey(update.group, update.id);
    if (steps.has(key)) steps.get(key).after = update.after;
    else steps.set(key, {...update});
  }
  return steps;
}

// Plans whether a batch of patches joins an open gesture or opens a new undo step.
// Pure: the document owns epoch, pendingHistory, edits identity, and version checks.
function planEditGesture(state, patches, {gesture, extended = false, openGesture = null} = {}) {
  const planned = planEditUpdates(state, patches, extended);
  if (!planned) return null;
  const openGestureId = typeof gesture === 'string' ? gesture : undefined;
  const join = openGestureId !== undefined && openGesture?.id === openGestureId && openGesture.steps instanceof Map;
  const steps = coalesceGestureSteps(join ? openGesture.steps : null, planned.updates);
  return {
    mode: join ? 'join' : 'create',
    steps,
    acceptedDiagonal: planned.acceptedDiagonal,
    openGestureId
  };
}

// Plans the exact edits mutations needed to apply one side ('before' or 'after') of a step map.
// Pure: value === null means remove the pending edit key.
function planStepApplication(edits, steps, side) {
  const mutations = [];
  for (const step of steps.values()) {
    const {group, id} = step;
    const value = step[side];
    if (sameValue(value, edits[group][id] ?? null)) continue;
    mutations.push({group, id, value});
  }
  return mutations;
}

function isGestureUnchanged(steps) {
  return [...steps.values()].every(step => sameValue(step.before, step.after));
}

module.exports = {
  groups,
  emptyEdits,
  layoutInScope,
  checkGroupRank,
  planEditUpdates,
  coalesceGestureSteps,
  planEditGesture,
  planStepApplication,
  isGestureUnchanged
};
