# Install RptStudio and work with a report

This guide is for version 0.3.309. It takes you from a GitHub run to a printed report, and then says what the version can and cannot do. The [compatibility table](../ROADMAP.md#compatibility-at-03278) and the [control table](../ROADMAP.md#control-authoring-parity) give the details for each kind of object, with the tests behind them.

## 1. Find the packages

Each editor has its own package. Two workflows build them for each pull request and for each push to `main` or a release branch.

| Editor | Workflow | Artifact | Package |
| --- | --- | --- | --- |
| Visual Studio | **Visual Studio editor** | `RptStudio-VisualStudio-x64` | `RptStudio.vsix` |
| VS Code | **VS Code editor** | `RptStudio-VSCode` | `rptstudio-vscode.vsix` |

1. Sign in to GitHub. Without an account you can see the runs, but not download from them.
2. Open the [commits on `main`](https://github.com/io7/RptStudio/commits/main) and select the check mark beside the commit you want. The list shows both workflows.
3. Open **Visual Studio editor**. No job may have failed. The job **invoice-handoff** runs for pull requests only, so it is skipped on `main`. Under **Artifacts**, download the package.
4. Do the same for **VS Code editor**. The summary of each run names the other run and links to it.

GitHub keeps the artifacts for 90 days. For an older commit, [build the packages from source](../README.md#edit-in-visual-studio-code). Commits that went to `main` before the workflows ran there have their packages in the run of their pull request.

## 2. Check the packages

Unzip each download. Beside the package is a record, for example `RptStudio.vsix.record.json`. The workflow writes it only when the package passes its check.

1. Calculate the SHA-256 of the package. In PowerShell, use `Get-FileHash RptStudio.vsix`. On Linux, use `sha256sum rptstudio-vscode.vsix`.
2. Compare it with `sha256` in the record, and with the summary page of the run on GitHub.
3. Compare `commit` and `version` in the two records. They must be the same in both.

| In the record | Meaning |
| --- | --- |
| `version`, `commit` | The version of the package and the commit it was built from. For a pull request, this is the test merge that GitHub makes. |
| `build` | The workflow, run number and link. For a pull request, also its number and its own last commit. |
| `engine` | The .NET runtime it needs, the SDK that built it, the revision of the report parser, and SHA-256 values for the report engine. |
| `dependencies` | Each library in the package, with its version. |

The record comes in the same download as the package. It finds a mix-up or a damaged file. It does not prove who made the package: for that, trust the run page on GitHub.

To repeat the full check, clone the repository, check out the commit in the record, and run this command with Node.js 24:

```sh
node tools/check-package.cjs RptStudio.vsix rptstudio-vscode.vsix
```

It fails in these cases:

- The report engine, a script or the design page comes from another commit.
- A version or the name of the extension differs from the source.
- A library is missing or has no notice, or a license text is missing or changed.
- The package holds a debug file, an unknown file, or a path from the machine that built it.

## 3. Install, upgrade or go back

Both editors use the .NET 10 runtime. Your report files are not part of the installation and do not change when you install, upgrade or remove the extension.

### VS Code

You need VS Code 1.90 or later. Install the .NET 10 runtime on the machine that runs the extension host, and make `dotnet` available on its `PATH`.

1. Run **Extensions: Install from VSIX…** and choose `rptstudio-vscode.vsix`. From a terminal, use `code --install-extension rptstudio-vscode.vsix`.
2. To upgrade, install the newer package in the same way. It replaces the older one.
3. Restart VS Code. `code --list-extensions --show-versions` shows `io7.rptstudio@0.3.309`.
4. To go back, run `code --install-extension rptstudio-vscode.vsix --force` with the older package. Without `--force`, VS Code keeps the newer version and says so.

These steps were followed on Linux with VS Code 1.149.0 and an empty profile, from 0.3.268 to 0.3.276 and back.

### Visual Studio

You need x64 Visual Studio 2022 version 17.14 or later, or Visual Studio 2026, and the x64 .NET 10 runtime. The x64 .NET 10 SDK includes the runtime.

1. Close Visual Studio and open `RptStudio.vsix`.
2. Select the installation you use and finish the installer.
3. Start Visual Studio. **Extensions → Manage Extensions** shows **RptStudio Report Editor** with its version.

GitHub installs the package on a clean Visual Studio 2026 and runs the desktop tests there for each change. The separate Windows release test checks a failed update, an upgrade and a return to the earlier version. Check the run for the exact pair of versions you plan to use. Visual Studio 2022 remains untested. If the installer refuses an older package, uninstall the extension first.

## 4. Follow an example

The example is an invoice for a fictional customer. Save these files in an empty folder.

- [CustomerStatement.rpt](../tests/fixtures/meridian/CustomerStatement.rpt), the report
- [InvoiceHandoff.json](../tests/fixtures/meridian/InvoiceHandoff.json), its rows and answers

Then do this in either editor.

1. Open `CustomerStatement.rpt`. If another designer opens it, choose **Reopen Editor With… → RptStudio Report Designer** in VS Code or **Open With… → RptStudio Report Editor** in Visual Studio.
2. The heading of this report is a formula. Choose **Formula Workshop**, and under **Script** choose **@ReportTitle**. Change the formula from `"STATEMENT OF ACCOUNT"` to `"Invoice test"`, with the quotation marks. Choose **Save and close**.
3. Save with **Ctrl+S**.
4. Choose **Print preview**. The report asks for a customer, so the preview says **Missing parameter values** and opens **Preview data**.
5. Choose **Open JSON…** and select `InvoiceHandoff.json`.
6. The preview shows **Page 1 of 3** with your heading, the invoices INV-000015 (81.25) and INV-000016 (93.50), and the balance 174.75. Page 3 has the grand total 174.75.
7. Choose **Save PDF…**. The PDF has the same three pages.
8. Close the report and open it in the other editor. **@ReportTitle** has your text.

## 5. Upgrade a Crystal Reports 8.5 file

An 8.5 file opens for reading only. To edit it, make a copy in the newer format. The original stays as it is.

1. Save [Legacy85Upgrade.rpt](../tests/fixtures/Legacy85Upgrade.rpt) in your folder, or use a report of your own. Note its SHA-256.
2. In VS Code, run **RptStudio: Create Editable Copy from Crystal Reports 8.5…**. In Visual Studio, choose **File → New → RptStudio Editable Copy from Crystal Reports 8.5…**. Choose the original.
3. Read the review. It counts the sections and objects of the copy and lists what the copy leaves out. For the example, it names two search formulas.
4. Choose **Cancel** to stop. Nothing is written. To go on, accept the losses and choose a new file name.
5. Compare the SHA-256 of the original with your note. It is the same.
6. Print the copy with rows that you know, and compare the values with a print from Crystal Reports before you use it.

The review can name charts, cross-tabs, summaries, search formulas and table links. It names a sort that uses a summary so you can check the group order and limit. A percentage with an unreadable base is left out and listed in the review. On 0.3.271, the copies of 23 public 8.5 reports had the same page count and the same text as Crystal's own prints in all 46 comparisons. Positions, fonts and graphics were not part of that comparison. The three charts and the cross-tab in those copies print within one point of the copies that Crystal upgraded itself. Crystal draws the category labels of the original 8.5 charts smaller, so there the columns can be up to 6 points longer. Some 8.5 files open for reading but cannot be converted.

## 6. What the version supports

| Task | Works in both editors | Limits |
| --- | --- | --- |
| Open | Reports in the Unicode format that came after Crystal Reports 8.5, up to 16 MiB. Older files open for reading only. | Virtual workspaces in VS Code are not supported. |
| Create | A blank report, a report from one SQLite table, or a report from one SQL Server table or view. | No joins in the designer. |
| Edit | Text, also with several styles, line breaks and fields in one text object. Fields, lines, boxes, pictures, running totals, sections, parameters and formulas. Cross-tabs in a report header or footer, with up to four levels on each axis. Charts in the header or footer of the main report. | A control or property that RptStudio cannot write safely is read-only. New OLE objects, maps and OLAP grids are not supported. The [control table](../ROADMAP.md#control-authoring-parity) lists the rest. |
| Record sorts | In **Sort Order**, choose a database field and select **Add sort**. Choose ascending or descending. Move a key up or down to change its priority, or remove it. In Visual Studio, turn on **Report tools** and select the key in the outline to see its controls. | Requires a supported design without saved rows and a field already declared in that report. Formula sorts and keys tied to a group can prevent changes to the list. |
| Groups and summaries | Order a group up or down, by named groups in your own order, or by a formula. Choose **Rank groups…** on a supported database group with one sum. Keep the top or bottom groups, change the count or choose **Remove ranking** to show all groups again. Add 16 kinds of summary and a weighted average, and show a sum as a percentage of the report or of an outer group. | You can name groups on text, number and currency fields only. A new ranking leaves out the other groups. Reports with saved rows keep their existing ranking. The editors can print an existing unlimited summary sort, correlation or covariance, but cannot create one. Print preview says so when a group prints in another order than the one stored. |
| Special fields | Page, record and group numbers, dates and times, title and comments. Also the data date and time, the record selection formula, and the author, creation date and path of the file. | A field without a known value prints blank with a warning. You cannot place the group selection formula or a template field. |
| Subreports | Create or import a subreport. Remove an explicit link and keep the child parameter. Create the parameter for a link in the same step, for text, number, Boolean, date and date-time values. | For a currency or time value, create the parameter in the subreport first. |
| Save | **Save** rewrites only the parts you changed. A save without changes gives the same bytes. **Save As** keeps the format. | If another program changed the file, the editor refuses to overwrite it. Use **Save As**. |
| Print and export | **Print preview** and **Save PDF…** show the same pages. **Print…** sends them to a printer, at actual size or fitted to the page, and follows the job in the print queue. | PDF is the only export format. VS Code does not list Windows printers that ask for a file name. The output on paper has not been compared with the PDF. |
| Data | JSON rows, the rows saved in the report, a SQLite file, or one SQL Server table or view. | Up to 8 MiB of JSON and two million cells. SQL Server refresh stops above 10,000 rows. RptStudio never uses the connection saved in a report and never runs SQL from it. |
| Parameters | Create and edit static parameters with one value, several values or ranges. Fill the list of values from SQLite, SQL Server or a CSV file, up to 10,000 values. | No dynamic lists and no list export. |
| Formulas | Crystal and Basic syntax for formula fields, formatting, page breaks and running-total conditions. Crystal syntax for record and group selections. **Check formula** gives the line and column of an error. | You cannot make a record selection read a value that comes later, such as a summary or a page number. A selection cannot use a function that a print has no value for there, such as `Rnd` or `DataDate`. A variable of a group selection must be `Local`. A formula or a selection cannot calculate with a field of another type. |

The browser editor is for small changes. It has no print preview and no PDF export.

## 7. Known limits

These cases give a wrong or incomplete print without stopping it. Check for them before you rely on a report.

- A division by zero normally stops the print and names the formula. In a Crystal `Select` expression with a total, only the chosen result counts. On an empty report, `Count` returns zero. With null values preserved, dividing directly by an empty `Sum` leaves the result blank. For a formula that divides after a loop or a local assignment, RptStudio also checks the result when it evaluates the summary. A hidden field or an unused branch does not stop the print.
- In the main report body, a formula field that combines a total with the page count can use the final number of pages. Check the result for formulas embedded in text objects, page bands and subreports.
- When no record is selected, a color, font, number format or **Display String** with a formula can keep its fixed setting, for example when the formula reads a summary or the position of the record. There is no warning. **Suppress** does read them then, if its formula has Crystal syntax.
- A counter in a `WhileReadingRecords` formula can include rows left out by a formula filter or an unanswered prompt. For an independent formula filter, a warning names the counter and gives the number of excluded records when it can. A linked subreport omits the count because the input can include other parents’ records. Check the numbering against the original print.
- A text that grows longer than a page is cut at the bottom of the page. With a database field in the page footer, a page with only the footer can follow it.
- A page footer can show a database picture and hide a label according to the last record on that page. Check the first and last pages after a break. A condition that reads the page number can still leave the footer out. See [page footer limits](../ROADMAP.md#fields-in-the-page-footer).
- An invalid position in `Mid`, `Left`, `Right` or `InStr` stops the print too. In a formula that reads a total, it prints an empty field.
- You can add Median, Mode, Percentile, Nth largest, Nth smallest and Nth most frequent on a numeric Crystal formula that reads each record. Stored population statistics also support a numeric formula in a report or group header or footer. RptStudio leaves these statistics blank with a warning when they include descendant groups in a hierarchy. Percentages of these formula summaries remain unsupported.
- A formula can move or resize the caption of an on-demand subreport along with its frame. Position and width formulas for a subreport printed in place, and links on lines and boxes, are saved but have no effect on the printed page.
- Maps and 3D, scatter, radar, bubble, stock, numeric axis, gauge, Gantt, funnel and histogram charts do not print. Check the warnings before sharing a PDF. Most charts with a summary for each subgroup can also be missing or incomplete.
- A supported report-header column chart can show monthly sums for the top or bottom groups. RptStudio uses a logarithmic scale for positive sums. Each tick represents ten times the previous value. The legend shows the month of each group's first printed date. Two groups share a key when their first date and time match. The same month can appear twice when those values differ. Check the detail sort if the legend changes after a refresh. The PDF warns if RptStudio cannot draw all the series.
- A report can group records by ID and display a name from another column. RptStudio recognises the generated `ToText` formula for one text column. It uses that name in group headings, text in group and detail sections, and `GroupName` formulas. Two IDs with the same name still have separate totals. Check page headers, page footers and custom formulas that combine several columns.

A report with an OLAP grid makes no PDF. The message names the grid.

These combinations have not been tested with 0.3.309:

- macOS and ARM64. The VS Code package holds libraries for them, but the tests run on x64 Windows and Linux only.
- An application that uses the printing package, and the result on paper.
- Cross-tabs and charts that RptStudio inserted, opened in SAP's designer. SAP Crystal Reports for Visual Studio SP40 opened and saved blank reports, simple controls, groups and formulas from RptStudio 0.3.80 to 0.3.83. Newer kinds of edits have no such check.

A print can have the same text as Crystal and still place it differently. [Comparing prints](workflow-coverage.md#comparing-prints) keeps the two measurements apart and gives the version of each.

## 8. When something is not supported

- **Work on a copy.** Keep the original until you have compared the print.
- **The editor refuses an edit.** It says why, and the file on disk stays as it was. Undo the edit, or make that change in Crystal Reports and open the result again.
- **The preview shows a warning.** The PDF can lack lines, fields or totals. Correct the cause and print again before you send it to anyone.
- **The preview stops.** The last good pages stay visible as **Previous preview**, but you cannot save them as a PDF. Correct the cause and refresh the main report.
- **The print looks wrong and there is no warning.** Use Crystal Reports for that report, and report the difference.
- **An upgrade leaves something out.** Cancel, and keep the 8.5 file in the program that uses it today.

Report a problem at https://github.com/io7/RptStudio/issues. Give the version, the `commit` from the record, the editor, the steps and the message. The page is public: use a fictional report, never a customer's file or data.
