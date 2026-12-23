# Cross-tab row field selection

This page covers a cross-tab that Crystal Reports made. In a cross-tab that RptStudio inserted, the Cross-Tab Expert has **Row field 1** to **Row field 4** and accepts text, whole number, number and date fields.

`NativeCrossTabRow` lets a designer switch the row grouping field of an existing editable one-level cross-tab in the Cross-Tab Expert (`RowFields`). Both the VS Code webview (`format-editor.js`) and Visual Studio (`TemplateView.ObjectFormat.cs`) render `RowFields` with their existing choice control when `InspectFormat` returns `Input = "choice"`.

## Supported designs

A cross-tab row is editable only when every native owner matches the proven schema-7 layout:

- One cross-tab object in the active scope (main report or embedded subreport), with one row axis, one column axis, four cell layouts, stored summaries, and consistent database, formula, and group-name field pools.
- Two row bands (`210`/`211`): grand total first, then level 1 (`210 -> 205 -> 203` with `header[24] == 1`) carrying either an empty template alias or the default alias equal to the current row field name.
- One unmodified default text axis (`229`) inside the level-1 row band, referencing either a declared database field (`pool = 0`) or an existing Crystal text formula (`pool = 1`), three zero option bytes, `"Others"`, `"Row #1 Name"` (`pool = 4`), `"@Row #{id + 1} Order"` (`pool = 1`), and the 82-byte trailing block.
- Unshared generated owners: `Row #{id + 1} Order` (`119`, unique name, standard `if IsNull ({field}) then 2 else 2` formula) and `Row #1 Name` (`121`, `kind = 2`, level `id`, matched to its single placement in the level-1 row band).
- At least one compatible declared text database field (`Type = 11`, positive width and byte length, unique bare column name, valid Crystal formula characters, MUTF-8 supported) and at least two eligible choices total, including the current row field.
- Existing Crystal text formula choices (`Purpose = 0`, `ResultCode = 11`, `Basic = false`, unique formula name, standard tag-113 string declaration) are included only when `FormulaEngine.CheckFormulas` confirms string result kind `7`, no errors, no summaries/variables/custom functions/print-time identifiers, and every dependency matches a declared database field slot.

## Record edits

Applying a new row field updates only the row's four owners in one splice without modifying existing user formulas, pool slots, cell layouts, column records, or summaries:

1. Row axis (`229`): updates the field name, pool (`0` or `1`), and slot.
2. Row band (`210`): updates the default alias when non-empty (`header.Length != 32`).
3. Row order formula (`119`): rewrites `Row #{id + 1} Order` with the new dependency and expression.
4. Row group-name field (`121`): updates the stored string width and byte length (`kind = 2`). For Crystal-saved string formulas whose tag-113 width/bytes satisfy `width <= 127` and `byteLength == width * 2` (such as `8/16`), Crystal stores double width/bytes (`16/32`) in tag `121`.

Simultaneous edits to `RowFields`, `ColumnFields`, summary calculations, and Cross-Tab Expert style flags apply in one operation. Switching a Crystal-saved template such as `InvoiceAgingGroupFooter.rpt` from `@AgingBucket` to `invoice.currency_code` and back restores the exact original `Contents` bytes.

## Kept read-only

Designs outside the proven subset stay `readonly` and reject direct `SetObjectFormat` writes:

- Date or numeric database rows, date grouping periods, and non-text, Basic-syntax, print-time, summary, or unsupported-dependency formula rows.
- Multi-level rows, multiple cross-tabs in one scope, and incomplete/legacy grids.
- Custom row aliases, custom sort orders or non-zero axis option bytes, custom order formulas, or extended/unrecognized tag-229 payloads.
- Duplicate `Row #{id + 1} Order` or formula names, duplicate bare database column names, or shared references to the row's group-name or order-formula slot.
