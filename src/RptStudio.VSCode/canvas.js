'use strict';

// The paper is laid out at 96 CSS pixels per inch. Native .rpt positions are in twips.
function movedBounds(original, start, endpoint, horizontalOnly, width, height, dx, dy) {
  function axis(key, size, end, endpointMax, reversed, limit, delta) {
    const position = start[key];
    const space = Math.floor(limit * 15);
    // An oversized drawing can still move while its origin lies on the paper.
    const extent = end != null && start[size] > space ? 1 : start[size];
    let min = 0, max = Math.max(position, Math.min(32767, space - extent));
    if (end != null) {
      const currentEnd = end + position - original[key] + (reversed ? -1 : 1) * (start[size] - original[size]);
      min = Math.max(0, position - currentEnd);
      max = Math.min(max, position + (endpointMax ?? 32767) - currentEnd);
    }
    const twips = Math.sign(delta) * Math.round(Math.abs(delta) * 15);
    return Math.max(min, Math.min(max, position + twips));
  }
  return {left:axis('left', 'width', endpoint?.x, endpoint?.maxX, endpoint?.reversedWidth, width, dx),
    top:horizontalOnly ? start.top : axis('top', 'height', endpoint?.y, endpoint?.maxY, endpoint?.reversedHeight, height, dy),
    width:start.width, height:start.height};
}

function captureControl(event, item, band, start) {
  // Let the canvas own this gesture. Moving focus through the inspector during a drag
  // can scroll a narrow webview out from under the pointer and release its capture.
  event.preventDefault();
  item.focus({preventScroll:true});
  item.setPointerCapture(event.pointerId);
  return {item, pointer:event.pointerId, x:event.clientX, y:event.clientY, start,
    scale:band.getBoundingClientRect().width / band.offsetWidth, width:band.offsetWidth,
    height:band.offsetHeight, moved:false};
}

function createGroupForm(toolbar, scroll, openForm, submit) {
  const open = document.createElement('button');
  open.type = 'button'; open.textContent = 'Insert group…';
  open.setAttribute('aria-controls', 'insert-group-form');
  toolbar.append(open);
  const form = document.createElement('form');
  form.id = 'insert-group-form'; form.className = 'report-tools group-form';
  form.setAttribute('aria-label', 'Insert group');
  form.innerHTML = `<label>Group by <select name="field" required></select></label>
    <label hidden>Interval <select name="interval"></select></label>
    <label>Order <select name="order"><option>Ascending</option><option>Descending</option></select></label>
    <label>Sum <select name="sum"></select></label>
    <button type="submit">Insert</button><button type="button">Cancel</button>`;
  scroll.before(form);
  const {field, interval, order, sum} = form.elements;
  let layout, scope;
  function showInterval() {
    interval.disabled = !layout.groupDateFields?.includes(field.value);
    interval.parentElement.hidden = interval.disabled;
  }
  field.onchange = showInterval;
  function close(restoreFocus) {
    form.hidden = true;
    open.setAttribute('aria-expanded', 'false');
    if (restoreFocus) open.focus();
  }
  close(false);
  open.onclick = () => {
    openForm();
    field.replaceChildren(...layout.groupFields.map(name => new Option(name, name)));
    interval.replaceChildren(...(layout.groupDateIntervals ?? []).map(name => new Option(name, name)));
    showInterval();
    sum.replaceChildren(new Option('None', ''), ...(layout.groupSumFields ?? []).map(name => new Option(name, name)));
    order.value = 'Ascending';
    form.hidden = false;
    open.setAttribute('aria-expanded', 'true');
    field.focus();
  };
  form.onsubmit = event => {
    event.preventDefault();
    if (!form.hidden && field.value) submit({scope, field:field.value, order:order.value,
      sumField:sum.value || undefined, interval:interval.disabled ? undefined : interval.value});
  };
  form.querySelector('[type=button]').onclick = () => close(true);
  form.onkeydown = event => {
    if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); close(true); }
  };
  return (current, id, preview) => {
    if (layout !== current || scope !== id || preview) close(false);
    layout = current; scope = id;
    open.disabled = !layout.groupFields?.length;
    open.title = open.disabled ? 'This report’s stored design does not support inserting a group.' :
      (layout.groups?.length ? 'Add a group inside the innermost group.' : 'Group by a database field or stored numeric formula.');
  };
}

function extendedFeatures(docs, isDiagonal, showScope) {
  const badge = document.createElement('details'), heading = document.createElement('summary');
  badge.className = 'extended-features';
  const warning = document.createElement('p'), list = document.createElement('ul');
  warning.textContent = 'SAP Crystal Reports can print these diagonal lines. Editing the report in SAP’s designer may straighten them.';
  badge.append(heading, warning, list);
  document.querySelector('.document-title').append(badge);
  badge.onkeydown = event => {
    if (event.key === 'Escape' && badge.open) {
      event.stopPropagation();
      badge.open = false;
      heading.focus();
    }
  };
  return () => {
    const items = [];
    for (const [id, doc] of docs) {
      const name = Array.from(document.getElementById('scope').options).find(o => o.value === id).text;
      for (const [index, section] of doc.sections.entries()) {
        for (const obj of section.objects) {
          if (!isDiagonal(obj)) continue;
          const li = document.createElement('li'), button = document.createElement('button');
          button.type = 'button';
          button.textContent = [name, section.name + ' (' + (index + 1) + ')', obj.name || 'Diagonal line'].join(' · ');
          button.disabled = !obj.id;
          button.onclick = () => { badge.open = false; heading.focus(); showScope(id, obj.id); };
          li.append(button);
          items.push(li);
        }
      }
    }
    heading.textContent = 'Extended features (' + items.length + ')';
    if (!items.length) badge.open = false;
    badge.hidden = items.length === 0;
    list.replaceChildren(...items);
  };
}

function createAuthoringCanvas({boundsOf, select, move, insert, insertGroup, deleteControl, properties, editText, editFormula, editSubreport, subreportLinks, formatCaption, navigateMenu, reportMenu,
  notify, isDiagonal, docs, showScope, requestMode, onFieldToolChange}) {
  const tools = document.createElement('div');
  tools.className = 'report-tools';
  tools.setAttribute('role', 'group');
  tools.setAttribute('aria-label', 'Report controls');
  const scroll = document.getElementById('scroll');
  scroll.before(tools);
  const picker = document.createElement('select');
  picker.setAttribute('aria-label', 'Field source');
  const subreportSource = document.createElement('select');
  subreportSource.setAttribute('aria-label', 'Subreport source');
  subreportSource.add(new Option('Existing report…', 'file'));
  subreportSource.add(new Option('New blank subreport', 'blank'));
  const subreportName = document.createElement('input');
  subreportName.type = 'text';
  subreportName.maxLength = 255;
  subreportName.placeholder = 'Automatic';
  subreportName.setAttribute('aria-label', 'Subreport name');
  const nameLabel = document.createElement('label');
  nameLabel.append('Name ', subreportName);
  subreportSource.onchange = () => { nameLabel.hidden = subreportSource.value !== 'blank'; };
  const menu = document.createElement('div');
  menu.className = 'control-context-menu';
  menu.hidden = true;
  menu.setAttribute('role', 'menu');
  const propertyButton = document.createElement('button');
  propertyButton.type = 'button';
  propertyButton.setAttribute('role', 'menuitem');
  const textButton = document.createElement('button');
  textButton.type = 'button';
  textButton.textContent = 'Edit Text Object';
  textButton.setAttribute('role', 'menuitem');
  const expertButton = document.createElement('button');
  expertButton.type = 'button';
  expertButton.setAttribute('role', 'menuitem');
  const subreportButton = document.createElement('button');
  subreportButton.type = 'button';
  subreportButton.textContent = 'Edit Subreport';
  subreportButton.setAttribute('role', 'menuitem');
  const linksButton = document.createElement('button');
  linksButton.type = 'button';
  linksButton.textContent = 'Change Subreport Links…';
  linksButton.setAttribute('role', 'menuitem');
  const formulaButton = document.createElement('button');
  formulaButton.type = 'button';
  formulaButton.textContent = 'Edit Formula…';
  formulaButton.setAttribute('role', 'menuitem');
  const deleteButton = document.createElement('button');
  deleteButton.type = 'button';
  deleteButton.textContent = 'Delete';
  deleteButton.setAttribute('role', 'menuitem');
  menu.append(formulaButton, textButton, subreportButton, propertyButton, expertButton, linksButton, deleteButton);
  const refreshReportMenu = reportMenu(menu, () => context?.node, hideMenu);
  menu.onkeydown = navigateMenu;
  document.body.append(menu);
  const buttons = new Map();
  const fragments = new WeakMap();
  let layout, scope, tool, context, drag, selectedBand = 0;

  let drawing;
  function cancelDrawing() {
    drawing?.guide.remove();
    drawing = undefined;
  }
  function syncFieldTool() {
    const selectedOption = picker.selectedOptions[0];
    const source = tool === 'Field' && selectedOption && !selectedOption.dataset.kind ? selectedOption.value : null;
    onFieldToolChange?.(source);
  }
  function choose(kind) {
    cancelDrawing();
    tool = kind;
    for (const [key, button] of buttons) button.setAttribute('aria-pressed', String(key === kind));
    picker.hidden = kind !== 'Field';
    subreportSource.hidden = kind !== 'Subreport';
    nameLabel.hidden = kind !== 'Subreport' || subreportSource.value !== 'blank';
    scroll.classList.toggle('placing-control', kind !== 'Select');
    syncFieldTool();
  }
  picker.addEventListener('change', syncFieldTool);
  for (const kind of ['Select','Text','Line','Diagonal','Box','Field','Picture','Subreport']) {
    const button = document.createElement('button');
    button.type = 'button';
    button.textContent = kind;
    button.onclick = () => choose(kind);
    button.onkeydown = event => {
      if (event.key === 'Enter' && kind === tool && kind !== 'Select') {
        event.preventDefault();
        place(selectedBand, 0, 0);
      }
    };
    buttons.set(kind, button);
    tools.append(button);
  }
  tools.append(picker, subreportSource, nameLabel);
  const resetGroupForm = createGroupForm(tools, scroll, () => choose('Select'), insertGroup);
  const showFeatures = extendedFeatures(docs, isDiagonal, showScope);
  const mode = document.createElement('select');
  mode.className = 'compatibility-mode';
  mode.setAttribute('aria-label', 'Compatibility mode');
  mode.title = 'Applies to all reports in VS Code. Extended mode allows diagonal lines. SAP’s designer may straighten them.';
  mode.add(new Option('SAP compatible', 'sap'));
  mode.add(new Option('Extended', 'extended'));
  tools.append(mode);
  mode.onchange = () => { mode.disabled = true; requestMode(mode.value === 'extended'); };
  const diagonal = buttons.get('Diagonal');
  diagonal.title = 'Draw from top left to bottom right in one section. SAP’s designer may straighten this line.';
  diagonal.hidden = true;

  function hideMenu() { menu.hidden = true; context = undefined; }
  function endDrag() {
    if (!drag) return;
    const {item, pointer} = drag;
    drag = undefined;
    for (const node of [item, ...(fragments.get(item) ?? [])]) node.style.transform = '';
    if (item.hasPointerCapture(pointer)) item.releasePointerCapture(pointer);
  }
  let previewMode = false;
  function showProperties(event, obj, node, index) {
    event.preventDefault();
    event.stopPropagation();
    selectedBand = index;
    endDrag();
    select(obj);
    context = {obj, node};
    propertyButton.textContent = formatCaption(obj);
    subreportButton.hidden = linksButton.hidden = !obj?.subreportId;
    expertButton.hidden = !obj?.hasChartExpert && !obj?.crossTab;
    expertButton.textContent = obj?.crossTab ? 'Cross-Tab Expert…' : 'Chart Expert…';
    formulaButton.hidden = previewMode || obj?.formulaOrdinal == null;
    textButton.hidden = previewMode || !obj?.editable || !['Text','Field heading'].includes(obj.kind);
    deleteButton.hidden = previewMode || !obj?.canDelete || !deleteControl;
    refreshReportMenu();
    menu.hidden = false;
    const bounds = node.getBoundingClientRect();
    const x = event.clientX || bounds.left, y = event.clientY || bounds.bottom;
    menu.style.left = Math.max(0, Math.min(x, innerWidth - menu.offsetWidth)) + 'px';
    menu.style.top = Math.max(0, Math.min(y, innerHeight - menu.offsetHeight)) + 'px';
    menu.querySelector('[role="menuitem"]:not([hidden])').focus();
  }
  function bindProperties(node, obj, index) {
    node.addEventListener('focus', () => { selectedBand = index; });
    node.oncontextmenu = event => showProperties(event, obj, node, index);
    node.addEventListener('keydown', event => {
      if (event.key === 'ContextMenu' || (event.shiftKey && event.key === 'F10')) showProperties(event, obj, node, index);
      else if (event.key === 'Delete' && !previewMode && obj?.canDelete && deleteControl && tool === 'Select') {
        event.preventDefault();
        deleteControl(obj);
      }
    });
  }
  function openProperties(action) {
    const opener = context;
    hideMenu();
    if (opener?.obj) properties(opener.obj, opener.node, action);
  }
  propertyButton.onclick = () => openProperties();
  expertButton.onclick = () => openProperties(context?.obj?.crossTab ? 'Cross-Tab Expert' : 'Chart Expert');
  // Edit Text Object edits the caption in place on the canvas. It opens no dialog.
  textButton.onclick = () => {
    const opener = context;
    hideMenu();
    choose('Select');
    if (!previewMode && opener?.obj?.editable && ['Text','Field heading'].includes(opener.obj.kind))
      editText?.(opener.obj, opener.node);
  };
  linksButton.onclick = () => {
    const opener = context;
    hideMenu();
    if (opener?.obj?.subreportId) subreportLinks(opener.obj, opener.node);
  };
  subreportButton.onclick = () => {
    const obj = context?.obj;
    hideMenu();
    if (obj?.subreportId) editSubreport(obj);
  };
  formulaButton.onclick = () => {
    const opener = context;
    hideMenu();
    if (!previewMode && opener?.obj?.formulaOrdinal != null) editFormula(opener.obj, opener.node);
  };
  deleteButton.onclick = () => {
    const obj = context?.obj;
    hideMenu();
    if (obj?.canDelete && deleteControl) deleteControl(obj);
  };
  document.addEventListener('pointerdown', event => { if (!menu.contains(event.target)) hideMenu(); }, true);
  menu.addEventListener('focusout', event => { if (!menu.contains(event.relatedTarget)) hideMenu(); });
  document.addEventListener('keydown', event => {
    if (event.key !== 'Escape') return;
    if (context) { const {node} = context; hideMenu(); node.focus(); }
    else if (drag) endDrag();
    else if (tool && tool !== 'Select') { choose('Select'); buttons.get('Select').focus(); }
    else return;
    event.preventDefault();
  });

  function place(index, x, y, size) {
    if (tools.hidden || tool === 'Select' || !layout.sections[index]?.canInsert) return;
    const slope = tool === 'Diagonal';
    const kind = slope ? 'Line' : tool, drawing = kind === 'Line' || kind === 'Box';
    const binding = kind === 'Field' ? picker.value : undefined;
    const bindingKind = kind === 'Field' ? picker.selectedOptions[0]?.dataset.kind : undefined;
    if (kind === 'Field' && !binding) return;
    const names = new Set(layout.sections.flatMap(s => s.objects.map(o => o.name.toLowerCase())));
    const pictureField = bindingKind === 'Database picture', prefix = pictureField ? 'DatabasePicture' : kind;
    let i = 1;
    while (names.has((prefix + i).toLowerCase())) i++;
    const left = Math.max(0, Math.min(32767, Math.round(x * 15)));
    const top = Math.max(0, Math.min(32767, Math.round(y * 15)));
    const width = slope ? size?.width ?? Math.max(1, Math.min(720, layout.widthTwips - left))
      : kind === 'Subreport' ? Math.max(1, Math.min(65535, layout.widthTwips - left))
      : kind === 'Picture' ? 0 : drawing ? 720 : 1440;
    const height = slope ? size?.height ?? Math.max(1, Math.min(360, layout.sections[index].heightTwips - top))
      : kind === 'Subreport' ? 600 : kind === 'Picture' ? 0 : pictureField ? 1440 : drawing ? (kind === 'Line' ? 0 : 360) : 240;
    const blank = kind === 'Subreport' && subreportSource.value === 'blank';
    const reportName = blank ? subreportName.value.trim() || undefined : undefined;
    choose('Select');
    insert({scope, section:index, kind, name:prefix + i, binding, bindingKind, createSubreport:blank || undefined, reportName,
      bounds:{left, top, width, height}});
  }

  return {
    setMode(extended) {
      mode.value = extended ? 'extended' : 'sap';
      mode.disabled = false;
      if (!extended && tool === 'Diagonal') choose('Select');
      diagonal.hidden = !extended;
    },
    context: bindProperties,
    fragments(item, parts) { fragments.set(item, parts); },
    databaseFields() {
      if (previewMode || tools.hidden || buttons.get('Field').disabled || !layout?.sections?.some(s => s.canInsert)) return [];
      return [...picker.options].filter(o => !o.dataset.kind).map(o => o.value);
    },
    selectDatabaseField(source) {
      if (previewMode || tools.hidden || buttons.get('Field').disabled || !layout?.sections?.some(s => s.canInsert)) return false;
      const option = [...picker.options].find(o => !o.dataset.kind && o.value === source);
      if (!option) return false;
      option.selected = true;
      choose('Field');
      picker.focus();
      return true;
    },
    selectRunningTotal(source) {
      if (previewMode || tools.hidden || buttons.get('Field').disabled) return false;
      const option = [...picker.options].find(o => o.dataset.kind === 'Running total' && o.value === source);
      if (!option) return false;
      option.selected = true;
      choose('Field');
      picker.focus();
      return true;
    },
    reset(current, id, preview) {
      endDrag(); hideMenu();
      showFeatures();
      const sameScope = layout != null && scope === id;
      if (sameScope && (current.subreports?.length ?? 0) > (layout.subreports?.length ?? 0)) subreportName.value = '';
      if (layout !== current || !sameScope) selectedBand = 0;
      layout = current; scope = id; previewMode = preview;
      const canInsert = layout.sections.some(s => s.canInsert);
      tools.hidden = preview || (!canInsert && !layout.groupFields?.length);
      resetGroupForm(current, id, preview);
      const previous = sameScope ? picker.selectedOptions[0] : undefined;
      picker.replaceChildren();
      const categories = new Map();
      function addOption(kind, source) {
        const label = kind ?? 'Database';
        if (!categories.has(label)) {
          const category = document.createElement('optgroup');
          category.label = label;
          categories.set(label, category);
          picker.append(category);
        }
        const option = new Option(source, source);
        if (kind) option.dataset.kind = kind;
        categories.get(label).append(option);
        if (previous?.value === source && previous.dataset.kind === kind) option.selected = true;
      }
      const fields = layout.databaseFields ?? [];
      for (const source of fields) addOption(undefined, source);
      for (const field of layout.reportFields ?? []) addOption(field.kind, field.source);
      buttons.get('Subreport').disabled = Boolean(id) || !canInsert;
      buttons.get('Subreport').title = id ? 'Crystal subreports cannot contain another subreport' : 'Create a blank subreport or import a local Crystal report';
      buttons.get('Field').disabled = !canInsert || !picker.options.length;
      choose('Select');
    },
    band(node, index, heading) {
      heading.addEventListener('focus', () => { selectedBand = index; });
      if (tools.hidden || !layout.sections[index].canInsert) return;
      node.tabIndex = 0;
      node.setAttribute('aria-label', layout.sections[index].name + ' section');
      node.onfocus = () => { selectedBand = index; };
      node.addEventListener('pointerdown', event => {
        if (tool !== 'Diagonal' || !event.isPrimary || event.button !== 0) return;
        event.preventDefault();
        node.setPointerCapture(event.pointerId);
        const rect = node.getBoundingClientRect(), scale = rect.width / node.offsetWidth;
        const x = (event.clientX - rect.left) / scale, y = (event.clientY - rect.top) / scale;
        const guide = document.createElement('span');
        guide.className = 'diagonal-guide';
        guide.style.left = x + 'px'; guide.style.top = y + 'px';
        node.append(guide);
        drawing = {node, guide, rect, scale, x, y, pointer:event.pointerId};
      }, true);
      function trackLine(event) {
        if (drawing?.node !== node || drawing.pointer !== event.pointerId) return;
        const {rect, scale, x, y, guide} = drawing;
        const dx = (event.clientX - rect.left) / scale - x, dy = (event.clientY - rect.top) / scale - y;
        if (Math.max(Math.abs(dx), Math.abs(dy)) < 4) { guide.style.width = '0'; return; }
        guide.style.width = Math.hypot(dx, dy) + 'px';
        guide.style.transform = 'rotate(' + Math.atan2(dy, dx) + 'rad)';
        return {width:Math.round(dx * 15), height:Math.round(dy * 15)};
      }
      node.addEventListener('pointermove', trackLine);
      node.addEventListener('lostpointercapture', () => { if (drawing?.node === node) cancelDrawing(); });
      node.addEventListener('pointerup', event => {
        if (drawing?.node !== node || drawing.pointer !== event.pointerId) return;
        const {x, y} = drawing, size = trackLine(event);
        cancelDrawing();
        if (size && (size.width <= 0 || size.height <= 0)) {
          choose('Select');
          notify('Draw the line from top left to bottom right. Upward diagonals are not supported.', true);
        } else if (size && Math.round(y * 15) + size.height > layout.sections[index].heightTwips) {
          choose('Select');
          notify('Keep both ends of the diagonal in the same section.', true);
        } else place(index, x, y, size);
      });
      node.addEventListener('click', event => {
        if (tool === 'Select' || event.button !== 0) return;
        event.preventDefault(); event.stopPropagation();
        const rect = node.getBoundingClientRect(), scale = rect.width / node.offsetWidth;
        place(index, (event.clientX - rect.left) / scale, (event.clientY - rect.top) / scale);
      }, true);
      node.addEventListener('keydown', event => {
        if (event.key === 'Enter' && tool !== 'Select') { event.preventDefault(); place(index, 0, 0); }
      });
    },
    object(item, outline, obj, band, index) {
      if (tools.hidden) return;
      if (!obj.canSetBounds) return;
      item.addEventListener('pointerdown', event => {
        if (!event.isPrimary || event.button !== 0 || tool !== 'Select') return;
        drag = captureControl(event, item, band, boundsOf(obj));
      });
      function track(event) {
        if (drag?.item !== item || drag.pointer !== event.pointerId) return;
        const dx = event.clientX - drag.x, dy = obj.verticalBoundsReadOnly ? 0 : event.clientY - drag.y;
        if (!drag.moved && Math.abs(dx) < 4 && Math.abs(dy) < 4) return;
        drag.moved = true;
        drag.next = movedBounds(obj.bounds, drag.start, obj.endpoint, obj.verticalBoundsReadOnly,
          drag.width, drag.height, dx / drag.scale, dy / drag.scale);
        const transform = 'translate(' + (drag.next.left - drag.start.left) / 15 + 'px,' + (drag.next.top - drag.start.top) / 15 + 'px)';
        for (const node of [item, ...(fragments.get(item) ?? [])]) node.style.transform = transform;
      }
      item.onpointermove = track;
      item.onpointerup = event => {
        if (drag?.item !== item || drag.pointer !== event.pointerId) return;
        track(event);
        const {next, start} = drag;
        endDrag();
        if (next && (next.left !== start.left || next.top !== start.top)) move(obj, next);
      };
      item.onlostpointercapture = item.onpointercancel = event => { if (drag?.pointer === event.pointerId) endDrag(); };
    }
  };
}

if (typeof module !== 'undefined') module.exports = {movedBounds, captureControl, createAuthoringCanvas};
