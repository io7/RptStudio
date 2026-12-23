using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Xunit;

namespace RptStudio.Tests;

public sealed class AttachmentPageFooterTests
{
    // SP40's InvSub3 and InvGroupFooter repeat the page number and the parent's
    // field on every child page. These invented variants place the child in a
    // report footer and also exercise a page-dependent formula there.
    private static byte[] Design(bool formula, bool before, bool detailReport = false, bool grouped = false,
        bool groupBreakAfter = false)
    {
        static byte[] List(string table) => ReportDocument.CreateFromTable(table, [new("Code", TableColumnType.Text)]);
        var child = ReportDocument.Open(List("Parcel")).InsertControl(
            new("", 2, "Field", "ParcelId", new(0, 0, 2700, 220)) { Binding = "Parcel.Code" });
        if (grouped)
        {
            var groupedChild = ReportDocument.Open(ReportDocument.Open(child).InsertGroup(new("", "Parcel.Code", "Ascending")));
            int header = groupedChild.Layout.Sections.ToList().FindIndex(s => s.Name == "Group header 0");
            child = groupedChild.SetObjectFormat(new(new("", Section: header), [new("NewPageBefore", "true")]));
            if (groupBreakAfter)
            {
                int footer = groupedChild.Layout.Sections.ToList().FindIndex(s => s.Name == "Group footer 0");
                child = ReportDocument.Open(child).SetObjectFormat(new(new("", Section: footer), [new("NewPageAfter", "true")]));
            }
        }
        var doc = ReportDocument.Open(List("Dispatch"));
        void Add(NewControl control) => doc = ReportDocument.Open(doc.InsertControl(control));
        if (detailReport)
            Add(new("", 2, "Subreport", "First", new(0, 0, 9000, 240)) { Report = child, ReportName = "First" });
        else
            Add(new("", 2, "Field", "Ticket", new(0, 0, 2400, 220)) { Binding = "Dispatch.Code" });
        Add(new("", 3, "Subreport", "Parcels", new(0, 0, 9000, 240)) { Report = child, ReportName = "Parcels" });
        Add(new("", 4, "Text", "FooterLabel", new(0, 0, 1500, 220), "DispatchDesk"));
        Add(new("", 4, "Field", "Sheet", new(2000, 0, 2000, 220)) { BindingKind = "Special", Binding = "Page N of M" });
        if (formula)
        {
            doc = ReportDocument.Open(doc.SetScript(new("", "Legend", "Crystal", "String",
                "If PageNumber > 1 Then 'Appendix' + {Dispatch.Code} Else 'Cover' + {Dispatch.Code}")));
            Add(new("", 4, "Field", "LegendText", new(4300, 0, 3000, 220)) { BindingKind = "Formula", Binding = "@Legend" });
        }
        else
            Add(new("", 4, "Field", "TicketNumber", new(4300, 0, 3000, 220)) { Binding = "Dispatch.Code" });
        return doc.SetObjectFormat(new(new("", Section: 3), [new("NewPageBefore", before ? "true" : "false")]));
    }

    [Theory]
    [InlineData("CBA")]
    [InlineData("CACBBA")]
    [InlineData("BBB")]
    public async Task ChildBreaksFollowPrintedGroupsEvenWhenInputOrderDiffers(string input)
    {
        var report = Design(true, true, grouped: true);
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new { Code = "Ash" } },
            subreports = new { Parcels = input.Select(code => new { Code = "Carton" + code }) }
        });
        var pages = await Print(report, data);
        Assert.Contains("CoverAsh", pages[0]);
        Assert.DoesNotContain("Carton", pages[0]);
        Assert.All(pages.Skip(1), page => Assert.Contains("AppendixAsh", page));
        // The inserted group adds a heading with the same code as the details.
        var groups = input.GroupBy(code => code).OrderBy(group => group.Key).ToArray();
        Assert.Equal(groups.Length + 1, pages.Length);
        for (int i = 0; i < groups.Length; i++)
        {
            var codes = Regex.Matches(pages[i + 1], "Carton([ABC])").Select(m => m.Groups[1].Value);
            Assert.Equal(Enumerable.Repeat(groups[i].Key.ToString(), groups[i].Count() + 1), codes);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task NewPageBeforeAChildGroupDoesNotAddAPageAfterTheLastGroup(int count)
    {
        var report = Design(true, true, grouped: true);
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new { Code = "Ash" } },
            subreports = new { Parcels = Enumerable.Range(1, count).Select(i => new { Code = "Carton" + i }) }
        });
        var pages = await Print(report, data);
        Assert.Equal(count + 1, pages.Length);
        Assert.Contains("CoverAsh", pages[0]);
        for (int i = 1; i <= count; i++)
        {
            Assert.Contains($"Carton{i}", pages[i]);
            Assert.Contains("AppendixAsh", pages[i]);
        }
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    public async Task FooterPrintsOnEachSheetAndNeverAlone(bool formula, bool before, bool detailReport)
    {
        byte[] report = Design(formula, before, detailReport);
        var children = new Dictionary<string, object> { ["Parcels"] = new[] { new { Code = "Parcel01" } } };
        if (detailReport) children["First"] = new[] { new { Code = "Start" } };
        var data = JsonSerializer.SerializeToElement(new { rows = new[] { new { Code = "Oak" } }, subreports = children });
        var pages = await Print(report, data);
        Assert.Equal(before ? 2 : 1, pages.Length);
        Assert.Contains(detailReport ? "Start" : "Oak", pages[0]);
        Assert.Contains("Parcel01", pages[^1]);
        for (int i = 0; i < pages.Length; i++)
            Assert.Contains(formula ? (i == 0 ? "CoverOak" : "AppendixOak") : "Oak", pages[i]);
    }

    // 78 rows end on page 4 with room for the child's two blank 30 pt report footers. With 79 to 81
    // rows those footers do not fit and take a page of their own, which no reference print covers.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(78)]
    public async Task KeepThePageFooterBoundToTheLastParentAcrossAChildList(int count)
    {
        byte[] report = Design(true, true);
        var input = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new { Code = "Elm" }, new { Code = "Bay" } },
            subreports = new { Parcels = Enumerable.Range(1, count).Select(i => new { Code = $"Box{i:000}" }) }
        });
        var pages = await Print(report, input);
        Assert.Contains("Elm", pages[0]);
        Assert.Contains("Bay", pages[0]);
        Assert.Contains("CoverBay", pages[0]);
        Assert.DoesNotContain("Box", pages[0]);
        // The stored report footer still requests a new page for an empty list.
        Assert.True(pages.Length >= 2);
        foreach (string page in pages.Skip(1))
        {
            Assert.Contains("AppendixBay", page);
            if (count > 0) Assert.Contains("Box", page);
        }
        Assert.Equal(Enumerable.Range(1, count).Select(i => $"Box{i:000}"),
            Regex.Matches(string.Join("\n", pages), @"Box\d{3}").Select(m => m.Value));
    }

    [Fact]
    public async Task ChildStartsEachGroupOnItsOwnPageInPrintOrder()
    {
        byte[] report = Design(true, true, grouped: true);
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new { Code = "Spruce" } },
            subreports = new { Parcels = new[] { "Maple", "Fir", "Maple", "Beech", "Fir" }.Select(code => new { Code = code }) }
        });
        var pages = await Print(report, data);
        Assert.Equal(4, pages.Length);
        // One group heading followed by every member, including duplicates.
        Assert.Equal(2, Regex.Matches(pages[1], "Beech").Count);
        Assert.Equal(3, Regex.Matches(pages[2], "Fir").Count);
        Assert.Equal(3, Regex.Matches(pages[3], "Maple").Count);
    }

    [Fact]
    public async Task ExplicitChildGroupFooterBreakStillStartsANewPage()
    {
        byte[] report = Design(true, true, grouped: true, groupBreakAfter: true);
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new { Code = "Pine" } },
            subreports = new { Parcels = new[] { new { Code = "Carton" } } }
        });
        var pages = await Print(report, data);
        Assert.Equal(3, pages.Length);
        Assert.Contains("Carton", pages[1]);
        Assert.DoesNotContain("Carton", pages[2]);
        Assert.Contains("AppendixPine", pages[2]);
    }

    private static async Task<string[]> Print(byte[] report, JsonElement data)
    {
        var printed = await PrintedReport.RenderAsync(report, data);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        var pages = pdf.GetPages().Select(p => ContentOrderTextExtractor.GetText(p)).ToArray();
        for (int i = 0; i < pages.Length; i++)
        {
            Assert.Single(Regex.Matches(pages[i], "DispatchDesk"));
            Assert.Contains($"Page {i + 1} of {pages.Length}", pages[i]);
        }
        return pages;
    }
}
