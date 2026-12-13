let reportMenuId = 0;

// commands: [{label, available(), open()}]. The Report item shows when one of its commands is available.
export function attachReportMenu(menu, commands) {
  const item = document.createElement("button");
  item.type = "button";
  item.textContent = "Report";
  item.setAttribute("aria-label", "Report");
  item.className = "report-menu-button";
  item.setAttribute("role", "menuitem");
  item.setAttribute("aria-haspopup", "menu");
  const panel = document.createElement("div");
  panel.className = "report-submenu";
  panel.id = "print-settings-menu-" + ++reportMenuId;
  item.setAttribute("aria-controls", panel.id);
  item.setAttribute("aria-owns", panel.id);
  panel.setAttribute("role", "menu");
  panel.setAttribute("aria-label", "Report");
  const buttons = commands.map(({label, open}) => {
    const command = document.createElement("button");
    command.type = "button";
    command.textContent = label;
    command.setAttribute("role", "menuitem");
    command.onclick = open;
    return command;
  });
  panel.append(...buttons);
  menu.append(item, panel);
  const shown = () => buttons.filter(button => !button.hidden);

  function collapse() {
    panel.hidden = true;
    item.setAttribute("aria-expanded", "false");
  }
  function expand(focus) {
    if (item.hidden) return;
    panel.hidden = false;
    item.setAttribute("aria-expanded", "true");
    const rect = item.getBoundingClientRect();
    const width = panel.offsetWidth, height = panel.offsetHeight;
    let left = rect.right, top = rect.top;
    if (left + width > innerWidth) {
      if (rect.left >= width) left = rect.left - width;
      else {
        // On a narrow screen, opening on hover must leave Report under the pointer.
        left = rect.left;
        top = innerHeight - rect.bottom >= height || innerHeight - rect.bottom >= rect.top
          ? rect.bottom : rect.top - height;
      }
    }
    panel.style.left = Math.max(0, Math.min(innerWidth - width, left)) + "px";
    panel.style.top = Math.max(0, Math.min(innerHeight - height, top)) + "px";
    if (focus) shown()[0]?.focus();
  }
  item.onclick = () => expand(true);
  item.onpointerenter = e => { if (e.pointerType === "mouse") expand(false); };
  item.onkeydown = e => {
    if (e.key === "ArrowRight") { e.preventDefault(); e.stopPropagation(); expand(true); }
  };
  panel.onkeydown = e => {
    const items = shown(), i = items.indexOf(document.activeElement);
    const next = {ArrowDown: (i + 1) % items.length, ArrowUp: (i + items.length - 1) % items.length, Home: 0, End: items.length - 1}[e.key];
    if (e.key === "Escape" || e.key === "ArrowLeft") {
      e.preventDefault(); e.stopPropagation(); collapse(); item.focus();
    } else if (next != null && items.length) {
      e.preventDefault(); e.stopPropagation(); items[next].focus();
    }
  };
  // Crossing the menu padding on the way to a command must not close it.
  // A stationary pointer can also receive pointerover when a keyboard menu appears.
  menu.addEventListener("focusin", e => { if (e.target !== item && !panel.contains(e.target)) collapse(); });
  return () => {
    collapse();
    commands.forEach(({available}, index) => { buttons[index].hidden = !available(); });
    item.hidden = !shown().length;
  };
}

export function showPrintDateAndTime(setting, save, restoreFocus) {
  const dialog = document.createElement("dialog");
  dialog.className = "format-dialog print-date-and-time";
  dialog.setAttribute("aria-labelledby", "print-date-title");
  dialog.innerHTML = `<header><h2 id="print-date-title">Set Print Date and Time</h2></header>
    <form><fieldset aria-label="Print date and time">
      <label><input type="radio" name="print-clock" value="current"> Today's Date and Time</label>
      <label><input type="radio" name="print-clock" value="other"> Other</label>
      <div class="print-date-fields">
        <label>Date <input type="date" name="date" min="1601-01-01" max="9999-12-31" required></label>
        <label>Time <input type="time" name="time" step="1" required></label>
      </div>
    </fieldset><footer><span role="alert"></span><button type="submit" class="primary">OK</button>
      <button type="button">Cancel</button></footer></form>`;
  const form = dialog.querySelector("form"), fields = form.elements;
  const [today, other] = fields.namedItem("print-clock");
  const date = fields.namedItem("date"), time = fields.namedItem("time"), status = dialog.querySelector('[role="alert"]');
  const now = new Date(), pad = n => String(n).padStart(2, "0");
  date.value = setting.current ? [now.getFullYear(), pad(now.getMonth()+1), pad(now.getDate())].join("-") : setting.date ?? "";
  time.value = setting.current ? [now.getHours(), now.getMinutes(), now.getSeconds()].map(pad).join(":") : setting.time ?? "";
  today.checked = setting.current;
  other.checked = !setting.current;
  const toggle = () => { date.disabled = time.disabled = today.checked; status.textContent = ""; };
  today.onchange = other.onchange = toggle;
  toggle();
  let saving = false;
  form.onsubmit = async e => {
    e.preventDefault();
    if (saving) return;
    const value = today.checked ? {current:true} : {current:false, date:date.value, time:time.value.length === 5 ? time.value + ":00" : time.value};
    if (value.current === setting.current && (value.current || (value.date === setting.date && value.time === setting.time))) {
      dialog.close(); return;
    }
    saving = true;
    form.inert = true;
    let failure;
    try { await save(value); dialog.close(); }
    catch (error) { failure = error.message; }
    finally {
      saving = false;
      form.inert = false;
      if (dialog.open) {
        (other.checked ? date : today).focus();
        if (failure) status.textContent = failure;
      }
    }
  };
  form.querySelector('button[type="button"]').onclick = () => dialog.close();
  dialog.oncancel = e => { if (saving) e.preventDefault(); };
  dialog.onclose = () => { dialog.remove(); restoreFocus(); };
  document.body.append(dialog);
  dialog.showModal();
  (today.checked ? today : other).focus();
}
