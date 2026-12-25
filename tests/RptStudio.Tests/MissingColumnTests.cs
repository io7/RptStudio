using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class MissingColumnTests
{
    private const string Amount = "invoice.amount_gross";

    [Fact]
    public async Task AnInvoiceWithoutItsAmountColumnNamesTheColumn()
    {
        var complete = await Print("CustomerStatement.rpt", Invoice());
        Assert.Empty(complete.Warnings);
        Assert.Contains("174.75", Text(complete));

        var input = Invoice();
        Remove(input["rows"]!, Amount);
        var printed = await Print("CustomerStatement.rpt", input);
        Assert.Equal("The rows have no column for invoice.amount_gross. Lines, totals or fields can be missing from this print. " +
            "Add the column, with null where a row has no value.", Assert.Single(printed.Warnings));
        Assert.DoesNotContain("174.75", Text(printed));
    }

    [Fact]
    public async Task ASubreportTableWithoutAPrintedColumnNamesTheSubreport()
    {
        byte[] report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.rpt"));
        using var main = Customers("CustomerEmail");
        using var lines = Customers();
        var printed = await DataSetReport.RenderAsync(report, main, new Dictionary<string, DataSet> { ["OrderLines"] = lines });
        Assert.All(printed.Warnings, w => Assert.Contains("CustomerEmail.", w));
        Assert.All(printed.Warnings, w => Assert.StartsWith("Subreport ", w));
        Assert.NotEmpty(printed.Warnings);

        static DataSet Customers(params string[] more)
        {
            var data = new DataSet();
            var table = data.Tables.Add("CReport_Models_Customer");
            table.Columns.Add("CustomerID", typeof(int));
            foreach (string name in new[] { "CustomerName", "CustomerCity", "CustomerCountry" }.Concat(more)) table.Columns.Add(name, typeof(string));
            table.Rows.Add(1, "ParentA", "CityA");
            return data;
        }
    }

    [Fact]
    public async Task RowsThatSupplyAFormulasValueNeedNoColumnForIt()
    {
        // The aging bucket decides the grid's column. Its formula reads the due date.
        byte[] report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));
        var supplied = await PrintedReport.RenderAsync(report, JsonDocument.Parse(
            """[{"@AgingBucket":"Current","name":"East","amount_gross":10,"invoice_id":1}]""").RootElement);
        Assert.Empty(supplied.Warnings);
    }

    [Fact]
    public async Task ANullAmountIsAValueAndGivesNoWarning()
    {
        var input = Invoice();
        foreach (var row in input["rows"]!.AsArray()) row![Amount] = null;
        Assert.Empty((await Print("CustomerStatement.rpt", input)).Warnings);
    }

    [Fact]
    public async Task ColumnsMissingFromTheFirstRowOnlyGiveNoWarning()
    {
        var input = Invoice();
        input["rows"]![0]!.AsObject().Remove(Amount);
        Assert.Empty((await Print("CustomerStatement.rpt", input)).Warnings);
    }

    [Fact]
    public async Task JsonRowsCanLeaveOutAPrintedFieldButATableMustDeclareIt()
    {
        // The account code is only printed. The tier is the group, so it decides where each line goes.
        var rows = new DataTable();
        rows.Columns.Add("name", typeof(string));
        rows.Columns.Add("tier", typeof(string));
        rows.Columns.Add("credit_limit", typeof(int));
        rows.Rows.Add("Alder", "Key", 10);
        const string json = """[{"name":"Alder","tier":"Key","credit_limit":10}]""";
        byte[] report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));

        var fromTable = await DataTableReport.RenderAsync(report, rows);
        Assert.Contains("no column for customer.account_code.", Assert.Single(fromTable.Warnings));
        var fromJson = await PrintedReport.RenderAsync(report, JsonDocument.Parse(json).RootElement);
        Assert.Empty(fromJson.Warnings);
        Assert.Equal(Text(fromJson), Text(fromTable));

        rows.Columns.Add("account_code", typeof(string));
        Assert.Empty((await DataTableReport.RenderAsync(report, rows)).Warnings);
        // An empty table says nothing about its columns' values, and nothing is missing from the print.
        rows.Clear();
        rows.Columns.Remove("account_code");
        Assert.Empty((await DataTableReport.RenderAsync(report, rows)).Warnings);
    }

    [Fact]
    public async Task AMissingGroupColumnNamesTheColumn()
    {
        var printed = await PrintedReport.RenderAsync(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "GroupDrawings.rpt")),
            JsonDocument.Parse("""[{"name":"Alder","account_code":"A1","credit_limit":10}]""").RootElement);
        Assert.Contains("customer.tier", Assert.Single(printed.Warnings));
    }

    [Fact]
    public void ARunningTotalNamesBothFieldsThatItReads()
    {
        // The field on the page is the weighted average alone.
        byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ledger", "Ledger.rpt"));
        using var input = new MemoryStream(file);
        var report = RptParser.Parse(input).Report!;
        var layout = ReportDocument.Open(file).Layout with { Sections = [], RunningTotals = [new("Weighted", "WeightedAverage", "Entry.Price", "EveryRecord", "Never") { SecondaryField = "Entry.Units" }] };
        var field = new LayoutObject("Weighted", "Field", "", false, new(0, 0, 1200, 200), null, null, false, false, false, null, null, "Left") { Binding = "#Weighted" };
        var rows = PrintData.Read(JsonDocument.Parse("""[{"Entry.Branch":"Oslo","Entry.Amount":10}]""").RootElement, report);
        string[] Warnings(ReportLayout design) => PrintMissingColumns.Warnings(report, design, rows, declared: false, savedSelection: false).ToArray();
        Assert.Empty(Warnings(layout));
        string warning = Assert.Single(Warnings(layout with { Sections = [new("Details", 240, false, [field])] }));
        Assert.Contains("no column for Entry.Price, Entry.Units.", warning);
    }

    [Fact]
    public void AFormulaValueInOneRowDoesNotSupplyTheOthers()
    {
        byte[] report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));
        Assert.Contains("due_date", Assert.Single(Warnings(report,
            """[{"@AgingBucket":"Current","name":"East","amount_gross":10,"invoice_id":1},{"name":"East","amount_gross":10,"invoice_id":2}]""")));
    }

    [Fact]
    public void AGridNamesItsColumnWithoutATable()
    {
        byte[] report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));
        Assert.Contains("invoice.amount_gross", Assert.Single(Warnings(report, """[{"@AgingBucket":"Current","name":"East","invoice_id":1}]""")));
    }

    [Fact]
    public void AHiddenFormulaThatCallsAVariableWriterNamesTheColumn()
    {
        // The balance is added up in a formula that the hidden one calls, and can print elsewhere.
        var file = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        var layout = file.Layout with { Sections = [] };
        var field = new LayoutObject("Hidden", "Field", "", false, new(0, 0, 1200, 200), null, null, false, false, false, null, null, "Left") { Binding = "@Caller", Suppressed = true };
        string[] Declared(string called)
        {
            using var input = new MemoryStream(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
            var report = RptParser.Parse(input).Report!;
            var design = layout with
            {
                Sections = [new("Details", 240, false, [field])],
                Formulas = new Dictionary<string, ReportFormula>(layout.Formulas, StringComparer.OrdinalIgnoreCase) { ["Caller"] = new("{@Called}"), ["Called"] = new(called) }
            };
            return PrintMissingColumns.Warnings(report, design, PrintData.Read(JsonDocument.Parse("""[{"name":"Alder"}]""").RootElement, report), declared: true, savedSelection: false).ToArray();
        }
        Assert.Empty(Declared("{customer.credit_limit}"));
        Assert.Contains("customer.credit_limit", Assert.Single(Declared("Shared NumberVar Balance; Balance := Balance + {customer.credit_limit}")));
    }

    [Theory]
    [InlineData("ScriptChartCategory.rpt")]
    [InlineData("ScriptChartSeries.rpt")]
    public async Task AChartOverAFormulaNamesTheFormulasColumn(string name)
    {
        byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
        // The chart's formula @Digit reads the country. Nothing else on the report does.
        var printed = await PrintedReport.RenderAsync(file, JsonDocument.Parse("""[{"Sales.Region":"North","Sales.Quarter":"Q1","Sales.Amount":1}]""").RootElement);
        Assert.Contains("no column for Sales.Country.", Assert.Single(printed.Warnings));
    }

    // The chart sums the formula @Digit over a column with the same name.
    [Fact]
    public void AChartOverAFormulaAndItsNamesakeNamesTheColumn()
    {
        byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ScriptChartSeries.rpt"));
        using var input = new MemoryStream(file);
        var report = RptParser.Parse(input).Report!;
        var layout = ReportDocument.Open(file).Layout;
        PrintChartFields.Apply(report, layout);
        report.Fields.Add(new DatabaseField { Name = "Sales.Digit", TableName = "Sales", ColumnName = "Digit", DataType = "String" });
        var chart = report.Sections.SelectMany(s => s.Objects).OfType<ChartObject>().Single();
        Assert.Equal("@Digit", chart.SeriesField);
        chart.CategoryFields[0] = "Digit";
        var data = PrintData.Read(JsonDocument.Parse("""[{"Sales.Region":"North","Sales.Quarter":"Q1","Sales.Amount":1,"Sales.Country":"Norway"}]""").RootElement, report);
        Assert.Contains("no column for Sales.Digit.", Assert.Single(PrintMissingColumns.Warnings(report, layout, data, declared: false, savedSelection: false)));
    }

    [Theory]
    [InlineData("""[{"B.Amount":1,"A.Region":"North"}]""", true)]
    [InlineData("""[{"A.Amount":1,"A.Region":"North"}]""", false)]
    public void AChartReadsTheFirstTableThatHasTheColumn(string rows, bool missing)
    {
        static ChartObject Chart(string name, string category) => new() { Name = name, CategoryFields = [category], Bounds = new(0, 0, 1000, 1000) };
        var report = new ReportDefinition
        {
            Fields = [.. new[] { ("A", "Region"), ("A", "Amount"), ("B", "Amount") }.Select(f =>
                new DatabaseField { Name = f.Item1 + "." + f.Item2, TableName = f.Item1, ColumnName = f.Item2, DataType = "String" })],
            Sections = [new Section { Type = SectionType.ReportHeader, Objects = [Chart("Shown", "Amount")] },
                new Section { Type = SectionType.ReportFooter, Suppress = true, Objects = [Chart("Hidden", "Amount")] }]
        };
        var layout = new ReportLayout(1000, []);
        var warnings = PrintMissingColumns.Warnings(report, layout, PrintData.Read(JsonDocument.Parse(rows).RootElement, report), declared: false, savedSelection: false).ToArray();
        if (missing) Assert.Contains("no column for A.Amount.", Assert.Single(warnings));
        else Assert.Empty(warnings);
    }

    [Fact]
    public void AHiddenGridNamesNoColumn()
    {
        byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));
        const string rows = """[{"@AgingBucket":"Current","name":"East"}]""";
        Assert.NotEmpty(Warnings(file, rows));
        var grid = ReportDocument.Open(file).Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Kind == "Cross-tab");
        file = ReportDocument.Open(file).SetObjectFormat(new(new FormatTarget("", grid.FormatIndex!.Value), [new PropertyEdit("Suppress", "true")]));
        Assert.Empty(Warnings(file, rows));
    }

    private static string[] Warnings(byte[] file, string json)
    {
        using var input = new MemoryStream(file);
        var report = RptParser.Parse(input).Report!;
        return PrintMissingColumns.Warnings(report, ReportDocument.Open(file).Layout, PrintData.Read(JsonDocument.Parse(json).RootElement, report),
            declared: false, savedSelection: false).ToArray();
    }

    [Fact]
    public void SavedSelectionsAndRankedGroupsNameTheirColumns()
    {
        byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "GroupDrawings.rpt"));
        using var input = new MemoryStream(file);
        var report = RptParser.Parse(input).Report!;
        var layout = ReportDocument.Open(file).Layout;
        // Leave out the report's own total of the credit limit, which would name it too.
        var plain = layout with { Sections = layout.Sections.Where(s => s.Name != "Group footer 0").ToArray() };
        var rows = PrintData.Read(JsonDocument.Parse("""[{"name":"Alder","tier":"Key"}]""").RootElement, report);
        string[] Warnings(ReportLayout design, bool saved = false) => PrintMissingColumns.Warnings(report, design, rows, declared: false, saved).ToArray();
        Assert.Empty(Warnings(plain));

        var selected = plain with { Scripts = [.. plain.Scripts, new(-1, "Saved", "Saved data selection", "Crystal", "Boolean", "{customer.credit_limit} > 0")] };
        Assert.Empty(Warnings(selected));
        Assert.Contains("customer.credit_limit", Assert.Single(Warnings(selected, saved: true)));

        report.Groups[0] = new GroupDefinition
        {
            Level = 0, TableName = report.Groups[0].TableName, FieldName = report.Groups[0].FieldName,
            TopN = new GroupTopN { Count = 5, TableName = "customer", FieldName = "credit_limit" }
        };
        Assert.Contains("customer.credit_limit", Assert.Single(Warnings(plain)));
    }

    [Fact]
    public async Task AColumnUsedOnlyInAHiddenSectionGivesNoWarning()
    {
        var report = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        report = ReportDocument.Open(report.DeleteControl(report.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetAccount").Id));
        var rows = new DataTable();
        foreach (string name in new[] { "name", "tier" }) rows.Columns.Add(name, typeof(string));
        rows.Columns.Add("credit_limit", typeof(int));
        rows.Rows.Add("Alder", "Key", 10);
        int header = report.Layout.Sections.ToList().FindIndex(s => s.Name == "Report header");
        byte[] file = report.InsertControl(new("", header, "Field", "Hidden", new(0, 0, 1200, 200)) { Binding = "customer.account_code" });
        Assert.Contains("customer.account_code", Assert.Single((await DataTableReport.RenderAsync(file, rows)).Warnings));
        file = ReportDocument.Open(file).SetObjectFormat(new(new FormatTarget("", Section: header), [new PropertyEdit("SectionSuppress", "true")]));
        Assert.Empty((await DataTableReport.RenderAsync(file, rows)).Warnings);
    }

    // The report's own columns, one of them on the page.
    private static string[] Placed(string column, string kind, string binding, DataTable rows, string? text = null)
    {
        var report = new ReportDefinition { Fields = [new DatabaseField { Name = "Orders." + column, TableName = "Orders", ColumnName = column, DataType = "String" },
            new DatabaseField { Name = "Orders.Goods", TableName = "Orders", ColumnName = "Goods", DataType = "String" }] };
        var item = new LayoutObject("Item", kind, "", false, new(0, 0, 1200, 200), null, null, false, false, false, null, null, "Left") { Binding = binding };
        if (text != null) item = item with { PlacedSpecial = (text, 0) };
        return PrintMissingColumns.Warnings(report, new ReportLayout(1000, [new("Details", 240, false, [item])]),
            new() { Data = rows }, declared: true, savedSelection: false).ToArray();
    }

    private static DataTable Table(params string[] columns)
    {
        var rows = new DataTable();
        foreach (string name in columns) rows.Columns.Add(name, typeof(string));
        rows.Rows.Add(rows.NewRow());
        return rows;
    }

    [Theory]
    [InlineData("Orders.Cost of Goods")]
    [InlineData("Sum of Orders.Cost of Goods")]
    [InlineData("Nth largest (N = 2) of Orders.Cost of Goods")]
    public void AColumnWithOfInItsNameIsNamedInFull(string binding)
    {
        Assert.Contains("no column for Orders.Cost of Goods.", Assert.Single(Placed("Cost of Goods", "Field", binding, Table("Goods"))));
        Assert.Empty(Placed("Cost of Goods", "Field", binding, Table("Cost of Goods")));
    }

    [Theory]
    [InlineData("Page Number", "Page Number")]
    [InlineData("M", "Page N of M")]
    public void APlacedSpecialFieldReadsNoColumn(string column, string source) =>
        Assert.Empty(Placed(column, "Field", source, Table("Goods"), source));

    [Theory]
    [InlineData("{}")]
    [InlineData("Sum of ")]
    public void AnIncompleteNameReadsNoColumn(string binding) => Assert.Empty(Placed("Amount", "Field", binding, Table("Goods")));

    [Fact]
    public void ARunningTotalsBasicConditionNamesItsColumn()
    {
        const string condition = "formula = {Orders.Status} = \"OPEN\"";
        var report = new ReportDefinition { Fields = [new DatabaseField { Name = "Orders.Status", TableName = "Orders", ColumnName = "Status", DataType = "String" },
            new RunningTotalField { Name = "Open", EvaluateCondition = condition }] };
        var item = new LayoutObject("Open", "Field", "", false, new(0, 0, 1200, 200), null, null, false, false, false, null, null, "Left") { Binding = "#Open" };
        var layout = new ReportLayout(1000, [new("Details", 240, false, [item])]) { BasicConditions = new HashSet<string> { condition } };
        Assert.Contains("no column for Orders.Status.", Assert.Single(PrintMissingColumns.Warnings(report, layout, new() { Data = Table("Goods") }, declared: false, savedSelection: false)));
    }

    [Fact]
    public async Task AMissingPictureColumnIsNamed()
    {
        byte[] report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt"));
        using var input = new MemoryStream(report);
        var columns = RptParser.Parse(input).Report!.Fields.OfType<DatabaseField>().Select(f => f.ColumnName).Distinct().ToArray();
        Assert.Contains("image", columns);
        Assert.Empty((await DataTableReport.RenderAsync(report, Table(columns))).Warnings);
        var printed = await DataTableReport.RenderAsync(report, Table(columns.Where(c => c != "image").ToArray()));
        Assert.Contains("product.image", Assert.Single(printed.Warnings));
    }

    [Fact]
    public async Task ARowKeyWithAnUnderscoreIsNotTheReportsColumn()
    {
        var input = Invoice();
        foreach (var row in input["rows"]!.AsArray())
        {
            row!["invoice_amount_gross"] = row[Amount]!.DeepClone();
            row.AsObject().Remove(Amount);
        }
        var printed = await Print("CustomerStatement.rpt", input);
        // The print does not read that spelling either.
        Assert.DoesNotContain("174.75", Text(printed));
        Assert.Contains("invoice.amount_gross", Assert.Single(printed.Warnings));
    }

    [Fact]
    public void AnOnDemandSubreportGivesNoWarningBeforeItIsOpened()
    {
        static string[] Warnings(bool onDemand)
        {
            var child = new ReportDefinition
            {
                Fields = [new DatabaseField { Name = "Lines.Amount", TableName = "Lines", ColumnName = "Amount", DataType = "Number" }],
                RecordSelectionFormula = "{Lines.Amount} > 0"
            };
            var report = new ReportDefinition { Sections = [new Section { Type = SectionType.ReportFooter,
                Objects = [new SubreportObject { SubreportName = "Lines", SubdocumentIndex = 1, Report = child, OnDemand = onDemand }] }] };
            var inner = new ReportLayout(1000, []) { Selections = new("{Lines.Amount} > 0", "") };
            var layout = new ReportLayout(1000, []) { Subreports = [new("/1", "Lines", inner)] };
            var data = new RuntimeOverrides { Data = Table("Any") };
            data.SubreportData["/1"] = Table("Other");
            return PrintMissingColumns.Warnings(report, layout, data, declared: false, savedSelection: false).ToArray();
        }
        Assert.Contains("Lines.Amount", Assert.Single(Warnings(false)));
        Assert.Empty(Warnings(true));
    }

    // The design still declares the fields of a table that its list of tables no longer has. Only the formula reads one.
    private static byte[] WithoutItsTable()
    {
        var doc = ReportDocument.Open(ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("amount", TableColumnType.Number)]));
        doc = ReportDocument.Open(doc.SetScript(new("", "Twice", "Crystal", "Number", "{sales.amount} * 2")));
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        return NativeReportFixture.ReplaceText(doc.InsertControl(new("", details, "Field", "F", new(100, 0, 2500, 240)) { Binding = "@Twice", BindingKind = "Formula" }),
            "sales", "other");
    }

    [Fact]
    public async Task AFormulaOfATableThatTheReportNoLongerHasPrintsFromTheRows()
    {
        var printed = await PrintedReport.RenderAsync(WithoutItsTable(),
            JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object> { ["other.amount"] = 10 } } }));
        Assert.Empty(printed.Warnings);
        Assert.Equal("20.00", Text(printed));
    }

    [Fact]
    public async Task AFormulaOfATableThatTheReportNoLongerHasIsNamed()
    {
        var printed = await PrintedReport.RenderAsync(WithoutItsTable(),
            JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object> { ["sales.city"] = "Oslo" } } }));
        Assert.Equal("{@Twice} reads the table other, which is not in the report. It has no value for other.amount.", Assert.Single(printed.Warnings));
        Assert.Equal("", Text(printed));
        // Without rows nothing is calculated.
        Assert.Empty((await PrintedReport.RenderAsync(WithoutItsTable(), JsonSerializer.SerializeToElement(new { rows = Array.Empty<object>() }))).Warnings);
    }

    private static JsonObject Invoice() => JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "InvoiceHandoff.json")))!.AsObject();

    private static void Remove(JsonNode rows, string column)
    {
        foreach (var row in rows.AsArray()) Assert.True(row!.AsObject().Remove(column));
    }

    private static Task<PrintedReport> Print(string report, JsonNode input) =>
        PrintedReport.RenderAsync(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, report)), JsonSerializer.SerializeToElement(input));

    private static string Text(PrintedReport printed)
    {
        using var pdf = PdfDocument.Open(printed.Pdf);
        return string.Join("\n", pdf.GetPages().Select(p => string.Join(" ", p.GetWords().Select(w => w.Text))));
    }
}
