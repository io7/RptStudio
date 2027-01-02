using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Core.NativeControlWriter;
using static RptStudio.Tests.TopNPrintTests;

namespace RptStudio.Tests;

public sealed class GroupCaptionTests
{
    // One description is shared by two IDs. Ranking, totals and details must still use the ID.
    private static readonly JsonElement Data = Rows([("Blue", 2, 10m), ("Blue", 1, 20m), ("Red", 3, 5m)]);
    private static readonly JsonElement Missing = JsonSerializer.SerializeToElement(new { rows = new[] {
        new Dictionary<string, object> { ["ledger.id"] = 1, ["ledger.amount"] = 10 }
    } });

    internal static byte[] Described(bool enabled = true, bool wrongSlot = false, byte purpose = 9, byte[]? table = null)
    {
        const string name = "GroupNameFormula";
        byte[] report = Script(Report(true, "ledger.id", table), name, "{ledger.region}");
        var doc = ReportDocument.Open(report);
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Group footer 0");
        report = doc.InsertControl(new("", footer, "Field", "Label", new(5000, 0, 2000, 240))
            { BindingKind = "Group name", Binding = "Group #1 Name" });
        return NativeReportFixture.ReplaceContents(report, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(payload);
            var formula = NativeFormula.Read(payload, records).OfType<NativeFormula>().Single(f => f.Name == name);
            var definition = Frame(113, [..String(name), 11, ..UInt16(40), ..String(""), ..Int32(80)]);
            var body = Frame(118, [..definition, ..UInt16(1), ..formula.Dependencies.Single().Entry,
                ..String("ToText ({ledger.region})"), purpose, 0, ..UInt16(1), ..new byte[16]]);
            var condition = records.Single(r => r.Tag == 229);
            var data = condition.Data;
            int at = data.AsSpan().IndexOf(String("@Group #1 Order")) + String("@Group #1 Order").Length + 3 + 12;
            data[at + 8 + 2 + 8 + 8] = enabled ? (byte)1 : (byte)0;
            var named = Frame(229, [..data[..at], ..String("@" + name), 1, ..UInt16(formula.Ordinal + (wrongSlot ? 1 : 0)), ..data[(at + 8)..]]);
            return ContentsCodec.Encode(NativeFieldPool.Splice(payload, [
                (formula.Wrapper.StreamOffset, formula.End, Frame(119, [..body, ..Int32(0)])),
                (condition.StreamOffset, condition.StreamOffset + 8 + data.Length, named)]), envelope);
        });
    }

    [Fact]
    public async Task GroupByIdAndPrintItsDescriptionInBothBands()
    {
        var bytes = Rank(Described(), 2);
        var group = Assert.Single(ReportDocument.Open(bytes).Layout.Groups);
        Assert.Equal("ledger.id", group.Field);
        Assert.Equal("ledger.region", group.CaptionField);
        Assert.Equal("Blue 1.00 20.00 Blue Blue 2.00 10.00 Blue", string.Join(" ", await Lines(bytes, Data)));
    }

    [Fact]
    public async Task AGroupThatGathersOthersKeepsTheGatheredName()
    {
        var lines = await Lines(Rank(Described(), 1, others: "Remaining"), Data);
        Assert.Contains("Remaining", lines);
        Assert.DoesNotContain("Red", lines);
    }

    private static byte[] InText(byte[] bytes, string text)
    {
        var doc = ReportDocument.Open(bytes);
        int band = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        return doc.InsertControl(new("", band, "Text", "Description", new(0, 0, 3800, 240), text));
    }

    [Theory]
    [InlineData("Region {Group #1 Name}", "Region Blue", "Region Red")]
    [InlineData("{Group #1 Name}", "Blue", "Red")]
    [InlineData("Region {Group #1}", "Region Blue", "Region Red")]
    public async Task NameInTextUsesTheDescription(string text, string blue, string red)
    {
        var lines = await Lines(InText(Described(), text), Data);
        Assert.Contains(blue + " 1.00", lines);
        Assert.Contains(blue + " 2.00", lines);
        Assert.Contains(red + " 3.00", lines);
    }

    [Theory]
    [InlineData("GroupName({ledger.id}) + '!'")]
    [InlineData("WhilePrintingRecords; GroupName({ledger.id}) + '!'")]
    public async Task GroupNameUsesTheDescriptionAndTheSummaryKeepsTheKey(string formula)
    {
        var report = Whole(Described(), "Details", formula);
        var text = string.Join(" ", await Lines(report, Data));
        Assert.Equal("Blue 1.00 Blue! 20.00 Blue Blue 2.00 Blue! 10.00 Blue Red 3.00 Red! 5.00 Red", text);
    }

    [Fact]
    public async Task AnInactiveRankDoesNotHideTheDescription()
    {
        var report = Rank(Described(), 1, others: "Remaining", sorted: false);
        Assert.Equal("Blue 1.00 20.00 Blue Blue 2.00 10.00 Blue Red 3.00 5.00 Red", string.Join(" ", await Lines(report, Data)));
    }

    [Fact]
    public async Task OlderPlacementsWithoutTheNameSuffixUseTheSameDescription()
    {
        byte[] bytes = NativeReportFixture.ReplaceContents(Described(), "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            byte[] name = String("Group #1 Name");
            var edits = TslvReader.ReadAll(payload).Where(r => r.Tag == 159 && r.Data.AsSpan().IndexOf(name) >= 0)
                .Select(r =>
                {
                    int at = r.Data.AsSpan().IndexOf(name);
                    return (r.StreamOffset, r.StreamOffset + 8 + r.Data.Length, Frame(159,
                        [..r.Data[..at], ..String("Group #1"), ..r.Data[(at + name.Length)..]]));
                }).ToArray();
            Assert.Equal(2, edits.Length);
            return ContentsCodec.Encode(NativeFieldPool.Splice(payload, edits), envelope);
        });
        Assert.Equal("Blue 1.00 20.00 Blue Blue 2.00 10.00 Blue Red 3.00 5.00 Red", string.Join(" ", await Lines(bytes, Data)));
    }

    [Fact]
    public async Task KeepTheDescriptionForTopGroupsAndNameTheRestOnce()
    {
        var report = Whole(InText(Described(), "Area {Group #1 Name}"), "Details", "GroupName({ledger.id}) + '!'");
        string text = string.Join(" ", await Lines(Rank(report, 1, others: "Rest"), Data));
        Assert.StartsWith("Blue Area Blue 1.00 Blue! 20.00 Blue Rest", text);
        Assert.Contains("Area Rest 2.00 Rest!", text);
        Assert.Contains("Area Rest 3.00 Rest!", text);
        Assert.EndsWith("15.00 Rest", text);
    }

    [Fact]
    public async Task TheNumberFormatOfTheKeyCannotReplaceATopGroupsDescription()
    {
        var bytes = Rank(Described(), 1, others: "Rest");
        var layout = ReportDocument.Open(bytes).Layout;
        using var input = new MemoryStream(bytes);
        var report = RptParser.Parse(input).Report!;
        PrintTopN.Restore(report, layout);
        var header = report.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "GroupName1");
        header.Format = header.Format with { FormatString = "0.00" };
        var result = await ModelPrinter.RenderAsync(report, PrintData.Read(Data, report), new HashSet<string>(), layout: layout);
        string text = PrintedReport.ReadPage(result.Pdf, 1).Text;
        Assert.Equal("Blue 1.00 20.00 Blue Rest 2.00 3.00 15.00 Rest", string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
    }

    [Fact]
    public async Task GroupSelectionCanAskForEitherTheNameOrTheKey()
    {
        var byName = Select(Described(), "Group selection", "GroupName({ledger.id}) = 'Blue'");
        var byKey = Select(Described(), "Group selection", "{ledger.id} = 1");
        Assert.Equal("Blue 1.00 20.00 Blue Blue 2.00 10.00 Blue", string.Join(" ", await Lines(byName, Data)));
        Assert.Equal("Blue 1.00 20.00 Blue", string.Join(" ", await Lines(byKey, Data)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("WhilePrintingRecords; ")]
    public async Task SummariesUseTheIdEvenBesideTheNameInOneFormula(string phase)
    {
        var report = Whole(Described(), "Details", phase + "GroupName({ledger.id}) + ':' + ToText(Sum({ledger.amount}, {ledger.id}), 0)");
        string text = string.Join(" ", await Lines(report, Data));
        Assert.Contains("Blue:20", text);
        Assert.Contains("Blue:10", text);
        Assert.Contains("Red:5", text);
        var top = string.Join(" ", await Lines(Rank(report, 1, others: "Rest"), Data));
        Assert.Contains("Blue:20", top);
        Assert.Contains("Rest:15", top);
        Assert.DoesNotContain("Red:", top);
    }

    [Fact]
    public async Task AQuotedGroupCallIsNotAReference()
    {
        var report = Whole(Described(), "Details", "'GroupName({ledger.id})' + GroupName({ledger.id})");
        Assert.Contains("GroupName({ledger.id})Blue", string.Join(" ", await Lines(report, Data)));
    }

    [Fact]
    public async Task AFormulaCanReadBothTheIdAndItsName()
    {
        var report = Whole(Described(), "Details", "ToText({ledger.id}, 0) + ':' + GroupName({ledger.id})");
        var lines = await Lines(report, Data);
        Assert.Contains("1.00 1:Blue", lines);
        Assert.Contains("2.00 2:Blue", lines);
        Assert.Contains("3.00 3:Red", lines);
    }

    [Fact]
    public async Task DivisionByZeroInTheNamedGroupStopsThePrint()
    {
        var report = Whole(Described(), "Details",
            "If GroupName({ledger.id}) = 'Red' Then 100 / (Sum({ledger.amount}, {ledger.id}) - 5) Else 0");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(report, Data));
        Assert.Equal("@Whole: Division by zero.", error.Message);
    }

    [Fact]
    public async Task DivisionByZeroOutsideTheSelectedBranchIsNotReached()
    {
        var report = Whole(Described(), "Details",
            "If GroupName({ledger.id}) = 'Red' Then 0 Else 100 / (Sum({ledger.amount}, {ledger.id}) - 5)");
        var lines = await Lines(report, Data);
        Assert.Contains("3.00 0.00", lines);
        Assert.Contains("2.00 20.00", lines);
    }

    [Fact]
    public async Task AGroupWithoutADescriptionDoesNotFallBackToItsNumber()
    {
        var report = Whole(InText(Described(), "Area {Group #1 Name}"), "Details", "'[' + GroupName({ledger.id}) + ']'");
        string text = string.Join(" ", await Lines(report, Rows([(null, 12, 10m)])));
        Assert.Equal("Area 12.00 [] 10.00", text);
    }

    [Theory]
    [InlineData("'Wrong'")]
    [InlineData("{ledger.region}")]
    public async Task AFormulaWithTheNameOfTheCaptionColumnCannotReplaceIt(string value)
    {
        var doc = Script(Described(), "region", value);
        var report = Whole(InText(doc, "Area {Group #1 Name}"), "Details", "GroupName({ledger.id}) + '!'");
        Assert.Contains("Area Blue 1.00 Blue!", await Lines(report, Data));
    }

    [Fact]
    public async Task TheSameCaptionInFormattedTextIsEscapedAndLiteralBracesStayLiteral()
    {
        var doc = ReportDocument.Open(InText(Described(), "Label"));
        var font = new ReportFont("Arial", 10, false, false, false, false);
        var report = TextContentTests.Set(doc, "Description", new TextContentParagraph([
            new("{Group #1 Name}: ", font) { Color = "#AA0000" },
            new("", font) { FieldKind = "Group name", Field = "Group #1 Name" }]));
        Assert.Contains("{Group #1 Name}: A & B 1.00", await Lines(report, Rows([("A & B", 1, 12m)])));
    }

    [Fact]
    public async Task ALinkedReportReadsItsOwnCaption()
    {
        byte[] child = Whole(InText(Described(), "Area {Group #1 Name}"), "Details", "GroupName({ledger.id}) + '!'");
        child = ReportDocument.Open(child).SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Key", Type = "Number" }));
        child = Select(child, "Record selection", "{ledger.id} = {?Key}");
        string text = string.Join(" ", await Lines(Linked(child), LinkedRows([1, 2], [("Blue", 1, 20m), ("Red", 2, 5m)])));
        Assert.Contains("Area Blue 1.00 Blue!", text);
        Assert.Contains("Area Red 2.00 Red!", text);
    }

    [Fact]
    public async Task MissingCaptionInputCanChangeAGroupsSelection()
    {
        var report = Select(Described(), "Group selection", "GroupName({ledger.id}) = 'Blue'");
        var result = await PrintedReport.RenderAsync(report, Missing);
        Assert.Contains(result.Warnings, w => w.Contains("ledger.region"));
    }

    private static byte[] WithoutLabels(byte[] report)
    {
        foreach (var name in new[] { "Label", "GroupName1" })
        {
            var doc = ReportDocument.Open(report);
            report = doc.DeleteControl(TextContentTests.Named(doc, name).Id);
        }
        return report;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACaptionOnlyInTextNeedsItsColumnWhenVisible(bool visible)
    {
        var report = WithoutLabels(InText(Described(), "Area {Group #1 Name}"));
        if (!visible)
        {
            var doc = ReportDocument.Open(report);
            int target = TextContentTests.Named(doc, "Description").FormatIndex!.Value;
            report = doc.SetObjectFormat(new(new FormatTarget("", target), [new PropertyEdit("Suppress", "true")]));
        }
        var result = await PrintedReport.RenderCoreAsync(report, Missing, null, declaredColumns: true);
        Assert.Equal(visible, result.Warnings.Any(w => w.Contains("ledger.region")));
    }

    [Fact]
    public async Task ACaptionOnlyInTextKeepsItsTableWhenAnotherColumnComesFirst()
    {
        var bytes = WithoutLabels(InText(Described(), "Area {Group #1 Name}"));
        var layout = ReportDocument.Open(bytes).Layout;
        using var input = new MemoryStream(bytes);
        var report = RptParser.Parse(input).Report!;
        report.DataSources.Single().Tables.Insert(0, new TableDefinition
        {
            Name = "other", Alias = "other", Columns = [new() { Name = "region", DataType = "String" }]
        });
        report.Fields.Insert(0, new DatabaseField { TableName = "other", Name = "region", ColumnName = "region", DataType = "String" });
        var rows = JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object> {
            ["ledger.id"] = 1, ["ledger.amount"] = 10, ["ledger.region"] = "Blue", ["other.region"] = "Wrong"
        } } });
        var data = PrintData.Read(rows, report, null);
        PlacedFieldBindings.Apply(report, layout);
        var result = await ModelPrinter.RenderAsync(report, data, new HashSet<string>(), layout: layout);
        Assert.Contains("Area Blue", PrintedReport.ReadPage(result.Pdf, 1).Text);
    }

    [Theory]
    [InlineData(false, false, 9)]
    [InlineData(true, true, 9)]
    [InlineData(true, false, 0)]
    public async Task IgnoreAnInactiveOrUnverifiedCaption(bool enabled, bool wrongSlot, byte purpose)
    {
        var bytes = Described(enabled, wrongSlot, purpose);
        Assert.Null(Assert.Single(ReportDocument.Open(bytes).Layout.Groups).CaptionField);
        Assert.Equal("1 1.00 20.00 1 2 2.00 10.00 2 3 3.00 5.00 3", string.Join(" ", await Lines(bytes, Data)));
    }
}
