import {createFormulaComponents} from "./formula-components.js";

// Object Properties shares one draft across all tabs. A nested formula dialog edits that draft.
export function showFormatEditor(model, check, apply, restoreFocus, readOnly = false, initialSection, expertTitle, vocabulary, references) {
  const node = (tag, text, cls) => {
    const item = document.createElement(tag);
    if (cls) item.className = cls;
    if (text != null) item.textContent = text;
    return item;
  };
  const button = (text, action, cls) => {
    const b = node("button", text, cls);
    b.type = "button"; b.onclick = action; return b;
  };
  // The browser dispatches close after focus can already have moved to a new menu
  // or dialog. Leave an explicit navigation intact while restoring the usual opener.
  function returnFocus(closed, previous, restore) {
    const focused = document.activeElement;
    closed.remove();
    if (focused === previous || focused === document.body || !focused?.isConnected) restore();
  }
  const previous = document.activeElement;
  const dialog = node("dialog", null, "format-dialog");
  dialog.setAttribute("aria-labelledby", "format-title");
  const sections = model.sections;
  const fullFormatEditor = !sections && !expertTitle && initialSection == null;
  const heading = node("h2", sections ? "Section Expert" : expertTitle ?? "Format Editor");
  heading.id = "format-title";
  const header = node("header");
  header.append(heading);
  if (!sections) header.append(node("span", model.name, "format-object"));
  const NUMBER_SYSTEM_ID = "system";
  const NUMBER_CUSTOM_ID = "custom";
  const NUMBER_CUSTOM_LABEL = "Custom Style";
  const NUMBER_FORMULA_WARNING_TITLE = "Warning!";
  const NUMBER_FORMULA_WARNING_MESSAGE = "A new format without formulas was selected.  This will delete your previous formulas.";

  function formatNumberSampleValue(zero, negative, thousands, leadingZero, decimals, rounding, thousandsSymbol, decimalSymbol, currencySymbolType = "0", currencySymbol = "", currencyPosition = "0", reverseSign = false, zeroValueString = null) {
    const clampedDecimals = Math.max(0, Math.min(10, decimals));
    const roundPlaces = 11 - rounding;
    const effectiveRound = Math.min(clampedDecimals, roundPlaces);
    let integer, fraction, isZero = false;
    if (effectiveRound >= 0) {
      if (effectiveRound === 0) {
        integer = "55556";
        fraction = "0".repeat(clampedDecimals);
      } else {
        integer = "55555";
        fraction = "5".repeat(effectiveRound - 1) + "6" + "0".repeat(clampedDecimals - effectiveRound);
      }
    } else {
      const rounded = {1: "55560", 2: "55600", 3: "56000", 4: "60000", 5: "100000"}[-effectiveRound];
      integer = rounded ?? "0";
      isZero = integer === "0";
      fraction = "0".repeat(clampedDecimals);
    }
    const hasSymbol = (currencySymbolType === "1" || currencySymbolType === "2") && Boolean(currencySymbol);
    const leading = currencyPosition !== "2" && currencyPosition !== "3";
    const signOutside = currencyPosition === "1" || currencyPosition === "3";
    const withSymbol = s => leading ? currencySymbol + s : s + currencySymbol;
    if (isZero) {
      if (zero) return "";
      if (zeroValueString != null && zeroValueString !== "<Default Format>")
        return hasSymbol ? withSymbol(zeroValueString) : zeroValueString;
    }
    if (isZero && !leadingZero && clampedDecimals > 0) integer = "";
    else if (thousands && thousandsSymbol && integer.length > 3) {
      let grouped = "";
      let first = integer.length % 3 || 3;
      grouped = integer.slice(0, first);
      for (let i = first; i < integer.length; i += 3) grouped += thousandsSymbol + integer.slice(i, i + 3);
      integer = grouped;
    }
    const body = clampedDecimals > 0 ? integer + decimalSymbol + fraction : integer;
    if (isZero || reverseSign) return hasSymbol ? withSymbol(body) : body;
    const inner = hasSymbol && signOutside ? withSymbol(body) : body;
    const signed = negative === "0" ? inner
      : negative === "2" ? inner + "-"
      : negative === "3" ? "(" + inner + ")"
      : "-" + inner;
    return hasSymbol && !signOutside ? withSymbol(signed) : signed;
  }

  function formatNumberSample(useSystemDefaults, customProps, targetEdits) {
    const byKey = new Map(customProps.map(p => [p.key, p]));
    let anyMixed = false;
    const effective = key => {
      const prop = byKey.get(key);
      if (!prop) return null;
      const val = targetEdits.get(prop.key)?.value ?? (prop.mixed ? null : prop.value);
      if (val == null && prop.mixed) anyMixed = true;
      return val;
    };
    const currencySymbolType = effective("CurrencySymbolType");
    const currencySymbol = currencySymbolType === "1" || currencySymbolType === "2" ? effective("CurrencySymbol") : "";
    if (useSystemDefaults) {
      if (anyMixed) return "Multiple values";
      return formatNumberSampleValue(false, "1", true, true, 2, 9, ",", ".", currencySymbolType ?? "0", currencySymbol ?? "", "1");
    }
    const currencyPosition = currencySymbolType === "1" || currencySymbolType === "2" ? effective("CurrencyPosition") : "0";
    const zero = effective("Zero");
    const negative = effective("Negative");
    const thousands = effective("Thousands");
    const leadingZero = effective("LeadingZero");
    const decStr = effective("DecimalPlaces");
    const rndStr = effective("Rounding");
    const thousandsSymbol = effective("ThousandsSymbol");
    const decimalSymbol = effective("DecimalSymbol");
    const reverseSign = effective("DisplayReverseSign");
    const zeroValueString = effective("ZeroValueString");
    if (anyMixed) return "Multiple values";
    const parsedDec = Number.parseInt(decStr ?? "", 10);
    const decimals = Number.isInteger(parsedDec) ? parsedDec : 2;
    const parsedRnd = Number.parseInt(rndStr ?? "", 10);
    const rounding = Number.isInteger(parsedRnd) ? parsedRnd : 11 - decimals;
    return formatNumberSampleValue(zero === "true", negative ?? "1", thousands !== "false", leadingZero !== "false",
      decimals, rounding, thousandsSymbol ?? ",", decimalSymbol ?? ".", currencySymbolType ?? "0", currencySymbol ?? "", currencyPosition ?? "0",
      reverseSign === "true", zeroValueString);
  }

  function classifyNumberStyle(presets, systemDefaults, customProps, targetEdits) {
    if (customProps.some(p => p.resultType && (targetEdits.get(p.key)?.formula ?? p.formula)?.trim()))
      return NUMBER_CUSTOM_ID;
    const effective = prop => prop ? (targetEdits.get(prop.key)?.value ?? (prop.mixed ? null : prop.value)) : null;
    if (systemDefaults) {
      const sys = effective(systemDefaults);
      if (sys == null) return "";
      if (sys === "true") return NUMBER_SYSTEM_ID;
    }
    const byKey = new Map(customProps.map(p => [p.key, p]));
    let anyMixed = false;
    const read = key => {
      const prop = byKey.get(key);
      if (!prop) return null;
      const val = effective(prop);
      if (val == null && prop.mixed) anyMixed = true;
      return val;
    };
    const zero = read("Zero");
    const negative = read("Negative");
    const thousands = read("Thousands");
    const leadingZero = read("LeadingZero");
    const decimals = read("DecimalPlaces");
    const rounding = read("Rounding");
    const thousandsSymbol = read("ThousandsSymbol");
    const decimalSymbol = read("DecimalSymbol");
    const reverseSign = read("DisplayReverseSign");
    const zeroValueString = read("ZeroValueString");
    if (anyMixed) return "";
    if ((zero != null && zero !== "false") || (leadingZero != null && leadingZero !== "true") ||
        (thousandsSymbol != null && thousandsSymbol !== ",") || (decimalSymbol != null && decimalSymbol !== ".") ||
        (reverseSign != null && reverseSign !== "false") || (zeroValueString != null && zeroValueString !== "<Default Format>"))
      return NUMBER_CUSTOM_ID;
    for (const preset of presets) {
      if (preset.systemDefaults) continue;
      if (preset.negative === negative && preset.thousands === thousands &&
          preset.decimalPlaces === decimals && preset.rounding === rounding)
        return preset.id;
    }
    return NUMBER_CUSTOM_ID;
  }

  function confirmFormulaDeletion(owner) {
    return new Promise(resolve => {
      const warning = node("dialog", null, "format-dialog warning-dialog");
      warning.setAttribute("aria-labelledby", "format-warning-title");
      warning.setAttribute("aria-describedby", "format-warning-message");
      const title = node("h2", NUMBER_FORMULA_WARNING_TITLE);
      title.id = "format-warning-title";
      const head = node("header");
      head.append(title);
      const body = node("div", null, "warning-body");
      const msg = node("p", NUMBER_FORMULA_WARNING_MESSAGE, "warning-message");
      msg.id = "format-warning-message";
      body.append(msg);
      const foot = node("footer");
      let settled = false;
      const finish = accepted => {
        if (settled) return;
        settled = true;
        warning.close();
        resolve(accepted);
      };
      const cancelBtn = button("Cancel", () => finish(false));
      const okBtn = button("OK", () => finish(true), "primary");
      foot.append(cancelBtn, okBtn);
      const previousWarningFocus = document.activeElement;
      warning.oncancel = e => { e.preventDefault(); finish(false); };
      warning.onclose = () => {
        returnFocus(warning, previousWarningFocus, () => owner?.focus());
        if (!settled) { settled = true; resolve(false); }
      };
      warning.append(head, body, foot);
      document.body.append(warning);
      warning.showModal();
      okBtn.focus();
    });
  }

  const notice = node("output", null, "format-status");
  notice.setAttribute("aria-live", "polite");
  let working = false;
  function makePage(properties, section) {
    const tabs = node("div", null, "format-tabs");
    tabs.setAttribute("role", "tablist"); tabs.setAttribute("aria-label", expertTitle ? expertTitle.replace(" Expert", " properties") : "Format properties");
    const panels = node("div", null, "format-panels");
    const edits = new Map();
    const confirmers = [];
    const presets = fullFormatEditor && Array.isArray(model.numberStyles) && model.numberStyles.length ? model.numberStyles : null;
    function update(prop, fields, targetEdits = edits) {
      const entry = {...targetEdits.get(prop.key), key:prop.key, ...fields};
      if (entry.value === prop.value || (prop.mixed && entry.value === "")) delete entry.value;
      if (entry.formula != null) {
        if (!entry.formula) { delete entry.syntax; delete entry.defaultValuesForNulls; }
        const original = (prop.formula ?? "").replace(/\r\n?/g,"\n");
        if (entry.formula === original && (!entry.formula || entry.syntax === (prop.syntax ?? "Crystal") &&
            entry.defaultValuesForNulls === prop.defaultValuesForNulls)) {
          delete entry.formula; delete entry.syntax; delete entry.defaultValuesForNulls;
        }
      }
      if (Object.keys(entry).length > 1) targetEdits.set(prop.key,entry); else targetEdits.delete(prop.key);
      notice.textContent = "";
    }
    function formula(prop, owner, targetEdits = edits, onChange) {
      const child = node("dialog", null, "format-dialog formula-dialog");
      child.setAttribute("aria-labelledby","format-formula-title");
      const title = node("h2", prop.label + " formula"); title.id = "format-formula-title";
      const titlebar = node("header"); titlebar.append(title);
      const body = node("div", null, "formula-body");
      const lang = node("select"), label = node("label","Syntax"), source = node("textarea");
      for (const value of ["Crystal","Basic"]) lang.append(node("option",value));
      lang.setAttribute("aria-label","Syntax");
      label.append(lang);
      const edit = targetEdits.get(prop.key), settings = node("div",null,"formula-settings");
      settings.append(label);
      const nulls = node("select");
      if (typeof prop.defaultValuesForNulls === "boolean") {
        nulls.setAttribute("aria-label","Null treatment");
        nulls.append(new Option("Exceptions for Nulls","exception"),new Option("Default Values for Nulls","default"));
        nulls.value = (edit?.defaultValuesForNulls ?? prop.defaultValuesForNulls) ? "default" : "exception";
        const nullLabel = node("label","Null treatment"); nullLabel.append(nulls); settings.append(nullLabel);
      }
      lang.value = edit?.syntax ?? prop.syntax ?? "Crystal";
      source.value = edit?.formula ?? prop.formula ?? "";
      source.rows = 8; source.maxLength = 65534; source.spellcheck = false;
      source.setAttribute("aria-label",prop.label + " formula");
      const hint = prop.key === "SectionSuppress" ? "Return True to hide this section."
        : prop.key === "Suppress" ? "Return True to hide this object."
        : prop.key === "Zero" ? "Return True to hide zero values, or False to display them."
        : prop.key === "Negative" ? "Return 0 (Unsigned), 1 (Leading minus), 2 (Trailing minus), or 3 (Parentheses), or use crNoNegativeSign, crLeadingMinus, crTrailingMinus, crBracketedNegatives."
        : prop.key === "Thousands" ? "Return True to show the thousands separator, or False to hide it."
        : prop.key === "LeadingZero" ? "Return True to show a leading zero before decimal values, or False to omit it."
        : prop.key === "ThousandsSymbol" ? "Return the thousands separator text, or DefaultAttribute."
        : prop.key === "DecimalSymbol" ? "Return the decimal separator text, or DefaultAttribute."
        : prop.key === "DecimalPlaces" ? "Return a whole number from 0 to 10."
        : prop.key === "Rounding" ? "Return a whole number from -6 to 10."
        : prop.key === "CurrencySymbolType" ? "Return 0 (No currency symbol), 1 (Fixed), or 2 (Floating), or use crNoCurrencySymbol, crFixedCurrencySymbol, crFloatingCurrencySymbol."
        : prop.key === "CurrencyPosition" ? "Return 0 ($-123), 1 (-$123), 2 (-123$ / (123)$), or 3 (-123$ / (123$)), or use crLeadingCurrencyOutsideNegative, crLeadingCurrencyInsideNegative, crTrailingCurrencyOutsideNegative, crTrailingCurrencyInsideNegative."
        : prop.key === "CurrencySymbol" ? "Return the currency symbol text, or DefaultAttribute."
        : prop.key === "OneCurrencySymbolPerPage" ? "Evaluated for each value: return True to leave the currency symbol off unless this is the field's first value on the page, False to show it, or DefaultAttribute."
        : prop.key === "DisplayReverseSign" ? "Return True to reverse the displayed sign, False to keep it, or DefaultAttribute."
        : prop.key === "BooleanOutput" ? "Return 0 (True / False), 1 (T / F), 2 (Yes / No), 3 (Y / N), or 4 (1 / 0), or use crTrueOrFalse, crTOrF, crYesOrNo, crYOrN, crOneOrZero."
        : prop.key === "DateOrder" ? "Return 0 (YMD), 1 (DMY), or 2 (MDY), or use crYearMonthDay, crDayMonthYear, crMonthDayYear."
        : prop.key === "Year" ? "Return 0 (Two digits), 1 (Four digits), or 2 (None), or use crShortYear, crLongYear, crNoYear."
        : prop.key === "Month" ? "Return 0 (Numeric), 1 (Leading zero), 2 (Short name), 3 (Full name), or 4 (None), or use crNumericMonth, crLeadingZeroMonth, crShortMonth, crLongMonth, crNoMonth."
        : prop.key === "Day" ? "Return 0 (Numeric), 1 (Leading zero), or 2 (None), or use crNumericDay, crLeadingZeroDay, crNoDay."
        : prop.key === "DayOfWeek" ? "Return 0 (Short name), 1 (Full name), or 2 (None), or use crShortDayOfWeek, crLongDayOfWeek, crNoDayOfWeek."
        : prop.key === "DateWindowsDefault" ? "Return 0 (Windows long), 1 (Windows short), or 2 (Custom), or use crWindowsLong, crWindowsShort, crCustom."
        : prop.key === "DayOfWeekPosition" ? "Return 0 (Leading) or 1 (Trailing), or use crLeadingDayOfWeek, crTrailingDayOfWeek."
        : prop.key === "TimeBase" ? "Return 0 (12 hour) or 1 (24 hour), or use crTwelveHour, crTwentyFourHour."
        : prop.key === "AmPmPosition" ? "Return 0 (Before) or 1 (After), or use crAMPMBefore, crAMPMAfter."
        : prop.key === "Hour" ? "Return 0 (Leading zero), 1 (Numeric), or 2 (None), or use crLeadingZeroHour, crNumericHour, crNoHour."
        : prop.key === "Minute" ? "Return 0 (Leading zero), 1 (Numeric), or 2 (None), or use crLeadingZeroMinute, crNumericMinute, crNoMinute."
        : prop.key === "Second" ? "Return 0 (Leading zero), 1 (Numeric), or 2 (None), or use crLeadingZeroSecond, crNumericSecond, crNoSecond."
        : prop.key === "DateTimeOrder" ? "Return 0 (Date then time), 1 (Time then date), 2 (Date only), or 3 (Time only), or use crDateThenTime, crTimeThenDate, crDateOnly, crTimeOnly."
        : prop.key === "DropShadow" ? "Return True to draw a drop shadow, False to omit it, or DefaultAttribute."
        : prop.key === "TightHorizontal" ? "Return True to tighten the border horizontally, False otherwise, or DefaultAttribute."
        : prop.key === "CloseAtPageBreak" ? "Return True to close the border on a page break, False otherwise, or DefaultAttribute."
        : prop.key === "DeltaX" ? "Return horizontal position adjustment in twips (1440 twips = 1 inch), or DefaultAttribute."
        : prop.key === "DeltaWidth" ? "Return width adjustment in twips (1440 twips = 1 inch), or DefaultAttribute."
        : prop.key === "KeepSectionTogether" ? "Return True to keep this section together on one page, or False."
        : prop.key === "SuppressBlankSection" ? "Return True to suppress this section when blank, or False."
        : prop.key === "ResetPageNumberAfter" ? "Return True to reset the page number after this section, or False."
        : prop.key === "PrintAtBottom" ? "Return True to print this section at the bottom of the page, or False."
        : prop.key === "Underlay" ? "Return True to underlay following sections, or False."
        : "Return " + prop.resultType + (prop.key === "FontSize" ? " in points." : ".");
      const components = createFormulaComponents(source, vocabulary, references);
      const refresh = () => components.update(lang.value, "Formatting");
      refresh(); lang.onchange = refresh;
      body.append(settings,node("p",hint,"format-hint"),components.panel,source);
      const message = node("output",null,"format-status"); message.setAttribute("aria-live","polite");
      body.oninput = () => { message.textContent = ""; };
      const footer = node("footer"); footer.append(message);
      let checking = false;
      async function submit(save) {
        if (checking) return;
        checking = true; footer.inert = body.inert = true;
        try {
          const draft = {key:prop.key,formula:source.value,syntax:lang.value};
          if (typeof prop.defaultValuesForNulls === "boolean") draft.defaultValuesForNulls = nulls.value === "default";
          if (draft.formula.trim()) await check(draft,section);
          if (save) { update(prop,draft,targetEdits); mark(owner,prop,targetEdits); onChange?.(); child.close(); }
          else message.textContent = draft.formula.trim() ? "Formula checked." : "No formula.";
        } catch (error) { message.textContent = error.message; }
        finally { checking = false; footer.inert = body.inert = false; }
      }
      footer.append(button("Check",()=>submit(false)), button("Cancel",()=>child.close()),button("OK",()=>submit(true),"primary"));
      const remove = button("Remove formula",()=>{ update(prop,{formula:"",syntax:lang.value},targetEdits); mark(owner,prop,targetEdits); onChange?.(); child.close(); });
      if ((edit?.formula ?? prop.formula)?.trim()) body.append(remove);
      child.oncancel = e => { if (checking) e.preventDefault(); };
      const previousFormulaFocus = document.activeElement;
      child.onclose = () => returnFocus(child, previousFormulaFocus, () => owner.focus());
      child.append(titlebar,body,footer); document.body.append(child); child.showModal(); source.focus();
    }
    function mark(b,p,targetEdits = edits) {
      const exists = Boolean((targetEdits.get(p.key)?.formula ?? p.formula)?.trim());
      b.classList.toggle("has-formula",exists);
      b.setAttribute("aria-label",(exists ? "Edit " : "Add ") + p.label + " formula");
      b.title = b.getAttribute("aria-label");
    }
    function renderPropertyRow(p, targetEdits = edits, rowReadOnly = readOnly, onChange) {
      const row = node("div",null,"format-row"), label = node("label",p.label), id = "format-value-" + p.key;
      row.append(label);
      const pending = targetEdits.get(p.key);
      const currentValue = pending?.value ?? p.value;
      const isMixed = Boolean(p.mixed && pending?.value == null);
      const currentFormula = pending?.formula ?? p.formula;
      if (rowReadOnly || p.input === "readonly") {
        const value = p.choices?.find(c => c.value === currentValue)?.label ??
          (p.input === "boolean" && currentValue != null ? (currentValue === "true" ? "Yes" : "No") : currentValue);
        const output = node("output", [isMixed ? "Multiple values" : value, currentFormula].filter(v => v != null && v !== "").join("\n") || "—", "format-fact");
        output.id = id; label.htmlFor = id;
        row.append(output); return row;
      }
      let input;
      if (p.choices) {
        input = node("select");
        if (p.mixed) input.append(new Option("Multiple values",""));
        else if (currentValue != null && !p.choices.some(c=>c.value===currentValue)) input.append(new Option("Stored value " + currentValue,currentValue));
        for (const c of p.choices) input.append(new Option(c.label,c.value));
      } else if (p.key === "Caption" && p.tab === "Text") {
        input = node("textarea"); input.rows = 3; input.maxLength = 2048;
      } else if (p.value != null || p.mixed) {
        input = node("input");
        input.type = p.input === "boolean" ? "checkbox" : ["size","number","percent"].includes(p.input) ? "number" : p.input === "color" && !p.mixed ? "color" : "text";
        if (p.mixed) input.placeholder = "Multiple values";
        if (p.input === "size") { input.min = 1; input.max = 255; input.step = "0.05"; }
        if (p.input === "percent") { input.min = "0.1"; input.step = "0.1"; }
        if (p.key === "MaxLines") { input.min = "0"; input.step = "1"; }
        if (p.input === "font") input.setAttribute("list","report-fonts");
        if (p.input === "fill") input.placeholder = "Transparent";
      }
      if (input) {
        input.id = id; label.htmlFor = id;
        if (input.type === "checkbox") { input.checked = !isMixed && currentValue === "true"; input.indeterminate = isMixed; }
        else input.value = isMixed ? "" : currentValue ?? "";
        input.oninput = input.onchange = () => {
          update(p,{value:input.type === "checkbox" ? String(input.checked) : input.value},targetEdits);
          onChange?.();
        };
        row.append(input);
      } else row.append(node("span"));
      if (p.resultType) {
        const b = button("x+2",()=>formula(p,b,targetEdits,onChange),"formula-button"); mark(b,p,targetEdits); row.append(b);
      }
      return row;
    }
    function renderNumberTab(panel, list, numberPresets) {
      const byKey = new Map(list.map(p => [p.key, p]));
      const systemDefaults = byKey.get("SystemDefaults");
      const customProps = list.filter(p => p.key !== "SystemDefaults");
      const presetById = new Map(numberPresets.map(p => [p.id, p]));
      const activeFormulaLabels = () => customProps
        .filter(p => p.resultType && (edits.get(p.key)?.formula ?? p.formula)?.trim())
        .map(p => p.label);
      const hasActiveFormula = () => activeFormulaLabels().length > 0;
      function stageValue(key, value) {
        const prop = byKey.get(key);
        if (!prop || prop.input === "readonly") return;
        const entry = {...edits.get(prop.key), key: prop.key};
        if (value == null || (!prop.mixed && value === prop.value)) delete entry.value;
        else entry.value = value;
        if (Object.keys(entry).length > 1) edits.set(prop.key, entry); else edits.delete(prop.key);
      }
      let currentStyle = classifyNumberStyle(numberPresets, systemDefaults, customProps, edits);
      const initialMixed = currentStyle === "";
      let hasCustomOption = currentStyle === NUMBER_CUSTOM_ID;
      const customSnapshot = new Map();
      function captureCustomSnapshot() {
        customSnapshot.clear();
        for (const p of list) customSnapshot.set(p.key, edits.get(p.key)?.value);
      }
      if (hasCustomOption) captureCustomSnapshot();

      const wrapper = node("div", null, "number-style-panel");
      const styleLabel = node("label", "Style");
      styleLabel.htmlFor = "format-number-style";
      const stylePicker = node("select", null, "number-style-picker");
      stylePicker.id = "format-number-style";
      stylePicker.disabled = readOnly || (systemDefaults && systemDefaults.input === "readonly") || customProps.every(p => p.input === "readonly");
      const actionRow = node("div", null, "number-action-row");
      const summary = node("p", null, "number-style-summary");
      const sampleLabel = node("label", "Sample:");
      sampleLabel.htmlFor = "format-number-sample";
      const sampleOutput = node("output", null, "number-sample-box");
      sampleOutput.id = "format-number-sample";

      function rebuildModes(selectedId) {
        stylePicker.replaceChildren();
        if (initialMixed) stylePicker.append(new Option("Multiple values", ""));
        for (const preset of numberPresets) stylePicker.append(new Option(preset.label, preset.id));
        if (hasCustomOption) stylePicker.append(new Option(NUMBER_CUSTOM_LABEL, NUMBER_CUSTOM_ID));
        stylePicker.size = Math.min(14, Math.max(2, stylePicker.options.length));
        stylePicker.value = selectedId;
      }
      function updatePreview() {
        const useSystem = currentStyle === NUMBER_SYSTEM_ID;
        sampleOutput.textContent = currentStyle === ""
          ? "Multiple values"
          : formatNumberSample(useSystem, customProps, edits);
        const activeLabels = activeFormulaLabels();
        const formulaDesc = activeLabels.length === 1
          ? activeLabels[0] + " formula"
          : (activeLabels.length === 2
              ? activeLabels[0] + " and " + activeLabels[1]
              : activeLabels.slice(0, -1).join(", ") + ", and " + activeLabels[activeLabels.length - 1]) + " formulas";
        const verb = activeLabels.length === 1 ? "is" : "are";
        if (currentStyle === "")
          summary.textContent = activeLabels.length ? "Multiple number styles. " + formulaDesc + " " + verb + " set." : "Multiple number styles.";
        else if (currentStyle === NUMBER_CUSTOM_ID)
          summary.textContent = activeLabels.length ? formulaDesc + " " + verb + " set." : "Custom number style.";
        else if (activeLabels.length)
          summary.textContent = formulaDesc + " will be removed on OK.";
        else
          summary.textContent = currentStyle === NUMBER_SYSTEM_ID ? "" : (presetById.get(currentStyle)?.label ?? "");
      }
      function applyStyleSelection(chosen) {
        if (chosen === currentStyle) return;
        if (currentStyle === NUMBER_CUSTOM_ID) captureCustomSnapshot();
        if (chosen === "") {
          for (const p of list) stageValue(p.key, null);
        } else if (chosen === NUMBER_CUSTOM_ID) {
          for (const p of list) stageValue(p.key, customSnapshot.get(p.key) ?? null);
        } else {
          const preset = presetById.get(chosen);
          if (preset) {
            if (preset.systemDefaults) {
              stageValue("SystemDefaults", "true");
              for (const p of customProps) stageValue(p.key, null);
            } else {
              stageValue("SystemDefaults", "false");
              stageValue("Negative", preset.negative);
              stageValue("Thousands", preset.thousands);
              stageValue("DecimalPlaces", preset.decimalPlaces);
              stageValue("Rounding", preset.rounding);
              stageValue("Zero", "false");
              stageValue("LeadingZero", "true");
              stageValue("ThousandsSymbol", ",");
              stageValue("DecimalSymbol", ".");
              stageValue("DisplayReverseSign", "false");
              stageValue("ZeroValueString", "<Default Format>");
            }
          }
        }
        currentStyle = chosen;
        notice.textContent = "";
        updatePreview();
      }
      stylePicker.onchange = () => applyStyleSelection(stylePicker.value);
      confirmers.push(async owner => {
        if (currentStyle === NUMBER_CUSTOM_ID || currentStyle === "" || !hasActiveFormula())
          return () => {};
        const confirmed = await confirmFormulaDeletion(owner);
        if (!confirmed) return null;
        const saved = [];
        for (const p of customProps) {
          if (!p.resultType) continue;
          const prev = edits.get(p.key);
          if (!(prev?.formula ?? p.formula)?.trim()) continue;
          saved.push([p.key, prev ? {...prev} : undefined]);
          update(p, {formula: ""}, edits);
        }
        return () => {
          for (const [key, prev] of saved) {
            if (prev) edits.set(key, prev); else edits.delete(key);
          }
        };
      });
      function openCustomStyle(owner) {
        const customReadOnly = readOnly || customProps.every(p => p.input === "readonly");
        const workingEdits = new Map();
        for (const p of customProps) {
          const existing = edits.get(p.key);
          if (existing) workingEdits.set(p.key, {...existing});
        }
        const customDialog = node("dialog", null, "format-dialog custom-style-dialog");
        customDialog.setAttribute("aria-labelledby", "format-custom-style-title");
        const customTitle = node("h2", "Custom Style");
        customTitle.id = "format-custom-style-title";
        const customHeader = node("header");
        customHeader.append(customTitle);
        const customBody = node("div", null, "custom-style-body");
        const customSampleBar = node("div", null, "custom-sample-bar");
        const customSampleLabel = node("label", "Sample:");
        customSampleLabel.htmlFor = "format-custom-sample";
        const customSample = node("output", null, "number-sample-box");
        customSample.id = "format-custom-sample";
        customSampleBar.append(customSampleLabel, customSample);
        const updateCustomSample = () => { customSample.textContent = formatNumberSample(false, customProps, workingEdits); };
        for (const p of customProps) customBody.append(renderPropertyRow(p, workingEdits, customReadOnly, updateCustomSample));
        customBody.append(customSampleBar);
        updateCustomSample();
        const customFooter = node("footer");
        let primary;
        if (customReadOnly) {
          primary = button("Close", () => customDialog.close(), "primary");
          customFooter.append(primary);
        } else {
          primary = button("OK", () => {
            let changed = false;
            for (const p of customProps) {
              const before = edits.get(p.key);
              const after = workingEdits.get(p.key);
              if ((before?.value ?? null) !== (after?.value ?? null) ||
                  (before?.formula ?? null) !== (after?.formula ?? null) ||
                  (before?.syntax ?? null) !== (after?.syntax ?? null) ||
                  (before?.defaultValuesForNulls ?? null) !== (after?.defaultValuesForNulls ?? null)) {
                changed = true;
                break;
              }
            }
            if (changed) {
              for (const p of customProps) {
                const staged = workingEdits.get(p.key);
                if (staged) edits.set(p.key, {...staged}); else edits.delete(p.key);
              }
              stageValue("SystemDefaults", "false");
              const nextStyle = classifyNumberStyle(numberPresets, systemDefaults, customProps, edits);
              hasCustomOption = nextStyle === NUMBER_CUSTOM_ID;
              if (hasCustomOption) captureCustomSnapshot();
              else customSnapshot.clear();
              currentStyle = nextStyle;
              rebuildModes(currentStyle);
              notice.textContent = "";
              updatePreview();
            }
            customDialog.close();
          }, "primary");
          customFooter.append(button("Cancel", () => customDialog.close()), primary);
        }
        const previousCustomFocus = document.activeElement;
        customDialog.onclose = () => returnFocus(customDialog, previousCustomFocus, () => owner.focus());
        customDialog.append(customHeader, customBody, customFooter);
        document.body.append(customDialog);
        customDialog.showModal();
        (customBody.querySelector("input:not(:disabled), select:not(:disabled), textarea:not(:disabled), button:not(:disabled)") ?? primary).focus();
      }
      const customize = button("Customize…", () => openCustomStyle(customize), "number-customize");
      actionRow.append(customize, summary);
      wrapper.append(styleLabel, stylePicker, actionRow, sampleLabel, sampleOutput);
      panel.append(wrapper);
      rebuildModes(currentStyle);
      updatePreview();
    }
    const pages = new Map();
    const order = new Set(properties.map(p => p.tab));
    let defaultTab;
    function activate(name, focus) {
      if (!pages.has(name)) name = defaultTab ?? pages.keys().next().value;
      for (const [tab,entry] of pages) {
        const active = tab === name;
        entry.panel.hidden = !active; entry.tab.tabIndex = active ? 0 : -1;
        entry.tab.setAttribute("aria-selected",String(active));
        if (active && focus) entry.tab.focus();
      }
    }
    function needsParameter(operation, which) {
      return which === "Rank" ? ["NthLargest","NthSmallest","NthMostFrequent"].includes(operation) : operation === "Percentile";
    }
    for (const name of order) {
      const list = properties.filter(p => p.tab === name);
      if (!list.length) continue;
      const tab = button(name,()=>activate(name,true));
      tab.id = "format-tab-" + pages.size; tab.setAttribute("role","tab");
      const panel = node("div",null,"format-page"); panel.id = "format-page-" + pages.size;
      panel.setAttribute("role","tabpanel"); panel.setAttribute("aria-labelledby",tab.id);
      tab.setAttribute("aria-controls",panel.id); pages.set(name,{tab,panel}); tabs.append(tab); panels.append(panel);
      tab.onkeydown = e => {
        const names = [...pages.keys()], i = names.indexOf(name);
        const next = {ArrowLeft:(i+names.length-1)%names.length,ArrowRight:(i+1)%names.length,Home:0,End:names.length-1}[e.key];
        if (next != null) { e.preventDefault(); activate(names[next],true); }
      };
      if (presets && name === "Number" && list.some(p => p.key !== "SystemDefaults")) {
        renderNumberTab(panel, list, presets);
        continue;
      }
      for (const p of list) {
        if (readOnly) {
          const match = /^Summary(Rank|Percentile)(\d+)$/.exec(p.key);
          if (match && !needsParameter(list.find(v => v.key === "SummaryOperation" + match[2])?.value, match[1])) continue;
        }
        panel.append(renderPropertyRow(p));
      }
    }
    defaultTab = presets && pages.has("Number") ? "Number" : pages.keys().next().value;
    const linkType = panels.querySelector("select#format-value-HyperlinkType");
    const linkTarget = panels.querySelector("input#format-value-Hyperlink");
    if (linkType && linkTarget) {
      const rule = linkTarget.parentElement.querySelector("button");
      const updateTarget = () => {
        const automatic = ["4","5","6"].includes(linkType.value);
        linkTarget.disabled = automatic;
        if (rule) rule.disabled = automatic;
      };
      linkType.addEventListener("change", updateTarget);
      updateTarget();
    }
    for (const choice of panels.querySelectorAll('select[id^="format-value-SummaryOperation"]')) {
      const index = choice.id.slice("format-value-SummaryOperation".length);
      const rank = panels.querySelector("#format-value-SummaryRank" + index);
      const percent = panels.querySelector("#format-value-SummaryPercentile" + index);
      function parameter(input, visible, min, max) {
        input.min = min; input.max = max; input.step = "1";
        input.closest(".format-row").hidden = !visible;
        if (!visible) {
          const key = input.id.slice("format-value-".length);
          input.value = properties.find(p => p.key === key).value;
          edits.delete(key);
        }
      }
      function showParameters() {
        parameter(rank, needsParameter(choice.value, "Rank"), "1", "65535");
        parameter(percent, needsParameter(choice.value, "Percentile"), "0", "100");
      }
      choice.addEventListener("change", showParameters);
      showParameters();
    }
    const grow = panels.querySelector("input#format-value-CanGrow");
    const maxLines = panels.querySelector("input#format-value-MaxLines");
    if (grow && maxLines) {
      const toggleLimit = () => { maxLines.disabled = !grow.checked; };
      grow.addEventListener("change", toggleLimit);
      toggleLimit();
    }
    for (const scale of properties.filter(p => p.input === "percent" && p.unscaledTwips > 0 && !readOnly)) {
      const size = properties.find(p => p.key === scale.key.slice("Scale".length));
      const sizeBox = panels.querySelector("#format-value-" + size.key);
      const scaleBox = panels.querySelector("#format-value-" + scale.key);
      function link(from, source, to, target, convert) {
        const sync = () => {
          const value = source.valueAsNumber;
          target.value = source.value === from.value ? to.value :
            Number.isFinite(value) && value > 0 ? String(convert(value)) : "";
          edits.delete(to.key);
        };
        source.addEventListener("input", sync);
        source.addEventListener("change", sync);
      }
      const natural = scale.unscaledTwips;
      link(scale, scaleBox, size, sizeBox, percent => Math.round(natural * percent / 100));
      link(size, sizeBox, scale, scaleBox, twips => Math.round(twips * 1000 / natural) / 10);
    }
    const content = node("div",null,"format-content");
    content.append(tabs,panels);
    activate(defaultTab,false);
    return {content, edits, activate, confirmers, active:() => tabs.querySelector('[aria-selected="true"]')?.textContent,
      focus:() => tabs.querySelector('[aria-selected="true"]')?.focus()};

  }
  const body = node("div",null,"format-body");
  const pageHost = node("div",null,"format-page-host");
  const visited = new Map();
  let active;
  function selectPage(index) {
    const page = sections?.find(s => s.section === index);
    if (!visited.has(index)) visited.set(index, makePage(page?.properties ?? model.properties, index));
    const tab = active?.active();
    active = visited.get(index);
    active.activate(tab,false);
    pageHost.replaceChildren(active.content);
    notice.textContent = "";
  }
  if (sections) {
    dialog.classList.add("section-expert");
    const list = node("select",null,"section-picker");
    list.size = Math.max(2,Math.min(10,sections.length));
    list.setAttribute("aria-label","Sections");
    for (const section of sections) list.append(new Option(section.name,String(section.section)));
    list.value = String(initialSection);
    list.onchange = () => selectPage(Number(list.value));
    body.append(list);
  }
  body.append(pageHost); selectPage(initialSection);
  const footer = node("footer"); footer.append(notice);
  if (readOnly || (sections ?? [model]).every(page => page.properties.every(p => p.input === "readonly")))
    footer.append(button("Close",()=>dialog.close(),"primary"));
  else {
    const okButton = button("OK",async()=>{
      if (working) return;
      working = true;
      const rollbacks = [];
      let locked = false;
      try {
        for (const page of visited.values()) {
          for (const confirm of page.confirmers) {
            const rollback = await confirm(okButton);
            if (!rollback) {
              for (let i = rollbacks.length - 1; i >= 0; i--) rollbacks[i]();
              return;
            }
            rollbacks.push(rollback);
          }
        }
        body.inert = footer.inert = locked = true;
        const own = [...visited.get(initialSection).edits.values()];
        const others = [...visited].filter(([index,page]) => index !== initialSection && page.edits.size)
          .map(([section,page]) => ({section,properties:[...page.edits.values()]}));
        if (own.length || others.length) await apply(own,others);
        dialog.close();
      } catch (error) {
        for (let i = rollbacks.length - 1; i >= 0; i--) rollbacks[i]();
        notice.textContent = error.message;
      }
      finally { working = false; if (locked) body.inert = footer.inert = false; }
    },"primary");
    footer.append(button("Cancel",()=>dialog.close()),okButton);
  }
  dialog.oncancel = e => { if (working) e.preventDefault(); };
  dialog.onclose = () => returnFocus(dialog, previous, restoreFocus);
  dialog.append(header,body,footer); document.body.append(dialog); dialog.showModal();
  if (sections) body.querySelector("select").focus(); else active.focus();
}
