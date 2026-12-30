using System.Data;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class QualifiedCurrencyTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AmountAndSymbolUseTheirOwnTableInEitherOrder(bool otherFirst, bool basic)
    {
        var print = await Print(otherFirst, basic);
        Assert.Empty(print.Warnings);
        var text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Contains("AA12,34", text);
        Assert.Contains("CC56,78", text);
        Assert.DoesNotContain("BB", text);
        Assert.DoesNotContain("99,99", text);
    }

    [Theory]
    [InlineData(false, "Sign")]
    [InlineData(true, "Sign")]
    [InlineData(false, "Other")]
    [InlineData(true, "Other")]
    public async Task AFormatCanReadAColumnDeclaredOnlyInTheTableSchema(bool basic, string otherSign)
    {
        var print = await Print(true, basic, schemaOnly: true, otherSign: otherSign);
        Assert.Empty(print.Warnings);
        Assert.Contains("AA12,34", PrintedReport.ReadPage(print.Pdf, 1).Text);
    }

    [Theory]
    [InlineData("{Missing.Sign}")]
    [InlineData("{Sign}")]
    public async Task UnresolvedSymbolKeepsThePrintWarning(string expression)
    {
        var print = await Print(false, false, expression);
        Assert.Contains(print.Warnings, w => w.Contains("Cannot resolve") && w.Contains("Sign"));
    }

    [Fact]
    public async Task BareColumnInCalculatedSymbolIsStillAmbiguous()
    {
        var print = await Print(true, false, "{@Symbol}");
        Assert.Contains(print.Warnings, w => w.Contains("Cannot resolve Sign"));
    }

    [Fact]
    public async Task AQualifiedSymbolCanComeFromAnotherTable()
    {
        var print = await Print(true, false, "{Prices.Sign}");
        Assert.Empty(print.Warnings);
        Assert.Contains("BB12,34", PrintedReport.ReadPage(print.Pdf, 1).Text);
    }

    [Fact]
    public async Task APhysicalTableAndItsAliasCountAsOneOwner()
    {
        var print = await Print(true, false, "{Sign}", otherSign: "Other", physical: true);
        Assert.Empty(print.Warnings);
        Assert.Contains("AA12,34", PrintedReport.ReadPage(print.Pdf, 1).Text);
    }

    [Fact]
    public async Task DistinctColumnNamesCanShareADatasetIdentifier()
    {
        var print = await Print(true, false, sign: "Currency_Sign", otherSign: "Currency Sign");
        Assert.Empty(print.Warnings);
        Assert.Contains("AA12,34", PrintedReport.ReadPage(print.Pdf, 1).Text);
    }

    [Fact]
    public async Task SchemaAndFieldListCanEachSupplyOneOwner()
    {
        var print = await Print(true, false, "{Sign}", schemaOnly: true, incompleteSchema: true);
        Assert.Contains(print.Warnings, w => w.Contains("Cannot resolve Sign"));
    }

    [Theory]
    [InlineData("Other", false)]
    [InlineData("Other", true)]
    [InlineData("Sign", false)]
    [InlineData("Sign", true)]
    public async Task SavedPhysicalFieldUsesTheSuppliedColumn(string otherSign, bool aliasRows)
    {
        var print = await Print(true, false, otherSign: otherSign, physical: true, aliasRows: aliasRows);
        Assert.Empty(print.Warnings);
        var text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Contains("AA12,34", text);
        Assert.Contains("CC56,78", text);
    }

    [Theory]
    [InlineData("{OrderLines.Sign}", "Sign")]
    [InlineData("{Sign}", "OrderLines.Sign")]
    public async Task AnEmbeddedAliasDoesNotReplaceTheExistingSymbolInput(string expression, string extraColumn)
    {
        var print = await Print(true, false, expression, otherSign: "Other", physical: true, aliasRows: true,
            extraColumn: extraColumn, color: "If RecordNumber = 1 Then crRed Else crBlack");
        Assert.Empty(print.Warnings);
        var text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Contains("AA12,34", text);
        Assert.Contains("CC56,78", text);
    }

    [Fact]
    public async Task AFormulaCanNameTheSameColumnWithAndWithoutItsAlias()
    {
        var print = await Print(true, false, "If RecordNumber = 1 Then {Orders.Sign} Else {Sign}",
            otherSign: "Other", physical: true);
        Assert.Empty(print.Warnings);
        var text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Contains("AA12,34", text);
        Assert.Contains("CC56,78", text);
    }

    [Theory]
    [InlineData("If RecordNumber = 1 And CurrentFieldValue = \"AA\" Then crRed Else crBlack")]
    [InlineData("If RecordNumber = 1 Then crRed Else crBlack")]
    [InlineData("If CurrentFieldValue = \"AA\" Then crRed Else crBlack")]
    public async Task EmbeddedTextAndStyleReadTheSameTable(string color)
    {
        var print = await Print(true, false, "{Prices.Sign}", color: color);
        Assert.Empty(print.Warnings);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(print.Pdf);
        var words = pdf.GetPage(1).GetWords().ToArray();
        Assert.Contains(words, w => w.Text == "BB12,34");
        Assert.Contains(words, w => w.Text == "AA" && w.Letters[0].Color.ToRGBValues() == (1d, 0d, 0d));
        Assert.Contains(words, w => w.Text == "CC" && w.Letters[0].Color.ToRGBValues() == (0d, 0d, 0d));
    }

    [Theory]
    [InlineData("Sign", "Sign")]
    [InlineData("@Sign", "_Sign")]
    public async Task StyledRunningTotalKeepsItsValueWhenTheSymbolExistsOnlyInTheSchema(string total, string sign)
    {
        var print = await Print(true, false, schemaOnly: true, sign: sign, otherSign: "Other",
            color: "If RecordNumber = 1 Then crRed Else crBlack", total: total);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(print.Pdf);
        var words = pdf.GetPage(1).GetWords().Select(w => w.Text).ToArray();
        Assert.Contains(words, w => w.Replace(',', '.') == "69.12");
        Assert.DoesNotContain("CC", words);
        Assert.Contains(print.Warnings, w => w.Contains("Cannot resolve Orders." + sign));
    }

    [Theory]
    [InlineData("Sign", "Sign")]
    [InlineData("@Sign", "Other")]
    public async Task IndependentDatasetSlotsKeepTheQualifiedSymbol(string total, string otherSign)
    {
        var print = await Print(true, false, schemaOnly: true, otherSign: otherSign, total: total);
        Assert.Empty(print.Warnings);
        Assert.Contains("AA12,34", PrintedReport.ReadPage(print.Pdf, 1).Text);
    }

    // The rows have no value for the field, and a table that the report does not have has one.
    [Fact]
    public async Task ASuppressionDoesNotReadTheFieldOfAnotherTable()
    {
        var print = await Print(true, false, noSign: true, otherSign: "Other", extraColumn: "Stray.Sign", suppress: "Not NextIsNull({Sign})");
        string text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Contains("12,34", text);
        Assert.Contains("56,78", text);
    }

    // The rows have the name of the table or its alias, and the formula has the alias or no table.
    [Theory]
    [InlineData("NextIsNull({Sign})", true, false, false)]
    [InlineData("NextIsNull({Sign})", true, false, true)]
    [InlineData("{Sign} = \"CC\" And Previous({Sign}) = \"AA\"", true, false, false)]
    [InlineData("{Sign} = \"CC\" And Previous({Sign}) = \"AA\"", true, false, true)]
    [InlineData("NextIsNull({Orders.Sign})", true, false, false)]
    [InlineData("{Orders.Sign} = \"CC\" And Previous({Orders.Sign}) = \"AA\"", true, false, false)]
    [InlineData("{Orders.Sign} = Previous({Orders.Sign})", true, true, false)]
    public async Task ASuppressionReadsTheNeighborOfAnAliasedField(string suppress, bool first, bool second, bool alias)
    {
        var print = await Print(true, false, physical: true, otherSign: "Other", suppress: suppress, aliasRows: alias);
        string text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Equal((first, second), (text.Contains("12,34", StringComparison.Ordinal), text.Contains("56,78", StringComparison.Ordinal)));
        Assert.Empty(print.Warnings);
    }

    // The table is OrderLines with the alias Orders. Its list of columns can be incomplete, and another table can have the alias OrderLines.
    [Theory]
    [InlineData(true, true, "Prices")]
    [InlineData(false, true, "Prices")]
    [InlineData(false, false, "OrderLines")]
    public async Task ASuppressionFindsTheTableOfAFieldWithoutOne(bool alias, bool incomplete, string otherAlias)
    {
        var print = await Print(true, false, physical: incomplete, otherSign: "Other", aliasRows: alias, suppress: "{Sign} = \"CC\" And Previous({Sign}) = \"AA\"",
            incompleteOrders: incomplete, otherAlias: otherAlias);
        string text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Equal((true, false), (text.Contains("12,34", StringComparison.Ordinal), text.Contains("56,78", StringComparison.Ordinal)));
        Assert.Empty(print.Warnings);
    }

    // Only the list of columns of the table has the field, and the rows name it without the table.
    [Fact]
    public async Task ASuppressionReadsAColumnWithoutItsTable()
    {
        var print = await Print(true, false, schemaOnly: true, noSign: true, otherSign: "Other", extraColumn: "Sign", suppress: "{Orders.Sign} = \"CC\" And Previous({Orders.Sign}) = \"AA\"");
        string text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Contains("12,34", text);
        Assert.DoesNotContain("56,78", text);
    }

    [Theory]
    [InlineData("NextIsNull({Orders.Sign})", "CC56,78")]
    [InlineData("PreviousIsNull({Orders.Sign})", "AA12,34")]
    public async Task AColorReadsTheNeighborOfAnAliasedField(string condition, string red)
    {
        foreach (bool alias in new[] { false, true })
        foreach (string prefix in new[] { "", "PageNumber > 0 And " })
        {
            var print = await Print(true, false, physical: true, otherSign: "Other", aliasRows: alias,
                neighborColor: $"If {prefix}{condition} Then crRed Else crBlack");
            Assert.Empty(print.Warnings);
            using var pdf = PdfDocument.Open(print.Pdf);
            var word = Assert.Single(pdf.GetPage(1).GetWords(), w => w.Letters[0].Color.ToRGBValues() is (1, 0, 0));
            Assert.Equal(red, word.Text);
        }
    }

    private static async Task<PrintedReport> Print(bool otherFirst, bool basic, string? imported = null,
        bool schemaOnly = false, string sign = "Sign", string otherSign = "Sign", bool physical = false,
        bool incompleteSchema = false, string? color = null, bool aliasRows = false, string? extraColumn = null, string? total = null, string? suppress = null, bool noSign = false,
        bool incompleteOrders = false, string otherAlias = "Prices", string? neighborColor = null)
    {
        var doc = ReportDocument.Open(ReportDocument.CreateFromTable("Orders", [
            new("Amount", TableColumnType.Number), new(sign, TableColumnType.Text)]));
        doc = ReportDocument.Open(doc.InsertControl(new("", 2, "Field", "Cost", new(0, 0, 2400, 260))
            { Binding = "Orders.Amount" }));
        var target = new FormatTarget("", Assert.Single(doc.Layout.Sections[2].Objects).FormatIndex!.Value);
        var bytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"), new("CurrencySymbolType", "2"), new("CurrencyPosition", "0"),
            new("DecimalPlaces", "2"), new("DecimalSymbol", ","), new("ThousandsSymbol", "."),
            new("CurrencySymbol", Formula: basic ? "Formula = {orders.sign}" : "{Orders." + sign + "}", Syntax: basic ? "Basic" : "Crystal")
        ]));
        if (neighborColor != null)
            bytes = GroupOrderPrintTests.ConvertNulls(ReportDocument.Open(bytes).SetObjectFormat(new(target,
                [new("FontColor", Formula: neighborColor, Syntax: "Crystal")])));
        if (suppress != null)
            bytes = ReportDocument.Open(bytes).SetObjectFormat(new(new("", Section: 2), [new("SectionSuppress", Formula: suppress.Replace("{Sign}", "{Orders.Sign}", StringComparison.Ordinal), Syntax: "Crystal")]));
        var layout = ReportDocument.OpenForPrint(bytes);
        // An imported format can contain references the authoring UI would reject.
        if (suppress?.Contains("{Sign}", StringComparison.Ordinal) == true)
            layout = layout with { Sections = layout.Sections.Select((s, i) => i == 2 ? s with { StoredFormatRules = s.StoredFormatRules!.Select(r => r with { Formula = suppress }).ToArray() } : s).ToArray() };
        if (imported != null)
        {
            var cost = layout.Sections[2].Objects.Single() with
            {
                StoredFormatRules = [new("", "CurrencySymbol", "Currency symbol", imported, "Crystal")]
            };
            layout = layout with { Sections = layout.Sections.Select((s, i) => i == 2 ? s with { Objects = [cost] } : s).ToArray() };
        }
        using var input = new MemoryStream(bytes);
        var report = RptParser.Parse(input).Report!;
        // Simulate a second table in the imported report. Both aliases supply Amount.
        var tables = report.DataSources.Single().Tables;
        tables[0] = new TableDefinition { Name = "OrderLines", Alias = "Orders", Columns = tables[0].Columns };
        tables.Insert(otherFirst ? 0 : tables.Count, new TableDefinition
        {
            Name = "OtherPrices", Alias = otherAlias, Columns = [
                new() { Name = "Amount", DataType = "Double" }, new() { Name = otherSign, DataType = "String" }]
        });
        report.Fields.Clear();
        foreach (var table in tables)
            foreach (var column in table.Columns)
                report.Fields.Add(new DatabaseField { TableName = physical && table.Alias == "Orders" && column.Name == sign ? table.Name : table.Alias,
                    Name = column.Name, ColumnName = column.Name, DataType = column.DataType });

        if (schemaOnly)
            report.Fields.RemoveAll(f => f is DatabaseField { TableName: "Orders" } db && db.ColumnName == sign);

        if (incompleteOrders)
            tables.Single(t => t.Alias == "Orders").Columns.RemoveAll(c => c.Name == sign);

        if (incompleteSchema)
            tables.Single(t => t.Alias == "Prices").Columns.RemoveAll(c => c.Name == "Sign");

        if (imported == "{@Symbol}")
        {
            report.Fields.Add(new FormulaField { Name = "Symbol", FormulaText = "{Sign}", ResultType = "String" });
            report.Sections[layout.Sections[2].FileIndex].Objects.Add(new FieldObject
                { Name = "PlacedSymbol", FieldName = "@Symbol", Bounds = new(2600, 0, 1800, 260) });
            layout = layout with { Formulas = new Dictionary<string, ReportFormula> { ["Symbol"] = new("{Sign}") } };
        }
        if (total != null)
            report.Fields.Add(new RunningTotalField { Name = total, DataType = "Float64", SummarizedFieldName = "Orders.Amount" });
        if (color != null)
        {
            string text = total != null ? "{#" + total + "}" : "{Orders.Sign}";
            var element = new LayoutTextElement(0, 0, text, true, new("Arial", 10, false, false, false, false), null)
                { FontRules = [new("", "FontColor", "Color", color, "Crystal")] };
            var label = new LayoutObject("Symbol", "Text", text, true, new(2900, 0, 1800, 260),
                "Arial", 10, false, false, false, null, null, "Left") { TextElements = [element] };
            report.Sections[layout.Sections[2].FileIndex].Objects.Add(new TextObject { Name = label.Name, Bounds = label.Bounds, Text = text });
            layout = layout with { Sections = layout.Sections.Select((s, i) => i == 2 ? s with { Objects = [.. s.Objects, label] } : s).ToArray() };
        }
        var rows = JsonSerializer.SerializeToElement(new[] { Row(12.34m, "AA"), Row(56.78m, "CC") });
        Dictionary<string, object> Row(decimal amount, string symbol)
        {
            var row = new Dictionary<string, object>();
            // A value for a column that this table does not have.
            if (otherAlias == "OrderLines") row.Add("OrderLines.Sign", "BB");
            foreach (var (name, value) in new Dictionary<string, object>
            {
                ["Orders.Amount"] = amount, [(physical && !aliasRows ? "OrderLines." : "Orders.") + sign] = symbol,
                [otherAlias + ".Amount"] = 99.99m, [otherAlias + "." + otherSign] = "BB"
            }) row.Add(name, value);
            if (extraColumn != null) row.Add(extraColumn, symbol);
            if (noSign) row.Remove("Orders." + sign);
            return row;
        }
        var originals = new Dictionary<DataRow, JsonElement>();
        var data = PrintData.Read(rows, report, originals);
        PlacedFieldBindings.Apply(report, layout);
        var clock = PrintClock.Read();
        var formats = PrintConditionalFormats.Apply(report, layout, data, originals, clock);
        return await ModelPrinter.RenderAsync(report, data, new HashSet<string>(), formats, clock, layout);
    }
}
