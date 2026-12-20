using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Core.Legacy85;
using RptStudio.Printing;
using RptStudio.Tests.Legacy85;
using Xunit;

namespace RptStudio.Tests;

public sealed class PrintedSeparatorTests
{
    private static readonly JsonElement Rows = JsonSerializer.SerializeToElement(new[]
    {
        new { Team = "East", Amount = 1234.56m },
        new { Team = "East", Amount = -2345.67m }
    });

    private static byte[] Orders()
    {
        var doc = ReportDocument.Open(ReportDocument.CreateFromTable("Orders", [
            new("Team", TableColumnType.Text), new("Amount", TableColumnType.Number)]));
        return doc.InsertControl(new("", 2, "Field", "Amount", new(0, 0, 2400, 260)) { Binding = "Orders.Amount" });
    }

    [Theory]
    [InlineData(".", ",", true, "1.234,56", "-2.345,67")]
    [InlineData(" ", ",", true, "1 234,56", "-2 345,67")]
    [InlineData(" ", ".", true, "1 234.56", "-2 345.67")]
    [InlineData(".", ",", false, "1234,56", "-2345,67")]
    [InlineData(" ", ".", false, "1234.56", "-2345.67")]
    public async Task PrintedAmountsUseTheSavedFieldSeparators(string thousands, string decimals,
        bool group, string positive, string negative)
    {
        var doc = ReportDocument.Open(Orders());
        var amount = Assert.Single(doc.Layout.Sections[2].Objects);
        var target = new FormatTarget("", amount.FormatIndex!.Value);
        var saved = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"), new("Negative", "1"), new("LeadingZero", "true"),
            new("DecimalPlaces", "2"), new("Rounding", "9"), new("CurrencySymbolType", "0"),
            new("Thousands", group ? "true" : "false"), new("ThousandsSymbol", thousands), new("DecimalSymbol", decimals)
        ]));
        var reopened = ReportDocument.Open(saved);
        var settings = reopened.InspectFormat(target).Properties;
        Assert.Equal(decimals, settings.Single(p => p.Key == "DecimalSymbol").Value);
        Assert.Equal(thousands, settings.Single(p => p.Key == "ThousandsSymbol").Value);
        var print = await PrintedReport.RenderAsync(saved, Rows);
        Assert.Empty(print.Warnings);
        var text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Contains(positive, text);
        Assert.Contains(negative, text.Replace('−', '-'));
        Assert.Equal(positive, Assert.Single(reopened.PreviewRow("", Rows[0].GetRawText()).Sections[2].Objects).Text?.Trim());
    }

    [Theory]
    [InlineData(false, "1,234.56 1.234,56")]
    [InlineData(true, "1.234,56 1,234.56")]
    public async Task FormulaAndDatabaseFieldsKeepIndependentFormatsOnTheSameRow(bool commaFirst, string expected)
    {
        var doc = ReportDocument.Open(Orders());
        doc = ReportDocument.Open(doc.SetScript(new("", "Copy", "Crystal", "Number", "{Orders.Amount}")));
        doc = ReportDocument.Open(doc.InsertControl(new("", 2, "Field", "CopyAmount", new(3600, 0, 2400, 260))
            { BindingKind = "Formula", Binding = "@Copy" }));
        foreach (var field in doc.Layout.Sections[2].Objects)
        {
            bool comma = field.Binding == "Orders.Amount" ? commaFirst : !commaFirst;
            doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [
                new("SystemDefaults", "false"), new("Negative", "1"), new("CurrencySymbolType", "0"),
                new("DecimalPlaces", "2"), new("Rounding", "9"), new("Thousands", "true"),
                new("ThousandsSymbol", comma ? "." : ","), new("DecimalSymbol", comma ? "," : ".")
            ])));
        }
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), Rows);
        Assert.Empty(print.Warnings);
        Assert.Contains(expected, PrintedReport.ReadPage(print.Pdf, 1).Text);
    }

    [Fact]
    public async Task SystemDefaultsIgnoreDormantSeparators()
    {
        var doc = ReportDocument.Open(Orders());
        var target = new FormatTarget("", Assert.Single(doc.Layout.Sections[2].Objects).FormatIndex!.Value);
        var custom = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"), new("DecimalPlaces", "2"), new("Rounding", "9"),
            new("Thousands", "true"), new("ThousandsSymbol", "'"), new("DecimalSymbol", ":")
        ]));
        var explicitPrint = await PrintedReport.RenderAsync(custom, Rows);
        Assert.Contains("1'234:56", PrintedReport.ReadPage(explicitPrint.Pdf, 1).Text);
        var reset = ReportDocument.Open(custom).SetObjectFormat(new(target, [new("SystemDefaults", "true")]));
        var print = await PrintedReport.RenderAsync(reset, Rows);
        var text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.DoesNotContain("'", text);
        Assert.Matches(@"234[.,]56", text);
    }

    // Summaries have no Number tab in the editor. Set the stored number format directly.
    private static byte[] FormatSum(byte[] bytes, bool currency = false) =>
        NativeReportFixture.ReplaceContents(bytes, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            void Set(int tag, int column, string value)
            {
                var records = TslvReader.ReadAll(payload);
                var summary = ControlRecord.Read(payload, records, "").Single(c => c.SummarySlot != null || c.RunningTotalSlot != null);
                var formats = summary.FormatRecords(records).Where(r => r.Tag == tag);
                var record = tag == 249 ? NumberDisplay.Select(formats, 6)! : formats.Single();
                var block = FormatProperties.Block.Read(record, record.StreamOffset, 8 + record.Data.Length)!;
                var replacement = block.SetValue(block.Cells[column], value);
                payload = [.. payload.AsSpan(0, block.Offset), .. replacement, .. payload.AsSpan(block.Offset + block.StoredLength)];
            }
            Set(241, 1, "0");
            Set(249, 2, "1");
            Set(249, 4, "2");
            Set(249, 5, "9");
            if (currency)
            {
                Set(249, 6, "2");
                Set(249, 7, "1");
                Set(249, 8, "0");
                Set(249, 11, "$");
            }
            Set(249, 9, ".");
            Set(249, 10, ",");
            return ContentsCodec.Encode(payload, envelope);
        });

    [Fact]
    public async Task TheGroupSumUsesItsOwnSeparatorSettings()
    {
        var grouped = ReportDocument.Open(Orders()).InsertGroup(new("", "Orders.Team", "Ascending", "Orders.Amount"));
        var print = await PrintedReport.RenderAsync(FormatSum(grouped), Rows);
        Assert.Empty(print.Warnings);
        var text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Contains("1,234.56", text);
        Assert.Contains("-1.111,11", text);
    }

    [Fact]
    public async Task ARunningSumUsesItsOwnSeparatorsOnEachRow()
    {
        var doc = ReportDocument.Open(Orders());
        doc = ReportDocument.Open(doc.InsertRunningTotal(new("", "Balance", "Orders.Amount", "Sum")));
        var report = doc.InsertControl(new("", 2, "Field", "RunningAmount", new(3600, 0, 2400, 260))
            { Binding = "#Balance", BindingKind = "Running total" });
        var print = await PrintedReport.RenderAsync(FormatSum(report), Rows);
        Assert.Empty(print.Warnings);
        var text = PrintedReport.ReadPage(print.Pdf, 1).Text.Replace('−', '-');
        Assert.Contains("1,234.56 1.234,56", text);
        Assert.Contains("-2,345.67 -1.111,11", text);
    }

    [Fact]
    public async Task AReportFooterSumOverAFormulaRetainsItsCurrencySymbol()
    {
        var archive = new LegacyArchiveWriter { SumGross = true }.Report();
        var report = LegacyConverter.Convert(archive, LegacyConvertMode.Upgrade).Bytes;
        var rows = JsonSerializer.SerializeToElement(new[] { new { Customer = 1, Amount = 1000.20m } });
        var print = await PrintedReport.RenderAsync(FormatSum(report, currency: true), rows);
        Assert.Empty(print.Warnings);
        Assert.Contains("$1.250,25", PrintedReport.ReadPage(print.Pdf, 1).Text);
    }
}
