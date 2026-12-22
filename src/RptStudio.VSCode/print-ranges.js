'use strict';

function createRangeInputs(panel) {
  const form = panel.querySelector('.range-fields');
  const changed = new Set();
  let values = new Map();
  function display(prompts) {
    values = new Map();
    form.replaceChildren();
    panel.hidden = !prompts.length;
    for (const prompt of prompts) {
      values.set(prompt.name, prompt.values);
      const group = document.createElement('fieldset');
      const legend = document.createElement('legend');
      legend.textContent = prompt.prompt || prompt.name;
      // A multiple-value parameter stores a single value as a range from the value to itself.
      // Decide this once, so that typing equal bounds into a range does not turn it into a value.
      const singles = new Set(prompt.values.filter(v => prompt.multiple && prompt.discrete &&
        v.lower != null && v.lower === v.upper && v.includeLower && v.includeUpper));
      const draw = () => {
        group.replaceChildren(legend);
        prompt.values.forEach((interval, index) => {
          const row = singles.has(interval) ? valueRow(prompt, interval) : rangeRow(prompt, interval);
          if (prompt.multiple && prompt.values.length > 1) row.append(button('Remove', prompt.name+' remove entry '+(index+1), () => {
            prompt.values.splice(index, 1);
            redraw(Math.min(index, prompt.values.length - 1));
          }));
          group.append(row);
        });
        if (!prompt.multiple || prompt.values.length >= 128) return;
        const actions = document.createElement('div');
        actions.className = 'range-row';
        const add = single => () => {
          // An empty new range is open at both ends. Empty text is itself a string bound.
          const end = single || prompt.type === 'String' ? '' : null;
          const interval = {lower:end, upper:end, includeLower:true, includeUpper:true};
          if (single) singles.add(interval);
          prompt.values.push(interval);
          redraw(prompt.values.length - 1);
        };
        if (prompt.discrete) actions.append(button('Add value', prompt.name+' add value', add(true)));
        actions.append(button('Add range', prompt.name+' add range', add(false)));
        group.append(actions);
      };
      const redraw = index => {
        changed.add(prompt.name);
        draw();
        group.querySelectorAll('.range-row')[index].querySelector('input:not([type=checkbox])').focus();
      };
      draw();
      form.append(group);
    }
  }
  function button(text, label, click) {
    const control = document.createElement('button');
    control.type = 'button'; control.textContent = text;
    control.setAttribute('aria-label', label);
    control.onclick = click;
    return control;
  }
  function valueInput(type, value) {
    const input = document.createElement('input');
    input.type = type === 'Date' ? 'date' : type === 'DateTime' ? 'datetime-local' : 'text';
    if (type === 'Number') input.inputMode = 'decimal';
    if (input.type === 'datetime-local') input.step = '1';
    input.value = value ?? '';
    return input;
  }
  function valueRow(prompt, interval) {
    const row = document.createElement('div');
    row.className = 'range-row';
    const label = document.createElement('label');
    label.textContent = 'Value ';
    const input = valueInput(prompt.type, interval.lower);
    input.required = prompt.type !== 'String';
    input.setAttribute('aria-label', prompt.name+' value');
    input.oninput = () => {
      interval.lower = interval.upper = prompt.type === 'String' ? input.value : input.value.trim();
      changed.add(prompt.name);
    };
    label.append(input);
    row.append(label);
    return row;
  }
  function rangeRow(prompt, interval) {
    const row = document.createElement('div');
    row.className = 'range-row';
    for (const end of ['lower','upper']) {
      const label = document.createElement('label');
      label.textContent = end === 'lower' ? 'Lower bound ' : 'Upper bound ';
      const input = valueInput(prompt.type, interval[end]);
      input.setAttribute('aria-label', prompt.name+' '+end+' bound');
      label.append(input);
      const inclusive = document.createElement('label');
      const check = document.createElement('input');
      const key = end === 'lower' ? 'includeLower' : 'includeUpper';
      const stringRange = prompt.type === 'String';
      check.type = 'checkbox'; check.checked = interval[key]; check.disabled = interval[end] == null;
      function updateBound() {
        interval[end] = stringRange ? (input.disabled ? null : input.value) : (input.value.trim() || null);
        check.disabled = interval[end] == null;
        changed.add(prompt.name);
      }
      input.oninput = updateBound;
      check.setAttribute('aria-label', prompt.name+' include '+end+' bound');
      check.onchange = () => { interval[key] = check.checked; changed.add(prompt.name); };
      inclusive.append(check, 'Inclusive');
      row.append(label, inclusive);
      if (stringRange) {
        const openLabel = document.createElement('label');
        const open = document.createElement('input');
        open.type = 'checkbox';
        open.checked = input.disabled = interval[end] == null;
        open.setAttribute('aria-label', prompt.name+' unbounded '+end);
        open.onchange = () => { input.disabled = open.checked; updateBound(); };
        openLabel.append(open, 'Unbounded');
        row.append(openLabel);
      }
    }
    return row;
  }
  return {display, reset:() => changed.clear(), edits:() => Object.fromEntries([...values].filter(([name]) => changed.has(name)))};
}
