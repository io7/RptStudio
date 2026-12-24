'use strict';

// The pages of a print job, as the engine reads them: "" for every page, otherwise "2-4,7".
function checkPages(text, count) {
  const list = text.trim();
  if (!list) return '';
  for (const part of list.split(',')) {
    const match = /^\s*(\d{1,9})\s*(?:-\s*(\d{1,9})\s*)?$/.exec(part);
    const first = Number(match?.[1]), last = Number(match?.[2] ?? match?.[1]);
    if (!match || first < 1 || last < first || last > count)
      throw new Error(count === 1 ? 'The report has one page. Leave Pages empty.' : 'Enter pages from 1 to '+count+', for example 1-2 or 1,'+count+'.');
  }
  return list;
}

// VS Code has no print dialog of its own. This one lists the printers of the computer where the extension runs,
// which is the remote computer in a remote window. It resolves with nothing when the user cancels.
async function choosePrintSettings(parent, readPrinters, count) {
  const {names, default:standard} = await readPrinters();
  if (!parent.open) return;
  if (!names.length)
    throw new Error('No printer is set up on this computer. Nothing was printed. You can choose Save PDF… and print the file from another program or computer.');
  const dialog = document.createElement('dialog');
  dialog.className = 'print-settings';
  dialog.setAttribute('aria-label','Print');
  dialog.innerHTML = `<form method="dialog"><h2>Print</h2>
    <label>Printer<select name="printer" required></select></label>
    <label>Pages<input name="pages" autocomplete="off" spellcheck="false"></label>
    <label>Copies<input name="copies" type="number" min="1" max="999" step="1" value="1" required></label>
    <fieldset><legend>Size</legend>
      <label><input type="radio" name="size" value="actual" checked> Actual size, on the report's paper</label>
      <label><input type="radio" name="size" value="fit"> Fit to page, on the printer's paper</label></fieldset>
    <div role="alert"></div>
    <footer><button type="submit">Print</button><button type="button">Cancel</button></footer></form>`;
  const form = dialog.querySelector('form'), {printer, pages, copies} = form.elements;
  for (const name of names) printer.add(new Option(name, name, name === standard, name === standard));
  // Without a system default the user chooses. The first name in a list is no choice.
  if (!standard && names.length > 1) {
    printer.add(new Option('Choose a printer', ''), 0);
    printer.selectedIndex = 0;
  }
  pages.placeholder = count === 1 ? 'All (1 page)' : 'All ('+count+' pages), or for example 1-2';
  return new Promise(resolve => {
    let chosen;
    form.onsubmit = event => {
      event.preventDefault();
      try {
        chosen = {printer:printer.value, pages:checkPages(pages.value,count), copies:copies.valueAsNumber, fitToPage:form.elements.size.value === 'fit'};
        dialog.close();
      } catch (error) {
        form.querySelector('[role=alert]').textContent = error.message;
        pages.focus(); pages.select();
      }
    };
    form.querySelector('button[type=button]').onclick = () => dialog.close();
    dialog.onclose = () => { dialog.remove(); resolve(chosen); };
    parent.append(dialog);
    dialog.showModal();
    printer.focus();
  });
}

if (typeof module !== 'undefined') module.exports = {checkPages};
