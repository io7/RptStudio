'use strict';

function createPrintPreview(request, closeSnapshot) {
  const launch = document.createElement('button');
  launch.textContent = 'Print preview';
  launch.type = 'button';
  launch.disabled = true;
  let open;
  launch.onclick = () => {
    if (open?.open) return;
    // A dialog closes synchronously, but dispatches close in a later frame.
    // Release its snapshot before rendering the next one.
    if (open) closeSnapshot();
    const dialog = document.createElement('dialog');
    dialog.className = 'print-preview';
    dialog.setAttribute('aria-label', 'Print preview');
    dialog.innerHTML = `<div class="print-toolbar">
      <button data-action="close">Return to design</button>
      <button data-action="previous">Previous page</button><span role="status" class="print-position"></span>
      <button data-action="next">Next page</button><button data-action="print">Print…</button><button data-action="export">Save PDF…</button>
      <button data-action="cancel-print" hidden>Cancel printing</button></div>
      <details class="print-data"><summary>Preview data</summary>
        <label>JSON preview data<textarea rows="3" spellcheck="false">[]</textarea></label>
        <button data-action="load">Open JSON…</button><button data-action="apply">Apply data</button>
        <button data-action="saved">Use saved rows</button><button data-action="sqlite">Refresh from SQLite…</button><button data-action="sqlserver">Refresh from SQL Server…</button>
        <button data-action="cancel" hidden>Cancel refresh</button>
        <details class="print-tables" hidden><summary>Report tables and links</summary><div aria-label="Saved tables, columns and links"></div></details>
      </details><details class="print-ranges" hidden><summary>Report parameters</summary><div class="range-fields"></div>
        <button data-action="apply-ranges">Apply parameters</button><button data-action="reset-ranges">Reset parameters</button>
      </details><div class="print-message" role="status"></div>
      <div class="print-sheet"><div class="print-paper" role="tabpanel" aria-label="Main report"><img hidden alt="Printed page"><div class="print-links"></div></div></div>
      <div class="print-tab-bar" hidden><div role="tablist" aria-label="Report previews"></div>
        <button data-action="close-tab">Close subreport</button></div>
      <details class="print-text"><summary>Page text</summary><pre></pre></details>`;
    open = dialog;
    const item = selector => dialog.querySelector(selector);
    const button = name => item('[data-action="'+name+'"]');
    const previous = button('previous'), next = button('next'), save = button('export'), print = button('print');
    const input = item('textarea'), message = item('.print-message'), position = item('.print-position');
    const image = item('img'), text = item('pre'), sheet = item('.print-sheet');
    const ranges = createRangeInputs(item('.print-ranges'));
    let page = 0, count = 0, busy = false, printing = false, generation = 0, refreshError;
    function showMessage(note = '') {
      message.textContent = refreshError
        ? ['Refresh failed. Refresh the main report before printing or saving a PDF.',refreshError,note].filter(Boolean).join('\n')
        : note;
    }
    function refreshFailed(error) {
      if (page) refreshError = error.message;
      showMessage(page ? '' : error.message);
    }
    function navigation(result) {
      const bar = item('.print-tab-bar'), list = item('[role="tablist"]'), paper = item('.print-paper');
      const main = result.activeTab === 'main';
      dialog.classList.toggle('print-child', !main);
      list.replaceChildren();
      for (const tab of result.tabs) {
        const selected = tab.id === result.activeTab;
        const b = document.createElement('button');
        b.type = 'button'; b.setAttribute('role','tab'); b.textContent = tab.caption || 'Subreport';
        b.setAttribute('aria-selected',String(selected)); b.tabIndex = selected ? 0 : -1;
        b.onclick = () => show('tab',tab.id);
        b.onkeydown = event => {
          const items = [...list.children], i = items.indexOf(b);
          const index = {ArrowLeft:(i+items.length-1)%items.length,ArrowRight:(i+1)%items.length,Home:0,End:items.length-1}[event.key];
          if (index !== undefined) { event.preventDefault(); items[index].click(); }
        };
        if (selected) paper.setAttribute('aria-label',b.textContent);
        list.append(b);
      }
      bar.hidden = result.tabs.length < 2;
      button('close-tab').hidden = main;
      const links = item('.print-links');
      links.replaceChildren();
      for (const link of result.links) {
        const b = document.createElement('button');
        b.type = 'button'; b.className = 'print-subreport-link';
        b.title = 'Open subreport '+(link.caption || 'Subreport');
        b.setAttribute('aria-label',b.title);
        Object.assign(b.style,{left:(link.x*100)+'%',top:(link.y*100)+'%',width:(link.width*100)+'%',height:(link.height*100)+'%'});
        b.onclick = () => show('drill',link.index);
        links.append(b);
      }
    }
    function state(value) {
      busy = value;
      previous.disabled = busy || page <= 1;
      next.disabled = busy || page >= count;
      save.disabled = print.disabled = busy || !page || !!refreshError;
      if (page) position.textContent = image.alt = (refreshError ? 'Previous preview · ' : '')+'Page '+page+' of '+count;
      button('close').disabled = printing;
      button('apply').disabled = button('load').disabled = button('sqlite').disabled = button('sqlserver').disabled = button('saved').disabled = busy;
      for (const control of dialog.querySelectorAll('.print-tab-bar button, .print-links button, .print-ranges fieldset, .print-ranges button')) control.disabled = busy;
    }
    async function show(action, arg) {
      const current = ++generation;
      const paging = action === 'page' && (document.activeElement === previous || document.activeElement === next)
        ? document.activeElement : null;
      const loadingRows = action === 'sqlite' || action === 'sqlserver' || action === 'saved';
      button('cancel').hidden = !loadingRows;
      input.readOnly = loadingRows;
      state(true);
      try {
        const result = await request(action, arg);
        if (!dialog.open || !result || current !== generation) return;
        if (loadingRows) {
          button('cancel').hidden = true;
          await request('accept-refresh', result.refreshId);
          if (!dialog.open || current !== generation) return;
        }
        refreshError = result.refreshError;
        if (typeof result.refreshedData === 'string') input.value = result.refreshedData;
        image.src = 'data:image/png;base64,'+result.image;
        page = result.number; count = result.count;
        text.textContent = result.text;
        image.hidden = false; sheet.scrollTop = 0;
        navigation(result);
        if (Array.isArray(result.ranges)) ranges.display(result.ranges);
        if (result.warnings) {
          const loaded = result.savedRowsMessage ? [result.savedRowsMessage] : [];
          showMessage([...loaded,...result.warnings].join('\n'));
        }
        if (typeof result.tableGuide === 'string') {
          item('.print-tables div').textContent = result.tableGuide;
          item('.print-tables').hidden = !result.tableGuide;
        }
        return true;
      } catch (error) {
        if (dialog.open && current === generation) {
          if (loadingRows || action === 'render') refreshFailed(error);
          else showMessage(error.message);
          if (!page) {
            position.textContent = '';
            const dataPanel = item('.print-data');
            if (error.message.startsWith('Missing parameter values.') && !dataPanel.open) {
              dataPanel.open = true;
              if (input.value.trim() === '[]') input.value = JSON.stringify({rows: [], parameters: {}}, null, 2);
              input.focus();
            }
          }
        }
      } finally {
        if (current === generation) {
          input.readOnly = false; button('cancel').hidden = true; state(false);
          // Disabling the active button while the worker loads a page can drop focus.
          // Keep the direction until the edge, unless the user moved to another control.
          if (paging && dialog.open && document.hasFocus() &&
              (document.activeElement === document.body || document.activeElement === paging)) {
            const opposite = paging === next ? previous : next;
            (paging.disabled ? opposite : paging).focus();
          }
          if (['drill','tab','close-tab'].includes(action))
            (item('.print-tab-bar:not([hidden]) [aria-selected="true"]') ?? item('.print-subreport-link'))?.focus();
        }
      }
    }
    async function render(reset = false) {
      const invalid = dialog.querySelector('.range-fields input:invalid');
      if (!reset && invalid) { invalid.reportValidity(); return; }
      if (!page) position.textContent = 'Preparing preview…';
      // Keep the displayed edits active if the replacement data fails to render.
      const rendered = await show('render', {data:input.value, ranges:reset ? {} : ranges.edits()});
      if (reset && rendered) ranges.reset();
    }
    for (const action of ['sqlite','sqlserver','saved']) button(action).onclick = () => {
      const invalid = dialog.querySelector('.range-fields input:invalid');
      if (invalid) { invalid.reportValidity(); return; }
      return show(action, {data:input.value, ranges:ranges.edits()});
    };
    button('cancel').onclick = async () => {
      generation++;
      input.readOnly = false;
      button('cancel').hidden = true;
      try {
        refreshError = await request('cancel');
        showMessage('Refresh cancelled.');
      }
      finally { state(false); }
    };
    button('apply').onclick = button('apply-ranges').onclick = () => render();
    button('reset-ranges').onclick = () => render(true);
    button('load').onclick = async () => {
      state(true);
      try {
        const data = await request('load');
        if (dialog.open && typeof data === 'string') { input.value = data; await render(true); }
      } catch (error) { if (dialog.open) refreshFailed(error); }
      finally { state(false); }
    };
    button('close-tab').onclick = () => show('close-tab');
    previous.onclick = () => show('page',page-1);
    next.onclick = () => show('page',page+1);
    save.onclick = async () => {
      state(true);
      try { await request('export'); } catch (error) { showMessage(error.message); }
      finally { state(false); }
    };
    async function sendToPrinter() {
      const settings = await choosePrintSettings(dialog, () => request('printers'), count);
      if (!dialog.open || !settings) return;
      printing = true; state(true);
      const stop = button('cancel-print');
      stop.hidden = false; stop.disabled = false; stop.focus();
      showMessage('Printing on '+settings.printer+'…');
      let failed = true;
      try {
        const outcome = await request('print-job',settings);
        if (!outcome) return;
        failed = outcome.state === 'problem';
        showMessage(outcome.message);
      } catch (error) { showMessage(error.message); }
      finally {
        printing = false; stop.hidden = true; state(false);
        // After a failure the PDF is the next step.
        if (dialog.open) (failed ? save : print).focus();
      }
    }
    print.onclick = async () => {
      print.disabled = true;
      try { await sendToPrinter(); }
      catch (error) { if (dialog.open) { showMessage(error.message); state(busy); save.focus(); } }
      finally { if (dialog.open) state(busy); }
    };
    button('cancel-print').onclick = event => {
      event.currentTarget.disabled = true;
      showMessage('Cancelling the print job…');
      void request('cancel-print');
    };
    // Escape must not hide a job that is on its way to the printer.
    dialog.oncancel = event => { if (printing) event.preventDefault(); };
    button('close').onclick = () => dialog.close();
    dialog.onclose = () => {
      dialog.remove();
      if (open !== dialog) return;
      closeSnapshot();
      open = undefined;
      // The user may already have moved to a control or opened its menu
      // between close() and this event. Keep that selection.
      if (document.activeElement === document.body) launch.focus();
    };
    document.body.append(dialog); dialog.showModal(); button('close').focus(); void render();
  };
  return layout => {
    if (!launch.isConnected) document.querySelector('.modes').append(launch);
    open?.close(); launch.disabled = !!layout.legacyArchive;
  };
}
