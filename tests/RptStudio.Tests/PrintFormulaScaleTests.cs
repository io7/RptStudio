using System.Data;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class PrintFormulaScaleTests
{
    // Each row prints X1, X2, ... and an amount. A stored one-symbol setting on the
    // amount must survive even if the formula on the neighbouring code fails.
    [Fact]
    public async Task LongReportKeepsSuppressionColourAndCurrency()
    {
        var printed = await Print(5000, [
            new("", "Suppress", "Suppress", "RecordNumber Mod 2 = 0", "Crystal"),
            new("", "FontColor", "Colour", "If RecordNumber Mod 4 = 1 Then crBlue Else crRed", "Crystal")
        ]);
        Assert.Empty(printed.Warnings);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
        var colours = new List<(double, double, double)>();
        foreach (var page in pdf.GetPages())
        {
            Assert.Single(page.Letters, l => l.Value == "$");
            colours.AddRange(page.Letters.Where(l => l.Value == "X").Select(l => l.Color.ToRGBValues()));
        }
        Assert.Equal(Enumerable.Range(0, 2500).Select(i => i % 2 == 0 ? (0d, 0d, 1d) : (1d, 0d, 0d)), colours);
    }

    [Fact]
    public async Task SharedCounterContinuesAcrossPrintBatches()
    {
        var printed = await Print(6200, [
            new("", "Suppress", "Suppress",
                "WhilePrintingRecords; Shared NumberVar tally; tally := tally + 1; tally <> 6001", "Crystal")
        ]);
        Assert.Empty(printed.Warnings);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
        Assert.Equal("X6001", Assert.Single(pdf.GetPages().SelectMany(p => p.GetWords()), w => w.Text.StartsWith('X')).Text);
    }

    [Fact]
    public void OversizedRequestKeepsInstanceGlobalsAndEarlierValuesWhenSplit()
    {
        // More than 4 MiB in the first 512 events. Each child counts its own rows
        // and reads the date returned by an earlier event in the parent report.
        var layout = ReportDocument.Open(ReportDocument.CreateBlank()).Layout;
        FormulaEngine.PrintScript[] scripts = [
            new("StartDay", new("Date(2025, 4, 17)"), 0),
            new("Line", new("WhilePrintingRecords; NumberVar n; n := n + 1; n + Day({@StartDay})"), 1)
        ];
        var events = new List<FormulaEngine.PrintEvent> { new(0, 0, []) };
        var values = new Dictionary<string, object?> { ["Crates.Note"] = new string('a', 9000) };
        for (int i = 0; i < 540; i++)
            events.Add(new(1, i % 2 + 1, values, EarlierValues: new() { ["StartDay"] = 0 }));

        var results = FormulaEngine.EvaluatePrintEvents(scripts, [layout, layout], events, PrintClock.Read());
        Assert.Equal(Enumerable.Range(0, 540).Select(i => 18d + i / 2), results.Skip(1).Select(r => r.GetDouble()));
    }

    [Fact]
    public async Task FailedBatchCountsDroppedFormatsAndKeepsTheOtherPages()
    {
        var printed = await Print(1500, [
            new("", "Suppress", "Suppress", "WhilePrintingRecords; Shared NumberVar n; n := n + 1; " +
                "If RecordNumber = 700 Then 1 / 0 > 0 Else n <> 800", "Crystal")
        ]);
        var warning = Assert.Single(printed.Warnings);
        Assert.Contains("Division by zero.", warning);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
        var names = new List<string>();
        foreach (var page in pdf.GetPages())
        {
            Assert.Single(page.Letters, l => l.Value == "$");
            names.AddRange(page.GetWords().Select(w => w.Text).Where(s => s.StartsWith('X')));
        }
        Assert.Contains("X700", names);
        Assert.DoesNotContain("X1", names);
        Assert.DoesNotContain("X1500", names);
        // Only the failed batch and the 800th successful write are visible. The
        // failed batch's tentative writes must not advance the shared counter.
        int dropped = names.Count - 1;
        Assert.Equal("X" + (800 + dropped), names[^1]);
        Assert.Contains($"dropped {dropped} print-time format", warning);
    }

    // Get the stored number settings from a field created in a blank report.
    private static LayoutObject Money()
    {
        var doc = ReportDocument.Open(ReportDocument.CreateBlank());
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        doc = ReportDocument.Open(doc.SetScript(new("", "Units", "Crystal", "Number", "2.25")));
        doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "Cost", new(1700, 0, 1500, 220))
            { BindingKind = "Formula", Binding = "@Units" }));
        var target = new FormatTarget("", doc.Layout.Sections[details].Objects.Single().FormatIndex!.Value);
        doc = ReportDocument.Open(doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"), new("CurrencySymbolType", "2"), new("CurrencySymbol", "$"),
            new("CurrencyPosition", "0"), new("OneCurrencySymbolPerPage", "true")
        ])));
        return doc.Layout.Sections[details].Objects.Single();
    }

    private static async Task<PrintedReport> Print(int count, FormatRule[] rules)
    {
        var blank = ReportDocument.CreateBlank();
        using var input = new MemoryStream(blank, writable: false);
        var report = RptParser.Parse(input).Report!;
        var details = report.Sections.Single(s => s.Type == SectionType.Details);
        var table = new TableDefinition { Name = "Crates", Columns = [] };
        report.DataSources.Add(new() { Name = "Crates", Tables = [table] });
        var types = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (column, type, kind) in new[] { ("Code", "String", 7), ("Cost", "Double", 1) })
        {
            table.Columns.Add(new() { Name = column, DataType = type });
            report.Fields.Add(new DatabaseField { Name = column, TableName = table.Name, ColumnName = column, DataType = type });
            types[column] = types["Crates." + column] = kind;
        }
        var fields = new List<LayoutObject>();
        Place("Code", 0, rules);
        Place("Cost", 1700, [], Money());

        void Place(string column, int left, FormatRule[] formats, LayoutObject? money = null)
        {
            string name = column + "Field";
            var bounds = new ObjectBounds(left, 0, 1500, 220);
            details.Objects.Add(new FieldObject { Name = name, FieldName = column, Bounds = bounds,
                Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = money?.NumberPattern } });
            fields.Add(new(name, "Field", column, false, bounds, "Arial", 9, false, false, false, null, null, "Left")
            {
                Binding = "Crates." + column, StoredFormatRules = formats,
                NumberDisplay = money?.NumberDisplay, NumberPattern = money?.NumberPattern
            });
        }

        var layout = ReportDocument.Open(blank).Layout;
        layout = layout with
        {
            Sections = layout.Sections.Select(s => s.Name == "Details" ? s with { Objects = fields } : s).ToArray(),
            Inputs = new FormulaInputs(report, new FormulaNulls(types, report.ConvertDatabaseNulls))
        };
        var data = JsonSerializer.SerializeToElement(Enumerable.Range(1, count).Select(i => new Dictionary<string, object>
            { ["Crates.Code"] = "X" + i, ["Crates.Cost"] = 2.25 }));
        var originals = new Dictionary<DataRow, JsonElement>();
        var overrides = PrintData.Read(data, report, originals);
        var clock = PrintClock.Read();
        var plan = PrintConditionalFormats.Apply(report, layout, overrides, originals, clock);
        return await ModelPrinter.RenderAsync(report, overrides, new HashSet<string>(), plan, clock, layout);
    }
}
