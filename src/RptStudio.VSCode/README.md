# RptStudio for Visual Studio Code

Open a local Crystal Reports `.rpt` template to see its sections and controls. Use **Reopen Editor With… → RptStudio Report Designer** to select it explicitly. Install the .NET 10 runtime on the machine running the extension host and make `dotnet` available on its PATH.

Choose **Text**, **Line**, **Box** or **Field** and click a report section to place it. For a field, choose its source before placing it. Database fields use table-qualified names. You can also focus a section and press Enter. Drag a control to move it, or right-click it and choose **Properties**. Select a control to change its caption, compatible database field, position or size. Use **Open subreport** to edit an embedded design. Select a cross-tab to inspect its cells, edit totals and preview local JSON rows. **File → Save**, **Save As**, **Undo** and **Redo** operate on the binary template. The designer runs locally.

Use **Font** in the properties pane to set a uniform font family, size and style. **Preview a row…** takes one JSON object and evaluates stored Crystal and Basic suppression formulas. The gallery also supports chart and map titles, graphic placement and embedded picture previews.

In a supported ungrouped report, choose **Insert group…** to group records by a database field and optionally sum a numeric field in its footer. Select a group header in the outline to change its **Group order** to **Ascending** or **Descending**. In a narrow editor, choose **Group by** and the field name from the object picker. **Print preview** shows the new order before you save. Groups with a custom or formula-controlled order show their saved setting as read-only.

Choose **Print preview** to paginate your current design, including unsaved edits. Open **Preview data** to supply local JSON rows for the report and its named subreports. **Report tables and links** lists the aliases and join keys for separate input tables. For a saved date or number range, open **Report parameters** to change its bounds and choose **Apply parameters**. **Reset parameters** returns to the file or preview-data values. **Save PDF…** writes the displayed document. Use **Return to design** to resume editing the native template.

Install the packaged extension using **Extensions: Install from VSIX…** or `code --install-extension rptstudio-vscode.vsix`. Build from the source directory with `npm ci` and `npm run package`. The VSIX is written to the repository's `artifacts` directory.
