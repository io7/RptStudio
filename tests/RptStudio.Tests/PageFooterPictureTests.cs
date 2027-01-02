using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;

namespace RptStudio.Tests;

// A database picture in the page footer follows the rule of a field there: each page shows the record of
// the last section on it. There is no Crystal print of a picture at these breaks to compare with.
// Every record has a picture in a color of its own, so the color on the page names the record.
public sealed class PageFooterPictureTests
{
    private const string Label = "FootLabel", Band = "Page footer", NoPicture = "no picture";

    // In twips. The label stands to the right of the picture, and its baseline is inside the height of the picture.
    private const int PictureLeft = 200, PictureWidth = 720, PictureHeight = 480, LabelLeft = 1400;

    // Nothing here depends on a break. When this fails, the cause is the report or the reading of the page.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReportOnOnePageShowsThePictureOfItsLastRecord(bool field) =>
        Assert.Equal([new Foot("1-9", Text(field, 9), "Row09")], await Feet(Report(field), Rows()));

    [Theory]
    [InlineData("NewPageAfter", 4, false)]
    [InlineData("NewPageAfter", 4, true)]
    [InlineData("NewPageBefore", 5, false)]
    [InlineData("NewPageBefore", 5, true)]
    public async Task EachPageShowsThePictureOfItsLastRecord(string property, int row, bool field) =>
        Assert.Equal([new Foot("1-4", Text(field, 4), "Row04"), new Foot("5-9", Text(field, 9), "Row09")],
            await Feet(Break(Report(field), property, row), Rows()));

    [Theory]
    [InlineData(4, "", " Page 2 of 2")]
    [InlineData(9, " Page 1 of 2", "")]
    public async Task ThePageCountAndPictureUseTheSameRecord(int hide, string first, string second)
    {
        byte[] report = Report(true);
        int band = Section(report, Band);
        report = ReportDocument.Open(report).InsertControl(new("", band, "Field", "Pages", new(7600, 120, 2000, 240))
            { BindingKind = "Special", Binding = "Page N of M" });
        var doc = ReportDocument.Open(report);
        var counter = doc.Layout.Sections[band].Objects.Single(o => o.Name == "Pages");
        report = doc.SetObjectFormat(new(new FormatTarget("", counter.FormatIndex!.Value),
            [new PropertyEdit("Suppress", Formula: $"{{product.name}} = \"Row{hide:D2}\"", Syntax: "Crystal")]));
        Assert.Equal([new Foot("1-4", Text(true, 4) + first, "Row04"), new Foot("5-9", Text(true, 9) + second, "Row09")],
            await Feet(Break(report, "NewPageAfter", 4), Rows()));
    }

    // A picture may be the background of a text label. Finding the letters in the
    // PDF is not enough if the image was painted on top of them.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePictureStaysBehindTheLabel(bool forced)
    {
        byte[] report = Report(true);
        report = ReportDocument.Open(report).InsertControl(new("", Section(report, Band), "Text", "Over", new(PictureLeft + 20, 70, 620, 300), "INK"));
        if (forced) report = Break(report, "NewPageAfter", 4);
        var printed = await PrintedReport.RenderAsync(report, Rows(count: forced ? 9 : 54));
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.True(pdf.NumberOfPages >= 2);
        foreach (var page in pdf.GetPages())
        {
            var word = Assert.Single(page.GetWords(), w => w.Text == "INK").BoundingBox;
            Assert.Contains(page.GetImages(), i => i.BoundingBox.Left <= word.Left && i.BoundingBox.Right >= word.Right &&
                i.BoundingBox.Bottom <= word.Bottom && i.BoundingBox.Top >= word.Top);
            using var drawn = SKBitmap.Decode(PrintedReport.ReadPage(printed.Pdf, page.Number).Image);
            double scale = drawn.Width / page.Width;
            int ink = 0;
            for (int y = (int)((page.Height - word.Top) * scale); y < (page.Height - word.Bottom) * scale; y++)
                for (int x = (int)(word.Left * scale); x < word.Right * scale; x++)
                    if (drawn.GetPixel(x, y) is { Red: < 80, Green: < 80, Blue: < 80 }) ink++;
            Assert.True(ink > 4, $"The label is covered on page {page.Number}.");
        }
    }

    // The text still prints for a record without a picture, and no other record lends it one.
    [Theory]
    [InlineData(4, NoPicture, "Row09")]
    [InlineData(9, "Row04", NoPicture)]
    // The record after the break is not on the first page.
    [InlineData(5, "Row04", "Row09")]
    public async Task ARecordWithoutAPictureLeavesItsPlaceEmpty(int without, string first, string second) =>
        Assert.Equal([new Foot("1-4", Text(true, 4), first), new Foot("5-9", Text(true, 9), second)],
            await Feet(Break(Report(field: true), "NewPageAfter", 4), Rows(without)));

    [Fact]
    public async Task AThirdPageCanSupplyThePicturePositionWhenTheSecondHasNone()
    {
        byte[] report = Report(true);
        var edits = new[] { new PropertyEdit("NewPageAfter", Formula: "{product.name} = \"Row03\" Or {product.name} = \"Row06\"", Syntax: "Crystal") };
        report = ReportDocument.Open(report).SetObjectFormat(new(new FormatTarget("", Section: Section(report, "Details")), edits));
        Assert.Equal([new Foot("1-3", Text(true, 3), "Row03"), new Foot("4-6", Text(true, 6), NoPicture),
            new Foot("7-9", Text(true, 9), "Row09")], await Feet(report, Rows(6)));
    }

    [Theory]
    [InlineData(null, "Row01")]
    [InlineData(1, NoPicture)]
    public async Task AReportHeaderOnAPageOfItsOwnTakesTheFirstPicture(int? without, string picture)
    {
        byte[] report = Report(true);
        int band = Section(report, "Report header");
        report = ReportDocument.Open(report).InsertControl(new("", band, "Text", "Cover", new(0, 0, 3000, 200), "Cover"));
        report = ReportDocument.Open(report).SetObjectFormat(new(new FormatTarget("", Section: band),
            [new PropertyEdit("NewPageAfter", "true")]));
        Assert.Equal([new Foot("", Text(true, 1), picture), new Foot("1-9", Text(true, 9), "Row09")],
            await Feet(report, Rows(without)));
    }

    // The catalog's innermost group is on the class name. Rows 1 to 4 are in one class and 5 to 9 in the next.
    [Theory]
    [InlineData("Group footer 2", "NewPageAfter", "Not OnLastRecord", false)]
    [InlineData("Group footer 2", "NewPageAfter", "Not OnLastRecord", true)]
    [InlineData("Group header 2", "NewPageBefore", "Not OnFirstRecord", false)]
    [InlineData("Group header 2", "NewPageBefore", "Not OnFirstRecord", true)]
    // A missing picture on either side of the break stays missing, and no other record lends it one.
    [InlineData("Group footer 2", "NewPageAfter", "Not OnLastRecord", true, 4)]
    [InlineData("Group header 2", "NewPageBefore", "Not OnFirstRecord", true, 5)]
    public async Task EachGroupPageShowsTheTextAndPictureOfItsLastRecord(string section, string property, string formula, bool field, int? without = null)
    {
        byte[] report = Report(field);
        Assert.Equal("cat_class.name", ReportDocument.Open(report).Layout.Groups[2].Field);
        // A group area with several sections adds a letter to their names.
        int band = ReportDocument.Open(report).Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith(section, StringComparison.Ordinal));
        report = ReportDocument.Open(report).SetObjectFormat(new(new FormatTarget("", Section: band),
            [new PropertyEdit(property, Formula: formula, Syntax: "Crystal")]));
        Assert.Equal([new Foot("1-4", Text(field, 4), without == 4 ? NoPicture : "Row04"), new Foot("5-9", Text(field, 9), "Row09")],
            await Feet(report, Rows(without, firstClass: 4)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFullPageShowsTheLastPictureOnThatPage(bool field)
    {
        const int count = 54;
        byte[] report = Report(field);
        var pages = await Feet(report, Rows(count: count));
        Assert.True(pages.Length > 1);
        int next = 1;
        foreach (var foot in pages)
        {
            int last = int.Parse(foot.Records.Split('-')[1], System.Globalization.CultureInfo.InvariantCulture);
            Assert.InRange(last, next, count);
            Assert.Equal(new Foot($"{next}-{last}", Text(field, last), Names[last - 1]), foot);
            next = last + 1;
        }
        Assert.Equal(count + 1, next);

        // A missing picture on either side of the page boundary must not leak the other record's picture.
        int boundary = int.Parse(pages[0].Records.Split('-')[1], System.Globalization.CultureInfo.InvariantCulture);
        var missing = await Feet(report, Rows(boundary, count));
        Assert.Equal(pages[0] with { Picture = NoPicture }, missing[0]);
        var following = await Feet(report, Rows(boundary + 1, count));
        Assert.Equal(pages[0], following[0]);
    }

    // Records 7 to 9 print no section at all, so the last page ends with record 6. Its picture and its text both
    // have to show that record. This is RptStudio's rule for the last section, without a Crystal print to compare with.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task HiddenRecordsAtTheEndLeaveTheFooterOnTheLastPrintedRecord(bool breaks, bool field)
    {
        byte[] report = HideDetails(Report(field), 7, 8, 9);
        Foot[] expected = [new("1-6", Text(field, 6), "Row06")];
        if (breaks)
        {
            report = Break(report, "NewPageAfter", 3);
            expected = [new("1-3", Text(field, 3), "Row03"), new("4-6", Text(field, 6), "Row06")];
        }
        Assert.Equal(expected, await Feet(report, Rows()));
    }

    [Theory]
    // The last printed record has no picture, and the hidden ones do not lend it theirs.
    [InlineData(6, false, NoPicture)]
    [InlineData(6, true, NoPicture)]
    // A hidden record without a picture does not take away that of the last printed record.
    [InlineData(9, false, "Row06")]
    [InlineData(9, true, "Row06")]
    public async Task AMissingPictureCountsOnlyForTheLastPrintedRecord(int without, bool breaks, string last)
    {
        byte[] report = HideDetails(Report(field: true), 7, 8, 9);
        Foot[] expected = [new("1-6", Text(true, 6), last)];
        if (breaks)
        {
            report = Break(report, "NewPageAfter", 3);
            expected = [new("1-3", Text(true, 3), "Row03"), new("4-6", Text(true, 6), last)];
        }
        Assert.Equal(expected, await Feet(report, Rows(without)));
    }

    // The control: the same report with record 9 printed, after hidden records or after none.
    [Theory]
    [InlineData(false, null, "Row09")]
    [InlineData(true, null, "Row09")]
    [InlineData(true, 8, "Row09")]
    [InlineData(true, 9, NoPicture)]
    public async Task APrintedLastRecordKeepsTheFooterWithTheSameSectionsSuppressed(bool hidden, int? without, string last) =>
        Assert.Equal([new Foot("1-9", Text(true, 9), last)],
            await Feet(HideDetails(Report(field: true), hidden ? [7, 8] : []), Rows(without)));

    // Hides the details of these records. The group and report footers go in every case, because they
    // would print the last record of the report below the details.
    private static byte[] HideDetails(byte[] report, params int[] records)
    {
        static bool Closes(LayoutSection section) => section.Name == "Report footer" || section.Name.StartsWith("Group footer", StringComparison.Ordinal);
        int count = ReportDocument.Open(report).Layout.Sections.Count;
        for (int i = 0; i < count; i++)
            if (Closes(ReportDocument.Open(report).Layout.Sections[i]))
                report = ReportDocument.Open(report).SetObjectFormat(new(new FormatTarget("", Section: i), [new PropertyEdit("SectionSuppress", "true")]));
        var closing = ReportDocument.Open(report).Layout.Sections.Where(Closes).ToArray();
        Assert.NotEmpty(closing);
        Assert.All(closing, section => Assert.True(section.Suppressed, section.Name));
        if (records.Length == 0) return report;
        string formula = string.Join(" Or ", records.Select(row => $"{{product.name}} = \"{Names[row - 1]}\""));
        return ReportDocument.Open(report).SetObjectFormat(new(new FormatTarget("", Section: Section(report, "Details")),
            [new PropertyEdit("SectionSuppress", Formula: formula, Syntax: "Crystal")]));
    }

    // The records in the body of a page, the text in its footer, and the record that the picture there belongs to.
    private sealed record Foot(string Records, string Text, string Picture);

    private static string Text(bool field, int row) => field ? $"{Label} {Names[row - 1]}" : Label;

    private static async Task<Foot[]> Feet(byte[] report, JsonElement rows)
    {
        var printed = await PrintedReport.RenderAsync(report, rows);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        return pdf.GetPages().Select(page => Read(page, printed.Pdf)).ToArray();
    }

    private static Foot Read(Page page, byte[] pdf)
    {
        var words = page.GetWords().ToArray();
        static double Baseline(Word word) => word.Letters[0].StartBaseLine.Y;
        var label = words.SingleOrDefault(w => w.Text == Label);
        var footer = label == null ? [] : words.Where(w => Math.Abs(Baseline(w) - Baseline(label)) < 2).OrderBy(w => w.BoundingBox.Left).ToArray();
        int[] records = words.Except(footer).Where(w => w.Text.StartsWith("Row", StringComparison.Ordinal))
            .Select(w => Array.IndexOf(Names, w.Text) + 1).Distinct().Order().ToArray();
        string body = records.Length == 0 ? "" : $"{records[0]}-{records[^1]}";
        if (label == null) return new(body, "no footer", NoPicture);
        return new(body, string.Join(' ', footer.Select(w => w.Text)), Picture(page, pdf, label));
    }

    // Looks where the report places the picture, first for an image and then for its color on the drawn page.
    private static string Picture(Page page, byte[] pdf, Word label)
    {
        double x = label.BoundingBox.Left - (LabelLeft - PictureLeft - PictureWidth / 2) / 20d, y = label.Letters[0].StartBaseLine.Y + 3;
        var images = page.GetImages().Where(i => i.BoundingBox.Left < x && i.BoundingBox.Right > x && i.BoundingBox.Bottom < y && i.BoundingBox.Top > y).ToArray();
        if (images.Length == 0) return NoPicture;
        var box = Assert.Single(images).BoundingBox;
        Assert.InRange(box.Width, PictureWidth / 20d - 1, PictureWidth / 20d + 1);
        Assert.InRange(box.Height, PictureHeight / 20d - 1, PictureHeight / 20d + 1);
        using var drawn = SKBitmap.Decode(PrintedReport.ReadPage(pdf, page.Number).Image);
        double scale = drawn.Width / page.Width;
        var color = drawn.GetPixel((int)((box.Left + box.Width / 2) * scale), (int)((page.Height - box.Bottom - box.Height / 2) * scale));
        int row = Enumerable.Range(1, Names.Length).FirstOrDefault(i => Color(i) == color);
        return row == 0 ? $"unknown color {color}" : Names[row - 1];
    }

    private static readonly string[] Names = [.. Enumerable.Range(1, 54).Select(i => $"Row{i:D2}")];

    private static SKColor Color(int row) => new((byte)(row * 4), (byte)(240 - row * 4), (byte)(row % 2 == 0 ? 200 : 60));

    // One color in the proportions of the placed picture, which then fills its whole box.
    private static string Image(int row)
    {
        using var image = new SKBitmap(24, 16);
        image.Erase(Color(row));
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        return Convert.ToBase64String(png.ToArray());
    }

    // The product catalog has the declared picture column that a report from CreateFromTable cannot have.
    // Its own footer goes, so that only these objects decide how the page footer prints.
    private static byte[] Report(bool field)
    {
        byte[] report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt"));
        while (ReportDocument.Open(report).Layout.Sections.Where(s => s.Name == Band).SelectMany(s => s.Objects).FirstOrDefault(o => o.CanDelete) is { } old)
            report = ReportDocument.Open(report).DeleteControl(old.Id);
        int band = Section(report, Band);
        report = ReportDocument.Open(report).InsertControl(new("", band, "Field", "FootPicture", new(PictureLeft, 0, PictureWidth, PictureHeight))
            { BindingKind = "Database picture", Binding = "product.image" });
        report = ReportDocument.Open(report).InsertControl(new("", band, "Text", Label, new(LabelLeft, 120, 2400, 240), Label));
        return !field ? report : ReportDocument.Open(report).InsertControl(
            new("", band, "Field", "FootName", new(5000, 120, 2400, 240)) { Binding = "product.name" });
    }

    private static byte[] Break(byte[] report, string property, int row) =>
        ReportDocument.Open(report).SetObjectFormat(new(new FormatTarget("", Section: Section(report, "Details")),
            [new PropertyEdit(property, Formula: $"{{product.name}} = \"Row{row:D2}\"", Syntax: "Crystal")]));

    private static int Section(byte[] report, string name) =>
        ReportDocument.Open(report).Layout.Sections.ToList().FindIndex(s => s.Name == name);

    // Invented products in the tables that the catalog joins. The rows after firstClass are in a second class.
    private static JsonElement Rows(int? without = null, int count = 9, int? firstClass = null) => JsonSerializer.SerializeToElement(new
    {
        tables = new
        {
            product = Enumerable.Range(1, count).Select(i => new
            {
                product_id = i, name = Names[i - 1], sku = $"SKU-{i}", supplier_id = 10, category_id = i > firstClass ? 41 : 40, uom_id = 7, is_active = "1", is_hazardous = "0",
                currency_code = "USD", unit_price = i * 10, weight_kg = (int?)null, image = i == without ? null : Image(i)
            }),
            supplier = new[] { new { supplier_id = 10, name = "Invented Supply" } },
            cat_class = Enumerable.Range(0, firstClass == null ? 1 : 2).Select(i => new { category_id = 40 + i, parent_id = 30, name = i == 0 ? "Class" : "Class two" }),
            cat_group = new[] { new { category_id = 30, parent_id = 25, name = "Group" } },
            cat_division = new[] { new { category_id = 25, name = "Division" } },
            uom = new[] { new { uom_id = 7, code = "EA", name = "Each" } }
        }
    });
}
