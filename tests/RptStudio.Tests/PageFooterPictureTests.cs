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

    // Invented products in one category, in the tables that the catalog joins.
    private static JsonElement Rows(int? without = null, int count = 9) => JsonSerializer.SerializeToElement(new
    {
        tables = new
        {
            product = Enumerable.Range(1, count).Select(i => new
            {
                product_id = i, name = Names[i - 1], sku = $"SKU-{i}", supplier_id = 10, category_id = 40, uom_id = 7, is_active = "1", is_hazardous = "0",
                currency_code = "USD", unit_price = i * 10, weight_kg = (int?)null, image = i == without ? null : Image(i)
            }),
            supplier = new[] { new { supplier_id = 10, name = "Invented Supply" } },
            cat_class = new[] { new { category_id = 40, parent_id = 30, name = "Class" } },
            cat_group = new[] { new { category_id = 30, parent_id = 25, name = "Group" } },
            cat_division = new[] { new { category_id = 25, name = "Division" } },
            uom = new[] { new { uom_id = 7, code = "EA", name = "Each" } }
        }
    });
}
