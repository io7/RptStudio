import {parameterNode, parameterButton, parameterLabel, parameterModal} from "./parameter-fields.js";

// The order of a report group: ascending, descending, named groups in the user's order, or a formula.
// The report engine checks the names, the conditions and the formula. Its message shows in the dialog.
const GROUP_ORDERS = [["Ascending", "In ascending order"], ["Descending", "In descending order"],
  ["Specified", "In specified order"], ["Formula", "From a formula"]];
const GROUP_COMPARISONS = {Equal:"is equal to", NotEqual:"is not equal to", OneOf:"is one of", Less:"is less than",
  LessOrEqual:"is less than or equal to", Greater:"is greater than", GreaterOrEqual:"is greater than or equal to",
  Between:"is between", StartsWith:"starts with", Like:"is like", Formula:"formula"};
const GROUP_OTHERS = [["Together", "Put them together in one group"], ["Separate", "Leave them in their own groups"], ["Discard", "Discard them"]];

// How the inspector describes an order that has no radio button.
export function groupOrderText(group) {
  const named = group.orderDetails?.named;
  if (group.order === "Specified") return named ? "Specified order, " + named.length + (named.length === 1 ? " named group" : " named groups") : "Specified order";
  return {Formula:"Determined by formula", OriginalOrder:"Original order"}[group.order] ?? group.order;
}

const MAX_RANK_COUNT = 32767;

// The stored Top N or Bottom N when the report engine can change it in place. Null for every other group.
export function groupRank(group) {
  const count = group.editableRankCount;
  if (group.canSetOrder || !Number.isInteger(count) || count < 1 || count > MAX_RANK_COUNT) return null;
  const order = ["Top", "Bottom"].find(name => group.order === name + " " + count);
  return order ? {order, count} : null;
}

// The request for the engine, or undefined when the dialog still shows the stored ranking.
// A group without a ranking has no rank, so its first ranking is always a change.
export function groupRankChange(rank, order, text) {
  if (order === "Unranked") return {order};
  const count = /^\d+$/.test(text.trim()) ? Number(text) : 0;
  if (count < 1 || count > MAX_RANK_COUNT) throw new Error("Enter a whole number of groups from 1 to " + MAX_RANK_COUNT + ".");
  return order === rank?.order && count === rank.count ? undefined : {order, details:{rankCount:count}};
}

// Changes or removes a stored ranking, or ranks a plain group by the stored sum that the engine names in rankField.
export function showGroupRank({group, save, restoreFocus}) {
  const rank = groupRank(group), start = rank ?? {order:"Top", count:5};
  const modal = parameterModal("Top N or Bottom N of the group on " + group.field, "group-rank-dialog", restoreFocus);
  const choice = parameterNode("select"), count = parameterNode("input");
  for (const order of ["Top", "Bottom"]) choice.add(new Option(order + " N", order));
  if (rank && group.canRemoveRank) choice.add(new Option("Remove ranking", "Unranked"));
  choice.value = start.order;
  count.type = "number";
  count.min = "1";
  count.max = String(MAX_RANK_COUNT);
  count.step = "1";
  count.value = String(start.count);
  const countLabel = parameterLabel("Number of groups (N)", count), note = parameterNode("p", undefined, "parameter-note");
  const fields = parameterNode("div", undefined, "parameter-head");
  fields.append(parameterLabel("Print the groups", choice), countLabel);
  modal.body.append(fields, note);
  const removing = () => choice.value === "Unranked";
  const update = () => {
    countLabel.hidden = count.disabled = removing();
    note.textContent = removing() ? "The report prints all groups again." :
      rank ? "The summary that ranks the groups and the setting for all other groups stay as they are." :
      "Sum of " + group.rankField + " ranks the groups. All other groups are left out of the report.";
  };
  choice.onchange = update;
  update();
  // The dialog shows its own message, like the other orders.
  modal.form.noValidate = true;
  modal.form.onsubmit = event => {
    event.preventDefault();
    modal.run(async () => {
      const change = groupRankChange(rank, choice.value, count.value);
      if (change) await save(change);
    }, removing() ? choice : count);
  };
  modal.open(choice);
}

export function showGroupOrder({group, order, save, restoreFocus}) {
  const details = group.orderDetails ?? {};
  const modal = parameterModal("Order of the group on " + group.field, "group-order-dialog", restoreFocus);
  const choice = parameterNode("select");
  // The dialog can replace an original order, but not choose it.
  if (order === "OriginalOrder") choice.add(new Option("In original order", order));
  for (const [value, label] of GROUP_ORDERS) choice.add(new Option(label, value));
  if (!group.namedGroupOperators) choice.querySelector("[value=Specified]").disabled = true;
  choice.value = order;
  const note = parameterNode("p", "RptStudio can store a specified order for groups on a text or a number.", "parameter-note");

  const named = parameterNode("fieldset", undefined, "parameter-values");
  named.append(parameterNode("legend", "Named groups"));
  const table = parameterNode("table"), thead = parameterNode("thead"), headings = parameterNode("tr"), rows = parameterNode("tbody");
  for (const text of ["Name", "Records where " + group.field, "Value", ""]) headings.append(parameterNode("th", text));
  headings.lastElementChild.setAttribute("aria-label", "Row commands");
  thead.append(headings);
  table.append(thead, rows);
  const add = parameterButton("Add group", () => {
    addRow({name:"", operator:"Equal", value:""});
    rows.lastElementChild.cells[0].firstElementChild.focus();
  });
  const commands = parameterNode("div", undefined, "parameter-commands");
  commands.append(add);
  const hint = parameterNode("p", "The groups print from the top down. A record goes to the first group whose condition it meets.", "parameter-note");
  named.append(hint, table, commands);

  const others = parameterNode("select");
  for (const [value, label] of GROUP_OTHERS) others.add(new Option(label, value));
  // No stored report shows how Crystal keeps this choice, so RptStudio only keeps one that is there.
  if (details.others !== "Discard") others.querySelector("[value=Discard]").disabled = true;
  others.value = details.others ?? "Together";
  const othersName = parameterNode("input");
  othersName.maxLength = 254;
  othersName.autocomplete = "off";
  othersName.value = details.othersName ?? "Others";
  const othersNameLabel = parameterLabel("Name of that group", othersName);
  const rest = parameterNode("div", undefined, "parameter-head");
  rest.append(parameterLabel("All other records", others), othersNameLabel);

  const formula = parameterNode("div", undefined, "group-order-formula");
  const syntax = parameterNode("select");
  for (const value of ["Crystal", "Basic"]) syntax.add(new Option(value + " syntax", value));
  syntax.value = details.syntax ?? "Crystal";
  const text = parameterNode("textarea");
  text.rows = 5;
  text.spellcheck = false;
  text.value = details.formula ?? "";
  formula.append(parameterLabel("Syntax", syntax), parameterLabel("Formula", text),
    parameterNode("p", "Return crAscendingOrder, crDescendingOrder or crOriginalOrder. The formula can use parameters.", "parameter-note"));
  modal.body.append(parameterLabel("Print the groups", choice), note, named, rest, formula);

  function addRow({name, operator, value, to}) {
    const row = parameterNode("tr"), cells = [0, 1, 2, 3].map(() => parameterNode("td"));
    const title = parameterNode("input"), compare = parameterNode("select"), first = parameterNode("input"), last = parameterNode("input");
    // A condition can have several lines, which an input would join.
    const condition = parameterNode("textarea");
    condition.rows = 3;
    title.maxLength = 254;
    for (const input of [title, first, last, condition]) { input.autocomplete = "off"; input.spellcheck = false; }
    title.value = name;
    for (const code of group.namedGroupOperators ?? []) compare.add(new Option(GROUP_COMPARISONS[code] ?? code, code));
    compare.value = operator;
    // Each keeps its own text while the user looks at another comparison.
    const entry = () => compare.value === "Formula" ? condition : first;
    entry().value = value;
    last.value = to ?? "";
    const and = parameterNode("span", "to"), range = parameterNode("div", undefined, "group-order-value");
    range.append(first, condition, and, last);
    condition.placeholder = "{" + group.field + "} = …";
    const shown = () => {
      first.hidden = entry() !== first;
      condition.hidden = entry() !== condition;
      and.hidden = last.hidden = compare.value !== "Between";
      first.placeholder = compare.value === "OneOf" ? "North; South" : "";
    };
    compare.onchange = shown;
    const move = (button, step) => () => {
      const other = step < 0 ? row.previousElementSibling : row.nextElementSibling;
      if (step < 0) other?.before(row); else other?.after(row);
      labelRows();
      button.focus();
    };
    const up = parameterButton("↑", undefined, "parameter-row-command"), down = parameterButton("↓", undefined, "parameter-row-command");
    up.onclick = move(up, -1);
    down.onclick = move(down, 1);
    const remove = parameterButton("×", () => {
      const next = row.nextElementSibling ?? row.previousElementSibling;
      row.remove();
      labelRows();
      (next?.cells[0].firstElementChild ?? add).focus();
    }, "parameter-row-command");
    cells[0].append(title);
    cells[1].append(compare);
    cells[2].append(range);
    cells[3].append(up, down, remove);
    row.append(...cells);
    row.read = () => {
      const result = {name:title.value, operator:compare.value, value:entry().value};
      return compare.value === "Between" ? {...result, to:last.value} : result;
    };
    row.label = number => {
      title.setAttribute("aria-label", "Name of group " + number);
      compare.setAttribute("aria-label", "Condition of group " + number);
      first.setAttribute("aria-label", "Value of group " + number);
      condition.setAttribute("aria-label", "Formula of group " + number);
      last.setAttribute("aria-label", "Last value of group " + number);
      up.setAttribute("aria-label", "Move group " + number + " up");
      down.setAttribute("aria-label", "Move group " + number + " down");
      remove.setAttribute("aria-label", "Remove group " + number);
    };
    rows.append(row);
    shown();
    labelRows();
  }
  function labelRows() {
    let number = 0;
    for (const row of rows.rows) row.label(++number);
  }
  function update() {
    named.hidden = rest.hidden = choice.value !== "Specified";
    formula.hidden = choice.value !== "Formula";
    note.hidden = !!group.namedGroupOperators;
    othersNameLabel.hidden = others.value !== "Together";
    if (choice.value === "Specified" && !rows.rows.length) addRow({name:"", operator:"Equal", value:""});
  }
  for (const item of details.named ?? []) addRow(item);
  choice.onchange = others.onchange = update;
  update();

  modal.form.onsubmit = event => {
    event.preventDefault();
    const change = {order:choice.value};
    if (change.order === order && !details.named && !details.formula) { modal.dialog.close(); return; }
    if (change.order === "Specified") {
      change.details = {named:[...rows.rows].map(row => row.read()), others:others.value};
      // A choice that has no group for the others keeps the stored name.
      if (others.value === "Together") change.details.othersName = othersName.value;
    } else if (change.order === "Formula") change.details = {formula:text.value, syntax:syntax.value};
    modal.run(() => save(change), choice);
  };
  modal.open(choice);
}
