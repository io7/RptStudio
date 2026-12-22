# Print a native report from an in-memory `DataTable`

Use `DataTableReport.RenderAsync(byte[] template, DataTable rows)` in `RptStudio.Printing` to render an existing native `.rpt` template from one flat in-memory `System.Data.DataTable`.

The call produces the same PDF and on-demand subreport links as an equivalent flat JSON preview passed to `PrintedReport.RenderAsync`, without creating a database connection or writing a temporary JSON file. The warnings are the same too, with one addition: a `DataTable` declares its columns, so a warning names each column that the report reads and the table lacks. Check that `PrintedReport.Warnings` is empty before you deliver the PDF.

## Usage example

A compiling console example lives at [examples/PrintFromDataTable/Program.cs](examples/PrintFromDataTable/Program.cs).

```csharp
using System.Data;
using RptStudio.Core;
using RptStudio.Printing;

byte[] template = ReportDocument.CreateFromTable("Entry", [
    new("Code", TableColumnType.Text),
    new("Label", TableColumnType.Text),
    new("Amount", TableColumnType.Decimal)
]);
var doc = ReportDocument.Open(template);
int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "CodeField", new(0, 0, 1800, 240)) { Binding = "Entry.Code" }));
doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "LabelField", new(2000, 0, 3200, 240)) { Binding = "Entry.Label" }));
doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "AmountField", new(5400, 0, 1800, 240)) { Binding = "Entry.Amount" }));
template = doc.SaveDesign(new());

using var rows = new DataTable();
rows.Columns.Add("Entry.Code", typeof(string));
rows.Columns.Add("Entry.Label", typeof(string));
rows.Columns.Add("Entry.Amount", typeof(decimal));
rows.Rows.Add("0001", "Nord", 313.90m);
rows.Rows.Add("0002", "Sør", -715.97m);

PrintedReport printed = await DataTableReport.RenderAsync(template, rows);
PrintedPage firstPage = PrintedReport.ReadPage(printed.Pdf, 1);
Console.WriteLine($"Pages: {firstPage.Count}, PDF bytes: {printed.Pdf.Length}, warnings: {printed.Warnings.Count}");
```

Build and run the example from the repository root:

```sh
dotnet run --project docs/examples/PrintFromDataTable
```

## Column names and row states

- **Single flat table:** Column names are preserved as given, including qualified names such as `Entry.Amount` and bare names such as `Amount`. `DataTable.TableName` is not prepended.
- **Column names:** The adapter rejects blank names, unpaired UTF-16 surrogates and names that differ only in letter case. It throws `ArgumentException` even when the table has no rows.
- **Row order and states:** Rows are read in `DataTable.Rows` order. `Unchanged`, `Added` and `Modified` rows use their current values (or the pending proposed value if `BeginEdit()` is open). `Deleted` rows are skipped.
- **Zero-row tables:** Tables with zero active rows (or all rows `Deleted`) render identically to an empty flat JSON array `[]`, after column names and types are validated.
- **No mutation:** `DataTableReport.RenderAsync` never calls `AcceptChanges()` or `RejectChanges()` and never modifies `template`, `rows`, column metadata, row states, original values, errors or `DataSet` ownership, even when an exception is thrown.

## Supported column types

Only columns with a supported CLR `DataType` are accepted. Values are serialized using culture-invariant representations; arbitrary user objects' `ToString()` or `IFormattable` methods are never called.

| `DataColumn.DataType` | Behavior |
|---|---|
| `DBNull` / `null` | Written as JSON `null` in any supported column. |
| `string` | Preserves empty strings, quotes, Unicode text (including Norwegian characters and valid surrogate pairs) and leading zeros. Unpaired UTF-16 surrogates are rejected with `ArgumentException`. |
| `bool` | Written as JSON `true` / `false`. Matches flat JSON preview: prints `True` / `False` on direct placement (blank for `DBNull`) and follows Crystal Boolean formatting when bound to a Boolean field or formula. |
| `byte`, `sbyte`, `short`, `ushort`, `int`, `uint`, `long`, `ulong` | Written as exact JSON numbers and parsed losslessly as `decimal` (including `long.MinValue`, `long.MaxValue` and `ulong.MaxValue`). |
| `decimal` | Written as exact invariant JSON numbers, preserving decimal cents and negative signs without culture-dependent separators. |
| `double`, `float` | Must be finite and round-trip losslessly through `decimal` (roughly `1e-12` to `7.92e28` for full-precision `double`, and exact decimal values down to `1e-28`; `-0.0` normalizes to `0`). `NaN`, `±Infinity`, overflow and precision-losing tiny values are rejected with `ArgumentException`. |
| `DateTime` | Written as civil ISO-8601 (`yyyy-MM-ddTHH:mm:ss` or `yyyy-MM-ddTHH:mm:ss.FFFFFFF`) without timezone offset or `DateTime.Kind` conversion. Parsed as a `DateTime` when the report declares the column as a Crystal Date, Time or DateTime field; otherwise kept as text, matching flat JSON preview. |
| `DateOnly` | Written as `yyyy-MM-dd`. Parsed as a midnight civil `DateTime` on Crystal Date/DateTime columns, matching flat JSON preview. |
| `TimeOnly` | Written with the OLE Automation base date (`1899-12-30THH:mm:ss[.FFFFFFF]`) so Crystal Time columns parse and format it identically to flat JSON preview. Bind `TimeOnly` columns to Crystal Time fields, not text fields. |

### Unsupported column types

`object`, `DateTimeOffset`, `TimeSpan`, `Guid`, `byte[]`, `char` and custom classes/structs/enums are rejected with an actionable `ArgumentException` naming the column and type:

- Convert `DateTimeOffset` to a civil `DateTime` explicitly before printing.
- Convert `Guid`, `TimeSpan` or formatted custom values to `string` (or numeric types) in your application before printing.
- Database pictures continue to use base64-encoded `string` columns (PNG, JPEG or BMP, up to 4 MiB each), matching flat JSON preview.

## Limits

The same 8 MiB limit applies to the JSON data you pass to `PrintedReport.RenderAsync` and `SubreportPreview.RenderAsync`. Count the UTF-8 bytes of the entire JSON value, including table names, child rows, prompts, whitespace inside the value and escape sequences. Opening a child tab uses the same parent input. The size of the extracted child does not change that limit.

`DataTableReport.RenderAsync` enforces the existing print preview limits plus the narrow scope below:

- **Template size:** Up to 16 MiB (`ReportDocument.MaxFileSize`).
- **Active cells:** Up to 2,000,000 cells (`activeRows * Math.Max(1, columnCount)`), matching `PrintData`.
- **Serialized row payload:** Up to 8 MiB UTF-8 JSON in memory, matching the preview host limit.
- **PDF output size:** Up to 32 MiB (`PrintedReport.MaxPdfSize`).
- **Database pictures:** Up to 4 MiB per picture and 33,554,432 rendered pixels across the report.
- **Narrower scope than full JSON preview:** `DataTableReport.RenderAsync` accepts one flat main `DataTable` only. Multi-table joins (`tables`), subreport datasets (`subreports`), explicit `parameters`, and custom `reportDate`/`reportTime` overrides are not exposed on this entry point; use `PrintedReport.RenderAsync` when those are needed.
