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
      group.append(legend);
      for (const interval of prompt.values) {
        const row = document.createElement('div');
        row.className = 'range-row';
        for (const end of ['lower','upper']) {
          const label = document.createElement('label');
          label.textContent = end === 'lower' ? 'Lower bound ' : 'Upper bound ';
          const input = document.createElement('input');
          input.type = prompt.type === 'Date' ? 'date' : prompt.type === 'DateTime' ? 'datetime-local' : 'text';
          if (prompt.type === 'Number') input.inputMode = 'decimal';
          if (input.type === 'datetime-local') input.step = '1';
          input.value = interval[end] ?? '';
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
        group.append(row);
      }
      form.append(group);
    }
  }
  return {display, reset:() => changed.clear(), edits:() => Object.fromEntries([...values].filter(([name]) => changed.has(name)))};
}
