using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class DistinctRunningTotalPrintTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "ledger");

    // The synthetic ledger has two placed totals with six-character names. Change only
    // their names and references, keeping both slot copies and all calculations intact.
    private static byte[] Ledger(string sum, string count)
    {
        byte[] source = File.ReadAllBytes(Path.Combine(Folder, "Ledger.rpt"));
        return NativeReportFixture.ReplaceContents(source, "", encoded =>
        {
            byte[] data = ContentsCodec.Decode(encoded);
            Rename("AllSum", sum);
            Rename("AllCnt", count);
            return ContentsCodec.Encode(data, encoded);

            void Rename(string old, string name)
            {
                Assert.Equal(old.Length, name.Length);
                foreach (string prefix in new[] { "", "#" })
                {
                    var hits = NativeFieldPool.FindStrings(data, prefix + old);
                    Assert.NotEmpty(hits);
                    foreach (int at in hits)
                        for (int i = 0; i < name.Length; i++)
                            data[at + 4 + prefix.Length + i] ^= (byte)(old[i] ^ name[i]);
                }
            }
        });
    }

    // Renaming a total must not change a single printed line. The unmodified
    // ledger has an SP40 reference. These renamed copies have no separate SAP print.
    [Theory]
    [InlineData("Amount", "AllCnt")]
    [InlineData("Branch", "Amount")]
    [InlineData("amount", "BRANCH")]
    [InlineData("Till-A", "Till A")]
    [InlineData("T/Cost", "T_Cost")]
    public async Task StoredNamesCannotOverwriteColumnsOrOtherTotals(string sum, string count)
    {
        byte[] report = Ledger(sum, count);
        var definitions = ReportDocument.Open(report).Layout.RunningTotalDefinitions;
        Assert.Contains(definitions, t => t.Name == sum);
        Assert.Contains(definitions, t => t.Name == count);
        await CheckLedger(report);
    }

    [Fact]
    public async Task AddingAFormulaNamedLikeATotalPreservesBoth()
    {
        var report = ReportDocument.Open(Ledger("AllSum", "AllCnt"));
        var added = ReportDocument.Open(report.SetScript(new("", "AllSum", "Crystal", "String", "\"Ledger\"")));
        var title = added.Layout.Scripts.Single(f => f.Name == "Title");
        var template = added.SetScript(new("", title.Name, title.Syntax, title.ResultType, "{@AllSum}") { Ordinal = title.Ordinal });
        await CheckLedger(template);
    }

    [Fact]
    public async Task FormulaReadsTheTotalAndTheOriginalAmountSeparately()
    {
        static byte[] Design(string total)
        {
            var source = ReportDocument.Open(Ledger(total, "AllCnt"));
            var doc = ReportDocument.Open(source.SetScript(new("", "Previous", "Crystal", "Number", "{#" + total + "} - {Entry.Amount}")));
            int section = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
            return doc.InsertControl(new("", section, "Field", "Before", new(8100, 0, 1700, 220))
                { BindingKind = "Formula", Binding = "@Previous" });
        }
        var reference = await Print(Design("AllSum"));
        Assert.Contains(reference, l => l.StartsWith("1 6 East ", StringComparison.Ordinal) && l.EndsWith("1,846.96", StringComparison.Ordinal));
        Assert.Equal(reference, await Print(Design("Amount")));
    }

    [Fact]
    public async Task EmbeddedReportUsesItsOwnNames()
    {
        static byte[] Design(string total) => ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(
            new("", 0, "Subreport", "LedgerChild", new(0, 0, 10000, 2000)) { Report = Ledger(total, "AllCnt") });
        using var data = JsonDocument.Parse(File.ReadAllText(Path.Combine(Folder, "LedgerRows.json")));
        var rows = data.RootElement.GetProperty("rows").EnumerateArray().Take(3).ToArray();
        var values = JsonSerializer.SerializeToElement(new { rows = new[] { new { dummy = 1 } }, subreports = new { LedgerChild = rows } });
        var printed = await Print(Design("AllSum"), values);
        Assert.Contains(printed, l => l.Contains("832.23", StringComparison.Ordinal));
        Assert.Equal(printed, await Print(Design("Amount"), values));
    }

    [Fact]
    public void FormatHooksUseTheNamedRunningTotalWithoutRewritingOtherReferences()
    {
        var shared = new ObjectFormat
        {
            CurrencySymbolFormula = "If {#amount} > 1000 Then \"EUR\" Else \"{#Amount}\"",
            CurrencySymbolTypeFormula = "If {#Amount} > {Sales.Amount} Then 1 Else 2",
            DateOrderFormula = "If {#Amount} > {@Amount} Then 0 Else 1 // {#Amount}"
        };
        var caption = new FormulaField { Name = "Title", FormulaText = "ToText({#Amount})" };
        var child = new SubreportObject { OnDemand = true, OnDemandCaptionFormula = "@Title" };
        var band = new Section { Objects = [new FieldObject { FieldName = "#Amount", Format = shared },
            new FieldObject { FieldName = "Sales.Posted", Format = shared }, child] };
        var model = new ReportDefinition
        {
            Fields = [new DatabaseField { ColumnName = "Amount" }, caption, new RunningTotalField { Name = "Amount" }],
            Sections = [band]
        };
        PrintRunningTotalNames.Bind(model, PrintRunningTotalNames.Choose(model));
        Assert.Equal("If {#RptStudioTotal1} > 1000 Then \"EUR\" Else \"{#Amount}\"", band.Objects[0].Format.CurrencySymbolFormula);
        Assert.Equal("If {#RptStudioTotal1} > {Sales.Amount} Then 1 Else 2", band.Objects[0].Format.CurrencySymbolTypeFormula);
        Assert.Equal("If {#RptStudioTotal1} > {@Amount} Then 0 Else 1 // {#Amount}", band.Objects[1].Format.DateOrderFormula);
        Assert.Equal("@Title", child.OnDemandCaptionFormula);
        Assert.Equal("ToText({#RptStudioTotal1})", caption.FormulaText);
        Assert.Contains("{#amount}", shared.CurrencySymbolFormula);
    }

    [Fact]
    public void PrintNamesRespectExistingFieldsAndTheFormulaDialect()
    {
        const string input = "{#Amount} + {Entry.Amount} + {@Amount}";
        var amount = new RunningTotalField { Name = "Amount", SummarizedFieldName = "Entry.Amount",
            Function = AggregateFunction.Maximum, ResetOn = RunningTotalCondition.OnChangeOfGroup, ResetGroup = 1 };
        var basic = new FormulaField { Name = "Test", Syntax = FormulaSyntax.Basic,
            FormulaText = "formula = \"{#Amount}\" & {#amount} ' {#Amount}" };
        var crystal = new FormulaField { Name = "Amount", FormulaText = input + " // {#Amount}" };
        var detail = new Section { NewPageAfterRecordsFormula = "{#Amount}", SuppressFormula = "{#Amount} < 0",
            HeightTwips = 500, Objects = [new FieldObject { FieldName = "#amount", SuppressFormula = "{#Amount} = 0" }] };
        var shape = new LineObject { EndSection = detail };
        var model = new ReportDefinition
        {
            Fields = [amount, basic, crystal, new DatabaseField { ColumnName = "Amount" },
                new DatabaseField { ColumnName = "RptStudioTotal1" }, new RunningTotalField { Name = "RptStudioTotal2" }],
            Sections = [new Section { Objects = [shape] }, detail],
            GroupSelectionFormula = "{#Amount} > 2"
        };
        var names = Assert.IsType<Dictionary<string, string>>(PrintRunningTotalNames.Choose(model));
        var alias = Assert.Single(names).Value;
        Assert.DoesNotContain(alias, new[] { "RptStudioTotal1", "RptStudioTotal2", "Amount" }, StringComparer.OrdinalIgnoreCase);
        PrintRunningTotalNames.Bind(model, names);
        string field = "{#" + alias + "}";
        Assert.Equal(field + " + {Entry.Amount} + {@Amount} // {#Amount}", crystal.FormulaText);
        Assert.Equal("formula = \"{#Amount}\" & " + field + " ' {#Amount}", basic.FormulaText);
        Assert.Equal(field + " > 2", model.GroupSelectionFormula);
        var band = model.Sections[1];
        Assert.Equal(500, band.HeightTwips);
        Assert.Same(band, shape.EndSection);
        Assert.Equal(field + " < 0", band.SuppressFormula);
        Assert.Equal(field, band.NewPageAfterRecordsFormula);
        var placement = Assert.IsType<FieldObject>(Assert.Single(band.Objects));
        Assert.Equal("#" + alias, placement.FieldName);
        Assert.Equal(field + " = 0", placement.SuppressFormula);
        var renamed = Assert.IsType<RunningTotalField>(model.Fields[0]);
        Assert.Equal(AggregateFunction.Maximum, renamed.Function);
        Assert.Equal("Entry.Amount", renamed.SummarizedFieldName);
        Assert.Equal(RunningTotalCondition.OnChangeOfGroup, renamed.ResetOn);
        Assert.Equal(1, renamed.ResetGroup);
    }

    [Fact]
    public void IndistinguishableTotalsAreRejectedBeforeConversion()
    {
        var report = new ReportDefinition { Fields = [new RunningTotalField { Name = "Sum" }, new RunningTotalField { Name = "sum" }] };
        var error = Assert.Throws<InvalidDataException>(() => PrintRunningTotalNames.Choose(report));
        Assert.Contains("#Sum", error.Message);
    }

    [Fact]
    public async Task RunningTotalInTextStillShowsTheAccumulatedValue()
    {
        static byte[] Design(string total)
        {
            var doc = ReportDocument.Open(Ledger(total, "AllCnt"));
            int section = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
            return doc.InsertControl(new("", section, "Text", "Caption", new(7800, 0, 2300, 220), "Due {#" + total + "}"));
        }
        var reference = await Print(Design("AllSum"));
        Assert.Contains(reference, line => line.Replace(",", "").Contains("Due 2915.26", StringComparison.Ordinal));
        Assert.Equal(reference, await Print(Design("Amount")));
    }

    [Fact]
    public void InlineTotalKeepsItsFormattingWhenANameSpansTwoFontRuns()
    {
        const string prefix = "Due {#Amount}\n";
        var text = new TextObject
        {
            Text = prefix + "{#amount} / {Entry.Amount}",
            FieldNumberFormats = { ["#Amount"] = ("C", "N3") },
            FieldFormats = { ["#Amount"] = "N2", ["Entry.Amount"] = "N1" },
            Runs = [new("Due {#Am", null, 9, true, false, false), new("ount}\n{#amount} / {Entry.Amount}", null, 8, false, true, false)],
            Paragraphs = [new(0, HorizontalAlignment.Left), new(prefix.Length, HorizontalAlignment.Right)]
        };
        var model = new ReportDefinition { Sections = [new Section { Objects = [text] }] };
        PrintRunningTotalNames.Bind(model, new(StringComparer.OrdinalIgnoreCase) { ["Amount"] = "RptStudioTotal1" });
        var result = Assert.IsType<TextObject>(Assert.Single(model.Sections[0].Objects));
        Assert.Equal("Due {#RptStudioTotal1}\n{#RptStudioTotal1} / {Entry.Amount}", result.Text);
        Assert.Equal(result.Text, string.Concat(result.Runs.Select(r => r.Text)));
        Assert.Equal("Due {#RptStudioTotal1}", result.Runs[0].Text);
        Assert.True(result.Runs[0].Bold);
        Assert.True(result.Runs[1].Italic);
        Assert.Equal(result.Text.IndexOf('\n') + 1, result.Paragraphs[1].Start);
        Assert.Equal(HorizontalAlignment.Right, result.Paragraphs[1].Alignment);
        Assert.Equal("N3", result.FieldNumberFormats["#RptStudioTotal1"].Number);
        Assert.Equal("N2", result.FieldFormats["#RptStudioTotal1"]);
        Assert.Equal("N1", result.FieldFormats["Entry.Amount"]);
    }

    [Fact]
    public void ACaptionWithUnmatchedFormattingCannotPrintAnUnrelatedValue()
    {
        var text = new TextObject { Name = "Caption", Text = "Due {#Net}", Runs = [new("stale", null, 9, false, false, false)] };
        var model = new ReportDefinition { Sections = [new Section { Objects = [text] }] };
        var error = Assert.Throws<InvalidDataException>(() => PrintRunningTotalNames.Bind(model, new() { ["Net"] = "RptStudioTotal1" }));
        Assert.Contains("Caption", error.Message);
    }

    private static async Task CheckLedger(byte[] report)
    {
        var original = report.ToArray();
        Assert.Equal(File.ReadAllLines(Path.Combine(Folder, "Ledger__LedgerRows.sap.txt")), await Print(report));
        Assert.Equal(original, report);
    }

    private static async Task<string[]> Print(byte[] report, JsonElement? input = null)
    {
        using var data = JsonDocument.Parse(File.ReadAllText(Path.Combine(Folder, "LedgerRows.json")));
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            var result = await PrintedReport.RenderAsync(report, input ?? data.RootElement);
            Assert.Empty(result.Warnings);
            return RunningTotalPrintTests.Lines(result.Pdf);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }
}
