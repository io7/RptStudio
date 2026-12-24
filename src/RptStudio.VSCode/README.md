# RptStudio for Visual Studio Code

Open a local `.rpt` file in **RptStudio Report Designer**. The editor starts in **SAP compatible** mode.

For a supported Crystal Reports 8.5 file, run **RptStudio: Create Editable Copy from Crystal Reports 8.5…** in the Command Palette. Review the proposed Schema-7 copy, check any omissions and choose an unused filename. The original stays read-only. **Save As** keeps the original format.

Use **Reopen Editor With… → RptStudio Report Designer** to select it explicitly. Install the .NET 10 runtime on the machine running the extension host and make `dotnet` available on its PATH.

To start from scratch, open the Command Palette and run **RptStudio: New Blank Report**. To start with a local table, run **RptStudio: New Report from SQLite…**, choose a database, table and fields, then save under a new `.rpt` filename. Choose **Field** and click in **Details** to place a column.

For SQL Server 2016 or later, install the 64-bit Microsoft ODBC Driver 18 for SQL Server. The editor uses Driver 17 when 18 is absent. In a trusted local window, run **RptStudio: New Report from SQL Server…**. Enter a trusted server and database. The editor uses your current account. Choose one table or view and up to 256 fields. Save to an unused `.rpt` file and place fields in **Details**.

Use **Print preview → Preview data → Refresh from SQL Server…** to connect again. Choose the matching source and an ascending sort field. Use a unique key for running totals. Check the row count before exporting. The editor stops a refresh above 10,000 rows, two million cells or 8 MiB. The design stores the name and field definitions. The connection, credentials and rows stay out of the file.

Choose **Text**, **Line**, **Box**, **Field** or **Picture** and click a report section to place it. In the main report you can also choose **Subreport**, and **Chart** for the report header or footer. **Insert cross-tab…** places a grid in a report header or footer. For a field, choose its source before placing it. Database fields use table-qualified names. You can also focus a section and press Enter. Drag a control to move it. To open the Format Editor for a field, right-click the field and choose **Format Object**. Select a control to change its caption, compatible database field, position or size. Use **Open subreport** to edit an embedded design. Select a cross-tab to inspect its cells, edit totals and preview local JSON rows. For a grid with multiple measures, choose one under **Preview summaries** or select **All summaries**. **File → Save**, **Save As**, **Undo** and **Redo** operate on the binary template. The designer runs locally.

To draw a diagonal, choose **Extended** on the report toolbar. Choose **Diagonal** and drag from top left to bottom right in one section, or in the main report from a group header of one section to its group footer. VS Code saves the mode in your user settings. Both modes keep existing diagonals. Open **Extended features** to find them. SAP’s designer may straighten these lines when you edit the report there.

Use **Font** in the properties pane to set a uniform font family, size and style. **Preview a row…** takes one JSON object and evaluates stored Crystal and Basic suppression formulas. Select a chart or map to edit its title. Right-click a chart and choose **Chart Expert…** to change its type and fields. You can also position graphics and preview embedded pictures.

In a supported report, choose **Insert group…** to group records by a database field or a stored numeric formula, also inside an existing group. You can sum a numeric field in its footer. Select a group header in the outline to change its **Group order** to **Ascending** or **Descending**. In a narrow editor, choose **Group by** and the field name from the object picker. **Print preview** shows the new order before you save. Choose **Specified order or formula…** to name groups and put them in your own order, or to let a formula choose the direction. Groups with a ranked order show their saved setting as read-only.

Choose **Print preview** to paginate your current design, including unsaved edits. Open **Preview data** to supply local JSON rows for the report and its named subreports. **Report tables and links** lists the aliases and join keys for separate input tables. For a saved date or number range, open **Report parameters** to change its bounds and choose **Apply parameters**. **Reset parameters** returns to the file or preview-data values. Use **Return to design** to resume editing the native template. A report with an OLAP grid makes no PDF: the preview names the grid.

Use **Formula Workshop** for formulas in Crystal or Basic syntax, **Parameter Fields** for parameters and their lists, and **Running Total Fields** for running totals.

Under **Preview data**, choose **Use saved rows** for a report with a complete set of saved rows, or **Refresh from SQLite…** to load a local table. Choose **Save PDF…** to export the result, or **Print…** to choose a printer, pages, copies and size. The dialog lists the printers of the computer where the extension runs. If a refresh fails, the last readable pages are marked **Previous preview**. Refresh the main report successfully to enable export again.

You need VS Code 1.90 or later. The tests run on Windows and Linux. The [user guide](https://github.com/io7/RptStudio/blob/main/docs/user-guide.md) covers installation, an example, known limits and what to do when something is not supported. Install the packaged extension using **Extensions: Install from VSIX…** or `code --install-extension rptstudio-vscode.vsix`. Build from the source directory with `npm ci` and `npm run package`. The VSIX is written to the repository's `artifacts` directory.
