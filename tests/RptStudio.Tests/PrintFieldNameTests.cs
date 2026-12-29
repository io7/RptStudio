using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Xunit;

namespace RptStudio.Tests;

// The print names a field by its letters, digits and underscores. Fields that differ only in other characters
// must still print their own values. Each report prints twice, with plain names and with such names, and the
// two prints must have the same text.
public sealed class PrintFieldNameTests
{
    private static ReportDocument Open(byte[] report) => ReportDocument.Open(report);
    private static int Section(byte[] report, string name) => Open(report).Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith(name, StringComparison.Ordinal));

    private static byte[] Place(byte[] report, string binding, int left, string name, string section = "Details") => Open(report).InsertControl(
        new("", Section(report, section), "Field", name, new(left, 0, 1500, 240))
        { Binding = binding, BindingKind = binding[0] switch { '@' => "Formula", '#' => "Running total", _ => null } });

    private static byte[] Formula(byte[] report, string name, string text) => Open(report).SetScript(new("", name, "Crystal", "Number", text));

    private static byte[] Select(byte[] report, string kind, string text)
    {
        var slot = Open(report).Layout.Scripts.Single(s => s.Kind == kind);
        return Open(report).SetScript(new("", slot.Name, "Crystal", "Boolean", text) { Kind = slot.Kind, Ordinal = slot.Ordinal });
    }

    private static byte[] Format(byte[] report, string name, PropertyEdit edit) => Open(report).SetObjectFormat(
        new(new("", Open(report).Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value), [edit]));

    private static byte[] Grouped(byte[] report) => Open(report).InsertGroup(new("", "sales.city", "Ascending"));

    // The second field in each use that a report can make of it. "one" and "two" are references without braces.
    private static byte[] Use(string use, byte[] report, string one, string two) => use switch
    {
        "values" => report,
        "sums" => new[] { one, two }.Aggregate(Grouped(report), (r, f) => Open(r).InsertGroupSummary(new(":g0", f, "Sum"))),
        "header" => Place(Place(report, two, 1000, "H1", "Report header"), one, 3000, "H2", "Report header"),
        "group" => Open(report).InsertGroup(new("", two, "Descending")),
        "formula" => Place(Formula(report, "Calc", $"{{{two}}} * 100 + {{{one}}}"), "@Calc", 6000, "F"),
        "print-time formula" => Place(Formula(report, "Calc", $"WhilePrintingRecords; NumberVar x; x := x + {{{two}}}; x"), "@Calc", 6000, "F"),
        "record selection" => Select(report, "Record selection", $"{{{two}}} > 15"),
        "group selection" => Select(Open(Grouped(report)).InsertGroupSummary(new(":g0", "sales.two", "Sum")), "Group selection", $"Sum({{{two}}}, {{sales.city}}) > 35"),
        "running total" => Place(Open(report).InsertRunningTotal(new("", "Run", two, "Sum")), "#Run", 6000, "R"),
        "running total condition" => Place(Open(report).InsertRunningTotal(new("", "Run", "sales.other", "Sum", Evaluate: new() { Formula = $"{{{two}}} > 15", Syntax = "Crystal" })), "#Run", 6000, "R"),
        "suppress" => Format(report, "One", new("Suppress", Syntax: "Crystal", Formula: $"{{{two}}} > 15")),
        "own value" => Format(Format(report, "Two", new("Suppress", Syntax: "Crystal", Formula: "CurrentFieldValue In [20, 60]")), "Two", new("DecimalPlaces", Syntax: "Crystal", Formula: "If CurrentFieldValue > 15 Then 2 Else 0")),
        "decimals" => Format(report, "One", new("DecimalPlaces", Syntax: "Crystal", Formula: $"If {{{two}}} > 15 Then 0 Else 3")),
        "turned" => Format(Place(report, two, 6000, "Three"), "Three", new("Rotation", "90")),
        "chart of it" => Open(report).InsertControl(new("", Section(report, "Report header"), "Chart", "Ch", new(0, 0, 5760, 2880)) { Chart = new("Bar", "sales.city", [new NewChartValue(two)]) }),
        "chart" => Open(report).InsertControl(new("", Section(report, "Report header"), "Chart", "Ch", new(0, 0, 5760, 2880)) { Chart = new("Bar", "sales.city", [new NewChartValue("sales.other")]) }),
        _ => throw new ArgumentException(use)
    };

    private static async Task<string> Print(byte[] report, string first, string second, params string[] subreports)
    {
        var rows = new[] { ("A", 1, 30, 7), ("A", 3, 10, 7), ("B", 5, 20, 8), ("B", 9, 20, 8) }.Select(r => new Dictionary<string, object>
            { ["sales.city"] = r.Item1, ["sales." + first] = r.Item2, ["sales." + second] = r.Item3, ["sales.other"] = r.Item4 });
        var printed = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new { rows, subreports = subreports.ToDictionary(name => name, _ => rows) }));
        Assert.Empty(printed.Warnings);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
        string text = Regex.Replace(string.Join(" ", pdf.GetPages().Select(p => ContentOrderTextExtractor.GetText(p))), @"\s+", " ").Trim();
        // The titles of a chart have the name of its field, in more than one line when it is long.
        return Regex.Replace(text, "Sum of " + string.Join(" ?", second.Select(c => Regex.Escape(c.ToString()))), "Sum of it");
    }

    private static byte[] Columns(string one, string two)
    {
        byte[] report = ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new(one, TableColumnType.Number), new(two, TableColumnType.Number), new("other", TableColumnType.Number)]);
        return Place(Place(report, "sales." + one, 1000, "One"), "sales." + two, 3000, "Two");
    }

    private static readonly string[] AllUses = ["values", "sums", "header", "group", "formula", "print-time formula", "record selection", "running total", "running total condition", "suppress", "own value", "decimals", "turned", "chart", "chart of it"];
    public static TheoryData<string> Uses => [.. AllUses];

    [Theory]
    [MemberData(nameof(Uses))]
    public async Task ColumnsWithNearlyTheSameNameKeepTheirOwnValues(string use)
    {
        string plain = await Print(Use(use, Columns("one", "two"), "sales.one", "sales.two"), "one", "two");
        Assert.Contains("30", plain);
        Assert.Equal(plain, await Print(Use(use, Columns("Net-Amount", "Net_Amount"), "sales.Net-Amount", "sales.Net_Amount"), "Net-Amount", "Net_Amount"));
        Assert.Equal(plain, await Print(Use(use, Columns("Net_Amount", "Net-Amount"), "sales.Net_Amount", "sales.Net-Amount"), "Net_Amount", "Net-Amount"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStatisticThatHidesAFieldUsesTheRightColumn(bool section)
    {
        const string hidden = "Median({sales.Net_Amount}) > 15";
        DatabaseField Column(string name) => new() { Name = name, ColumnName = name, TableName = "sales", DataType = "Float64" };
        var report = new ReportDefinition
        {
            DataSources = [new() { Tables = [new() { Name = "sales", Columns = [
                new() { Name = "Net-Amount", DataType = "Float64" }, new() { Name = "Net_Amount", DataType = "Float64" }] }] }],
            Fields = [Column("Net-Amount"), Column("Net_Amount")],
            Sections = [
                new Section { Type = SectionType.Details, HeightTwips = 240, Objects = [
                    new TextObject { Name = "Item", Text = "Item", Bounds = new(0, 0, 1800, 240) }] },
                new Section { Type = SectionType.ReportFooter, HeightTwips = 240, SuppressFormula = section ? hidden : null, Objects = [
                    new TextObject { Name = "Low", Text = "Low median", SuppressFormula = section ? null : hidden, Bounds = new(0, 0, 1800, 240) }] }]
        };
        var rows = JsonSerializer.SerializeToElement(new[] { 25, 10, 40 }
            .Select(amount => new Dictionary<string, object> { ["sales.Net-Amount"] = 2, ["sales.Net_Amount"] = amount }));
        var print = await ModelPrinter.RenderAsync(report, PrintData.Read(rows, report), new HashSet<string>());
        Assert.Empty(print.Warnings);
        Assert.Equal("Item\nItem\nItem", PrintedReport.ReadPage(print.Pdf, 1).Text.ReplaceLineEndings("\n"));
    }

    // No letter of these names is an ASCII letter, a column can start with the mark of a formula, and a digit gets an underscore.
    [Theory]
    [InlineData("金额", "数量")]
    [InlineData("Rate", "@Rate")]
    [InlineData("@Rate", "Rate")]
    [InlineData("1x", "_1x")]
    public async Task ColumnsWithOtherNamesThatPrintAlikeKeepTheirOwnValues(string one, string two)
    {
        foreach (string use in new[] { "values", "sums", "record selection" })
            Assert.Equal(await Print(Use(use, Columns("one", "two"), "sales.one", "sales.two"), "one", "two"), await Print(Use(use, Columns(one, two), "sales." + one, "sales." + two), one, two));
        // A report that places only the second of the two.
        byte[] Only(string first, string second) => Place(ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new(first, TableColumnType.Number), new(second, TableColumnType.Number), new("other", TableColumnType.Number)]), "sales." + second, 1000, "Two");
        Assert.Equal(await Print(Only("one", "two"), "one", "two"), await Print(Only(one, two), one, two));
    }

    // Each row prints the subreport with the rows that have its own second value.
    private static byte[] Linked(string one, string two, string selection)
    {
        byte[] child = Use("sums", Columns(one, two), "sales." + one, "sales." + two);
        byte[] report = Open(Columns(one, two)).InsertControl(new("", Section(Columns(one, two), "Details"), "Subreport", "Lines", new(0, 300, 9000, 600)) { ReportName = "Lines.rpt", Report = child });
        SubreportLinkChange Link(string source) => new(Open(report).Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Kind == "Subreport").Id, "Pm-sales." + source, "sales." + source, "Create")
            { SelectData = true, SelectionField = "sales." + source };
        report = Open(report).SetSubreportLink(Link(two));
        report = Open(report).InsertGroup(new("", "sales." + two, "Ascending"));
        return selection.Length == 0 ? report : Select(report, "Group selection", selection.Replace("two", two));
    }

    [Theory]
    [InlineData("", "Lines")]
    // Rows for one placement make the print work on a copy of the report.
    [InlineData("", "/1")]
    [InlineData("ToNumber(GroupName({sales.two})) > 15", "/1")]
    [InlineData("Sum({sales.two}, {sales.two}) > 15", "/1")]
    public async Task ALinkedSubreportReadsTheValueOfItsOwnColumn(string selection, string key)
    {
        string plain = await Print(Linked("one", "two", selection), "one", "two", key);
        Assert.Contains("30", plain);
        Assert.Equal(plain, await Print(Linked("Net-Amount", "Net_Amount", selection), "Net-Amount", "Net_Amount", key));
        Assert.Equal(plain, await Print(Linked("Net_Amount", "Net-Amount", selection), "Net_Amount", "Net-Amount", key));
    }

    private static byte[] Formulas(string one, string two)
    {
        byte[] report = ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("one", TableColumnType.Number), new("two", TableColumnType.Number), new("other", TableColumnType.Number)]);
        report = Formula(Formula(report, one, "{sales.one} * 2"), two, "{sales.two} * 3");
        return Place(Place(report, "@" + one, 1000, "One"), "@" + two, 3000, "Two");
    }

    [Theory]
    [InlineData("values")]
    [InlineData("header")]
    [InlineData("group")]
    [InlineData("formula")]
    [InlineData("print-time formula")]
    [InlineData("record selection")]
    [InlineData("group selection")]
    [InlineData("running total")]
    [InlineData("running total condition")]
    [InlineData("suppress")]
    [InlineData("own value")]
    [InlineData("decimals")]
    [InlineData("turned")]
    [InlineData("chart")]
    public async Task FormulasWithNearlyTheSameNameKeepTheirOwnValues(string use)
    {
        string plain = await Print(Use(use, Formulas("First", "Second"), "@First", "@Second"), "one", "two");
        Assert.Contains("90", plain);
        Assert.Equal(plain, await Print(Use(use, Formulas("Total %", "Total $"), "@Total %", "@Total $"), "one", "two"));
    }

    // Two formulas that the print calculates, each with its own variable, and two that the formula engine calculates for each record.
    [Theory]
    [InlineData("WhilePrintingRecords; NumberVar x; x := x + {sales.one}; x", "WhilePrintingRecords; NumberVar y; y := y + 10; y", "1.00 10.00 4.00 20.00 9.00 30.00 18.00 40.00")]
    [InlineData("Local NumberVar x := {sales.one}; x + 1", "Local NumberVar y := {sales.one}; y + 2", "2.00 3.00 4.00 5.00 6.00 7.00 10.00 11.00")]
    [InlineData("WhilePrintingRecords; NumberVar x; x := x + {sales.one}; x", "{sales.two} / 10", "1.00 3.00 4.00 1.00 9.00 2.00 18.00 2.00")]
    public async Task FormulasWithVariablesAndNearlyTheSameNameKeepTheirOwnValues(string first, string second, string expected)
    {
        byte[] report = ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("one", TableColumnType.Number), new("two", TableColumnType.Number), new("other", TableColumnType.Number)]);
        report = Formula(Formula(report, "Total %", first), "Total $", second);
        Assert.Equal(expected, await Print(Place(Place(report, "@Total %", 1000, "One"), "@Total $", 3000, "Two"), "one", "two"));
    }

    // The converter tells a formula and a column apart only when they have exactly one name and the report has no chart.
    [Theory]
    [InlineData("Net Amount", "Net-Amount")]
    [InlineData("Rate", "Rate")]
    public async Task AFormulaAndAColumnWithNearlyTheSameNameKeepTheirOwnValues(string formula, string column)
    {
        byte[] Report(string formula, string column) => Place(Place(Formula(ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("one", TableColumnType.Number),
            new(column, TableColumnType.Number), new("other", TableColumnType.Number)]), formula, "{sales.one} * 2"), "@" + formula, 1000, "One"), "sales." + column, 3000, "Two");
        foreach (string use in AllUses.Where(u => u != "sums"))
            Assert.Equal(await Print(Use(use, Report("First", "two"), "@First", "sales.two"), "one", "two"),
                await Print(Use(use, Report(formula, column), "@" + formula, "sales." + column), "one", column));
    }

    [Fact]
    public async Task TwoParametersThatPrintAlikeAreNamedInTheMessage()
    {
        byte[] report = Columns("one", "two");
        foreach (string name in new[] { "Total %", "Total $" })
            report = new NativeEdit(Open(report).Layout.Revision!, SetParameter: new("", "Create", Definition: new() { Name = name, Type = "Number", DefaultValue = "1", Values = [new("1")] })).Apply(Open(report));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Print(report, "one", "two"));
        Assert.Contains("?Total %", error.Message);
        Assert.Contains("?Total $", error.Message);
    }

    // The print copies the definition of a subreport that is placed twice, and the copies share their columns and groups.
    [Fact]
    public void CopiesOfOneSubreportHaveTheSameNames()
    {
        var columns = new[] { "Net-Amount", "Net_Amount" }.Select(name => (ReportField)new DatabaseField { Name = name, ColumnName = name, TableName = "T", DataType = "Float64" }).ToArray();
        var groups = new List<GroupDefinition> { new() { Level = 0, TableName = "T", FieldName = "Net_Amount" } };
        ReportDefinition Child() => new() { Fields = [.. columns], Groups = groups, Sections = { new Section { Type = SectionType.Details, HeightTwips = 300,
            Objects = { new FieldObject { Name = "Value", FieldName = "Net_Amount", Bounds = new(0, 0, 900, 240) } } } } };
        SubreportObject Place(string name, int top) => new() { Name = name, SubreportName = name, Report = Child(), Bounds = new(0, top, 3000, 240) };
        var report = new ReportDefinition { Fields = { new DatabaseField { Name = "Net_Amount", ColumnName = "Net_Amount", TableName = "T", DataType = "Float64" }, new DatabaseField { Name = "Net Amount", ColumnName = "Net Amount", TableName = "T", DataType = "Float64" } },
            Sections = { new Section { Type = SectionType.Details, HeightTwips = 900, Objects = { new FieldObject { Name = "Own", FieldName = "Net Amount", Bounds = new(0, 0, 900, 240) }, Place("First", 300), Place("Second", 600) } } } };
        PrintFieldNames.Choose(report);
        var (main, children) = PrintFieldNames.ConvertReport(report, () => Majorsilence.Crystal.Runtime.RenderPrep.ConvertWithSubreports(report, omitConnections: true, keyedDescriptions: true, rowSentinel: true));
        Assert.Matches(@"<Field Name=""Net_Amount_2_Stored"">\s*<DataField>T.Net Amount</DataField>", main);
        Assert.Equal(2, children.Count);
        foreach (string rdl in children.Values)
        {
            Assert.Matches(@"<Field Name=""Net_Amount_2_Stored"">\s*<DataField>T.Net_Amount</DataField>", rdl);
            Assert.Matches(@"<Value>=Fields!Net_Amount_2.Value</Value>", rdl);
            Assert.Contains("<GroupExpression>=Fields!Net_Amount_2.Value</GroupExpression>", rdl);
        }
        Assert.Equal("Net_Amount", groups[0].FieldName);
    }

    // A chart from Crystal can name its column with the table before it, and a formula like a column.
    [Theory]
    [InlineData("sales Net_Amount", "@Total $", "Net_Amount_2", "Total___2")]
    [InlineData("Net_Amount", "@Rate", "Net_Amount_2", "Rate")]
    [InlineData("Net-Amount", "Rate", "Net_Amount", "Rate_2")]
    public void AChartReadsItsOwnFields(string category, string series, string expectedCategory, string expectedSeries)
    {
        DatabaseField Column(string name) => new() { Name = name, ColumnName = name, TableName = "sales", DataType = "Float64" };
        var chart = new ChartObject { Name = "Ch", Bounds = new(0, 0, 5760, 2880), CategoryFields = [category], SeriesField = series, SeriesFunction = AggregateFunction.Sum };
        var report = new ReportDefinition
        {
            Fields =
            {
                Column("Net-Amount"), Column("Net_Amount"), Column("Rate"), new FormulaField { Name = "Total %", FormulaText = "1", ResultType = "Float64" },
                new FormulaField { Name = "Total $", FormulaText = "2", ResultType = "Float64" }, new FormulaField { Name = "Rate", FormulaText = "{sales.Rate} * 2", ResultType = "Float64" }
            },
            Sections = { new Section { Type = SectionType.ReportHeader, HeightTwips = 3000, Objects = { chart } } }
        };
        PrintFieldNames.Choose(report);
        string rdl = PrintFieldNames.ConvertReport(report, () => new RdlConverter { OmitConnections = true }.Convert(report));
        Assert.Contains($"=Sum(Fields!{expectedSeries}.Value)", rdl);
        Assert.Contains($"=Fields!{expectedCategory}.Value", rdl);
        Assert.Equal((expectedCategory, expectedSeries), (PrintFieldNames.OfChart(report, category), PrintFieldNames.OfChart(report, series)));
        Assert.Equal((category, series), (chart.CategoryFields[0], chart.SeriesField));
    }

    // A column can start with the mark of a parameter or a running total. A formula that reads "?Limit" means the parameter.
    [Fact]
    public void AColumnNeverTakesTheReferenceToAParameter()
    {
        var report = new ReportDefinition
        {
            Fields =
            {
                new DatabaseField { Name = "?Limit", ColumnName = "?Limit", TableName = "sales", DataType = "Float64" }, new DatabaseField { Name = "#Run", ColumnName = "#Run", TableName = "sales", DataType = "Float64" },
                new ParameterField { Name = "Limit", DataType = "Float64" }, new RunningTotalField { Name = "Run", SummarizedFieldName = "?Limit" }
            }
        };
        PrintFieldNames.Choose(report);
        Assert.Equal("{?Limit} + {#Run} + {sales._Limit_2} + {sales._Run_2}", PrintFieldNames.Text(report, "{?Limit} + {#Run} + {sales.?Limit} + {sales.#Run}"));
        // A chart has only columns and formulas.
        Assert.Equal("_Limit_2", PrintFieldNames.OfChart(report, "?Limit"));
    }

    // Every place in a report where the converter reads a field. Afterwards the report has its own names again.
    [Fact]
    public void TheConverterReadsThePrintNamesAndTheReportKeepsItsOwn()
    {
        var number = new ObjectFormat();
        var child = new ReportDefinition
        {
            Fields = { new ParameterField { Name = "Pm-T.Net_Amount", DataType = "Float64" }, new DatabaseField { Name = "X", ColumnName = "X", TableName = "C", DataType = "Float64" } },
            Sections = { new Section { Type = SectionType.Details, HeightTwips = 300, Objects = { new FieldObject { Name = "X1", FieldName = "X", Bounds = new(0, 0, 900, 240) } } } }
        };
        var report = new ReportDefinition
        {
            RecordSelectionFormula = "{T.Net_Amount} > 1 // {T.Net_Amount}",
            Fields =
            {
                new DatabaseField { Name = "Net-Amount", ColumnName = "Net-Amount", TableName = "T", DataType = "Float64" },
                new DatabaseField { Name = "Net_Amount", ColumnName = "Net_Amount", TableName = "T", DataType = "Float64" },
                new DatabaseField { Name = "Day", ColumnName = "Day", TableName = "T", DataType = "String" },
                new FormulaField { Name = "Total %", FormulaText = "{T.Net-Amount}", ResultType = "Float64" },
                new FormulaField { Name = "Total $", FormulaText = "{T.Net_Amount} + {@Total %}", ResultType = "Float64" },
                new RunningTotalField { Name = "Run", SummarizedFieldName = "Net_Amount", EvaluateOn = RunningTotalCondition.OnFormula, EvaluateCondition = "{@Total $} > 2" }
            },
            Groups = { new GroupDefinition { Level = 0, TableName = "T", FieldName = "Net_Amount", TopN = new() { Count = 2, TableName = "T", FieldName = "Net_Amount" } } },
            SortFields = { new SortField { TableName = "T", FieldName = "Net_Amount" } },
            Sections =
            {
                new Section { Type = SectionType.ReportHeader, HeightTwips = 3000, Objects = {
                    new CrossTabObject { Name = "Grid", Bounds = new(0, 0, 3000, 900), RowGroupFields = { "Net_Amount" }, ColumnGroupFields = { "Day" }, Cells = { new("Net_Amount", AggregateFunction.Sum) } } } },
                new Section { Type = SectionType.GroupHeader, HeightTwips = 300, SuppressFormula = "{T.Net_Amount} > 5", Objects = {
                    new TextObject { Name = "Caption", Text = "of {T.Net_Amount} and {@Total $}", Bounds = new(0, 0, 3000, 240) } } },
                new Section { Type = SectionType.Details, HeightTwips = 600, Objects = {
                    new FieldObject { Name = "Second", FieldName = "Net_Amount", Bounds = new(0, 0, 900, 240), SuppressFormula = "{@Total $} = 0" },
                    new FieldObject { Name = "Formula", FieldName = "@Total $", Bounds = new(1000, 0, 900, 240) },
                    new SubreportObject { Name = "Sub", SubreportName = "Sub", Report = child, Bounds = new(0, 300, 3000, 240) } } },
                new Section { Type = SectionType.GroupFooter, HeightTwips = 300, Objects = {
                    new FieldObject { Name = "Sum", FieldName = "Net_Amount", SummaryFunction = AggregateFunction.Sum, Bounds = new(0, 0, 900, 240) } } }
            }
        };
        string Describe() => JsonSerializer.Serialize(new { report.Fields.Count, Names = report.Fields.Select(f => (object)f), report.RecordSelectionFormula, report.Groups, report.SortFields,
            Sections = report.Sections.Select(s => new { s.SuppressFormula, Objects = s.Objects.Select(o => (object)o) }) }, new JsonSerializerOptions { MaxDepth = 128 });
        string before = Describe();
        PrintFieldNames.Choose(report);
        string rdl = PrintFieldNames.ConvertReport(report, () => new RdlConverter { OmitConnections = true }.Convert(report));
        Assert.Equal(before, Describe());

        string fields = Regex.Replace(rdl, @">\s+<", "><");
        // The plain name is the first field's, which only the formula {@Total %} reads.
        Assert.Contains("<Field Name=\"Net_Amount_Stored\"><DataField>T.Net-Amount</DataField>", fields);
        Assert.Contains("<Field Name=\"Net_Amount_2_Stored\"><DataField>T.Net_Amount</DataField>", fields);
        Assert.Contains("<Field Name=\"Total__\"><Value>=Fields!Net_Amount.Value</Value>", fields);
        Assert.Single(Regex.Matches(rdl, @"Fields!Net_Amount\.Value"));
        Assert.DoesNotContain("Fields!T_", rdl);
        Assert.True(Regex.Matches(rdl, @"Fields!Net_Amount_2\.Value").Count >= 10, rdl);
        Assert.Single(Regex.Matches(rdl, @"Fields!Total__\.Value"));
        Assert.True(Regex.Matches(rdl, @"Fields!Total___2\.Value").Count >= 3, rdl);
        Assert.Equal("Net_Amount_2", PrintFieldNames.Own(report, "T.Net_Amount"));
        Assert.Null(PrintFieldNames.Own(report, "T.Net-Amount"));
        Assert.Equal("Total___2", PrintFieldNames.Own(report, "@Total $"));
    }
}
