using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class PageCurrencySymbolTests
{
    private static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    private static readonly JsonElement Rows = JsonSerializer.SerializeToElement(
        new[] { 100.50m, 200.25m, 300.75m, 400m, 500m }.Select((amount, i) => new Dictionary<string, object>
        {
            ["customer.name"] = $"R{i + 1}", ["customer.account_code"] = $"A{i + 1}",
            ["customer.tier"] = ((char)('A' + i / 2)).ToString(), ["customer.credit_limit"] = amount
        }));

    private static int Section(ReportDocument doc, string name) =>
        doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase));

    private static byte[] Grouped(int breakAfter = 0, bool removeDetail = false)
    {
        var doc = ReportDocument.Open(Read("BasicSyntax.rpt"));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.tier", "Ascending")));
        LayoutObject Find(string name) => doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);
        var bytes = doc.DeleteControl(Find("GroupName1").Id);
        if (removeDetail)
        {
            doc = ReportDocument.Open(bytes);
            bytes = doc.DeleteControl(Find("DetCreditLimit").Id);
        }
        if (breakAfter == 0) return bytes;
        doc = ReportDocument.Open(bytes);
        return doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")),
            [new("NewPageAfter", Formula: $"{{customer.account_code}} = \"A{breakAfter}\"", Syntax: "Crystal")]));
    }

    private static byte[] AddAmount(byte[] source, string section, bool oneSymbol = true)
    {
        var doc = ReportDocument.Open(source);
        int band = Section(doc, section);
        bool formula = section == "Group footer";
        doc = ReportDocument.Open(doc.InsertControl(new("", band, "Field", "BandAmount", new ObjectBounds(3700, 20, 1400, 220))
        {
            BindingKind = formula ? "Formula" : null,
            Binding = formula ? "@BasicDoubleFn" : "customer.credit_limit"
        }));
        var field = doc.Layout.Sections[band].Objects.Single(o => o.Name == "BandAmount");
        return doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [
            new("SystemDefaults", "false"), new("CurrencySymbolType", "2"), new("CurrencySymbol", "$"),
            new("CurrencyPosition", "0"), new("OneCurrencySymbolPerPage", oneSymbol ? "true" : "false")
        ]));
    }

    private static async Task<string[]> Print(byte[] report, JsonElement rows)
    {
        var printed = await PrintedReport.RenderAsync(report, rows);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        return pdf.GetPages().Select(p => p.Text).ToArray();
    }

    // SP40 gh_p2mid and gf_p2mid, with and without the corresponding Details amount.
    [Theory]
    [InlineData("Group header", true)]
    [InlineData("Group header", false)]
    [InlineData("Group footer", true)]
    [InlineData("Group footer", false)]
    public async Task ADetailAtTheTopOfThePageUsesTheGroupSymbol(string section, bool removeDetail)
    {
        var pages = await Print(AddAmount(Grouped(1, removeDetail), section), Rows);
        Assert.Equal(2, pages.Length);
        Assert.Contains("R1", pages[0]);
        if (section == "Group header") Assert.Contains("$100.50", pages[0]);
        else Assert.DoesNotContain("$", pages[0]);
        Assert.Contains("R2", pages[1]);
        Assert.Contains(section == "Group header" ? "300.75" : "200.25", pages[1]);
        Assert.DoesNotContain("$", pages[1]);
    }

    [Fact]
    public async Task AGroupFooterAtTheTopOfTheNextPageKeepsItsSymbol()
    {
        var pages = await Print(AddAmount(Grouped(2), "Group footer"), Rows);
        Assert.Equal(2, pages.Length);
        Assert.DoesNotContain("$", pages[0]);
        Assert.Contains("$200.25", pages[1]);
        Assert.Equal(1, pages[1].Count(c => c == '$'));
    }

    [Theory]
    [InlineData("Report footer", true, 0)]
    [InlineData("Report footer", false, 1)]
    [InlineData("Group footer", false, 3)]
    public async Task OnlyTheStoredOptionRemovesASymbolAfterDetails(string section, bool oneSymbol, int symbols)
    {
        var report = section == "Report footer" ? Read("BasicSyntax.rpt") : Grouped();
        string page = Assert.Single(await Print(AddAmount(report, section, oneSymbol), Rows));
        Assert.Contains("500.00", page);
        Assert.Equal(symbols, page.Count(c => c == '$'));
    }

    // Recreate the numeric settings of the saved SP40 probes. The editor has no
    // Number tab for these placements. Only change the indicated format records.
    private static byte[] StoredSymbol(byte[] bytes, string source, bool oneSymbol, bool dormantOnly = false) =>
        NativeReportFixture.ReplaceContents(bytes, "", envelope =>
        {
            byte[] payload = ContentsCodec.Decode(envelope);
            void Set(int tag, int index, int field, string value)
            {
                var records = TslvReader.ReadAll(payload);
                var control = ControlRecord.Read(payload, records, "").Single(c => c.Reference == source);
                var record = control.FormatRecords(records).Where(r => r.Tag == tag).ElementAt(index);
                var block = FormatProperties.Block.Read(record, record.StreamOffset, 8 + record.Data.Length)!;
                var replacement = block.SetValue(block.Cells[field], value);
                payload = [.. payload.AsSpan(0, block.Offset), .. replacement, .. payload.AsSpan(block.Offset + block.StoredLength)];
            }
            Set(241, 0, 1, "0");
            for (int n = 0; n < 2; n++)
            {
                Set(249, n, 6, "2");
                Set(249, n, 7, oneSymbol && (!dormantOnly || n == 0) ? "1" : "0");
                Set(249, n, 8, "0");
                Set(249, n, 11, "$");
            }
            return ContentsCodec.Encode(payload, envelope);
        });

    // SP40 group_sum_only, group_sum_ctrl and group_sum_p2.
    [Theory]
    [InlineData(0, true, 0)]
    [InlineData(0, false, 3)]
    [InlineData(2, true, 1)]
    public async Task SubtotalsKeepTheAmountAndUseTheFirstPositionOnThePage(int after, bool oneSymbol, int symbols)
    {
        var doc = ReportDocument.Open(Grouped(after));
        var bytes = doc.InsertGroupSummary(new(Assert.Single(doc.Layout.Groups).Id, "customer.credit_limit", "Sum"));
        var pages = await Print(StoredSymbol(bytes, "Sum of customer.credit_limit", oneSymbol), Rows);
        Assert.Equal(after == 0 ? 1 : 2, pages.Length);
        Assert.Contains("700.75", pages[^1]);
        if (after > 0) Assert.Contains("$300.75", pages[1]);
        Assert.Equal(symbols, pages.Sum(p => p.Count(c => c == '$')));
    }

    [Fact]
    public async Task ARunningSumOnSeveralPagesChangesOnlyTheSymbols()
    {
        var report = Read("runningtotals/RtEval-placed.rpt");
        using var data = JsonDocument.Parse(Read("runningtotals/Rows60.json"));
        var rows = JsonSerializer.SerializeToElement(Enumerable.Range(0, 2)
            .SelectMany(_ => data.RootElement.GetProperty("rows").EnumerateArray()));
        var normal = await Print(StoredSymbol(report, "#EvEach", false), rows);
        var once = await Print(StoredSymbol(report, "#EvEach", true), rows);
        Assert.True(normal.Length >= 2);
        Assert.Equal(normal.Length, once.Length);
        for (int i = 0; i < normal.Length; i++)
        {
            Assert.Equal(1, once[i].Count(c => c == '$'));
            Assert.Equal(normal[i].Replace("$", ""), once[i].Replace("$", ""));
        }
    }

    [Fact]
    public async Task AFlagInTheUnusedCurrencyFormatCannotChangeANumberSum()
    {
        var report = Read("runningtotals/RtEval-placed.rpt");
        using var data = JsonDocument.Parse(Read("runningtotals/Rows16.json"));
        var normal = await Print(StoredSymbol(report, "#EvEach", false), data.RootElement);
        var dormant = await Print(StoredSymbol(report, "#EvEach", true, dormantOnly: true), data.RootElement);
        Assert.Equal(normal, dormant);
    }

    // SP40 RtEval-rt-flag. The first amount is 500.00, followed by 1,700.00.
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 16)]
    public async Task ARunningSumKeepsItsOwnSymbol(bool oneSymbol, int symbols)
    {
        var report = StoredSymbol(Read("runningtotals/RtEval-placed.rpt"), "#EvEach", oneSymbol);
        using var data = JsonDocument.Parse(Read("runningtotals/Rows16.json"));
        string page = Assert.Single(await Print(report, data.RootElement));
        Assert.Contains("$500.00", page);
        Assert.Contains("1,700.00", page);
        Assert.Equal(symbols, page.Count(c => c == '$'));
    }
}
