# RptStudio compatibility roadmap

RptStudio aims to give an existing Crystal Reports user a familiar, MIT-licensed designer powered by .NET 10. A user should be able to open a legacy template in its original version, edit controls and formulas, and print the same values in the same positions. An upgrade should be an explicit choice.

The first milestone is to edit an invoice in Visual Studio on Windows, continue in VS Code and reopen the result in Visual Studio. Its main report and subreport must retain their edits. The invoice must show the right fields for each record.

## Starting point

This plan uses the code reviewed on 2 December 2026. The implementation is in [PR #5](https://github.com/io7/RptStudio/pull/5) at [4f641ed](https://github.com/io7/RptStudio/tree/4f641ede44cf48fd709b2202d757b3fd481ffa73).

| Area | What the reviewed code can do |
| --- | --- |
| Native files | Edit supported records in the main report and its subreports. A save without edits returns the original bytes. |
| Text and formulas | Set uniform fonts on text and fields. Preview stored Crystal and Basic suppression rules with one row. |
| Data-bound controls | Preview one cross-tab measure at a time. Read chart families and map bindings, edit their titles and display cached pictures. |
| Print preview | Paginate the current native design with local main and subreport rows or separate tables joined by the saved links in either IDE. Browse page images, inspect page text and export the displayed PDF. |
| Legacy archives | Inspect declared object classes in recognized pre-Unicode archives, including tested Crystal 8.5 files. Save a byte-identical copy. |

## What belongs in the engine

Keep the original file and its native records in the .NET 10 core. `ReportDocument.SaveDesign` already applies scoped edits to the stored design. A control ID belongs to one report revision and subreport path. Show which operations a file supports, why a placement is read-only, and which versions the writer can produce.

Derive preview results from the design. The .NET engine should supply typed fields and parameters, bind subreport links and schedule evaluation as it reads, groups and paginates records. The existing Rust/WASM interpreter should evaluate Crystal and Basic expressions with the supplied context and its existing execution limits. A field called `PageNumber` is valid row data. Only the pagination engine can supply the `PageNumber` special. SAP documents when grouping, summaries and print-time values become available. [Evaluation time functions](https://help.sap.com/docs/SAP_CRYSTAL_REPORTS/dfc124becfa845ffa91b1e717b20e3ec/474ab1d26e041014910aba7db0e91070.html) · [Report processing, pass 1](https://help.sap.com/docs/SAP_CRYSTAL_REPORTS/dfc124becfa845ffa91b1e717b20e3ec/4775cbb16e041014910aba7db0e91070.html)

Visual Studio loads a .NET Framework 4.8 WPF extension. It calls the same .NET 10 engine as VS Code through the editor host. The browser calls the core over local HTTP. Keep undo, recovery and file dialogs in the editor that owns them. Measure preview time on a real report before adding a persistent engine process.

## Edit and reopen the first invoice

Use a private invoice locally and a separately authored fictional invoice in public CI. Give the public file a parent and child with a same-named control, a stored suppression rule and an opaque embedded object.

1. Open the invoice in Visual Studio. Save an unedited copy and compare its bytes with the original.
2. Change a parent font and save. Open that file in VS Code, edit the child label, save and close. Reopen it in Visual Studio. Verify both edits in their own scopes, the source format and the contents of every untouched compound-file stream.
3. Preview two synthetic rows with different reference values. Check the field's visibility and the surrounding text positions in both editors. Open the edited file in an independent reader. Compare the invoice with a reference page at the same paper size and with the same fonts.
4. Open the same file in two independent editor sessions. Save different edits from the same revision concurrently. Exactly one save must succeed. The other editor must report a conflict, retain its edits for **Save As**, and leave the winning file intact. Exercise two VS Code sessions and a Visual Studio/VS Code pair on Windows.
5. Give a row a column called `PageNumber`. An explicit field reference must read that column. The bare `PageNumber` expression must report missing print context in row preview. Reopen the report and repeat the check.

Fix concurrent saves first. In a local Linux test at the reviewed revision, both VS Code documents reported success in four of six simultaneous saves to the same file. Next, keep print-time values separate from row values. The WASM interpreter accepted a row value as the page number. Then run the full invoice check in both installed editors.

## Work after the first invoice

| Milestone | Implementation | Acceptance test |
| --- | --- | --- |
| Conditional formatting | Add a formula editor for suppression on objects and sections, then for font and color properties. Preserve the native dialect and mixed text runs. | Author a rule in each dialect. Reopen it in the other editor. Exercise both branches, an invalid formula and a missing input. Check the saved bytes outside the edited property. |
| Groups and linked subreports | Build record selection, sorting, groups and summaries over local typed rows. Pass parameters from each parent placement to its child. Add report variables and running totals in verified evaluation order. | Use two groups and two placements of the same child with different parameters. Assert the detail order, child values, group totals and final total. Repeat the preview to catch state carried over from the previous run. |
| Saved data and refresh | Let users preview a stored result set offline, then refresh it with a chosen data source and parameter values. Feed both sources through the same record evaluation. | Open a public fixture offline. Refresh it from a local test database with a parameter that selects different rows. Verify the new rows and totals. Cancel a second refresh and retain the last complete preview. |
| Pages and print output | Derive pages from band sizes, fonts, growth, suppression and page breaks. Resolve print-time formulas and page totals from that result. Use the same page layout for the viewers and print output. | Test a zero-row report and a two-page invoice with a growing field, a repeated header and a footer. Compare page count, text, breaks and selected bounds against an independent export with the same fonts. |
| Controls and authoring | Start with the controls present in real reports. Cover insert, edit and delete for text, fields, lines, boxes and subreports. Create a new report for one supported version. Extend cross-tabs to multiple measures. Draw chart series, map regions and row-supplied BLOB images. | Track preservation, inspection, rendering, editing and creation separately for each control and format family. Each claimed operation gets a focused test and an installed-editor case. Check cross-tab totals, plotted values and map regions against known inputs. |
| Legacy formats and optional upgrade | Collect versioned fixtures alongside the other milestones. Decode one format family at a time. **Save** and **Save As** retain the source format. Offer **Upgrade a copy** for a named, tested target, even for a read-only source. | Test same-format edits wherever the writer supports them. For an upgrade, open the new copy independently and compare sections, links, formulas and output. Verify the original's hash. If conversion would lose a feature, identify it and refuse the conversion. |

OLAP grids need a genuine example before we claim support. A synthetic file can exercise the parser while we look for one. For Flash and other opaque embeddings, the acceptance test compares their stored bytes after an unrelated edit. OLE previews use the stored presentation.

## Control authoring parity

The Visual Studio and VS Code toolbars now insert text, lines, boxes and scalar database fields in writable sections, including embedded reports. The scope for the remaining authoring work includes the families below. SAP also exposes groups and summaries on its Insert Tools toolbar. [SAP Crystal Reports Insert Tools](https://help.sap.com/docs/SAP_CRYSTAL_REPORTS/dfc124becfa845ffa91b1e717b20e3ec/4745a0b36e041014910aba7db0e91070.html) · [SAP Crystal Reports 2025 User Guide](https://help.sap.com/doc/37c8938b12384f399940e22b7315979f/2025/en-US/cr2025_usergde_en.pdf)

| Family | Existing native editor support | Remaining authoring work |
| --- | --- | --- |
| Text, lines and boxes | Insert, move and size. Edit single-run text and its uniform font. | Delete, rich text and embedded fields, line and border styles. |
| Fields and headings | Place a scalar database field from the saved schema, inspect existing fields, rebind compatible database fields and edit static headings. | Extend native storage type coverage. Place formula, parameter, special, group-name, template and running-total fields. Author their definitions and verify their values. |
| Groups and summaries | Read group bands and placed field references. | Insert groups and summaries, configure grouping and evaluate totals. |
| Pictures, BLOB fields and OLE | Move existing placements and display supported cached pictures. | Insert pictures, bind BLOB data, and author embedded or linked OLE objects. |
| Subreports | Open and edit a supported child design and its existing placement. | Insert or import a subreport and configure its links and parameters. |
| Cross-tabs | Inspect axes, edit selected settings and preview one measure. | Insert a grid, edit axes and measures, and lay out the resulting cells. |
| Charts and geographic maps | Inspect stored settings, edit titles and move frames. | Insert, bind and render series or geographic regions. |
| OLAP grids | A genuine test fixture is still needed. | Read, insert, configure and render an independently verified grid. |
| Legacy Flash | Preserve the stored bytes on unrelated edits. | Playback and authoring are excluded by project decision. |

Verify each new authoring operation through both installed editors. Save from one, reopen in the other, and compare the native source, geometry and rendered values. Turn each confirmed compatibility or editing bug into a failing regression test before fixing it.

Use redistributable fixtures in public CI. Keep customer reports, renders, data and connection details in private QA. Use a licensed SAP designer on a separate Windows VM to open a saved copy and export a reference page. Tagua can provide a second comparison of a user workflow. Base the compatibility specification on published documentation and observed behavior. Record the product version, input, operation and result.
