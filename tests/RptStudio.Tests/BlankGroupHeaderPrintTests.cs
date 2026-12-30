using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

public sealed class BlankGroupHeaderPrintTests
{
    // SP40 leaves 15 points before the details in each group, even when its first detail is suppressed.
    [Fact]
    public async Task EmptyGroupHeaderKeepsItsHeightWithSuppressBlankSection()
    {
        var doc = Open(New.InsertGroup(new("", "Crew.Low", "Ascending", "Crew.Units")));
        int GroupSection(string prefix) => doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith(prefix, StringComparison.Ordinal));
        int header = GroupSection("Group header"), footer = GroupSection("Group footer");
        foreach (int index in new[] { header, footer })
        {
            doc = Open(doc.DeleteControl(Assert.Single(doc.Layout.Sections[index].Objects).Id));
            Assert.Empty(doc.Layout.Sections[index].Objects);
            Assert.Equal(300, doc.Layout.Sections[index].HeightTwips);
        }
        doc = Open(doc.SetObjectFormat(new(new("", Section: footer), [new("NewPageAfter", "true")])));
        doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")),
            [new("SectionSuppress", Formula: "{Crew.Key} = \"K2\"", Syntax: "Crystal")])));
        var rows = Rows().Take(5).ToArray();
        for (int i = 0; i < rows.Length; i++) rows[i]["Crew.Low"] = i / 2;

        var visible = await Positions(null, "SectionSuppress");
        var suppressBlank = await Positions("SuppressBlankSection", "SuppressBlankSection");
        var hidden = await Positions("SectionSuppress", "SectionSuppress");
        Assert.Equal(visible, suppressBlank);
        for (int i = 0; i < hidden.Length; i++) Assert.Equal(15, hidden[i] - visible[i], 2);

        async Task<double[]> Positions(string? headerSetting, string footerSetting)
        {
            byte[] file = doc.SetObjectFormat(new(new("", Section: footer), [new(footerSetting, "true")]));
            if (headerSetting != null)
                file = Open(file).SetObjectFormat(new(new("", Section: header), [new(headerSetting, "true")]));
            var print = await PrintedReport.RenderAsync(file, Data(rows: rows));
            Assert.Empty(print.Warnings);
            using var pdf = PdfDocument.Open(print.Pdf);
            var marks = pdf.GetPages().SelectMany(p => p.GetWords().Where(w => w.Text.StartsWith('K'))
                .Select(w => (p.Number, w.Text, Y: w.Letters[0].StartBaseLine.Y))).ToArray();
            Assert.Equal([(1, "K0"), (1, "K1"), (2, "K3"), (3, "K4")], marks.Select(m => (m.Number, m.Text)));
            return marks.Select(m => m.Y).ToArray();
        }
    }
}
