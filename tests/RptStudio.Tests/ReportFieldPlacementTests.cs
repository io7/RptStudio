using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class ReportFieldPlacementTests
{
    private static byte[] Sample(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
    private static readonly (string Kind, string Source, byte Pool, byte Slot)[] Fields = [
        ("Formula", "@Balance", 1, 4), ("Parameter", "?ReportingCurrency", 5, 1), ("Group name", "Group #1 Name", 4, 0),
        ("Running total", "#RTBalance", 9, 0), ("Special", "Page N of M", 3, 16)
    ];

    [Fact]
    public async Task FiveFieldFamiliesReopenAtTheirNativeSlotsAndPrintTheirOwnValues()
    {
        var original = Sample("CustomerStatement.rpt");
        byte[] current = original;
        var initial = ReportDocument.Open(original).Layout;
        int detail = initial.Sections.Select(s => s.Name).ToList().IndexOf("Details");
        for (int i = 0; i < Fields.Length; i++)
        {
            var (kind, source, _, _) = Fields[i];
            Assert.Contains(new ReportFieldChoice(kind, source), initial.ReportFields);
            current = ReportDocument.Open(current).InsertControl(new("", detail, "Field", "StatementField" + i, new(i * 1950, 480, 1800, 240))
                { BindingKind = kind, Binding = source });
        }
        var reopened = ReportDocument.Open(current).Layout;
        Assert.Equal(initial.ReportFields, reopened.ReportFields);
        Assert.Equal(Fields.Select(f => f.Source), reopened.Sections[detail].Objects.Where(o => o.Name.StartsWith("StatementField")).Select(o => o.Binding));
        var raw = TslvReader.ReadAll(Payload(current));
        var placed = raw.Where(r => r.Tag == 159 && r.ParseChildren()[0].ReadMutf8String(16, out _)?.StartsWith("StatementField") == true).ToArray();
        Assert.Equal(Fields.Length, placed.Length);
        for (int i = 0; i < placed.Length; i++)
        {
            var (_, source, pool, slot) = Fields[i];
            int at = 8 + placed[i].ParseChildren()[0].Data.Length;
            Assert.Equal(source, placed[i].ReadMutf8String(at, out int used));
            Assert.Equal(new byte[] { pool, 0, slot, 0, 0, 0, 0, 0, 0, 0, slot, pool }, placed[i].Data[(at + used)..]);
        }
        static IEnumerable<byte[]> Declarations(List<TslvRecord> records) => records.SkipWhile(r => r.Tag != 111).TakeWhile(r => r.Tag != 112).Select(r => r.Data);
        Assert.Equal(Declarations(TslvReader.ReadAll(Payload(original))), Declarations(raw));
        Assert.Equal(StreamBytes(original, name: "QESession"), StreamBytes(current, name: "QESession"));
        using var rows = JsonDocument.Parse(Sample("StatementFields.json"));
        var print = await PrintedReport.RenderAsync(current, rows.RootElement);
        var page = PrintedReport.ReadPage(print.Pdf, 1);
        Assert.Equal(3, page.Count);
        Assert.Contains("81.25 12.34 417 81.25 Page 1 of 3", page.Text);
        Assert.Contains("93.50 12.34 417 174.75 Page 1 of 3", page.Text);
    }

    [Fact]
    public void RejectsMismatchedSourcesUnknownPoolsAndStaleFieldCounts()
    {
        var original = Sample("CustomerStatement.rpt");
        var report = ReportDocument.Open(original);
        var field = new NewControl("", 5, "Field", "ChosenField", new(0, 0, 1000, 240)) { BindingKind = "Parameter", Binding = "@Balance" };
        Assert.Throws<ArgumentException>(() => report.InsertControl(field));
        Assert.Throws<ArgumentException>(() => report.InsertControl(field with { BindingKind = "Unknown" }));
        Assert.Throws<ArgumentException>(() => report.InsertControl(field with { Kind = "Text", Binding = null }));
        Assert.Throws<ArgumentException>(() => report.InsertControl(field with { BindingKind = "Formula", Binding = "@Group #1 Order" }));
        var stale = ReportDocument.Open(ControlTests.CreateRangeSample()); // Its synthetic parameter is outside the declared count.
        Assert.DoesNotContain(stale.Layout.ReportFields, f => f.Kind == "Parameter");
        Assert.Contains(stale.Layout.ReportFields, f => f.Source == "Page Number");
    }

    [Fact]
    public void EmbeddedFieldUsesItsOwnDeclarationAndPreservesTheEnclosingReport()
    {
        var original = Sample("EmbeddedGroupDrawings.rpt");
        var report = ReportDocument.Open(original);
        var child = Assert.Single(report.Layout.Subreports);
        var field = new NewControl(child.Id, 0, "Field", "ChildPage", new(0, 0, 900, 240)) { BindingKind = "Special", Binding = "Page Number" };
        var saved = report.InsertControl(field);
        Assert.Equal(StreamBytes(original), StreamBytes(saved));
        var outer = ReportDocument.Open(saved).Layout;
        var reopenedChild = Assert.Single(outer.Subreports).Layout;
        Assert.Equal("Page Number", Assert.Single(reopenedChild.Sections[0].Objects, o => o.Name == "ChildPage").Binding);
        Assert.DoesNotContain(outer.Sections.SelectMany(s => s.Objects), o => o.Name == "ChildPage");
    }
}
