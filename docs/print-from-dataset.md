# Print a native report from an in-memory `DataSet`

Use `DataSetReport.RenderAsync(byte[] template, DataSet data)` in `RptStudio.Printing` to render an existing native `.rpt` template (including reports with data-bound subreports) from the named tables in one in-memory `System.Data.DataSet`.

This entry point feeds the report's saved table links through the `"tables"` and `"subreports"` JSON paths of `PrintedReport.RenderAsync`. It stays separate from `DataTableReport.RenderAsync(byte[] template, DataTable rows)`, which supplies one flat pre-joined table.

## Usage example

A compiling console example lives at [examples/PrintFromDataSet/Program.cs](examples/PrintFromDataSet/Program.cs).

```csharp
using System.Data;
using RptStudio.Printing;

byte[] template = File.ReadAllBytes("tests/fixtures/meridian/ProductCatalog.rpt");

using var data = new DataSet("Catalog");
var product = data.Tables.Add("product");
product.Columns.Add("product_id", typeof(int));
product.Columns.Add("name", typeof(string));
product.Columns.Add("sku", typeof(string));
product.Columns.Add("supplier_id", typeof(int));
product.Columns.Add("category_id", typeof(int));
product.Columns.Add("uom_id", typeof(int));
product.Columns.Add("is_active", typeof(string));
product.Columns.Add("is_hazardous", typeof(string));
product.Columns.Add("currency_code", typeof(string));
product.Columns.Add("unit_price", typeof(decimal));
product.Columns.Add("description", typeof(string));
product.Columns.Add("image", typeof(string));
product.Columns.Add("weight_kg", typeof(decimal));
product.Rows.Add(1, "Fir Desk", "DESK-A", 20, 40, 7, "1", "0", "USD", 180.50m, "Solid fir", DBNull.Value, 22.50m);
product.Rows.Add(2, "Linen Chair", "CHAIR-B", 10, 40, 7, "1", "0", "USD", 95.25m, "Natural linen", DBNull.Value, 4.75m);

var supplier = data.Tables.Add("supplier");
supplier.Columns.Add("supplier_id", typeof(int));
supplier.Columns.Add("name", typeof(string));
supplier.Rows.Add(10, "Cedar Supply");
supplier.Rows.Add(20, "Birch Works");
// ... add cat_class, cat_group, cat_division and uom tables matching the report's saved aliases

PrintedReport printed = await DataSetReport.RenderAsync(template, data);
PrintedPage firstPage = PrintedReport.ReadPage(printed.Pdf, 1);
Console.WriteLine($"Pages: {firstPage.Count}, PDF bytes: {printed.Pdf.Length}, warnings: {printed.Warnings.Count}");
```

Build and run the example from the repository root:

```sh
dotnet run --project docs/examples/PrintFromDataSet
```

## What does and does not use `DataSet.Relations`

- **Report joins do not use `DataSet.Relations`:** `DataSetReport.RenderAsync` always joins tables using the `.rpt` file's saved table links (`Inner`, `LeftOuter`, `RightOuter`, `FullOuter`). You do not need to define `DataRelation` objects for printing, and any `DataRelation` objects already present on your `DataSet` are ignored by the join.
- **Application integrity keeps using `DataSet.Relations`:** `DataSet.Relations`, `PrimaryKey`, `UniqueConstraint`, `ForeignKeyConstraint`, `RowError`, column errors, and `ExtendedProperties` stay entirely under your application's control. `DataSetReport.RenderAsync` neither reads nor modifies them, even when rendering fails.

## Table aliases, columns and row states

- **Exact saved aliases:** Each `DataTable.TableName` must match a saved table alias in the `.rpt` (case-insensitively), such as `cat_class`, not the underlying database name (`category`) or a schema-qualified name (`dbo.product`) unless that exact string is the saved alias.
- **No duplicate table names:** Blank names, unpaired UTF-16 surrogates, and duplicate table names (including case-only collisions in a `CaseSensitive` `DataSet` or tables sharing a name across different `DataTable.Namespace` values) throw `ArgumentException`.
- **No accidental fallback to saved rows:** Every table the report reads must be supplied in `data.Tables` (pass an empty zero-row `DataTable` for an empty table). Missing required tables, missing link columns on non-empty tables, or unknown extra tables throw `ArgumentException` instead of falling back to saved rows in the `.rpt`.
- **Bare column names per table:** Supply each table's own bare column names (for example `name` and `supplier_id`), not table-qualified names (`product.name` or `supplier.name`). `DataSetReport.RenderAsync` rejects any column prefixed with a supplied table alias followed by `.` (case-insensitively, including another table's alias or an alias containing dots) with `ArgumentException`, even on zero-row tables, while unrelated literal column names containing dots remain allowed. During the join, RptStudio qualifies every table's columns by its saved alias so shared names such as `name` stay separate across tables.
- **Row order, states and immutability:** Rows are read in `DataTable.Rows` order. `Unchanged`, `Added` and `Modified` rows use their current values (or pending proposed values while `BeginEdit()` is open); `Deleted` rows are skipped. Neither `template` nor `data` is mutated.

## Subreports from one `DataSet` (and per-subreport overrides)

A compiling subreport example lives at [examples/PrintSubreportFromDataSet/Program.cs](examples/PrintSubreportFromDataSet/Program.cs).

- **One `DataSet` across main and subreports:** When the template contains data-bound subreports, `DataSetReport.RenderAsync(template, data)` routes each `DataTable` in `data.Tables` to the main report and to every subreport whose saved table aliases match that `TableName` (case-insensitively).
  - If the main report reads `customer` and a subreport reads `invoice`, put both `customer` and `invoice` in the same `DataSet`.
  - If the main report and a subreport both read `customer` (for example a grouped summary whose linked child filters `customer` by account code), put `customer` in the `DataSet` once; both scopes receive it and the report's saved subreport links filter the child rows.
  - Every table in `data.Tables` must match a saved alias on the main report or at least one data-bound subreport; unknown extra tables throw `ArgumentException`.
  - Every table a subreport reads must be supplied (use an empty zero-row `DataTable` for an empty table); missing subreport tables throw `ArgumentException` instead of falling back to saved rows in the `.rpt`.
- **Distinct rows for a shared alias:** When a subreport shares a table alias with the main report or another subreport and needs different rows, pass an explicit per-subreport map to `DataSetReport.RenderAsync(template, data, subreports)` keyed by subreport name or structural scope (for example `"/1"` or `"OrderLines"`). Any subreport not listed in `subreports` still routes from `data`.

Build and run the subreport example from the repository root:

```sh
dotnet run --project docs/examples/PrintSubreportFromDataSet
```

## Supported types and limits

- **Column types:** Uses the exact same supported CLR column types and culture-invariant serialization rules as [`DataTableReport.RenderAsync`](print-from-datatable.md) (`string`, `bool`, `byte`, `sbyte`, `short`, `ushort`, `int`, `uint`, `long`, `ulong`, `decimal`, `double`, `float`, `DateTime`, `DateOnly`, `TimeOnly`, plus `DBNull`/`null`). Unsupported types and provider objects (such as `object`, `Guid`, `DateTimeOffset`, `TimeSpan`, `byte[]`, `char`, `SqlString`, `SqlDecimal`, or custom `IFormattable` types) throw `ArgumentException` without calling `ToString()` or any formatter.
- **Cell budget:** The main report and its subreports share 2,000,000 cells. A table that the main report and a subreport both use counts once for each of them, toward the cells and toward the JSON size below. For a single table without links or dotted column names, the printer reuses those rows. Joins also count placeholder columns and the output table, including qualified names and unique short names. A dotted input column still requires that separate output table.
- **Size limits:** The combined input must fit in 8 MiB of UTF-8 JSON, including table names, column names and subreport data. The template limit is 16 MiB. The PDF limit is 32 MiB.
- **Narrow scope:** `DataSetReport.RenderAsync` supplies named tables for the main report and its subreports. Database connections, SQL execution, explicit parameters, and custom print clock overrides are out of scope; use `PrintedReport.RenderAsync` when those are needed. An invoice that asks for a customer or a statement date needs it.
- **Read the warnings:** `PrintedReport.Warnings` can name a required answer that was not supplied, or a column that the report reads and a table with rows lacks. The PDF is still produced, but lines, totals or fields can be missing from it. Check that the list is empty before you deliver the PDF. Use `DBNull` for a value that is not known. The call throws `ArgumentException` when it cannot print without the answer.
