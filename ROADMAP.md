# RptStudio compatibility roadmap

An existing Crystal Reports user should be able to edit an invoice in Visual Studio on Windows, continue in VS Code, and print the same pages as Crystal Reports. The MIT-licensed .NET 10 engine must preserve the source format on ordinary saves. An upgrade writes a separate copy at the user's request.

## Architecture review, 3 December 2026

PRs #13–#16 are merged. The release branch includes canvas authoring in both editors, revision-checked native saves, stored cross-tab formats, printed pages and PDF export. It reads joined tables for main reports and subreports and preserves saved date and numeric ranges. Agy and Claude reviewed the save and print changes. [Release baseline](https://github.com/io7/RptStudio/tree/9680ba5495a4d65f9950d67c6c7d3e1affe80eea)

| Area | What the reviewed code can do |
| --- | --- |
| Native files | Edit supported records in the main report and its subreports. A save without edits returns the original bytes. |
| Text and formulas | Set uniform fonts on text and fields. Preview, print and edit stored Crystal and Basic object suppression, font color, font style, object background color, and section suppression/background color formulas while keeping the last valid formula and original dialect on invalid edits. |
| Data-bound controls | Preview individual cross-tab measures or display their amounts and counts together. Read chart families and map bindings, edit their titles and display cached pictures. |
| Print preview | Paginate the current native design with local main and subreport rows or separate tables joined by the saved links in either IDE. Browse page images, inspect page text and export the displayed PDF. |
| Legacy archives | Inspect declared object classes in recognized pre-Unicode archives. Read qualified fields, types and formula source in supported Crystal 8.5 field managers. Save a byte-identical copy. |

Two earlier failures now have regression tests. Concurrent saves to the same path and revision have one winner. A row can contain a field called `PageNumber`, while the bare page-number special requires print context. On private Windows QA, Visual Studio reopened an invoice saved by VS Code and displayed its four credit amounts. SAP opening and re-saving these native edits remains a separate compatibility check. [Save tests](tests/RptStudio.Tests/EditorFileTests.cs) · [Formula context tests](tests/RptStudio.Tests/FormulaAndFontTests.cs)

## Architecture decisions

| Boundary | Decision |
| --- | --- |
| Native files | `ReportDocument` owns the original compound file. `SaveDesign` and `InsertControl` change known native records in a particular main report or subreport. Keep unknown records and streams. Report each file's supported edits and read-only reasons. |
| Editors | Keep the .NET Framework 4.8 WPF adapter in Visual Studio and the VS Code custom editor. Both package the .NET 10 worker. The host owns gestures, undo, recovery and file dialogs. The worker owns edit validation and file semantics. Keep one process per command until measurements on real reports justify a longer-lived worker. |
| Evaluation | The row preview uses the Rust/WASM interpreter. The grid preview aggregates supplied rows in C#. Printing translates a report to RDL. Give these paths the same typed field bindings, parameters and report date. Evaluate each formula when its record, group or page context exists. Keep the existing input and execution limits. [SAP evaluation times](https://help.sap.com/docs/SAP_CRYSTAL_REPORTS/dfc124becfa845ffa91b1e717b20e3ec/474ab1d26e041014910aba7db0e91070.html) |
| Printing | Keep Majorsilence behind the print adapter for offline pagination and PDF export. PR #14 builds the pinned parser with its currency-sign correction and uses print engine 0.5.0. Retain the MIT notices. Use its SAP reference pages to isolate a specific rendering error before changing pagination. [Pinned parser](https://github.com/majorsilence/majorsilence.crystal/commit/17e8f0bb98f06654532804305aec53a907063e76) · [Reference pages](https://github.com/majorsilence/majorsilence.crystal/tree/v0.5.0/tests/reference-renders) |

## Next milestones

### 1. Make every reported save trustworthy

The review reproduced a silent save failure. The old worker accepted an unknown property and returned the original report. A structural edit could also change the meaning of a control ID between selection and save.

- PR #16 binds each native edit to the inspected report revision. The worker rejects unknown properties, unsupported versions and stale selections. The Windows writer keeps a recovery copy of the original during replacement. All 15 private templates retained their original bytes on an empty save. Edited copies reopened with the expected labels in 14 main reports and 10 embedded reports. An independent Rust reader also decoded the revised heading in a public sample. [Native save PR](https://github.com/io7/RptStudio/pull/16)
- Both installed Windows editors opened the same public report. Visual Studio saved its heading first. VS Code refused to overwrite it, kept its pending heading and saved that heading in a separate native copy. Focused tests cover competing saves from the same revision, rejected placements and alternate paths through a directory junction.
- Carry the same copy through Visual Studio, VS Code and a licensed SAP designer. Change a parent font and a child label with the same control name as a parent label. Check the scoped edits, stored format and untouched streams. Record the SAP version, any expected version-upgrade prompt, whether it requested repair, and the values and positions after SAP re-saves a copy. Repeat for a field rebind and an insertion. Mark each operation **SAP-verified** only after that round trip. Other development can proceed while vendor verification is pending.

The [linked subreport fixture](tests/fixtures/LinkedSubreport.rpt) places one embedded report twice for each parent. Each placement feeds a different field into the same child parameter. The first parent prints counts of two and one. Both counts for the second parent are zero. The engine tests reverse the parents to check that the counts follow them. Each installed editor test edits the child, reopens it through the other placement and compares the exported PDF with preview.

### 2. Calculate invoice-aging buckets from raw rows

The Meridian invoice-aging report now evaluates its stored bucket formula from each invoice’s due date, region and amount. A fixed report date gives the designer grid and printed cross-tab the same clock. The native-save and print baseline is [release commit 9680ba5](https://github.com/io7/RptStudio/tree/9680ba5495a4d65f9950d67c6c7d3e1affe80eea). [Raw invoice fixture](tests/fixtures/meridian/AgingInvoices.json)

An invoice due tomorrow belongs in `Current`. One 45 days overdue belongs in `31-60`. Tests also cover every bucket boundary, missing inputs and rows with previously calculated values. After a native save and reopen in each IDE, compare both buckets, the empty cells and the grand total with the exported PDF. Flat rows and six linked tables must produce identical page text for the same invoices.

During the follow-up architecture review, Claude identified an error if rows were filtered between input and calculation. The print adapter now binds each result to the surviving data row. Agy recommended testing two parents that share one child report before extending group authoring. Use the same .NET worker, formula interpreter and print adapter for that test.

### 3. Resolve linked subreports and conditional formatting in context

The current print adapter resolves the two placements independently. Keep that rendering path as coverage expands to section and object suppression, optional parameters, group selection and running totals. Render twice with different inputs and check for values carried over from the first run. [SAP report processing](https://help.sap.com/docs/SAP_CRYSTAL_REPORTS/dfc124becfa845ffa91b1e717b20e3ec/4775cbb16e041014910aba7db0e91070.html)

Both editors now provide a properties editor for stored suppression, font color, font style, and object/section background color formulas in Crystal and Basic syntax, preserving the last valid formula and original dialect when an invalid edit is rejected, and verifying both branches in design preview and on printed pages. Optional parameters (`HasValue({?p})` with explicit `null` or omitted values), `GroupSelectionFormula` filtering over record-selected group partitions, running totals (with group reset and evaluation formulas), and repeated multi-run rendering across two linked placements of a shared subreport are now covered in the engine, formula preview, and print adapter.

## Later milestones

| Workflow | Acceptance test |
| --- | --- |
| Page fidelity | Compare a zero-row report and a growing, two-page invoice with a SAP export at the same paper size, fonts and input values. Check breaks, repeating sections, page numbers and selected text bounds. Correct preview of cross-section lines and boxes with four-byte coordinates. Native insertion already preserves their section references. Compare chart labels and plotted values separately. |
| Saved data and refresh | Both editors refresh from an explicitly selected, read-only SQLite test database. Check changed rows and group totals, cancel a refresh and export the previously displayed PDF. Use saved rows reopens complete scalar main and embedded subreport caches offline. Both editors load 30 orders and three distinct embedded lines from the synthetic report and export all four pages. Repeated placements keep their own links, and nested or equally named reports use separate storage paths. Other native cache encodings remain open. |
| New designs and controls | Both installed editors can create a fixed-key Unicode report with schema-7 design records and five empty sections. A new report prints one blank page. Insert a heading, save, reopen and check the exported PDF. Expand authoring by control family as listed below. |
| Legacy formats and upgrade | Both editors expose the 8.5 field manager for inspection. Across 23 public 8.5 designs, 329 database fields and 56 formula bodies matched the source bytes. Continue with section and object layouts. **Save** and **Save As** retain the source format. **Upgrade a copy** names the tested target. If conversion would drop a feature, explain the loss and leave the copy unwritten. Verify the source hash, embedded objects, formulas and output in an independent reader. |

Both editors read native string-range parameters and apply inclusive, exclusive and unbounded ends to supported comparisons. The customer name fixture selects three rows from five. Its native prompt and both stored bounds reopened in an independent reader. SAP’s original Order Processing Efficiency Dashboard saves one customer interval and two discrete names in the same parameter. Its Basic custom function formats that array as rich text. Running that function remains open.

The 8.5 reader was checked against a pinned set of 23 original reports. The desktop test uses a fictional archive with two typed fields, a Windows-1252 formula and a second formula longer than 254 bytes. [Public Crystal Reports 8.5 collection](https://github.com/jorgerodriguesdev/RelatoriosCrystalReports02/tree/ab135038ebd68b7e98f53fbb8e934ac4212881e7)

## Control authoring parity

The public Top5France report also exists as an embedded design in USAvsFrance. Its page header and page footer appear as additional report sections in the embedded version. The imported file follows that arrangement and keeps all 51 cached rows. Crystal supports one level of embedded reports. [SAP subreport guide](https://help.sap.com/docs/SAP_CRYSTAL_REPORTS/dfc124becfa845ffa91b1e717b20e3ec/47797a9d6e041014910aba7db0e91070.html)

In a check of 128 public samples and 29 SAP examples, 147 imported and reopened. Eight already contained subreports. Product Catalog and Order Packing List use different drill-down settings for sections that would share a single area. The editor identifies that conflict before saving. Different native page breaks and page-number resets stay with their original band boundaries. [Public samples](https://github.com/MrSrsen/rpt-rs/tree/3f5beb51dd34d36c4a4326280d25f473b44889d1/tests/fixtures/reports) · [SAP examples](https://userapps.support.sap.com/sap/support/knowledge/en/1231843)

The Visual Studio and VS Code toolbars now insert text, lines, boxes and scalar database fields in writable sections, including embedded reports. SAP also exposes groups and summaries on its Insert Tools toolbar. [SAP Crystal Reports Insert Tools](https://help.sap.com/docs/SAP_CRYSTAL_REPORTS/dfc124becfa845ffa91b1e717b20e3ec/4745a0b36e041014910aba7db0e91070.html) · [SAP Crystal Reports 2025 User Guide](https://help.sap.com/doc/37c8938b12384f399940e22b7315979f/2025/en-US/cr2025_usergde_en.pdf)

| Family | Existing native editor support | Remaining authoring work |
| --- | --- | --- |
| Text, lines and boxes | Insert, move, size and delete (with undo/redo in both editors). Move cross-section drawings horizontally while preserving their destination and vertical offset. Print a box across successive sections of the same header. In a supported main report or an immediate child report placed in a parent's Details section, print an upright line or box around the detail rows of one outer group when its header, footer and placement frame share a page. Edit single-run text and its uniform font. Set the line pattern, width and color on native lines and uniform box borders. Set or clear a box fill. Change a supported drawing’s end section and offset, including returning it to its starting section. | Extend group drawings across page breaks, nested groups, deeper subreports and suppressed sections. Edit reversed-height drawing destinations, mixed box edges, rich text and embedded fields. |
| Fields and headings | Place a scalar database field from the saved schema. Place an existing formula, scalar parameter, group name, running total or supported special field. Rebind compatible database fields and edit static headings. Both editors reopen and export the values from the five report field families. | Extend native storage type coverage. Place template fields, more special fields and multivalue parameters. Author and verify new field definitions. |
| Groups and summaries | Insert and nest groups with independent names, orders and optional numeric sums in supported main reports and subreports. Add Sum, Average, Count, numeric Minimum and Maximum, Distinct count and Sample standard deviation below existing footer objects. Each summary uses its own group, including in an embedded report. Change ordinary group order. Group by an existing record-time numeric Crystal formula with declared database inputs and print its subtotals. Group Date and DateTime fields using eight calendar intervals from daily to annual. Change the interval on an existing ordinary database date group independently of its sort order and any cross-tab on the same field. | Add remaining aggregate functions, other formula types and time-of-day groups. Edit formula-driven or specified orders. |
| Pictures, BLOB fields and OLE | Insert a PNG, JPEG or BMP as a native static picture in a main report or embedded subreport. Move and size it, reopen it in either editor and export its pixels in the PDF. Display supported cached pictures. | Keep PNG transparency over colored sections. Bind BLOB data and author embedded or linked OLE objects. |
| Subreports | Create a named blank child or import a local report as an embedded copy. In either IDE, link a declared parent database field, formula or single-value parameter to an existing single-value child parameter. Change the source or remove a direct link on one placement. A filtered child can take a placement-specific preview value. | Create child parameter definitions and configure automatic child field selection. |
| Cross-tabs | Inspect axes, edit grid and total settings, and preview one or all supported summaries. Render multiple values stacked or side by side using native cell dimensions, number formats and total positions. The invoice-aging grid calculates its invoice amounts and distinct invoice counts from the same raw rows as the PDF. | Insert a grid, edit axes, calculate percentage summaries and show intermediate group subtotals. |
| Charts and geographic maps | Inspect stored settings, edit titles and move frames. | Insert, bind and render series or geographic regions. |
| OLAP grids | Inspect the stored placement, row and column levels, filters and data cell definitions. The SAP OLAP Cube Report has one row level and two column levels. Its grid and native cache survive edits to surrounding headings. [SAP Feature Examples](https://userapps.support.sap.com/sap/support/knowledge/en/1231843) | Read the saved cube values and render them. Insert a grid and configure its dimensions and filters. |
| Legacy Flash | Preserve the stored bytes on unrelated edits. | Playback and authoring are excluded by project decision. |

### Drawing positions on printed pages

Use the positions of the printed group header and footer to place the ends of a line or box. Rows can grow and groups can continue across pages. Test two groups with different row counts, a suppressed section, an embedded report and a group that spans three pages. For page breaks, compare where a line resumes beneath the page header and whether the box stays open at the break. Use a Crystal export to establish the exact positions for these cases. [SAP line and box formatting](https://help.sap.com/docs/SAP_CRYSTAL_REPORTS/dfc124becfa845ffa91b1e717b20e3ec/475db6e96e041014910aba7db0e91070.html) · [SAP vertical lines](https://help.sap.com/docs/SAP_CRYSTAL_REPORTS/dfc124becfa845ffa91b1e717b20e3ec/475da89d6e041014910aba7db0e91070.html)

## How to verify a parity claim

Start each new editing operation in Visual Studio on Windows. Repeat the same task in installed VS Code. Keep a focused regression test, a native save and reopen, and a check against the expected output. Record the report family, operation, editor and reference version. A `rpt-rs` readback already corroborates a sample label edit. Extend independent verification as each new write operation lands.

Public CI uses redistributable fixtures and fictional data. Customer originals, exports, data and connection details stay in private QA. Use aggregate results in public review notes. SAP exports establish print behavior. Opening the edited file in SAP establishes native interoperability for the operation tested. Tagua can provide a second observation of an editing workflow.
