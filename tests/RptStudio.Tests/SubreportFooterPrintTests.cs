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

public sealed class SubreportFooterPrintTests
{
    // SP40, review-139-5264b2a/sap-parity/sap/head-det600-rftext.pdf: the two captions
    // start 30 pt apart. ParentB follows Kid10 by 72 pt (12 pt of detail and two 30 pt
    // footers), also with both footers empty in head-det600.pdf.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FormerPageFooterPrintsAfterTheChildReportFooter(bool labelFirst)
    {
        var parent = Rows();
        var child = Rows();
        var first = new Section { Type = SectionType.ReportFooter, HeightTwips = 600 };
        var second = new Section { Type = SectionType.ReportFooter, HeightTwips = 600, NewPageAfter = true };
        if (labelFirst) first.Objects.Add(Caption("ParcelEnd"));
        second.Objects.Add(Caption("PackingEnd"));
        child.Sections.AddRange([first, second]);
        parent.Sections[0].HeightTwips = 900;
        parent.Sections[0].Objects.Add(new SubreportObject
        {
            Name = "Parcels", SubreportName = "Parcels", Report = child, Bounds = new(0, 300, 8000, 600)
        });
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new { Item = "Alder" }, new { Item = "Birch" } },
            subreports = new { Parcels = new[] { new { Item = "Box" }, new { Item = "Crate" } } }
        });
        var print = await ModelPrinter.RenderAsync(parent, PrintData.Read(data, parent), new HashSet<string>());
        Assert.Empty(print.Warnings);
        Assert.Equal(labelFirst ? 1 : 0, first.Objects.Count);
        Assert.Single(second.Objects);
        using var pdf = PdfDocument.Open(print.Pdf);
        var words = Assert.Single(pdf.GetPages()).GetWords().ToList();
        double[] Positions(string text) => words.Where(w => w.Text == text).Select(w => -w.Letters[0].StartBaseLine.Y).Order().ToArray();
        var ends = Positions("PackingEnd");
        Assert.Equal(2, ends.Length);
        var last = Positions("Crate");
        Assert.Equal(2, last.Length);
        Assert.Equal(72, Assert.Single(Positions("Birch")) - last[0], 1);
        var labels = Positions("ParcelEnd");
        Assert.Equal(labelFirst ? 2 : 0, labels.Length);
        for (int i = 0; i < ends.Length; i++)
        {
            Assert.Equal(42, ends[i] - last[i], 1);
            if (labelFirst) Assert.Equal(30, ends[i] - labels[i], 1);
        }
    }

    private static TextObject Caption(string name) => new() { Name = name, Text = name, Bounds = new(0, 0, 2880, 240) };

    private static ReportDefinition Rows()
    {
        using var input = new MemoryStream(ReportDocument.CreateBlank());
        var report = RptParser.Parse(input).Report!;
        report.DataSources.Add(new DataSource
        {
            Name = "Stock", Tables = [new() { Name = "Stock", Columns = [new() { Name = "Item", DataType = "String" }] }]
        });
        report.Fields.Add(new DatabaseField { Name = "Item", TableName = "Stock", ColumnName = "Item", DataType = "String" });
        report.Sections.Clear();
        report.Sections.Add(new Section
        {
            Type = SectionType.Details, HeightTwips = 240,
            Objects = [new FieldObject { Name = "ItemField", FieldName = "Item", Bounds = new(0, 0, 2000, 240) }]
        });
        return report;
    }
}
