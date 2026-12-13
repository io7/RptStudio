using System.Text.Json;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class CrossTabColumnTests
{
    private static readonly byte[] Invoice = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));

    private static FormatTarget Target(ReportDocument doc)
    {
        var obj = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        return new("", obj.FormatIndex!.Value) { CrossTabExpert = true };
    }

    private static FormatProperty Column(ReportDocument doc) =>
        doc.InspectFormat(Target(doc)).Properties.Single(p => p.Key == "ColumnFields");

    private static byte[] Change(ReportDocument doc, string field, params PropertyEdit[] more) =>
        doc.SetObjectFormat(new(Target(doc), [new("ColumnFields", field), ..more]));

    [Fact]
    public void SelectAnExistingDateFieldWithoutChangingTheRowOrSummaries()
    {
        var doc = ReportDocument.Open(Invoice);
        var column = Column(doc);
        Assert.Equal("region.name", column.Value);
        Assert.Equal("choice", column.Input);
        Assert.Equal(new[] { "invoice.due_date", "region.name" }, column.Choices!.Select(o => o.Value).Order());
        Assert.Equal(Invoice, Change(doc, "region.name"));

        var bytes = Change(doc, "invoice.due_date");
        var reopened = ReportDocument.Open(bytes);
        Assert.Equal("invoice.due_date", Column(reopened).Value);
        CrossTabDefinition Grid(ReportDocument d) => d.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null).CrossTab!;
        var after = Grid(reopened);
        Assert.Equal(Grid(doc).Rows, after.Rows);
        Assert.Equal(Grid(doc).Measures, after.Measures);
        Assert.Equal(Grid(doc).Options, after.Options);
        Assert.True(Assert.Single(after.Columns).IsDate);
        Assert.Equal(bytes, Change(reopened, "invoice.due_date"));
        Assert.Equal("region.name", Column(ReportDocument.Open(Change(reopened, "region.name"))).Value);
    }

    [Fact]
    public async Task RegroupTheSameInvoicesByDayAcrossDatesAndRegions()
    {
        var bytes = Change(ReportDocument.Open(Invoice), "invoice.due_date");
        var doc = ReportDocument.Open(bytes);
        var obj = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        var rows = JsonSerializer.SerializeToElement(new
        {
            reportDate = "2026-03-01",
            rows = new[]
            {
                new { due_date = "2026-03-17", name = "East", amount_gross = 15, invoice_id = 1 },
                new { due_date = "2026-03-03", name = "West", amount_gross = 10, invoice_id = 2 },
                new { due_date = "2026-03-03", name = "East", amount_gross = 2, invoice_id = 3 }
            }
        });
        var preview = doc.PreviewCrossTab(obj.Id, rows.GetRawText(), 0);
        string[] days = [MachineFormats.Current.ShortDate(new DateTime(2026, 3, 3)),
            MachineFormats.Current.ShortDate(new DateTime(2026, 3, 17)), "Total"];
        Assert.Equal(days, preview.Headers.Skip(1));
        Assert.Equal(new[] { "Total", "12.00", "15.00", "27.00" }, preview.Rows[^1]);
        var printed = await PrintedReport.RenderAsync(bytes, rows);
        Assert.Empty(printed.Warnings);
        var page = PrintedReport.ReadPage(printed.Pdf, 1);
        Assert.Equal(1, page.Count);
        Assert.Contains(string.Join(" ", days), page.Text);
        Assert.Contains("Total 12.00 15.00 27.00", page.Text);
        Assert.DoesNotContain("East", page.Text);
    }

    [Fact]
    public void ApplyColumnCalculationAndStyleAsOneEdit()
    {
        var doc = ReportDocument.Open(Invoice);
        var saved = Change(doc, "invoice.due_date", new("SummaryOperation0", "Average"),
            new("ShowGrid", "false"), new("SuppressRowGrandTotals", "true"));
        var reopened = ReportDocument.Open(saved);
        Assert.Equal("invoice.due_date", Column(reopened).Value);
        var grid = reopened.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null).CrossTab!;
        Assert.Equal("Average", grid.Measures[0].Function);
        Assert.False(grid.Options.ShowGrid);
        Assert.False(grid.Options.RowGrandTotals);
        Assert.Equal("region.name", Column(doc).Value);
        Assert.Throws<ArgumentException>(() => Change(doc, "invoice.due_date", new PropertyEdit("ShowGrid", "invalid")));
    }

    [Fact]
    public void RejectDuplicateFormulaAndNonExpertChanges()
    {
        var doc = ReportDocument.Open(Invoice);
        var property = new PropertyEdit("ColumnFields", "invoice.due_date");
        Assert.Throws<ArgumentException>(() => Change(doc, "invoice.due_date", property));
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(Target(doc), [property with { Formula = "true" }])));
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(Target(doc) with { CrossTabExpert = false }, [property])));
        Assert.Equal(Invoice, Change(doc, "region.name"));
    }

    [Theory]
    [InlineData("region.name", "choice")]
    [InlineData("Sales area", "readonly")]
    public void PreserveACustomCaptionAndUpdateOnlyTheDefaultAlias(string alias, string input)
    {
        var file = NativeReportFixture.ReplaceContents(Invoice, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var band = TslvReader.ReadAll(payload).Last(r => r.Tag == 206);
            var header = band.ParseChildren().First(r => r.Tag == 204).ParseChildren().First(r => r.Tag == 203);
            byte[] body = [..header.Data[..27], ..NativeControlWriter.String(alias)];
            var inner = NativeControlWriter.Frame(204, NativeControlWriter.Frame(203, body));
            byte[] replacement = NativeControlWriter.Frame(206, [..inner, 0, 0]);
            return ContentsCodec.Encode([..payload[..band.StreamOffset], ..replacement,
                ..payload[(band.StreamOffset + 8 + band.Data.Length)..]], envelope);
        });
        var doc = ReportDocument.Open(file);
        Assert.Equal(input, Column(doc).Input);
        if (input == "readonly")
        {
            Assert.Throws<ArgumentException>(() => Change(doc, "invoice.due_date"));
            return;
        }
        var saved = Change(doc, "invoice.due_date");
        var before = TslvReader.ReadAll(NativeReportFixture.Payload(file));
        var after = TslvReader.ReadAll(NativeReportFixture.Payload(saved));
        Assert.Equal(before.Count, after.Count);
        var changed = before.Zip(after).Where(pair => !pair.First.Data.SequenceEqual(pair.Second.Data));
        Assert.Equal(new[] { 119, 121, 206, 229 }, changed.Select(pair => (int)pair.First.Tag));
        Assert.Equal("choice", Column(ReportDocument.Open(saved)).Input);
    }

    [Fact]
    public void TheNewColumnBelongsOnlyToTheChild()
    {
        var file = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(
            new("", 0, "Subreport", "Lines", new(0, 0, 9000, 1200)) { Report = Invoice, ReportName = "Lines.rpt" });
        var parent = ReportDocument.Open(file);
        var child = parent.Layout.Subreports.Single();
        var grid = child.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        var target = new FormatTarget(child.Id, grid.FormatIndex!.Value) { CrossTabExpert = true };
        var saved = parent.SetObjectFormat(new(target, [new("ColumnFields", "invoice.due_date")]));
        Assert.Equal(NativeReportFixture.StreamBytes(file), NativeReportFixture.StreamBytes(saved));
        var reopened = ReportDocument.Open(saved);
        Assert.Equal("invoice.due_date", reopened.InspectFormat(target).Properties.Single(p => p.Key == "ColumnFields").Value);
        var restored = reopened.SetObjectFormat(new(target, [new("ColumnFields", "region.name")]));
        Assert.Equal("region.name", ReportDocument.Open(restored).InspectFormat(target).Properties.Single(p => p.Key == "ColumnFields").Value);
    }

    [Theory]
    [InlineData("column slot")]
    [InlineData("column flags")]
    [InlineData("column alias")]
    [InlineData("group slot")]
    [InlineData("group name")]
    [InlineData("order slot")]
    [InlineData("order expression")]
    [InlineData("order label")]
    [InlineData("trailing extension")]
    public void UnknownBindingsAndCustomSettingsStayReadOnly(string variation)
    {
        var bytes = NativeReportFixture.ReplaceContents(Invoice, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(payload);
            var axis = records.Single(r => r.Tag == 229 && r.ReadMutf8String(0, out _) == "region.name");
            axis.ReadMutf8String(0, out int start);
            int after = axis.StreamOffset + 8 + start;
            var order = records.Single(r => r.Tag == 119 && r.ParseChildren().Any(c => c.Tag == 118 &&
                c.Data.AsSpan().IndexOf("if IsNull ({region.name})"u8) >= 0));
            var group = records.Where(r => r.Tag == 121).Last();
            var band = records.Where(r => r.Tag == 206).Last();
            if (variation == "trailing extension")
            {
                byte[] extended = NativeControlWriter.Frame(229, [..axis.Data, 0]);
                payload = [..payload[..axis.StreamOffset], ..extended, ..payload[(axis.StreamOffset + 8 + axis.Data.Length)..]];
            }
            else
            {
                int position = variation switch
                {
                    "column slot" => after + 2,
                    "column flags" => after + 3,
                    "column alias" => band.StreamOffset + 8 + band.Data.Length - 3,
                    "group slot" => after + 53,
                    "group name" => group.StreamOffset + 8 + group.Data.Length - 6,
                    "order slot" => after + 81,
                    "order expression" => order.StreamOffset + 8 + order.Data.Length - 30,
                    "order label" => after + 60,
                    _ => throw new InvalidOperationException()
                };
                payload[position] ^= 1;
            }
            return ContentsCodec.Encode(payload, envelope);
        });
        var doc = ReportDocument.Open(bytes);
        Assert.Equal("readonly", Column(doc).Input);
        Assert.Throws<ArgumentException>(() => Change(doc, "invoice.due_date"));
        var style = doc.SetObjectFormat(new(Target(doc), [new("ShowGrid", "false")]));
        Assert.Equal("readonly", Column(ReportDocument.Open(style)).Input);
    }

    [Theory]
    [InlineData("invoice.invoice_id")]
    [InlineData("invoice.amount_gross")]
    [InlineData("Invoice.Due_Date")]
    [InlineData("due_date")]
    [InlineData("customer.name")]
    [InlineData("@AgingBucket")]
    [InlineData("")]
    public void RejectUnknownOrIneligibleReferences(string source)
    {
        var doc = ReportDocument.Open(Invoice);
        Assert.Throws<ArgumentException>(() => Change(doc, source));
        Assert.Equal(Invoice, Change(doc, "region.name"));
    }
}
