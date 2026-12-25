# Report workflows and print references

Start with the invoice handoff. It checks whether an edit in one editor survives a save in the other. It also checks that the child rows, amounts and page breaks survive both edits.

## First workflow

1. Copy `tests/fixtures/meridian/CustomerStatement.rpt` and load `InvoiceHandoff.json` from the same folder.
2. Use the saved test inputs for Customer, StatementDate and ReportingCurrency. Keep the report date and child rows fixed.
3. Change the main heading in Visual Studio. Save the copy, preview it and export the PDF.
4. Open the copy in VS Code. Check the heading, change the child heading and save. Export again.
5. Reopen the file in Visual Studio. Check both headings, the total of 174.75 and all three pages.
6. Compare the exported pages with the previews. Check that the child edit left the parent-only pages unchanged.
7. Check that the original file still has the same hash.

[The Windows test](../tools/Test-InvoiceHandoff.ps1) specifies the expected text at each step. A matching Crystal export of this edited invoice is missing.

### Two objects with the same name

An object name identifies an object only within its own report. [The shared name test](../tools/Test-SharedNameHandoff.ps1) puts a label called `SharedNote` in the invoice and in its child report. Visual Studio sets the parent label to Arial 14 and adds a field. VS Code changes the caption of the child label and adds a field there. Visual Studio opens the result.

Each saved file is checked for the position, font and caption of both labels. Each editor also undoes and repeats an insert, saves without edits and tries to save over a file it cannot write. The last valid file must remain. Both editors print the invoice with no rows, two rows and 120 rows. The test keeps its reports and PDFs so that another reader can check them.

## Coverage by task

The examples use fictional data. Paths for reports and data start at [tests/fixtures](../tests/fixtures). Native means a later editable RPT file. Record the writer version separately if known. The desktop hosts are Visual Studio and VS Code. App rows use the .NET printing API. Unless a row says otherwise, the output is a PDF and the test supplies no prompts. A native file with no writer version listed has an unverified writer version. Treat the matching SP40 export as missing unless the row identifies archived pages.

**Tested** means the linked check covers the stated operation. **Missing** means the feature or reference is absent. **Open** means the operation needs verification. Each result applies only to the named example. A test of the engine leaves the installed editor check open. The table describes version 0.3.279. The Visual Studio tests run on Visual Studio 2026, the VS Code tests on VS Code 1.149.0 for Windows and Linux.

| Report and task | File, input and host | Read | Edit | Create | Expected result or gap |
|---|---|---|---|---|---|
| Invoice with child rows, save between editors | Native, invoice inputs above, desktop | Tested | Tested | Open | Three pages and the same total in both editors. See the first workflow. |
| New table report, place a field and refresh | Native, `meridian/PreviewCustomers.sqlite`, Microsoft.Data.Sqlite, desktop | Tested | Tested | Tested | [New table tests](../tests/RptStudio.Tests/NewTableTests.cs) check printed rows in the engine. [VS Code](../src/RptStudio.VSCode/test/new-sqlite-report.cjs) and [Visual Studio](../tools/Test-BlankReport.ps1) create and reopen the report. [Both](../tools/Test-SqlitePreview.ps1) [editors](../src/RptStudio.VSCode/test/sqlite-preview.cjs) refresh a changed row and cancel a locked refresh in another report. Visual Studio does not yet place a field in the new report and print it. |
| SQL Server report, choose a table or view | Native, [fixture setup](../tools/New-SqlServerFixture.ps1), LocalDB, desktop | Tested | Tested | Tested | [Source tests](../tests/RptStudio.Tests/SqlServerReportTests.cs) cover settings and failures. [Both editors](../tools/Test-SqlRefresh.ps1) refresh no rows, one row and several pages, cancel a waiting refresh, time out and retry. Each run logs the ODBC driver and server versions. A named server, its permissions and a print reference remain open. |
| Conditional colors, edit the stored formulas | Native, `meridian/ConditionalFormatDialects.rpt`, desktop, offline | Tested | Tested | Open | Check Crystal and Basic edits in [Visual Studio](../tools/Test-ConditionalFormats.ps1) and [VS Code](../src/RptStudio.VSCode/test/conditional-formats.cjs). Check the stored syntax after reopening. |
| Turned text, vertical alignment, field indents and picture borders, print | Native, generated `ObjectLooks.rpt`, invented rows, engine and desktop | Tested | Tested | Tested | [Print tests](../tests/RptStudio.Tests/ObjectLookPrintTests.cs) check fixed values and formulas on two pages, in the main report and a subreport, and on the frame of a subreport. The [cross-tab tests](../tests/RptStudio.Tests/CrossTabLookTests.cs) turn and align each kind of cell. The canvas tests for [VS Code](../src/RptStudio.VSCode/test/object-looks.cjs) and [Visual Studio](../tools/Test-ObjectLooks.ps1) check both rows. No Crystal print of these settings is available. |
| Currency, read two tables with the same column names | Generated native layout, synthetic joined rows, engine | Tested | Tested | Tested | [Currency tests](../tests/RptStudio.Tests/QualifiedCurrencyTests.cs) check each row and both field orders. The same value in both tables hides an incorrect binding. |
| Multiple values, change prompts and print | Native, `MultiValuePrompts.rpt` and its JSON prompt lists, engine | Tested | Tested | Open | [Prompt tests](../tests/RptStudio.Tests/MultiValueParameterTests.cs) check printed values. [Mixed value tests](../tests/RptStudio.Tests/MixedParameterValueTests.cs) check ranges together with single values. |
| Names in different case, filter by one value, a list, a range and a mix | Generated native layout, invented rows with trailing spaces, engine | Tested | Tested | Tested | [Comparison tests](../tests/RptStudio.Tests/TextComparisonTests.cs) check 29 conditions in nine places, with the report option on and off, in English, Norwegian and Turkish. The option switched off and padded names have no SAP reference on disk: unmeasured. |
| Times of day, compare, hide, select, group and print | Generated native layouts and `TemporalTimes.rpt`, invented rows, engine | Tested | Open | Open | [Time tests](../tests/RptStudio.Tests/TimeValueTests.cs) check 16 conditions on a time column and on calculated, read-time and shared times, in the main report and in subreports with and without a link. They include midnight, the last second of the day, a null time, lists, ranges and date literals. No SAP page on disk shows these reports: unmeasured. |
| Formula, divide by zero or cut text at a computed position | Generated native layout, engine | Tested | Tested | Tested | [Operand tests](../tests/RptStudio.Tests/ComputedOperandTests.cs) check the message, the row and the values that print. No SAP page on disk shows these messages: unmeasured. |
| Parameter list, fetch keys, import a CSV file and print | Native, `meridian/GroupDrawings.rpt`, `meridian/PreviewCustomers.sqlite`, a generated CSV file, engine and desktop | Tested | Tested | Tested | [List tests](../tests/RptStudio.Tests/ParameterListTests.cs) check that the printed rows and totals follow the chosen keys after reopening, and that a refused source leaves the list. [VS Code](../src/RptStudio.VSCode/test/parameter-lists.cjs) and [Visual Studio](../tools/Test-ParameterFields.ps1) import a file, refuse a value with two labels and cancel a pick. VS Code also fetches from SQLite. A SQLite fetch in Visual Studio, a SQL Server fetch in either editor and the SP40 import format remain open. |
| Invoice aging, change a grid calculation | Native, `meridian/InvoiceAging.rpt`, fictional rows, engine | Tested | Tested | Open | [Grid tests](../tests/RptStudio.Tests/CrossTabCalculationTests.cs) check calculations. Verify new grids with multiple levels separately. |
| Sales cross-tab, insert and change levels | Native, `CrossTabSales.rpt`, invented rows, desktop | Tested | Tested | Tested | [Level tests](../tests/RptStudio.Tests/CrossTabLevelTests.cs) check every cell, subtotal and total of a similar report against a hand count, in the engine's preview and over six PDF pages. [Both editors](../tools/Test-InsertCrossTab.ps1) insert, move, undo and reopen the other editor's levels. A suppressed subtotal is left out on each axis; the option is read from grids in public reports. Neither editor test prints the grid. A grid from Crystal Reports takes no new levels. Inner subtotals and multi-level print have no SAP reference on disk: unmeasured. |
| Group percentage, choose the total and print | Native, generated two-level report, invented rows with nulls and zero totals, a pinned public report, desktop and engine | Tested | Tested | Tested | [Percentage tests](../tests/RptStudio.Tests/GroupPercentageTests.cs) check each value against a separate calculation, the stored records against the public report, and that report's shares against Crystal's. [VS Code](../src/RptStudio.VSCode/test/summary-functions.cjs) and [Visual Studio](../tools/Test-SummaryFunctions.ps1) add one, undo, reopen and export it. A weighted average is stored as in a public report. No report from Crystal has a correlation or covariance placed in a group: print only. No Crystal print of a two-field summary is on disk: unmeasured. |
| Monthly chart, print stored rows | Native, pinned SavedOrders fixture, saved cache, engine | Tested | Tested | Open | [Chart tests](../tests/RptStudio.Tests/ChartTextPrintTests.cs) check six pages, colors and searchable labels. Shapes lie within about one SP40 chart pixel of the archived pages, and text within 1 pt (0.3.268). |
| New chart, choose type and values, print | Native, generated `Sales` table, two values with a missing, a negative and a zero value, VS Code and engine | Tested | Tested | Tested | [Chart authoring tests](../tests/RptStudio.Tests/ChartAuthoringTests.cs) and the [VS Code chart test](../src/RptStudio.VSCode/test/chart-expert.cjs) change the type and values, undo and reopen. [Print tests](../tests/RptStudio.Tests/ChartAuthoringPrintTests.cs) check the drawn values of seven types, and the axis of the five that have one. The Chart tool and Chart Expert have no test in installed Visual Studio. Only one-series column charts have an SP40 reference. |
| Text with styles, a field, a line break and a formula, write and print | Native, SP40-saved `EmbeddedPrintCounter.rpt` and a new text object, desktop and engine | Tested | Tested | Tested | [Text tests](../tests/RptStudio.Tests/TextContentTests.cs) check that every stored text of the test reports takes an edit and gives its bytes back. [Print tests](../tests/RptStudio.Tests/TextContentPrintTests.cs) cover fixed and growing boxes at a page break. The desktop tests save the text in one editor and change it in the other. They do not print it. No SP40 page has two sizes on one line, so its position is unmeasured. |
| Special fields in a text, print | Native, generated from a bundled fixture, engine | Tested | Tested | Tested | [Special field tests](../tests/RptStudio.Tests/SpecialFieldPlacementTests.cs) check that each field keeps its own value when a parameter or another field later gets the same name. |
| Columns and formulas with nearly the same name, print | Native, generated reports, invented rows, engine | Tested | Open | Open | [Name tests](../tests/RptStudio.Tests/PrintFieldNameTests.cs) print each report with plain names and with names such as `Net-Amount` and `Net_Amount`, and compare the text, also in a linked subreport. The editor does not offer such fields for a new cross-tab. |
| Parameters and repeated fields in a row of Details, print | Native, generated report, invented rows, engine | Tested | Open | Open | [Placement tests](../tests/RptStudio.Tests/RepeatedPlacementPrintTests.cs) compare seven parameter types with the report header, and check the font, color and decimals of each of two placements. |
| Group selection, cross-tab preview and print | Native, generated report, invented rows, engine | Tested | Open | Open | [Group selection tests](../tests/RptStudio.Tests/CrossTabGroupSelectionTests.cs) compare the preview with the print. [Late value tests](../tests/RptStudio.Tests/LateSelectionTests.cs) check the warning about a selection that reads a value of the print. |
| Special fields for the file, data and groups, place and print | Native, bundled fixtures with invented values, engine | Tested | Tested | Tested | [Special field value tests](../tests/RptStudio.Tests/SpecialFieldValueTests.cs) send each field through the requests of both editors, reopen the report and check two pages with a fixed clock. No Crystal export with these fields is known. |
| Subreport link, create its parameter | Native, bundled fixture with invented rows, engine | Tested | Tested | Tested | [Typed link tests](../tests/RptStudio.Tests/SubreportTypedLinkTests.cs) check Boolean, Date and DateTime keys for two parents, a missing key and a time part. |
| Rows without a needed column, print | Native, fictional JSON rows, `DataTable` and `DataSet`, engine | Tested | Open | Open | [Missing column tests](../tests/RptStudio.Tests/MissingColumnTests.cs) check that a warning names the column and the subreport. In JSON, a field that the report only prints gives no warning. |
| Lines and boxes around nested groups, print | Native, `meridian/GroupDrawingsNested.rpt`, generated footers, engine | Tested | Tested | Open | [Nested group tests](../tests/RptStudio.Tests/NestedGroupDrawingTests.cs) move the last row over a page end, also in a subreport, with footers that grow as one band or as a row of printing cells. SAP exports cover fixed footers. Hidden and growing footers have no Crystal reference. |
| Legacy design, review losses and upgrade | 8.5, `Legacy85Upgrade.rpt`, desktop, offline | Tested | Missing on original | Tested for copies | [Copy tests](../tests/RptStudio.Tests/Legacy85/UpgradeCopyTests.cs) cover the new file. Check seven sections, two omitted search formulas and unchanged source bytes. |
| Legacy design, print an upgraded copy | 8.5 to Schema-7, 23 pinned designs, synthetic JSON tables and prompts, engine | Tested | Tested on four copies | Tested for copies | Compare both selections with archived pages. Check charts and cross-tabs separately from amounts. [Both editors](../tools/Test-UpgradeHandoff.ps1) edit three chart titles and the lines of a cross-tab. [Placement tests](../tests/RptStudio.Tests/Legacy85/UpgradedPlacementTests.cs) hold the three charts to the places and line widths of the SP40 pages, and the cross-tab to its places. |
| Catalog, supply linked tables from an app | Native, `meridian/ProductCatalog.rpt`, [DataSet example](examples/PrintFromDataSet/Program.cs), app | Tested | Open | Open | [DataSet tests](../tests/RptStudio.Tests/DataSetReportTests.cs) check saved links. A print from the consuming application is missing. |
| Invoice, print for two customers from an app | Native, `meridian/CustomerStatement.rpt`, linked tables and prompts as JSON, engine | Tested | Open | Open | [Application tests](../tests/RptStudio.Tests/ApplicationPrintTests.cs) print both customers in one process, one at a time and at once, and again after a failure. The tests stand in for an application. No application that uses the printing package has been identified, so its print and export remain open. |
| New design, supply a table from an app | Native, [DataTable example](examples/PrintFromDataTable/Program.cs), app | Tested | Tested | Tested | [DataTable tests](../tests/RptStudio.Tests/DataTableReportTests.cs) cover the API. Compare the target application's PDF and physical output separately. |

## Checks in both editors

| Action | Visual Studio | VS Code |
|---|---|---|
| Create from the example SQLite database | [Tested](../tools/Test-BlankReport.ps1) | [Tested](../src/RptStudio.VSCode/test/new-sqlite-report.cjs) |
| Open a context menu on the canvas | [Tested with the menu key](../tools/Test-Canvas.ps1). The right-click check needs an interactive desktop (`-Mouse`). | [Tested with a formula](../src/RptStudio.VSCode/test/report-scripts.cjs) |
| Edit a format and reopen a saved formula | [Tested with Crystal and Basic colors](../tools/Test-ConditionalFormats.ps1) | [Tested with a Basic duplicate condition](../src/RptStudio.VSCode/test/report-scripts.cjs) |
| Change the script language and save | [Tested with Basic and Crystal](../tools/Test-FormulaWorkshop.ps1) | [Tested with Basic and Crystal](../src/RptStudio.VSCode/test/report-scripts.cjs) |
| Mix styles and fields in a text object | [Tested](../tools/Test-FormattedText.ps1) | [Tested](../src/RptStudio.VSCode/test/formatted-text.cjs) |
| Reopen the other editor's formatted text | [Tested after a VS Code edit](../tools/Test-FormattedText.ps1) | [Tested after a Visual Studio edit](../src/RptStudio.VSCode/test/formatted-text.cjs) |
| Reopen the other editor's saved invoice | [Tested after the child edit](../tools/Test-InvoiceHandoff.ps1) | [Tested after the parent edit](../tools/Test-InvoiceHandoff.ps1) |

For each editable example, open the object from the canvas and outline. Right-click it and check the properties. Change one setting in Format Editor. Undo, redo, save and reopen in the other editor. Repeat for a new object. Check Crystal and Basic separately. Record the host version, command, saved value and PDF for each result.

The [control checklist](../ROADMAP.md#control-authoring-parity) tracks the remaining objects. Keep drawings across pages, running totals, subreport links, maps, OLAP grids and the insertion of OLE objects in scope. The editors print to a queue at actual size ([queue tests](../tests/RptStudio.Tests/SystemPrintQueueTests.cs)). Results on paper, exports beyond PDF and the target application's driver and paper settings remain open.

## Comparing prints

Keep the report bytes, rows, prompt answers, clock, fonts, paper and reference pages fixed. Record substituted fonts. Keep these counts separate.

* Print each of the 23 upgrades with its selection and with all three rows. Compare text, warnings and page count separately.
* Score the 615 historical references twice. The second view corrects six inputs. Count the 40 child reports separately.
* Compare 510 further pairs, including eight that require saved rows. Exclude the 40 temporary rule changes, 18 clock controls and two missing prompt cases from this score.
* Compare 3,000 runs with the previous build. Check each refused input and its diagnostic. A refusal does not count as a matching PDF.

For each page, record words, positions, font differences and graphics. Record missing references and any checks the measurement omits. Text agreement alone cannot establish image placement, drawing order or printer output.

### Baseline for 0.3.263, with later results

Each result names its version. Results for 0.3.278 are given where a print of that version was scored. The other sets were not scored again.

The comparison on 21 December 2026 used the source tree at `dd4eeb23` and archived SP40 pages. The historical results use the fixed clock from the previous build of that tree. The further pairs use a fresh render. Both use substitute fonts on Linux. The visible score accounts for clipping. The strict score retains the original text and shape measurements.

| Set | Strict report matches | Strict page matches | Visible report matches |
|---|---:|---:|---:|
| Historical | 577/615 | 1,011/1,082 | 599/615 |
| Same references with six input corrections | 583/615 | 1,021/1,082 | 605/615 |
| Child reports | 40/40 | 40/40 | 40/40 |
| Further pairs | 398/510 | 1,538/1,744 | 398/510 |

On 0.3.278, the historical set has the same strict result: 577/615 reports and 1,011/1,082 pages. The comparison covers 2,954 prints, of which 682 come from archived SP40 inputs.

On 0.3.263, all 510 pairs agreed on page count and words per page. The 112 differences involved 64 child headings, 36 layouts without explicit margins, four currency positions and eight charts. Repeat the comparison with Tahoma before attributing a difference to font metrics. Since 0.3.269 the 36 layouts without explicit margins print with SP40's 18 pt margins and match 1:1. In the eight charts, on 0.3.268, bars, grid lines and color keys lie within about one SP40 chart pixel (0.75 pt, the largest difference is 0.78 pt). SP40's own two prints of that chart differ by one pixel.

The separate 8.5 comparison on 0.3.263 matched normalized text on 41 of 46 prints in each of en-US and C.UTF-8. The five differences occurred after clearing the selection. One affected currency formatting. The other four involved charts and a cross-tab. On 0.3.271, all 46 prints had SP40's page count and text, with dates and times masked. This compares text, not placement.

In the three upgraded charts, columns, lines and text lie within 0.5 pt of SP40's print of its own upgraded copy, and the lines are as wide. SP40 prints the category labels of the 8.5 original smaller than those of its upgraded copy, which leaves room for a plot up to 5.4 pt taller. An RptStudio copy stores the same text settings as SP40's copy and follows that print. In the cross-tab, text lies within 0.4 pt and the last rule within 0.65 pt: the row of totals is as high as the other rows.
