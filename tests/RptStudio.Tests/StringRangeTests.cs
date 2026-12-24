using System.Data;
using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class StringRangeTests
{
    private static readonly ParameterField Field = new() { Name = "Customer interval", DataType = "String" };

    public static byte[] CreateSample() => ControlTests.CreateRangeSample("Alder Cycles", "Beech Sports", upperKind: "Inclusive", textRange: true);

    [Theory]
    [InlineData("en-US")]
    [InlineData("nb-NO")]
    [InlineData("sv-SE")]
    [InlineData("tr-TR")]
    public async Task BoundValidationAndDirectRecordSelectionUseTheSameComparison(string culture)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            string[] names = ["Aardvark", "Alder Cycles", "Aster & Wheel", "Beech", "Iris", "iris  ", "Ægir"];
            var rows = JsonSerializer.SerializeToElement(names.Select((name, i) =>
                new { CustomerID = i + 1, CustomerName = name, CustomerCity = "City" + i }));
            var edits = JsonSerializer.Deserialize<JsonElement>("""
                {"Customer interval":[{"lower":"Aardvark","upper":"Aster & Wheel","includeUpper":false},
                                      {"lower":"Iris","upper":"Iris"}]}
                """);
            var result = await PrintedReport.RenderAsync(CreateSample(), rows, edits);
            string page = PrintedReport.ReadPage(result.Pdf, 1).Text;
            Assert.Equal(new[] { 0, 1, 4, 5, 6 }, Enumerable.Range(0, names.Length).Where(i => page.Contains("City" + i)));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    // This file stores its selection as a formula field, so it can have Basic syntax.
    [Theory]
    [InlineData("formula = {CReport_Models_Customer.CustomerName} Like \"A*\"")]
    [InlineData("formula = {CReport_Models_Customer.CustomerName} In \"A\" To \"B\"")]
    [InlineData("formula = Not ({CReport_Models_Customer.CustomerName} = \"Beech\")")]
    public async Task ASelectionInBasicSyntaxFindsItsRecords(string text)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "StringRangeCustomers.rpt")));
        var stored = doc.Layout.Scripts.Single(s => s is { Name: "Record Selection", Kind: "Formula field" });
        var file = doc.SetScript(new("", stored.Name, "Basic", "Boolean", text) { Kind = stored.Kind, Ordinal = stored.Ordinal });
        var rows = JsonSerializer.SerializeToElement(new[] { "Aker", "Beech" }.Select((name, i) => new { CustomerID = i + 1, CustomerName = name, CustomerCity = "City" + i }));
        var edits = JsonSerializer.Deserialize<JsonElement>("""{"Customer interval":{"lower":null,"upper":"Aster & Wheel"}}""");
        string page = PrintedReport.ReadPage((await PrintedReport.RenderAsync(file, rows, edits)).Pdf, 1).Text;
        Assert.Contains("City0", page, StringComparison.Ordinal);
        Assert.DoesNotContain("City1", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnboundedLowerEndIncludesNamesBeforeAlderInNorwegianPreview()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("nb-NO");
            var rows = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "StringRangeCustomers.json")));
            var edit = JsonSerializer.Deserialize<JsonElement>("""{"Customer interval":{"lower":null,"upper":"Aster & Wheel"}}""");
            var result = await PrintedReport.RenderAsync(CreateSample(), rows, edit);
            string page = PrintedReport.ReadPage(result.Pdf, 1).Text;
            Assert.Contains("Aardvark", page);
            Assert.Contains("ALDER CYCLES", page);
            Assert.Contains("Aster & Wheel", page);
            Assert.DoesNotContain("Beech Sports", page);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public void RepeatedFieldRangesShareOneResultColumnAndUseTheQualifiedInput()
    {
        using var data = new DataTable { Locale = CultureInfo.InvariantCulture };
        data.Columns.Add("Name");
        data.Columns.Add("Owner.Name");
        data.Columns.Add("RptStudioTextRange1");
        data.Rows.Add("West", "East", "Existing");
        data.Rows.Add("East", "West", "Another");
        var report = new ReportDefinition { CaseInsensitiveStrings = false,
            RecordSelectionFormula = "{Owner.Name} = {?Scope} Or {?Scope} = {Owner.Name}" };
        report.Fields.Add(new ParameterField { Name = "Scope", DataType = "String" });
        var overrides = new RuntimeOverrides { Data = data };
        var ranges = new Dictionary<string, List<ParameterInterval>> { ["Scope"] = [new("East", "East")] };
        long budget = PrintData.AvailableCells(overrides);
        PrintParameters.Apply(report, overrides, ranges, default);
        Assert.Equal(budget - data.Rows.Count, PrintData.AvailableCells(overrides));
        var result = Assert.Single(report.Fields.OfType<DatabaseField>());
        Assert.Equal(true, data.Rows[0][result.ColumnName]);
        Assert.Equal(false, data.Rows[1][result.ColumnName]);
        Assert.Equal("Existing", data.Rows[0]["RptStudioTextRange1"]);
        Assert.DoesNotContain("{?Scope}", report.RecordSelectionFormula);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    public void TextRangeProjectionChargesChildRowsBeforeAddingAColumn(int mainRows, int remaining)
    {
        using var main = new DataTable { Locale = CultureInfo.InvariantCulture };
        main.Columns.Add("Name");
        for (int row = 0; row < mainRows; row++) main.Rows.Add("East");
        using var child = new DataTable { Locale = CultureInfo.InvariantCulture };
        for (int i = 0; i < 200; i++) child.Columns.Add("Key" + i, typeof(bool));
        for (int i = 0; i < PrintData.MaxCells / 200 - 1; i++) child.Rows.Add(child.NewRow());
        using var extra = new DataTable { Locale = CultureInfo.InvariantCulture };
        extra.Columns.Add("Key", typeof(bool));
        for (int i = 0; i < 200 - mainRows - remaining; i++) extra.Rows.Add(false);
        var overrides = new RuntimeOverrides { Data = main };
        overrides.SubreportData.Add("Lines", child);
        overrides.SubreportData.Add("Totals", extra);
        var report = new ReportDefinition { RecordSelectionFormula = "{Name} = {?Scope}" };
        report.Fields.Add(new ParameterField { Name = "Scope", DataType = "String" });
        var ranges = new Dictionary<string, List<ParameterInterval>> { ["Scope"] = [new("East", "East")] };
        Assert.Equal(remaining, PrintData.AvailableCells(overrides));
        var error = Assert.Throws<ArgumentException>(() => PrintParameters.Apply(report, overrides, ranges, default));
        Assert.Contains("two million cells", error.Message);
        Assert.Single(main.Columns.Cast<DataColumn>());
    }

    [Theory]
    [InlineData(false, "West", false)]
    [InlineData(true, "West", true)]
    [InlineData(false, "west  ", true)]
    public void TextRangeCaseAndPaddingFollowTheReport(bool ignoreCase, string value, bool expected)
    {
        var range = new ParameterInterval("west", "west");
        Assert.Equal(expected, range.ContainsText(value, ignoreCase));
    }

    [Theory]
    [InlineData("""{"lower":null,"upper":null}""", "Empty,Space,Alpha,Delta")]
    [InlineData("""{"lower":"","upper":""}""", "Empty,Space")]
    [InlineData("""{"lower":null,"upper":"B"}""", "Empty,Space,Alpha")]
    [InlineData("""{"lower":"a","upper":null}""", "Alpha,Delta")]
    // A null ends the selection formula, as SP40 does for a number, so no range holds it.
    public async Task TextRangesHoldEmptyTextButNoNull(string range, string expected)
    {
        var rows = JsonSerializer.Deserialize<JsonElement>("""
            [{"CustomerID":1,"CustomerName":null,"CustomerCity":"Null"},
             {"CustomerID":2,"CustomerCity":"Missing"},
             {"CustomerID":3,"CustomerName":"","CustomerCity":"Empty"},
             {"CustomerID":4,"CustomerName":" ","CustomerCity":"Space"},
             {"CustomerID":5,"CustomerName":"a","CustomerCity":"Alpha"},
             {"CustomerID":6,"CustomerName":"D","CustomerCity":"Delta"}]
            """);
        var edit = JsonSerializer.Deserialize<JsonElement>("""{"Customer interval":""" + range + "}");
        var result = await PrintedReport.RenderAsync(CreateSample(), rows, edit);
        string page = PrintedReport.ReadPage(result.Pdf, 1).Text;
        string[] markers = ["Null", "Missing", "Empty", "Space", "Alpha", "Delta"];
        Assert.Equal(expected.Split(','), markers.Where(name => page.Contains(name)));
    }

    [Fact]
    public async Task NativeStringRangeSelectsItsBoundaryRowsAndPreservesTheOriginalOnReset()
    {
        var report = CreateSample();
        Assert.Equal(report, File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "StringRangeCustomers.rpt")));
        var rows = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "StringRangeCustomers.json")));
        var native = await PrintedReport.RenderAsync(report, rows);
        var prompt = Assert.Single(native.Ranges);
        Assert.Equal("String", prompt.Type);
        Assert.Equal(new ParameterInterval("Alder Cycles", "Beech Sports"), Assert.Single(prompt.Values));
        string first = PrintedReport.ReadPage(native.Pdf, 1).Text;
        Assert.Contains("ALDER CYCLES", first);
        Assert.Contains("Aster & Wheel", first);
        Assert.Contains("Beech Sports", first);
        Assert.DoesNotContain("Aardvark", first);
        Assert.DoesNotContain("Cedar Trail", first);
        var edit = JsonSerializer.Deserialize<JsonElement>("""{"Customer interval":[{"lower":"Aster & Wheel","upper":"Beech Sports","includeUpper":false},{"lower":"Cedar Trail","upper":"Cedar Trail"}]}""");
        var altered = await PrintedReport.RenderAsync(report, rows, edit);
        string changed = PrintedReport.ReadPage(altered.Pdf, 1).Text;
        Assert.Contains("Aster & Wheel", changed);
        Assert.Contains("Cedar Trail", changed);
        Assert.DoesNotContain("ALDER CYCLES", changed);
        Assert.DoesNotContain("Beech Sports", changed);
        var reset = await PrintedReport.RenderAsync(report, rows);
        Assert.Equal(first, PrintedReport.ReadPage(reset.Pdf, 1).Text);
    }

    [Fact]
    public async Task NativeIntervalAndTwoDiscreteNamesAllContributeToTheSelection()
    {
        var report = ControlTests.CreateRangeSample("Aster", "Beech", "Inclusive", "Inclusive", true, "Dune", "Elder");
        var names = new[] { "Aster", "Beech", "Cedar", "Dune", "Elder", "Fir" };
        var rows = JsonSerializer.SerializeToElement(names.Select((name, i) => new { CustomerID = i + 1, CustomerName = name }));
        var result = await PrintedReport.RenderAsync(report, rows);
        var intervals = Assert.Single(result.Ranges).Values;
        Assert.Equal([new("Aster", "Beech"), new("Dune", "Dune"), new("Elder", "Elder")], intervals);
        string text = PrintedReport.ReadPage(result.Pdf, 1).Text;
        foreach (string name in new[] { "Aster", "Beech", "Dune", "Elder" }) Assert.Contains(name, text);
        foreach (string name in new[] { "Cedar", "Fir" }) Assert.DoesNotContain(name, text);
    }

    [Fact]
    public async Task LiteralQuotesBracesAndAmpersandsRemainPartOfTheCustomerName()
    {
        const string quoted = "A \"North\" & {?City}";
        var file = ControlTests.CreateRangeSample(quoted, quoted, upperKind: "Inclusive", textRange: true);
        var rows = JsonSerializer.SerializeToElement(new[] { new { CustomerID = 1, CustomerName = quoted }, new { CustomerID = 2, CustomerName = "Zebra" } });
        var printed = await PrintedReport.RenderAsync(file, rows);
        Assert.Equal(new ParameterInterval(quoted, quoted), Assert.Single(printed.Ranges.Single().Values));
        var text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Contains(quoted, text);
        Assert.DoesNotContain("Zebra", text);
    }

    [Fact]
    public async Task OpenBoundAndEmptyStringProduceDifferentPrintedSelections()
    {
        var report = CreateSample();
        var input = JsonSerializer.Deserialize<JsonElement>("""
            [{"CustomerID":1,"CustomerName":"","CustomerCity":"EmptyMarker"},
             {"CustomerID":2,"CustomerName":"Beech","CustomerCity":"OrdinaryMarker"}]
            """);
        async Task<string> Page(string ends)
        {
            var edits = JsonSerializer.Deserialize<JsonElement>("""{"Customer interval":""" + ends + "}");
            var result = await PrintedReport.RenderAsync(report, input, edits);
            return PrintedReport.ReadPage(result.Pdf, 1).Text;
        }
        string point = await Page("""{"lower":"","upper":""}""");
        Assert.Contains("EmptyMarker", point);
        Assert.DoesNotContain("OrdinaryMarker", point);
        string unbounded = await Page("""{"lower":null,"upper":null}""");
        Assert.Contains("EmptyMarker", unbounded);
        Assert.Contains("OrdinaryMarker", unbounded);
    }

    [Theory]
    [InlineData("""{"lower":null,"upper":""}""", null, "")]
    [InlineData("""{"lower":"  ","upper":null}""", "  ", null)]
    [InlineData("""{"lower":"007","upper":"09"}""", "007", "09")]
    public void EmptyWhitespaceAndDigitStringsStayDistinctFromUnboundedEnds(string json, string? lower, string? upper)
    {
        var range = ParameterInterval.FromJson(Field, JsonSerializer.Deserialize<JsonElement>(json), true);
        Assert.Equal(lower, range.Lower);
        Assert.Equal(upper, range.Upper);
    }

    [Fact]
    public void NamesTheRangeAndItsConsumerIfAFunctionNeedsTheWholeArray()
    {
        var fields = new Dictionary<string, ParameterField> { ["Customer interval"] = Field };
        var ranges = new Dictionary<string, List<ParameterInterval>> { ["Customer interval"] = [new("A","B")] };
        var error = Assert.Throws<ArgumentException>(() => PrintParameters.Rewrite(
            """DisplaySelectedNames({?Customer interval},"Customers")""", fields, ranges));
        Assert.Contains("Customer interval", error.Message);
        Assert.Contains("DisplaySelectedNames", error.Message);
    }

    [Theory]
    [InlineData("""{"lower":"Zebra","upper":"Alder"}""")]
    [InlineData("""{"lower":7,"upper":"9"}""")]
    public void ReversedOrNumericStringBoundsAreRejected(string json)
    {
        Assert.Throws<ArgumentException>(() => ParameterInterval.FromJson(Field, JsonSerializer.Deserialize<JsonElement>(json), true));
    }
}
