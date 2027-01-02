# RptStudio

RptStudio opens Crystal Reports `.rpt` templates in Visual Studio, Visual Studio Code or a local browser. Edit report layouts and embedded subreports, then save a native `.rpt` file. Its report engine runs on .NET 10 without the SAP runtime.

Start with [the user guide](docs/user-guide.md). It says where the packages are, how to check, install and upgrade them, and what version 0.3.309 can do. See the [compatibility table](ROADMAP.md#compatibility-at-03278) for the workflows each desktop editor supports, the Windows checks still open and the limits of the archived print comparisons.

For a source build, clone with `git clone --branch main --recurse-submodules https://github.com/io7/RptStudio.git`. In an existing checkout, run `git submodule update --init vendor/majorsilence.crystal` to get the pinned report parser. Both extension installers bundle the compiled parser.

Install the exact .NET SDK version in [global.json](global.json) before you build from source. Run `dotnet --version` in the repository root to check it.

## Edit in Visual Studio Code

You need VS Code 1.90 or later. Install the .NET 10 runtime on the machine running VS Code's extension host, and make `dotnet` available on its `PATH`. Sign in to GitHub and open a successful **VS Code editor** run for the commit on `main`, pull request or release branch you want to try. Download **RptStudio-VSCode** from **Artifacts**, unzip it and run **Extensions: Install from VSIX…** on `rptstudio-vscode.vsix`. The [user guide](docs/user-guide.md#2-check-the-packages) explains the record beside the package and how to go back to an earlier version.

To start a report, choose **RptStudio: New Blank Report** in the Command Palette and enter a new `.rpt` filename. The designer opens the report header, page header, details, report footer and page footer. Choose **Text** and click a section to place your first label.

To start with a table, run **RptStudio: New Report from SQLite…**. Choose a local database, a table and the fields you need. Save the design under a new `.rpt` filename. The editor opens five empty sections. Select **Field**, choose a source and click **Details** to place it.

For SQL Server, run **RptStudio: New Report from SQL Server…** in a trusted local window. See [SQL Server setup and refresh](#use-a-sql-server-table-or-view).

Open a local `.rpt` file or select **Reopen Editor With… → RptStudio Report Designer**. The extension uses the same designer as the browser and runs the report engine locally over standard input and output. Save, Save As, undo, redo, revert and unsaved-document recovery use VS Code’s document commands. The controls toolbar places text, lines, boxes and database fields in writable sections. Drag a control to move it, or right-click to open its properties.

To build the VS Code package from source, run `npm ci` and `npm run package` in `src/RptStudio.VSCode`.

## Edit in Visual Studio on Windows

The extension targets x64 Visual Studio 2022 version 17.14 and Visual Studio 2026. Install the x64 .NET 10 runtime if you do not already have the x64 .NET 10 SDK.

1. Sign in to GitHub and open a successful **Visual Studio editor** run for the commit on `main`, pull request or release branch you want to try. Under **Artifacts**, download **RptStudio-VisualStudio-x64** and extract `RptStudio.vsix`.
2. Close Visual Studio, open the VSIX, and select the Visual Studio installation you use.
3. In Visual Studio, open `samples/ReportCustomer.rpt`. If you have another Crystal designer installed, use **Open With… → RptStudio Report Editor**.
4. Select **Customers List** in the report outline or on the page. At the bottom of the outline, choose **Report tools** and change **Label text**.
5. Press **Ctrl+S** to save, or use **File → Save As** to write a separate report.

Open **Report tools** whenever you need the drawing controls, group summaries or cross-tab previews. A bundled process runs the .NET 10 report engine. If another program changes the source file while the tab is open, use **Save As** to keep your edits.

Choose **File → New → RptStudio Report…** to create the same blank design in Visual Studio. Both editors create the fixed-key Unicode format with schema-7 section records. SAP Crystal Reports for Visual Studio SP40 opened and saved the blank report from 0.3.80. If SAP reports an unknown database connector on a blank template created with RptStudio 0.3.79 or earlier, open it in RptStudio, make a design edit and save.

For a new report with database fields, choose **File → New → RptStudio Report from SQLite…**. Choose the database and table, select the fields, then choose **Next** and enter an unused `.rpt` filename.

For SQL Server, choose **File → New → RptStudio Report from SQL Server…**.

To build the installer on Windows, run `./tools/Build-Vsix.ps1` with the .NET 10 SDK and Visual Studio MSBuild installed. The script writes `artifacts/RptStudio.vsix`.

## Draw a diagonal in Visual Studio or VS Code

Both editors start in **SAP compatible** mode. Open the compatibility menu on the report toolbar and choose **Extended**. The choice applies to your other reports in that editor. It does not change the report file.

Choose **Diagonal**. Click to place a short line, or drag from top left to bottom right within one section, or in the main report from a group header of one section to its group footer. Use **Position and size** to change the width and height in twips. Choose a single, dashed or dotted line. Dashed and dotted lines use a stroke width of zero.

Both modes keep and print existing diagonals. Open **Extended features** to find them in the main report and its subreports. SAP’s designer may straighten them when you edit the report there.

## Run the browser editor

From the repository root, run this command with the .NET 10 SDK.

```sh
dotnet run --project src/RptStudio.Web
```

Open http://127.0.0.1:5188 in your browser. The editor opens the included customer-list template. Report files are processed in memory by the local .NET application.

1. Select **Customers List** on the page.
2. Change **Label text** to **Customer directory**.
3. Select **Save copy**. The browser downloads `ReportCustomer-edited.rpt` and the editor opens the copy.

Use **Open report…** to try your own file. **Layout preview** hides the design guides. Database fields appear as placeholders. The browser editor has no toolbar for new controls, no print preview and no PDF export. Use a desktop editor for those.

Select an **OLAP grid** in the outline to inspect its row and column levels, filter dimensions, selected members and data cell definitions. You can edit nearby headings and save the native report. In the desktop editors, print preview cannot display cube values yet: it makes no PDF and names each grid, its subreport and what is missing.

## Use a SQL Server table or view

Use SQL Server 2016 or later. Install the 64-bit Microsoft ODBC Driver 18 for SQL Server on the editor machine. The editor can also use Driver 17 when 18 is absent. Use an account with read access to the source. The editor uses your current Windows identity or Kerberos credentials. Network connections require encryption and a trusted server certificate. Enter only a server you trust.

On Windows, enter `(localdb)\MSSQLLocalDB` or the name of your own LocalDB instance after `(localdb)\`. LocalDB uses a local pipe without TLS. Other names, including `localhost`, still require a trusted certificate.

1. In Visual Studio, choose **File → New → RptStudio Report from SQL Server…**. In VS Code, open the Command Palette and run **RptStudio: New Report from SQL Server…**. Enter a server name, `server\instance` or `server,port`, then the database name.
2. Choose one table or view. Select 1 to 256 fields and save under a new `.rpt` filename.
3. Select **Field**, choose a source and click **Details**. Save the design.
4. Open **Print preview → Preview data → Refresh from SQL Server…**. Enter the connection again. Choose a matching table or view and a field to sort in ascending order. Use a unique key for running totals. Rows with the same key can change places.
5. Check the row count and the order before you choose **Save PDF…**. If the refresh fails, [refresh the main report](#print-preview-and-pdf-export) before you export.

The design stores the table or view name and field definitions. The server, database, schema name, credentials and rows stay out of the report. Opening a design makes no connection. Each refresh checks the selected source against the saved fields. You can also supply matching JSON. The preview data box and exported PDF can contain the values you read.

The picker supports text, GUIDs, integers, floating point numbers, money and decimals with up to 28 digits of precision. If a floating point value would lose precision in the print engine, the refresh stops. You can return that field as text from a view. The picker maps bit values to 0 or 1 and dates and times to ISO text. It omits unsupported fields, including binary data. Use a view to rename fields that contain periods or braces, filter a large table or combine several tables.

A refresh accepts up to 10,000 rows, two million cells and 8 MiB of preview data. A larger result stops the refresh. The picker accepts up to 32,768 visible catalog columns. RptStudio issues read-only queries. It does not run SQL from a report, prompt for a password or follow a saved connection. Joins in the designer, stored procedures, SQL Server subreports and SQL login prompts are outside this workflow. Opening these offline designs in SAP Crystal Reports still needs testing.

## Print preview and PDF export

Use **Field** to place **Record Number** in Details or in a group header of the main report. Print preview and PDF export number the selected rows in print order. The count starts at 1 and continues across groups and pages. When no records match, a visible **Record Number** in the main report’s Details or group header prints 1 in the empty section. The data fields stay blank.

To open results stored in a report, choose **Print preview → Preview data → Use saved rows**. Both editors read complete scalar caches offline and show separate counts for the main report and embedded subreports. Each placement applies its own saved links to the child rows. If saved rows are missing, incomplete or unreadable, the editor refuses the load.

For a saved text interval, expand **Report parameters** and edit its lower or upper bound. Use **Unbounded** to remove a limit. An enabled empty text box represents the empty string. Choose **Apply parameters** to check the selected names, or **Reset parameters** to restore the native interval. Try the [customer name range](tests/fixtures/StringRangeCustomers.rpt) with its [five customer rows](tests/fixtures/StringRangeCustomers.json).

A new SQLite design stores one table name and 1 to 256 field definitions. The database path and rows stay out of the report. Use **Refresh from SQLite…** each time you need to load rows. You can also supply matching JSON to the preview or print engine.

The SQLite picker scans up to 512 ordinary tables and 8,192 columns. Hidden, generated and unsupported columns count toward the scan limit. The picker lists ordinary tables with declared text, integer, real or decimal columns. It skips views, hidden and generated columns, BLOBs and unsupported types. The picker also skips tables whose names or column names differ only in letter case. Table and column names can have up to 128 characters. Avoid periods, braces and surrounding spaces. A table name cannot start with `@`, `?` or `#`. RptStudio uses an offline ADO.NET schema for these designs. Opening them in Crystal still needs testing.

To refresh from a local SQLite test database, open **Print preview → Preview data → Refresh from SQLite…** and choose the file. Supply a table for each alias listed under **Report tables and links**, with the report's column names. For an existing database picture, store the PNG, JPEG or BMP in its BLOB column. In JSON preview rows, supply a base64 string under the same field or use `null` for an empty picture. Keep the preview within 8 MiB of JSON and two million cells. The editor reads a snapshot from the selected database and shows its rows in the preview data box. Choose the file again to read later changes.

In Visual Studio or VS Code, choose **Print preview** to paginate the current design, including unsaved edits. Use **Previous page** and **Next page** to review the output. **Page text** exposes each page's text for selection and assistive technology. **Save PDF…** exports the same document shown in the preview. **Return to design** keeps your selection and pending edits.

**Print…** sends the displayed document to a printer. The default is actual size, on the report’s paper and in its orientation. If the printer does not offer that paper, nothing is printed and the message names the paper. **Fit to page** scales every page to the printer’s paper instead. Copies come out in page order.

- Visual Studio opens the Windows print dialog. Choose the size beside **Print…**, and the printer, pages, copies and printer settings in the dialog.
- VS Code opens its own dialog with printer, pages, copies and size. It lists the printers of the computer where the extension runs. Tray and two-sided printing follow the printer’s defaults. Windows printers that ask for a file name, such as Microsoft Print to PDF, are not in the list: use **Save PDF…** for that. On Linux and macOS, VS Code uses the system’s `lp` command.

RptStudio follows the job for up to 30 seconds after it is sent, and then tells you what the print queue says: finished, still waiting, removed, or stopped by an error such as a paused or offline printer. It calls a report printed only when the queue does. **Cancel printing** takes the job out of the queue. If a printer cannot be reached, choose **Save PDF…** and print the file from another program.

If you cancel a refresh, you can still export a valid preview. If the refresh fails, the editor marks the last good pages **Previous preview**. You can still read those pages. **Print…** and **Save PDF…** stay disabled across all tabs until you successfully refresh or render the main report.

To update the preview, switch to **Main report** if a subreport tab is active. Correct the cause shown in the error message.

- Choose **Apply data** or **Open JSON…** under **Preview data** to render valid JSON rows.
- Choose **Use saved rows**, **Refresh from SQLite…** or **Refresh from SQL Server…** to load rows from a valid source.
- Choose **Apply parameters** or **Reset parameters** under **Report parameters** to apply valid parameter bounds.
- Choose **Return to design** to fix the layout, formula or parameter settings, then open **Print preview** again.

To print with local data, expand **Preview data**. Paste a JSON array of main-report rows and choose **Apply data**, or choose **Open JSON…**. For a report with embedded subreports, supply a row array for each child under its report or placement name. If the name identifies more than one embedded design, use the native storage paths shown in the error, such as `/7` and `/7/8`. This applies to both `subreports` and `subreportParameters`. Several placements of the same design can still share one set of rows. This example works with `tests/fixtures/ComponentGallery.rpt`.

```json
{
  "rows": [{"CustomerID": 7, "CustomerCity": "Mainville"}],
  "subreports": {"Subreport1": [{"CustomerID": 1001}, {"CustomerID": 1002}]}
}
```

When you supply preview rows, the editor warns if a subreport requests data you left out. Check the name and path in the warning. Supply the rows under `subreports`, or use an empty array such as `"Subreport1": []` when there are no rows. You can still export the preview.

The editor also warns if the rows have no column for a field that chooses the lines or makes a total. Such a field is in a selection formula, a group, a subreport link, a cross-tab, a chart, a summary or a running total. Without the column, an invoice can print with no lines and no total. Add the column to the rows, with `null` where a row has no value. A field that the report only prints stays blank without a warning.

A selection chooses the records or groups before the report prints. If a formula that it uses reads a value that comes later, such as a running total, a summary, a shared variable or `PageNumber`, the print can have the wrong records. The print preview then names the formula and the value.

Two columns or formulas whose names differ only in spaces or special characters, such as `Net-Amount` and `Net_Amount`, each print their own value. A percentage or a weighted average of such a field prints blank with a warning. Two such parameters stop the print, and the message names them. A field that is placed twice in one row of Details has its own font, color and number format in each place.

The preview starts with empty data. It uses the supplied rows offline. Charts, cross-tabs, zero-row headers and print-time formulas can differ from SAP output. Pre-Unicode archives support inspection and byte-preserving Save As.

To try a formula group, open [TransitTime.rpt](tests/fixtures/meridian/TransitTime.rpt) and apply its [shipment rows](tests/fixtures/meridian/TransitShipments.json). The report calculates transit days from pickup and delivery times. The two-day group contains two shipments with a total freight cost of 15.00. The five-day group contains one with a cost of 13.00. Select the group header in the report outline and choose **Descending**. Print preview shows the five-day group first. Save the report and open it in the other editor to see the same order.

Choose **Subreport** in the main report. To start an empty design, choose **New blank subreport**, enter a name if needed and click the section where it should appear. Right-click the placement and choose **Edit Subreport** to add content to its report header, details or report footer. The parent file contains the design. To style an on-demand subreport caption, right-click the placement, choose **Format Object**, and use the **Font** tab.

To use an existing design, leave **Existing report…** selected, click a section and choose a local `.rpt`. You can move the source file after saving. Page headers and footers from the source become additional report headers and footers. Try it with the [customer list](samples/ReportCustomer.rpt). New and imported placements are unlinked.

Crystal gives the combined header or footer one **Hide (Drill-Down OK)** setting. If the source needs different settings for sections that can appear during drill-down, the editor explains the conflict and leaves the parent as it was.

Choose **Picture**, click the report section where it belongs and select a PNG, JPEG or BMP. The picker accepts single-frame images up to 4 MiB and 2,097,152 pixels. The report embeds a 96-DPI bitmap. A JPEG keeps its stored orientation and transparent areas print on white. Reopen the report in either editor and move or resize the picture in its properties.

To print a picture from each database row, select **Field**, choose a source under **Database picture** and place it in a section. In the sample product catalog, select `supplier.logo` and open `tests/fixtures/LinkedProducts.json` in print preview. Each product prints with its supplier’s logo.

To change an existing database picture, select it and choose **Picture field** in Properties. In the product catalog, changing `image1` from `product.image` to `supplier.logo` prints the supplier logo in the original photo’s position and size. Undo restores the previous field. Open **Format Object → Picture** to set its width and height in twips (1,440 per inch). For an uncropped bitmap or database picture with a known original size, enter a scale percentage for either axis. The other measure updates as you type. **Common → Suppress → x+2** controls which rows show the picture. The Format Editor also supports pictures saved without an explicit Common or Border record.

Select a supported line or box and open its **Drawing style** properties. Choose a line pattern, enter its width in twips (20 twips = 1 point) and set its color. A box also has a fill color. Clear the fill field to make the box transparent. Choose **Apply drawing style** and save the report. You can reopen the native copy in the other editor. The style editor is available for stored line and uniform box border records.

In Visual Studio or VS Code, select an upright line or box with an editable endpoint. Choose the **End section**, enter an **End offset (twips)** measured from the top of that section and choose **Apply drawing destination**. The destination can be the starting section or any section printed after it. Undo restores the previous destination.

To create the first group in an ungrouped report, open [BasicSyntax.rpt](tests/fixtures/meridian/BasicSyntax.rpt). Choose **Insert group…** on the toolbar, select `customer.tier` under **Group by**, and choose `customer.credit_limit` under **Sum**. **Insert** adds a live group name in the header and a subtotal in the footer. Open print preview and apply the [three customer rows](tests/fixtures/meridian/CustomerGroups.json). Key contains Birch and totals 50.00. Strategic contains Alpha and Cedar and totals 75.00. Leave **Sum** at **None** for an empty footer. Choose **Insert group…** again to group records inside the existing group. Each level has its own header, footer, order and optional subtotal.

You can also add an inner group to a report with running totals or static parameters. For example, open [Ledger.rpt](tests/fixtures/ledger/Ledger.rpt) and group by `Entry.Item` with a sum of `Entry.Amount`. Apply the [ledger rows](tests/fixtures/ledger/LedgerRows.json). Each item has its own subtotal. The existing branch total still resets when the branch changes. The final balance is 128,262.63. **Insert group…** stays unavailable if the report uses a field list that RptStudio cannot safely update.

To decide the order of a group by hand, select it in the outline and choose **Specified order or formula…**. Choose **In specified order** and add named groups. Each has a name and a condition on the group field, such as **is one of** `North; South`. They print from the top down, and a record goes to the first group whose condition it meets. An empty named group does not print. **All other records** go together in one last group or stay in their own groups after the named ones. You can name groups on text, number and currency fields. RptStudio prints a report that discards the other records and keeps that choice, but does not store it in a new order.

A report from Crystal can sort its groups by a summary, or print only the top or bottom N of them. It can leave the other groups out, or print them as one group with a name of its own. RptStudio ranks the groups by the stored summary, also in a linked subreport and for a group on a formula or a date interval. A group selection and a top or bottom N decide which groups print. The totals around those groups still count every record, and so does a cross-tab or a chart on the fields of the records. A running total, and a chart on the groups themselves, have only the groups that print. Print preview names the group when it cannot calculate the summary. It also names a cross-tab or a chart that counts only the groups that print, because it reads a value from the print.

To keep only the five customer tiers with the highest total credit limit, group by tier and choose credit limit as the field to sum. Select the group in the outline and choose **Rank groups…**. Check which sum the dialog names. Accept **Top** and **5**, or choose **Bottom** and enter another count. The remaining groups disappear from the detail bands. The report total still includes their rows.

**Rank groups…** needs a regular database group with one supported stored sum and no saved rows. To restore all groups, open the ranking again and choose **Remove ranking**. RptStudio offers removal only when it can restore the original group order and keep the detail sort keys.

To change an existing ranking, select the group in the outline. Choose **Top N or Bottom N…** in Visual Studio or **Change Top N or Bottom N…** in VS Code. Choose the direction and enter a count from 1 to 32767. The summary and the treatment of remaining groups stay the same. The command appears only when RptStudio can match the stored sort to its group and summary. Reports with saved rows keep their original ranking.

Choose **From a formula** to let a formula return `crAscendingOrder`, `crDescendingOrder` or `crOriginalOrder`. It is evaluated once, before the groups print, so it can read parameters and constants but no field that changes from record to record. If it gives no valid order, print preview keeps the stored order and says why.

For a calendar group, choose a Date or DateTime field and then its **Interval**. The default is **Daily**. In [CarrierScorecard.rpt](tests/fixtures/meridian/CarrierScorecard.rpt), choose `carrier_scorecard.period_month`, **Monthly** and **Descending**, then sum `carrier_scorecard.claims_count`. Apply the [dated scorecard rows](tests/fixtures/meridian/DateScorecards.json). Apex Freight prints 20 claims for January 2026 and 31 for January 2025. Beacon Line prints 18 for January 2025. To split the January totals by day, select the saved date group in the outline and change **Calendar interval** to **Daily**. Apex now prints 20, 19 and 12 in descending date order. Its total stays 51. Save and reopen the report to keep the new interval.

On a machine with no regional settings, a **Daily** group caption and a date field set to **System defaults** both use `M/d/yyyy`. For example, January 2, 2026 prints as `1/2/2026`.

To add another value to a group footer, select the group in the outline. Choose **Count** and `customer.name`, then **Add summary**. Repeat with **Average** and `customer.credit_limit`. With the same three rows, Key prints a count of 1 and an average of 50.00. Strategic prints 2 and 37.50. You can select each new summary on the canvas to move or delete it. The same picker offers **Minimum**, **Maximum**, **Sample standard deviation**, **Sample variance**, **Population standard deviation** and **Population variance** on numeric fields. A group needs at least two numeric values to show either sample statistic. A group needs at least one numeric value to show either population statistic, and a single numeric value prints zero. Choose **Distinct count** to count each different value once within a group. **Median**, **Mode**, **Percentile**, **Nth largest**, **Nth smallest** and **Nth most frequent** also work on numeric fields and on supported numeric Crystal formulas that read the current record. Enter a percentile from 0 to 100, or the rank to print. A rank above the number of values prints blank. **Add report total** puts the same calculation over every record in the report footer. **Weighted average** also asks for a **Weight field**. It adds up each value times its weight and divides by the sum of the weights. A record without a value or a weight does not count, and weights that add up to zero print blank.

A database field that you place in a group footer without a summary prints its value in the last record of the group. In a group header it prints the value of the first record.

To show a group's share of a total, choose **Sum** and set **Show as** to the total it divides by: **Percentage of the report total**, or **Percentage of the total for each** outer group. With the same three rows, Key prints 40.00% and Strategic 60.00% of the report total. The object's description names that total. A group without a value prints 0.00%. If the total is zero, there is nothing to divide by and the percentage prints blank. The percentage keeps the plain total of the outer group or the report in the file, as Crystal does. RptStudio also prints stored percentages of other calculations, and stored correlations and covariances of two number fields. It does not add them, because no report saved by Crystal has one placed in a group. **Minimum** and **Maximum** also take a text, date or date-time field and show its first or last value. Text is ordered as in the language of the computer. If a stored summary cannot be calculated, the print leaves it blank and a warning names it.

Choose **Field** to place an existing formula, scalar parameter, group name, running total or supported special field. The field picker lists the choices for the current report or subreport. In the [customer statement](tests/fixtures/meridian/CustomerStatement.rpt), place `@Balance`, `?ReportingCurrency`, `Group #1 Name`, `#RTBalance` and `Page N of M` in Details. Apply the [two invoice rows](tests/fixtures/meridian/StatementFields.json) in print preview. The balances are 81.25 and 93.50. The running total reaches 174.75 on the second invoice.

Select a running total on the report to see the calculation, the source field and when the total starts over. For example, `#UnitsPct40` in the [ledger](tests/fixtures/ledger/Ledger.rpt) shows the 40th percentile of `Entry.Units`. The description uses the saved settings, even when the name suggests a different rank. For a weighted average, it also shows the field that supplies the weights.

To add a running balance in the desktop designer, open [Ledger.rpt](tests/fixtures/ledger/Ledger.rpt). Under **Running Total Fields**, choose **New running total…**. Name it `Branch balance`. Choose `Entry.Amount` and **Sum**. Leave **Evaluate** at **For each record**. Set **Reset** to **On change of group 1 · Entry.Branch**. Choose **Create**, then click in **Details** to the right of the price. In print preview, apply the [ledger rows](tests/fixtures/ledger/LedgerRows.json). The first two East balances are 1,846.96 and 2,915.26. The balance starts over at the first row of each branch.

The picker lists compatible functions for each declared database field, then for each formula field. Print preview computes a running total record by record, so RptStudio refuses to save a total on a formula field that reads a summary, another running total, a variable or a page value, and names that value. This works in the main report and in a subreport. You can also evaluate or reset when a database field or a group changes, or choose **Use a formula** and enter a condition in Crystal or Basic syntax. The condition returns True for each record that counts or starts the total over. RptStudio refuses a condition that reads a summary, another running total, a variable or a page value, and names that value. In VS Code and the browser, right-click the design and choose **Report → New Running Total…** if the outline is hidden. In the browser, use **Save copy** to keep the definition. Open that copy in a desktop designer to place the field.

To change a calculation or reset rule, expand **Running Total Fields**. In Visual Studio, right-click the total and choose **Edit…**. In VS Code or the browser, choose **Edit, rename or delete…**, select the total and choose **Edit…**. In VS Code, clicking the total’s name in the outline prepares it for placement. **Rename** updates supported formula references and placed fields. **Delete** also removes the placed fields of the total. It is not available while a formula, a formatting formula or a subreport link uses the total. Changing a record sort can change the balance at a page break even when the group total stays the same. In a page footer, a running total in a field, text object, formula or numeric display rule uses the last printed record on that page.

To author a parameter, use **Parameter Fields** at the end of the outline: **New parameter…** in VS Code and the browser, or right-click it and choose **New…** in Visual Studio. Where the outline is hidden, right-click the design and choose **Report → Parameter Fields…**. The dialog has the fields of SAP's: name, type, a static list of values with descriptions, prompt text, **Prompt With Description Only**, **Optional Prompt**, default value, **Allow custom values**, **Allow multiple values**, discrete and range values, length limits and edit mask for a string, and minimum and maximum values for numbers, dates and times. VS Code and the browser take dates and times in date and time pickers and Boolean values from a True/False list. In Visual Studio, type values as `1.5`, `true`, `2024-01-15`, `08:30:00` or `2024-01-15T08:30:00`. **Edit…**, **Rename…** and **Delete** act on the selected parameter, each as one undo step. Rename updates the formula fields, record and group selection formulas and placed fields that use the parameter. Delete removes its placed fields too, and is not available while a formula or a selection formula uses the parameter. A parameter used by a subreport link or a conditional formatting formula cannot be renamed or deleted, and a parameter that receives a subreport link value is read-only. The engine checks each change against SAP's rules and shows the reason in the dialog, for example "The parameter field already exists."

In Visual Studio and VS Code, **Fetch from SQLite…**, **Fetch from SQL Server…** and **Import CSV file…** fill the list of values. Each distinct value of the chosen column becomes one row, with an optional column of labels. A CSV file is UTF-8 text with a value and an optional label on each line, in the invariant form above. A `Value,Description` heading is skipped, and a file whose first line has `;` and no `,` uses `;`. The rows are added after the list, or replace it with **Replace the list instead of adding to it**. A value with two labels, an empty source, a cancelled pick, an invalid file, a value outside the dialog's minimum and maximum, or a number with more digits than a number parameter keeps leaves the list as it was. The report keeps the values and labels, never the connection or the file. When the answer that a print uses, given, edited or saved in the report, is not in a list that refuses custom values, the preview warns and prints the answer as given.

The default value in **Edit Parameter** sets the initial prompt value. Changing it does not replace an answer saved with the report. For print preview, supply required answers under `parameters` alongside `rows`. For example, `"parameters": {"ReportingCurrency": 0}` supplies zero. To reuse a saved answer, omit that parameter.

For separate input tables, expand **Report tables and links** to see the saved aliases, columns and join conditions. Supply each table by alias under `tables`, using an empty array for a table with no rows. The same form works under a named subreport. The local [catalog sample data](tests/fixtures/LinkedProducts.json) exercises the five links in `ProductCatalog.rpt`.

If two placements use the same embedded report, you can supply its rows once. Each placement filters those rows through its own saved link for the current parent. Open [LinkedSubreport.rpt](tests/fixtures/LinkedSubreport.rpt) and apply its [sample orders](tests/fixtures/LinkedSubreport.json). The first parent prints counts of two and one. The second prints zero in both placements.

Right-click a subreport and choose **Change Subreport Links…**. Choose the placement and child parameter, then select a compatible database field, formula or parent parameter under **Available fields**. Use **Add**, **Replace** or **Remove** to change the links. If the child has no parameter yet, use the **New parameter** row to create one with the link. It takes its name from the source, for example `Pm-customer.customer_id`, and works for Number, String, Boolean, Date and DateTime sources. For a Currency or Time source, create the parameter in the subreport first. **OK** applies all changes together. **Cancel** discards them. Each placement keeps its own parent source. When you remove a link to a parameter that RptStudio created, the child keeps its parameter. Other placements and formulas can still use it. Check **Select data in subreport based on field** and choose a **Subreport field** to filter child rows by the linked value. Clearing it removes the linked comparison and keeps the child’s other record-selection conditions. Placements of the same embedded report share this child selection. Undo restores the previous settings.

Open [LinkSources.rpt](tests/fixtures/LinkSources.rpt) and use the [sample orders](tests/fixtures/LinkedSubreport.json). Set the **ByName** source to `@Placement city`. The first parent now has one matching line in each placement, and the second has none. Change the source to `?Report key` and add `"parameters": {"Report key": "ParentA"}` to the preview data. **ByName** now prints two lines under each parent. **ByCity** still prints one and zero. If the child filter needs a parent parameter, preview asks for its value before replacing the printed page.

In the [linked placements sample](tests/fixtures/LinkedSubreport.rpt), remove the **ByName** link and apply its [order rows](tests/fixtures/LinkedSubreport.json). The child still filters on **Child key**, so preview asks for its value. Add the following property to the same JSON object and apply it again. **ByName** now shows the two matching lines for each parent. **ByCity** continues to use each parent's city.

```json
{"subreportParameters": {"ByName": {"Child key": "ParentA"}}}
```

A subreport parameter without a link and without a value in `subreportParameters` takes the answer of the main report's parameter with the same name. `HasValue` is then true. A list or a range in the main report is not an answer for a parameter that takes one value.

**Multi-value prompts.** Open [the multi-value report](tests/fixtures/PlacedPrompts.rpt) to try saved selections in both Crystal and Basic formulas. In **Print preview**, open **Preview data** and load [the sample selections](tests/fixtures/MultiValuePrompts.json). In **Preview a row…**, use `{"row":{},"parameters":{"Tags":["GOLD","BLUE","GOLD"]}}`. `Join` keeps the selection order and duplicates. `UBound({?Tags})` returns 3. Read the second entry with `{?Tags}[2]` in Crystal or `{?Tags}(2)` in Basic. A parameter placed directly on the main report displays its first selected value.

Supply numbers or currency amounts as JSON numbers, dates as `YYYY-MM-DD`, times as `HH:mm:ss` and date-times as `YYYY-MM-DDTHH:mm:ss`. A single choice can use a one-item array. For an optional prompt, `"Choice": null` sets **No Value**, while `"Choice": [""]` selects an empty string. Omit a prompt to use its saved selection. If a report opens with an unanswered prompt, Print preview opens **Preview data** and names the prompt. Enter its selection under `parameters` and choose **Apply data**.

For a main report with a saved date or numeric parameter range, **Print preview** uses the stored bounds when it selects rows. Expand **Report parameters** to change the bounds and whether each endpoint is included. A blank bound leaves that end open. **Apply parameters** recalculates the report. **Reset parameters** restores the values from the preview data or the template. Preview choices last until you close the preview.

Open [RangeCustomers.rpt](tests/fixtures/RangeCustomers.rpt) with [RangeCustomers.json](tests/fixtures/RangeCustomers.json) to try it. The saved interval includes customer 10 and excludes customer 20. Preview JSON can also supply named main-report parameters, for example `"parameters": {"Customer interval": {"lower": 18, "upper": 20, "includeUpper": true}}`. A range prompt that accepts several values can take an array of intervals and single values, for example `[{"lower": "Bea", "upper": "Cia"}, "Ada"]`. In **Report parameters**, use **Add value**, **Add range** and **Remove** to change that list. In a record selection formula, both `{field} In {?param}` and `{field} = {?param}` keep the rows that match one of the values or fall inside one of the ranges. To exclude them, write `Not ({field} In {?param})`. Scalar parameters accept a number, string or Boolean.

Text compares the same way in a single value, a list, a range, a `Case` and a parameter. The report option **Database Server is Case-Insensitive** decides whether `ADA` equals `Ada`, and trailing spaces never count. The rule holds in record and group selection, formulas, conditional formats, running totals and cross-tabs, and it does not depend on the language of the computer. `InStr` and `StrCmp` tell upper and lower case apart unless you ask them not to.

If a formula divides by zero, **Print preview** stops and names the formula, for example `@Margin on row 2: Division by zero.` A formula that reads a total is named without a row. Test the divisor first, as in `If {order.cost} = 0 Then 0 Else {order.profit} / {order.cost}`. A start position below 1 or a negative length in `Mid`, `Left`, `Right` or `InStr` stops the print in the same way, unless the formula reads a total.

## Formula Workshop

Double-click a field, function or operator to insert it at the cursor. You can also select it and press Enter or choose **Insert**. Formula Workshop and the Format Editor's conditional formulas use the fields and custom functions from the active report or subreport. On a narrow screen, select **Report Fields**, **Functions** or **Operators** above the list.

Open **Formula Workshop** from the outline in Visual Studio or the top toolbar in VS Code and the browser. Choose **New formula field** or **New custom function**, give it a name and choose **Crystal** or **Basic** syntax. **Check formula** checks the draft. **Save** applies the formula and keeps the workshop open. **Save and close** returns to the designer. Save the report document to keep your changes on disk. To display a formula field, choose **Field** and place it in a section. Right-click a placed formula field and choose **Edit Formula** to open its source in the current report or subreport. Choose **Format Object** to open that field’s **Format Editor**.

To hide a repeated field value, right-click the field and choose **Format Object**. On **Common**, select **Suppress if duplicated**. Use its **x+2** button to set the condition in Crystal or Basic. For example, `{customer.tier} = "A"` hides repeated values on rows where the tier is A.

In the same dialog, **Common → Tool tip text** sets the text a reader sees when they hover over the field in row preview. On **Hyperlink**, choose a link type and set the target. Both properties accept a formula. Website and email links also appear in exported PDFs.

Choose **Null treatment** for a formula field in Formula Workshop or for a property formula in Format Editor or Section Expert. Each formula stores its own choice. With **Exceptions for Nulls**, a formula stops at the first null field that it reads and has no value. Test the field first to detect a missing amount: `IsNull({customer.credit_limit}) Or {customer.credit_limit} < 100`. In a record selection, a null in one part of an `Or` loses no record that another part takes. With **Default Values for Nulls**, the same amount reads as zero. When the report converts database nulls globally, every formula receives the converted value.

Currency formulas retain their type when you multiply an amount by a quantity. In either syntax, `ToText(CCur(-37.5) * 2, 2)` displays `($75.00)`. Use `CDbl` when assigning a Currency result to a Number variable.

Use a subscript to read characters from a string or elements from an array. The first position is 1. A negative position counts back from the end. In Crystal, `{customer.name}[1 to 3]` returns the first three characters. In Basic, use `Formula = {customer.name}(1 To 3)`. A Crystal record selection such as `{customer.name}[1] = "E"` prints only names that start with E. To include rows with a missing name, guard the expression with `IsNull({customer.name}) Or`. Crystal evaluates the right side only when a value is present.

For example, create a Crystal custom function named `ReviewLabel` using the following source.

```text
Function (StringVar value)
"Workshop " & value
```

A Basic formula field can call it with `Formula = ReviewLabel({customer.name})`. Supply the customer's name in **Preview a row…** or **Print preview** to see the result. The workshop also opens existing record selection, group selection and formatting formulas. Print preview evaluates record counters and running balances in print order, including a text label around the calculated amount. Crystal formulas accept `Date(2024, 2, 29)`, `Time(13, 45, 0)` and `DateTime(2024, 2, 29, 13, 45, 0)`. In Basic use `CDate`, `CTime`, `CDateTime`, `DateSerial` or `TimeSerial`. In either language, `CDate(2024, 2, 29) + CTime(13, 45, 7)` combines the date and time into one DateTime. Placed Crystal and Basic formulas can share values between a parent and its inline subreports. Open `tests/fixtures/meridian/SharedInvoices.rpt` and apply the matching JSON in Print preview. The invoices accumulate to 17, 46 and 87, and the report footer shows 87. This works for fixed-size formula fields that use database columns or scalar parameters. Use a Crystal `Global NumberVar` (or `NumberVar`) or a Basic `Global … As Number` in print-time formulas to keep a value within one report. Each invocation of a linked subreport has its own globals. Format Editor conditions on fixed-size objects can use these values for properties such as suppression and font size. In Basic or Crystal, `EvaluateAfter({@SetVariable})` waits for that placed formula to run. Two fields can keep their positions while the right-hand field sets a value for the left-hand field to read on the same row. A single-row preview reports when an expression requires print-time state. Pre-Unicode reports support inspection of the stored formula source.

Use `BeforeReadingRecords` in a placed Basic or Crystal formula field to set an opening value for a report. A field in Details shows that same result on each row. A `WhilePrintingRecords` formula can then update the variable for each printed row. Each run of a linked subreport initializes its own globals and can read the scalar parameter supplied by its parent.

When you place the same print-time formula twice in Details, both fields show its result for that record. For example, a counter that adds one shows 1 in both copies on the first row and 2 in both copies on the second. A copy in the report footer runs again when the footer prints. Each copy keeps its own display string. A suppressed formula still updates the counter before the next field prints.

A `WhileReadingRecords` formula runs once for each record that the report reads, in the main report and in each subreport. A record selection on database fields and the sort order on database fields apply first. For example, if the selection leaves out one of four records, the other three have the counts 1, 2 and 3 in sorted order, and a print-time formula reads the final count of 3. A selection formula or a Format Editor condition can also use the value. A selection that reads the counter itself runs on every record.

Use `ModificationDate` and `ModificationTime` in a Crystal or Basic formula to read the saved date and time of the report that owns the formula. An embedded subreport reads its own saved clock. The preview date and the filesystem timestamp are independent of these values. To place a clock value, choose **Field** and select **Modification Date**, **Modification Time**, **Print Date** or **Print Time** from the special fields. The print fields use the main report’s print clock. The same list offers **Page Number**, **Page N of M** and **Report Title**, **Record Number** in Details and in the group headers of the main report, and **Total Page Count** and **Report Comments** in the main report. It also offers these fields:

| Field | Where | Printed value |
|---|---|---|
| **Group Number** | Group headers, group footers and Details of a grouped report | The same number as `GroupNumber` in a formula: the count of groups of that level so far in the report |
| **Data Date**, **Data Time** | Main report and subreports | The moment the rows were read, not the print date. It is blank for the rows saved in the report, because the report does not store that moment |
| **Record Selection Formula** | Main report and subreports | The saved record selection of the report that holds the field |
| **File Author** | Main report | The author in the report’s summary information |
| **File Creation Date** | Main report | The creation date in the report’s summary information, in local time. It is blank if the file stores none |
| **File Path and Name** | Main report | The path of the opened file. It is blank for a report without a file, such as a new report or an upload in the browser |

A field that is blank for one of these reasons gives a warning in print preview. If the title, author and comments in the file’s properties are damaged, the fields that show them are blank with the same warning, and the rest of the report prints. RptStudio does not place **Group Selection Formula** or a template field, because no report is known that shows how Crystal stores it. Right-click the placement and choose **Format Object** to change its date or time format in the Format Editor.

In a print-time formula, `RecordNumber`, `OnFirstRecord` and `OnLastRecord` follow the selected and sorted rows. Record numbers start at 1 for each linked subreport. A data-free formula that displays `RecordNumber` shows 1 even when selection leaves the report empty. You can use these functions in a Format Editor condition or in a subreport preview-tab caption.

Use `Previous({customer.name})` and `Next({customer.name})` in Crystal or `PreviousValue({customer.name})` and `NextValue({customer.name})` in Basic. Both dialects accept `PreviousIsNull` and `NextIsNull`. The null tests cover a missing neighbor at the edge of the report as well as an empty field on an existing row. For example, `NextIsNull({product.image})` on **Suppress** checks the next product’s picture. One formula can read a neighbor beside a summary or a running total: `If OnFirstRecord Then 0 Else ({invoice.total} - Previous({invoice.total})) / Sum({invoice.total})`.

A summary in a formula names its group by the field, and by the interval for a date: `Sum({invoice.total}, {invoice.invoice_date}, "monthly")`. You can leave the interval out when the report has one group on that field. A formula for a group that the report does not have stops the print with the formula's name. So does a record selection that print preview cannot apply.

On a field or text object with **Can Grow**, a **Suppress** formula can use first/last record flags, record-number comparisons and neighboring null checks before the layout measures the text. On a database field, a **Size (points)** formula such as `If PreviousIsNull({customer.credit_limit}) Then 24 Else 8` also changes the line spacing and the height of the printed row. The maximum line count uses the size chosen for that record.

Main-report print scripts can use `PageNumber`, `TotalPageCount` and `PageNofM` after pagination. A group that resets page numbering starts its own page count. On a fixed-size object, a **Suppress** formula such as `PageNumber = TotalPageCount` hides that object on the last page of the range.

## Object Properties

In Visual Studio, select a control on the canvas or in the outline to see its values in the dockable **Properties** window. Press **F4** or choose **Properties** from the control’s menu to show the window. Direct edits use the same native report writer as the Format Editor. **Report tools** in the outline opens the group, drawing, link and preview commands.

For detailed formatting in either editor, right-click a control and choose its format command. Choose **Format Object** on a field, text object, picture, drawing or chart to open the **Format Editor**. Choose **Edit Text Object** to edit a label directly on the canvas. Press Enter for a new line, Ctrl+Enter to apply the caption, or Escape to cancel. On **Common**, edit **Object name** to rename a placement in the current report. A linked field heading follows the renamed field. Renaming a subreport placement keeps the embedded report name. The **Properties** window shows its native bounds in twips. Other tabs depend on the control. For charts, choose **Chart Expert… → Text** to edit the title, subtitle, footnote, group title and data title. Pie and doughnut charts have no axes. **Picture** shows the image or bound field, and **OLAP grid** shows the stored cube levels and filters. Text, fields, cross-tab cells, lines, boxes, maps, OLE objects and embedded subreports use the same menu. The visible continuation of a drawing opens the properties of its original placement.

Supported properties can be edited in the dialog. A layout-managed control shows its stored values for inspection. Report sections and group headings also have property sheets. A group with an editable sort order or date interval exposes those settings on **Group**. In a pre-Unicode archive, right-click a class in the outline to inspect its declaration.

Choose **x+2** beside **Suppress** to hide the object when a formula returns True. The **Font** tab on a text label sets its font directly. On a database field, the formula button beside **Size (points)** takes a numeric result. For example, use `If {customer.credit_limit} > 20000 Then 18 Else 9`. The formula editor accepts Crystal or Basic syntax and can check or remove a condition. Its **OK** returns to the property sheet. The outer **OK** applies the whole sheet as one undoable change. **Cancel** discards the sheet. Save the report to keep the changes.

**Text rotation** on **Common** turns a field or text object. At 90 degrees the text reads upwards, at 270 downwards. A turned object keeps its size, so **Can grow** has no effect while it is turned. **Vertical alignment** puts the text at the top, center or bottom of its object, with a fixed value or a formula. On a text field, **Paragraph** sets the first line, left and right indents. The first line is measured from the left indent, and a line after a line break starts a new paragraph. On a picture or a subreport, **Border** sets the lines, color, fill and drop shadow, each with a fixed value or a formula. The canvas, print preview and PDF all show these settings. In a cross-tab, print preview and the PDF turn and align the text of each cell, and the canvas shows the grid without that. They follow the [SAP Crystal Reports user guide](https://help.sap.com/doc/37c8938b12384f399940e22b7315979f/2020.5/en-US/cr20sp2_usergde_en.pdf). We have no Crystal print of them to compare with.

To set conditional formatting on any property of a number or currency field, open **Format Object → Number → Customize…**. Choose the formula button beside **Suppress if zero**, **Negative numbers**, **Thousands separator**, **Leading zero**, **Decimals**, **Rounding**, **Thousands symbol**, **Decimal symbol**, **Currency symbol type**, **Currency symbol position**, **Currency symbol**, **One symbol per page** or **Reverse sign for display**, or set **Show zero values as** for custom zero display text. For example, `If CurrentFieldValue < 0 Then 3 Else 1` on **Decimals** displays three decimal places for negative values and one for other values (whole numbers from 0 to 10), `If CurrentFieldValue < 0 Then 1 Else 0` on **Rounding** rounds negative values to tenths and other values to whole units (whole numbers from -6 for millions through 10 for ten-billionths), `If CurrentFieldValue < 0 Then crBracketedNegatives Else crLeadingMinus` on **Negative numbers** formats negative values in parentheses, `If CurrentFieldValue < 0 Then crFloatingCurrencySymbol Else crNoCurrencySymbol` on **Currency symbol type** toggles the symbol, `If CurrentFieldValue < 0 Then crTrailingCurrencyOutsideNegative Else crLeadingCurrencyOutsideNegative` on **Currency symbol position** chooses leading or trailing placement around the negative sign, and `If CurrentFieldValue < 0 Then " kr" Else DefaultAttribute` on **Currency symbol** picks the symbol text.

To print `1.234,56`, open **Format Object → Number → Customize…**. Enable **Thousands separator**, enter `.` for **Thousands symbol** and `,` for **Decimal symbol**, and set **Decimals** to 2. You can use different separators for two fields on the same row.

For a right-aligned field with custom formatting and a leading minus, choose **Fixed currency symbol** and position the symbol before the sign. Print preview and PDF leave space between the symbol and the amount as the width allows. **Floating currency symbol** keeps the symbol next to the amount. The row preview shows the value without layout spacing. If the font or characters have no known widths, print preview keeps the original spacing.

With **One symbol per page**, the first value of each field on a page uses the symbol, even if that value hides it. Each page and each subreport instance starts again. If a formula sets the option, print preview evaluates it for each value. If the formula fails or exceeds the formula engine’s limits, preview shows a warning and uses the saved setting. Cross-Tab cells ignore the option.

In the main report, a group header, group footer or report footer omits the symbol if a Details row has already printed on the page. A subtotal at the top of a new page can show the symbol. A page header or page footer keeps its own first symbol. RptStudio reads the saved option for a sum of a numeric database field in a group footer and for a running sum of such a field in Details. Other totals and conditional number formats on totals still have limited support.

A record hidden by the Suppress formula of its Details section also uses the symbol. It normally counts on the page of the previous printed section, and counts on the next page after **New Page After** or **New Page Before** on Details or after a group page break (including conditional group breaks and breaks whose group header or footer is suppressed). When no earlier section printed, it counts on the page before a separating group break, or otherwise on the page of the next printed record.

On Boolean fields, **Format Object → Boolean** supports literal and conditional **Display** formatting (`crTrueOrFalse`, `crTOrF`, `crYesOrNo`, `crYOrN`, `crOneOrZero`). On Date, Time and DateTime fields, **Format Object → Date**, **Time** and **Date and time** support Crystal and Basic conditional formatting across date order, year/month/day/day-of-week, Windows default, separators, 12/24-hour clock, hour/minute/second, AM/PM text and position, and date/time order and separator. Click **OK** in Custom Style and the Format Editor to apply the change.

In a text object that contains fields, right-click a word or field to open **Text Formatting…**. A field also offers **Format Embedded Field…**. The **Text Format** dialog shows the selected occurrence. Set its font, style, size, color, underline or strikethrough. Each of those six settings on an embedded field accepts a formula. You can also select the occurrence in the Visual Studio outline or use the **Text element** list in VS Code Properties.

To write such a text, right-click the text object and choose **Edit Text Object…**. On a plain label, the command is **Edit Formatted Text…**, and **Edit Text Object** still edits the label on the canvas. Both editors open the same dialog. Select a part of the text and set its **Font**, **Size**, **Bold**, **Italic**, **Underline** or **Color**. Choose a field and **Insert Field** to place a database field, formula, group name or special field at the cursor. A field moves, copies and deletes as one piece and never becomes fixed text. Enter adds a line, Ctrl+Enter or **OK** applies the text as one undo step, and Escape cancels. A field that you leave in place keeps its format and its conditional formulas, and each line keeps its alignment and indents. The dialog does not insert parameters or running totals, because no stored report shows how Crystal keeps them in a text. Those that are there already stay. A text with a part that RptStudio does not know is kept as it is, and the dialog says so.

Right-click a subreport and choose **Format Object**. On the **Subreport** tab, the formula button beside **On-demand subreport caption** accepts a string in Crystal or Basic. The caption uses the containing report's fields and prints at the selected placement when **On-demand subreport** is checked. Set **Subreport preview tab caption** to name the tab that opens when you click the caption in **Print preview**. The child uses the links and parameter values for the clicked row. Switch back to **Main report** to return to the same page. **Save PDF…** exports the selected tab.

Right-click a section and choose **Section Expert…** to edit its Common, Paging and Color settings. The section list includes the main report or the currently open subreport. Changes across several sections share one **OK**, **Cancel** and undo. **Suppress (No Drill-Down)** accepts a Boolean formula. On **Paging**, the formula buttons beside **New Page Before** and **New Page After** accept Crystal or Basic. For example, apply `Not OnLastRecord` to New Page After in Details to print one record per page. **Background Color** accepts a color formula. To reclaim the space around an empty inline subreport, select **Suppress blank subreport** in its Format Editor and **Suppress Blank Section** on the containing section.

## Format support

The designer reads the fixed-key compressed `Contents` format used by the sample. Select an object in the outline or on the page.

In Visual Studio and VS Code, drag a movable control on the page to reposition it within its section. Press Escape to cancel a drag. Select an object to edit its text or coordinates in the Properties window. Its right-click format command opens the Format Editor. A shape spanning multiple sections moves horizontally. The geometry editor supports compact native positions and shape endpoints up to 32,767 twips (about 22.8 inches).

To add a control, choose **Text**, **Line**, **Box**, **Field** or **Chart** on the report controls toolbar. For a database field, choose the table-qualified column from the picker. Click a writable section to place the control. With the keyboard, select a section or object in the outline, choose the tool, then press Enter to place it at the section origin. The new control is selected. Use the **Position** properties to resize it. Press **Ctrl+S** to save. These operations also work inside a supported embedded subreport, except that a chart goes in the main report only.

| Control | Designer operations |
| --- | --- |
| Text and field headings | Edit a plain caption on the canvas, including multiple paragraphs. In a text object, mix styles, line breaks and fields in the **Edit Text Object** dialog. Move or resize the control and inspect a heading’s linked field. |
| Fields | Place a scalar database field from the current report or subreport. The picker reads its saved schema offline and includes previously unused columns when their native storage type is known. Inspect, move, resize or rebind a placed field to a compatible existing placement. |
| Lines and boxes | Change the stored position and size in twips (1,440 per inch), the line pattern, width and color, and the fill of a box. For a shape spanning sections, the designer draws the whole shape and allows horizontal changes while preserving its endpoints in both sections. |
| Cross-tabs | Choose **Insert cross-tab…** to place a new one in a report header or footer, with one row field, one column field and one summary. In a cross-tab that RptStudio inserted, **Cross-Tab Expert…** takes up to four **Row field** and **Column field** levels. A report with a cross-tab from Crystal Reports takes no new one. For that cross-tab, right-click it and choose **Cross-Tab Expert…** to inspect row groups, columns and summarized fields. Use **Columns** to choose an existing date or text field when the list is available. For an editable numeric field, choose a calculation from the list next to the field. Enter a rank or percentile if requested. Under **Customize Style**, change grid lines or suppress row or column grand totals. **Format Object** opens the Common, Border and Hyperlink settings stored for the grid. |
| Embedded subreports | Create or import an embedded report, right-click its placement and choose **Edit Subreport** to open the child design. **Format Object** opens the placement’s Format Editor. Save the parent file to keep the changes. Inspect the placement’s links or change the parent column on a supported database-field link. |
| Groups | Create and nest groups on supported database fields or existing numeric Crystal formulas that use record-time database values. Choose daily, weekly, biweekly, semimonthly, monthly, quarterly, semiannual or annual groups on date and date-time fields, and groups by second, minute, hour or AM/PM on time and date-time fields. Optionally add a numeric sum. Change an existing group's sort order, including inside a subreport. Choose **Specified order or formula…** to name groups and put them in your own order, or to let a formula choose the direction. The inspector shows the stored order for ranked and original-order groups. |
| Pictures, OLE objects and BLOB fields | Insert a PNG, JPEG or BMP as a native static picture in a main report or subreport. Move and resize the placement. The designer displays a stored BMP, GIF, JPEG or PNG presentation and shows a BLOB field's binding. The designer and PDF preserve the opacity of a 32-bit bitmap watermark. Place an image field from the report’s database schema. Print each row’s picture from SQLite or JSON. For an OLE object, the **OLE** tab shows whether it is embedded or linked, its type and the linked file. RptStudio prints the picture that the report stores. It never opens the linked file and never starts another program. An object without a picture that RptStudio can draw prints as an empty frame, and the print preview names it. You cannot insert an OLE object yet. |
| Charts | Choose **Chart** and click the main report header or footer to place a bar chart. Open **Chart Expert…** to edit the chart captions and axis titles. On **Type** and **Data**, choose bar, stacked bar, percent bar, line, area, pie or doughnut, the field to group on and one or two values with Sum, Average, Maximum, Minimum or Count. **Printing** says whether RptStudio prints the chart type. The print names missing and negative values that the chart cannot show. The print preview and PDF include the subtitle and footnote. Use **Format Object** for placement and formatting. |
| Geographic maps | Inspect the geographic field and, for a supported group map, the Sum that supplies its values. Edit the title and move or resize the map frame. |

Select a control with a uniform font to change its family, point size, bold, italic, underline or strikethrough. Modern records store twentieths of a point. Earlier font records support whole points. Mixed-format text retains its original runs.

**Preview a row…** accepts one JSON row of up to 256 KiB in UTF-8. It evaluates field values and the stored **Suppress** formulas on controls and sections. For the fictional product catalog under `tests/fixtures/meridian`, enter `{"product.is_hazardous":"1"}` to see its hazard label. Change the value to `"0"` to hide it. The preview accepts Crystal and Basic formula syntax, named formulas, local row fields and parameter values prefixed with `?`. A condition that needs unavailable data or print context produces a diagnostic and uses the stored visibility setting.

**Preview with JSON data…** calculates a cross-tab from local rows. In Visual Studio, paste JSON rows or open a JSON file, then choose **Calculate preview**. Use the field names shown in the inspector. For a grid grouped by team and date with a sum of hours, example rows are `[{"Team":"A","Date":"2026-01-05","Hours":3},{"Team":"A","Date":"2026-01-20","Hours":5}]`. A monthly column groups both entries in January and displays 8. On a stored DateTime field, preview and print also respect yearly and quarterly groups. The first quarter of 2026 appears as `1/2026`.

For a grid with several summaries, **Preview summaries** starts with its first measure. Choose an individual measure or **All summaries**. The editors accept up to 1 MiB of UTF-8 JSON, 5,000 input rows and 4,096 measure cells for a cross-tab. The designer uses the template’s stored grid geometry for its cells. Summaries appear above one another or side by side according to the stored cell dimensions. Detail cells and totals use their saved number and currency formats. Each distinct count counts unique values in its own row, column or grand total. An empty numeric intersection shows zero. When a group has fewer values than the requested rank, the cell stays blank.

To group columns by date instead of region, open **Cross-Tab Expert…**. Under **Columns**, choose the date field, then choose **OK**. To check the new groups, select **Preview with JSON data…**. For a cross-tab from Crystal Reports, the list shows date and text fields already stored in this report or subreport. It appears for supported grids with one row field, one column field and the default column settings. A custom column caption or an unfamiliar layout keeps the column read-only.

You can sum a 32-bit integer field, such as a quantity, or average it to get a fractional value. Select a summary cell to change its horizontal alignment. The totals can have a different alignment from the detail values.

To change a sum to an average, open **Cross-Tab Expert…** and select **Average** beside the amount field. Choose **OK** and use **Preview with JSON data…** to check the totals before you save. In a cross-tab from Crystal Reports, you can change the calculation on supported Number fields when it has one row field and one column field. In a cross-tab that RptStudio inserted, **Calculation** works with any number of levels. If the summary has a shared or unrecognized layout, the expert shows it as read-only. Changing the calculation alone keeps the same fields and groups.

For a saved cross-tab, the preview and PDF use the stored calculation even if the caption names an earlier one. They support Sum, Average, Count, Distinct count, Minimum, Maximum, sample and population variance and standard deviation, Median, Percentile, Nth largest, Nth smallest, Mode and Nth most frequent. Each total uses the underlying records. For example, an average across two regions counts each invoice once. If a stored calculation or its database field cannot be read, RptStudio reports the error and stops the preview or export. When a saved cross-tab in the report header or footer shows a Sum as a percentage of the column total, each subtotal uses the total of its own column, even when the total is hidden. RptStudio leaves the percentage blank for a zero total. Crystal’s result for that case is unverified. If Top N or a specified order discards groups and the grid uses a value calculated while printing, export stops when the row total would divide by a different set of records. To show both amounts in a cross-tab you inserted, open **Cross-Tab Expert…** and choose **Sum and % of column total** for a number field. To remove the percentage, choose **Sum**. Customizing a cell format disables **Calculation** so the editor keeps the custom layout. On an existing grid that stores this pair, **Sum and column %** changes the source of both values together when a compatible field is available. The grid keeps its custom number formats. Other percentage formats, weighted averages, correlations and covariances stop preview and export. If Crystal's **Suppress Subtotal** option is set on a row or column field, the preview and PDF leave out the subtotal of each of its groups, and saving keeps the option.

For a formula-based cross-tab, supply the fields the saved formula reads. To reproduce an invoice aging run, use an object with `"reportDate": "2025-10-31"` and a `"rows"` array. Set `"reportTime": "14:07:09"` to fix the time as well. Set `"dataDate"` and `"dataTime"` in the same way to fix the values of the **Data Date** and **Data Time** fields. Formulas in the grid, row preview, linked subreports and printed pages share one print clock. Omitted date or time values use the report’s saved setting. To change it, right-click the report design and choose **Report → Set Print Date and Time…**. Select **Today's Date and Time** to use the local clock, or select **Other** and enter a date and time. Save the report to keep the setting. `PrintDate` and `CurrentDate` return the date. `PrintTime` and `CurrentTime` return the time, `CurrentDateTime` returns both, and `Now` returns the workstation time as text in the computer’s time format, such as `6:41:47 AM`, even when a print time is set. A row can also supply a calculated value such as `"@AgingBucket": "Current"`. The raw invoice example is in `tests/fixtures/meridian/AgingInvoices.json`. **Preview a row…** accepts these clock settings with a single `"row"` object.

If a grouping or number format formula reads a prompt such as `{?Area}`, put `"parameters": {"Area": "West"}` alongside `"rows"`. For a list, supply an array. Use `null` to choose **No Value** for an optional prompt. Omit the answer to reuse a selection saved in the main report. Changing an answer in the preview leaves the saved selection intact. If a list has no saved answer, the grid asks for it only when the selected calculation needs it.

In Visual Studio and VS Code, you can also supply the tables for the selected report under `tables`. Use the aliases and link columns shown in **Report tables and links**. Each input table and each join must fit within 5,000 rows. Both the input and the joined rows must fit within 1 MiB of JSON. For the browser editor, supply flat rows.

The grid applies supported record selection formulas before it calculates totals, as the print does. A group selection and a top or bottom N choose the groups that print. They leave no record out of a cross-tab. When you preview a subreport grid on its own, supply the child’s rows or tables directly. If its filter needs a link from the parent, put the value in `parameters`, for example `"parameters": {"Pm-customer.customer_id": 417}`. The grid asks for a missing key before it calculates totals.

For a cross-tab grouped by day, supply dates as `YYYY-MM-DD`. The grid and printed report sort date fields in calendar order. By default, the labels use the computer’s short date format. Text fields still sort as text.

In **Print preview**, a wide cross-tab in the main report or a growing subreport continues on the next PDF page. Use **Next page** to see the remaining columns and the row totals. Each continuation keeps the headings and values together. Read the row names on the first sheet. When the grid also continues down the page, each set of rows starts on a new sheet.

Plain text labels support multiple paragraphs, blank lines and tabs. The caption editor accepts up to 2,048 UTF-16 code units, and the **Edit Text Object** dialog up to 16,384. The file limit is 16 MiB, with up to 32 MiB of expanded design per stream and 64 MiB across the document. The design page and **Preview a row…** do not query databases, plot charts, evaluate across rows or paginate. Use **Print preview** for those. Neither draws map geography.

Each save starts from the original file and rewrites only the design streams with edits. A save without changes produces a byte-identical copy.

Both desktop editors check that the document on disk still matches the version they opened. If another editor saves first, use **Save As** to keep your changes in a separate report. If the engine rejects a property, the editor keeps the pending changes so you can correct or undo that edit and save again.

In Visual Studio, each change to a font, field binding or cross-tab grid in the sidebar takes one **Undo**. Applying a suppression or color formula and reverting it are separate steps. When a text box has focus, **Undo** edits its text. Select an object in the outline to undo a report change, even after saving. **Redo** back to the saved version makes the report clean again.

Pre-Unicode MFC archives open for read-only inspection. Both editors list the declared control classes. In supported Crystal Reports 8.5 archives, the report sheet counts areas, sections and placed objects. A cross-tab counts once, including its cells. The sheet lists qualified database fields and their types. Expand a formula to read its stored source. Save As preserves the original bytes. Both desktop editors keep legacy archives read-only, with **Print preview** disabled. To edit a supported Crystal Reports 8.5 design, create a separate copy.

### Create an editable copy of a Crystal Reports 8.5 report

1. In VS Code, run **RptStudio: Create Editable Copy from Crystal Reports 8.5…** from the Command Palette. In Visual Studio, choose **File → New → RptStudio Editable Copy from Crystal Reports 8.5…**.
2. Choose the original `.rpt`. The review shows the section and object counts for the new Schema-7 report and lists known changes. Check for omitted charts, cross-tabs, summaries and search formulas, or table links that need review.
3. Cancel to leave the files as they are. To continue, accept any listed losses and choose an unused `.rpt` filename. RptStudio opens the new copy. If the original changed since you reviewed it, start again.

The copy can keep a vertical bar chart for one group summary or a cross-tab with one row field, one column field and one summary. You can change the chart title or the grid settings and save the copy. Charts use a default palette and lettering. Review the appearance before printing.

Chart titles and captions can contain accented characters. The print engine requires printable ASCII in the series reference. Charts and cross-tabs also need distinct field names. The upgrade lists an object as a loss if the printer could confuse columns across tables or a formula with a column. Review these warnings before approving a copy without the affected objects.

Check the copy’s layout, formulas and printed totals with your own test data. Some archives can be inspected but cannot be converted. Keep the original for comparison.

## Use the .NET library

Reference `src/RptStudio.Core/RptStudio.Core.csproj` from a .NET 10 project. Edit keys are report object names. The sample's heading is `Text1`.

```csharp
using RptStudio.Core;

var report = ReportDocument.Open(File.ReadAllBytes("samples/ReportCustomer.rpt"));
var labels = report.Layout.Sections.SelectMany(section => section.Objects)
    .Where(item => item.Editable);
foreach (var label in labels)
    Console.WriteLine($"{label.Name} = {label.Text}");

var copy = report.SaveCopy(new Dictionary<string, string> { ["Text1"] = "Customer directory" });
File.WriteAllBytes("Customer-directory.rpt", copy);
```

Use `SaveDesign(new DesignChanges { ... })` for scoped edits. Each control has an `Id` within the opened document. A placement’s `SubreportId` identifies its design in `Layout.Subreports`.

## Verify a change

Run both download commands once. They verify and cache the saved-row samples and 23 public Crystal Reports 8.5 reports. Further test runs can use the same files offline.

```sh
node tools/get-saved-rows-fixture.cjs --inputs
node tools/get-legacy85-fixtures.cjs
dotnet build RptStudio.slnx -c Release
dotnet test RptStudio.slnx -c Release --no-build
```

The tests reopen saved files, compare the other compound-file streams, and check the bytes of untouched report records. They cover embedded reports with duplicate object names, field rebinding and geometry, independent cross-tab totals, monthly grouping, static text edits, opaque streams and repeat saves.

For a release check, wait for both editor builds on `main` to pass. In GitHub Actions, run **Windows release acceptance** from `main`. Enter the full commit hash of an earlier `main` build with a lower version and both packages still available. The job checks the four downloads against their source and build records. On a disposable Windows machine it tests an incomplete update, a successful upgrade and a rollback. Both editors exchange an invoice at each stage. The upgraded pair also runs the SQL refresh and saved report checks. A truncated download tests rejection before installation. It does not simulate a power failure during installation.

The component gallery exercises 16 chart families, pictures, an OLE presentation, a BLOB and a geographic map. Regenerate it with `dotnet run --file tools/Generate-ComponentGallery.cs -- tests/fixtures/ComponentGallery.rpt`. The installed VS Code tests also save fonts, reopen them, and check conditional visibility with both input rows from the product catalog.

To rebuild the embedded formula interpreter, install the Rust 1.94.1 toolchain with the `wasm32-unknown-unknown` target, then run `bash tools/build-formulas.sh`. A regular .NET build uses the embedded copy.

For an independent format check, we opened the edited sample with `rpt-rs` 0.4.0 and compared its full report model before and after. Only the edited strings differed. Its PDF renderer printed both updated labels. SAP Crystal Reports for Visual Studio SP40 also saved and reopened blank reports, ordinary and nested groups, and Crystal and Basic formula fields from RptStudio 0.3.80 to 0.3.83. Its text export reproduced the same date and time before and after the SAP save. Later kinds of edits have no such check.

The .NET test suite also renders a saved native report with Majorsilence.Crystal.RptEngine 0.5.0 and fictional rows. It checks the heading and the position of a newly placed field in the resulting PDF. The renderer shares our report parser. SAP's printed output provides a separate visual reference through the [upstream comparison suite](https://github.com/majorsilence/majorsilence.crystal/tree/3f5598d5326f9ed49ba67c4a4f67a217fe9700e7/tests/reference-renders).

## License

We publish RptStudio's own code and embedded report content under the [MIT license](LICENSE). The [desktop editor inventory](THIRD-PARTY-NOTICES.md#desktop-editor-inventory) lists the libraries, source revisions and notices for both packages.

When contributing, use original designs or credited MIT material for templates, native records and resources. Keep third-party library code separate. We accept MIT, BSD, Apache 2.0 and MPL 2.0 libraries. Keep the MPL headers and source for any MPL files you change. We exclude GPL, LGPL and AGPL dependencies from the packages.

Generate new test reports from fictional designs with RptStudio. Existing third-party fixtures retain their own licenses. For an external test collection, pin the source revision and verify each download by SHA-256. Commit the expected results and the manifest. Keep the downloaded reports out of the repository.
