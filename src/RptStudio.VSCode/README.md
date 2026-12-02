# RptStudio for Visual Studio Code

Open a local Crystal Reports `.rpt` template to see its sections and controls. Use **Reopen Editor With… → RptStudio Report Designer** to select it explicitly. Install the .NET 10 runtime on the machine running the extension host and make `dotnet` available on its PATH.

Select a control to change its caption, compatible database field, position or size. Use **Open subreport** to edit an embedded design. Select a cross-tab to inspect its cells, edit totals and preview local JSON rows. **File → Save**, **Save As**, **Undo** and **Redo** operate on the binary template. The designer runs locally.

Install the packaged extension using **Extensions: Install from VSIX…** or `code --install-extension rptstudio-vscode.vsix`. Build from the source directory with `npm ci` and `npm run package`. The VSIX is written to the repository's `artifacts` directory.
