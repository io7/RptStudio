'use strict';

function createPrintPreview(request, closeSnapshot) {
  const launch = document.createElement('button');
  launch.textContent = 'Print preview';
  launch.type = 'button';
  launch.disabled = true;
  let open;
  launch.onclick = () => {
    const dialog = document.createElement('dialog');
    dialog.className = 'print-preview';
    dialog.setAttribute('aria-label', 'Print preview');
    dialog.innerHTML = `<div class="print-toolbar">
      <button data-action="close">Return to design</button>
      <button data-action="previous">Previous page</button><span role="status" class="print-position"></span>
      <button data-action="next">Next page</button><button data-action="export">Save PDF…</button></div>
      <details class="print-data"><summary>Preview data</summary>
        <label>JSON preview data<textarea rows="3" spellcheck="false">[]</textarea></label>
        <button data-action="load">Open JSON…</button><button data-action="apply">Apply data</button>
        <button data-action="saved">Use saved rows</button><button data-action="sqlite">Refresh from SQLite…</button><button data-action="cancel" hidden>Cancel refresh</button>
        <details class="print-tables" hidden><summary>Report tables and links</summary><div aria-label="Saved tables, columns and links"></div></details>
      </details><details class="print-ranges" hidden><summary>Report parameters</summary><div class="range-fields"></div>
        <button data-action="apply-ranges">Apply parameters</button><button data-action="reset-ranges">Reset parameters</button>
      </details><div class="print-message" role="status"></div>
      <div class="print-sheet"><img hidden alt="Printed page"></div>
      <details class="print-text"><summary>Page text</summary><pre></pre></details>`;
    open = dialog;
    const item = selector => dialog.querySelector(selector);
    const button = name => item('[data-action="'+name+'"]');
    const previous = button('previous'), next = button('next'), save = button('export');
    const input = item('textarea'), message = item('.print-message'), position = item('.print-position');
    const image = item('img'), text = item('pre'), sheet = item('.print-sheet');
    const ranges = createRangeInputs(item('.print-ranges'));
    let page = 0, count = 0, busy = false, generation = 0;
    function state(value) {
      busy = value;
      previous.disabled = busy || page <= 1;
      next.disabled = busy || page >= count;
      save.disabled = busy || !page;
      button('apply').disabled = button('load').disabled = button('sqlite').disabled = button('saved').disabled = busy;
      for (const control of dialog.querySelectorAll('.print-ranges fieldset, .print-ranges button')) control.disabled = busy;
    }
    async function show(action, arg) {
      const current = ++generation;
      const loadingRows = action === 'sqlite' || action === 'saved';
      button('cancel').hidden = !loadingRows;
      input.readOnly = loadingRows;
      state(true);
      try {
        const result = await request(action, arg);
        if (!dialog.open || !result || current !== generation) return;
        if (typeof result.refreshedData === 'string') input.value = result.refreshedData;
        image.src = 'data:image/png;base64,'+result.image;
        page = result.number; count = result.count;
        position.textContent = image.alt = 'Page '+page+' of '+count;
        text.textContent = result.text;
        image.hidden = false; sheet.scrollTop = 0;
        if (Array.isArray(result.ranges)) ranges.display(result.ranges);
        if (result.warnings) {
          const count = result.savedRowCount;
          const loaded = Number.isInteger(count) ? ['Loaded '+count+' saved '+(count === 1 ? 'row.' : 'rows.')] : [];
          message.textContent = [...loaded,...result.warnings].join('\n');
        }
        if (typeof result.tableGuide === 'string') {
          item('.print-tables div').textContent = result.tableGuide;
          item('.print-tables').hidden = !result.tableGuide;
        }
      } catch (error) {
        if (dialog.open && current === generation) { message.textContent = error.message; if (!page) position.textContent = ''; }
      } finally {
        if (current === generation) { input.readOnly = false; button('cancel').hidden = true; state(false); }
      }
    }
    async function render(reset = false) {
      const invalid = dialog.querySelector('.range-fields input:invalid');
      if (reset !== true && invalid) { invalid.reportValidity(); return; }
      if (!page) position.textContent = 'Preparing preview…';
      await show('render', {data:input.value, ranges:ranges.edits()});
    }
    for (const action of ['sqlite','saved']) button(action).onclick = () => {
      const invalid = dialog.querySelector('.range-fields input:invalid');
      if (invalid) { invalid.reportValidity(); return; }
      return show(action, {data:input.value, ranges:ranges.edits()});
    };
    button('cancel').onclick = async () => {
      generation++;
      input.readOnly = false;
      button('cancel').hidden = true;
      try { await request('cancel'); message.textContent = 'Refresh cancelled.'; }
      finally { state(false); }
    };
    button('apply').onclick = button('apply-ranges').onclick = render;
    button('reset-ranges').onclick = () => { ranges.reset(); return render(true); };
    button('load').onclick = async () => {
      state(true);
      try {
        const data = await request('load');
        if (dialog.open && typeof data === 'string') { input.value = data; ranges.reset(); await render(true); }
      } catch (error) { if (dialog.open) message.textContent = error.message; }
      finally { state(false); }
    };
    previous.onclick = () => show('page',page-1);
    next.onclick = () => show('page',page+1);
    save.onclick = async () => {
      state(true);
      try { await request('export'); } catch (error) { message.textContent = error.message; }
      finally { state(false); }
    };
    button('close').onclick = () => dialog.close();
    dialog.onclose = () => { closeSnapshot(); dialog.remove(); open = undefined; launch.focus(); };
    document.body.append(dialog); dialog.showModal(); button('close').focus(); void render();
  };
  return layout => {
    if (!launch.isConnected) document.querySelector('.modes').append(launch);
    open?.close(); launch.disabled = !!layout.legacyArchive;
  };
}
