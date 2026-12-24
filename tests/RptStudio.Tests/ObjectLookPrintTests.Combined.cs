using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;
using static RptStudio.Tests.ObjectLookReport;

namespace RptStudio.Tests;

// The same settings together with other formulas, with placements that share a definition, and without records.
public sealed partial class ObjectLookPrintTests
{
    private static async Task<byte[]> PrintAsync(byte[] report, System.Text.Json.JsonElement data)
    {
        var printed = await PrintedReport.RenderAsync(report, data);
        Assert.Empty(printed.Warnings);
        return printed.Pdf;
    }

    // A formula that prints no valid line must not cost the report its other formulas, such as a hidden text.
    [Fact]
    public async Task AWrongLineStyleKeepsTheStoredLineAndTheOtherFormulas()
    {
        var report = Create();
        report.SetIn("", "LookPicture", new PropertyEdit("BottomLine", "1"));
        report.SetIn("", "LookPicture", Rule("TopLine", "crSingleLine", "99", atPrint: true));
        report.SetIn("", "LookText", Rule("Suppress", "False", "True", atPrint: true));
        var printed = await PrintedReport.RenderAsync(report.Bytes, Data);
        Assert.Contains("LookPicture", Assert.Single(printed.Warnings));
        var lines = Lines(printed.Pdf);
        Assert.Contains(lines, l => l.Page == 1 && l.Text == "Heading" && l.Y < Record(lines, "North").Top + 100);
        double south = Record(lines, "South").Top;
        Assert.DoesNotContain(lines, l => l.Page == 2 && l.Text == "Heading" && l.Y < south + 70);
        // The stored lines of South's picture: one at the bottom, none at the top.
        Assert.InRange(Assert.Single(Around(Inks(printed.Pdf), 2, south)).Top - south, FramedPicture[3] - 0.6, FramedPicture[3] + 0.6);
    }

    [Fact]
    public async Task ASuppressedPictureLeavesTheOtherFormulasAlone()
    {
        var report = Create().Set("LookText", Rule("VerticalAlignment", "crCenteredVertically", "crBottomAligned", atPrint: true));
        string expected = Drawn(await report.PrintAsync());
        report.Set("LookPicture", Rule("BorderColor", "crRed", "crBlue", atPrint: true)).Set("LookPicture", new PropertyEdit("Suppress", "true"));
        string[] pictures = expected.Split('\n').Where(l => l.EndsWith(" 45.0 22.5", StringComparison.Ordinal)).ToArray();
        Assert.Equal(6, pictures.Length);
        Assert.Equal(expected.Split('\n').Except(pictures), Drawn(await report.PrintAsync()).Split('\n'));
    }

    // The two placements of the subreport share its layout, but each has its own picture and formula.
    [Fact]
    public async Task APictureFormulaRunsOnceForEachPicture()
    {
        var report = Create();
        report.SetIn(report.Child, "LookPicture", Box);
        report.SetIn(report.Child, "LookPicture", new PropertyEdit("BorderColor", Syntax: "Crystal",
            Formula: "WhilePrintingRecords; Shared NumberVar pictures; pictures := pictures + 1; If Remainder(pictures, 2) = 1 Then crRed Else crBlue"));
        var pdf = await report.PrintAsync();
        var lines = Lines(pdf);
        var inks = Inks(pdf);
        Assert.Equal(["FF0000", "0000FF", "FF0000", "0000FF"], new[] { "ANorth", "AOslo", "ASouth", "AVoss" }.Select(value =>
        {
            var (page, top) = Record(lines, value);
            return Assert.Single(Around(inks, page, top).Select(i => i.Stroke).Distinct());
        }));
    }

    // The converter gives a name without the characters that an RDL name cannot have, so two pictures can share one.
    [Theory]
    [InlineData("Details", "Suppress")]
    [InlineData("Report header", "SectionSuppress")]
    [InlineData("Page header", "SectionSuppress")]
    public async Task APictureThatDoesNotPrintKeepsItsLinkToItself(string section, string suppress)
    {
        var report = Create();
        PropertyEdit[] Link(string address) => [new("HyperlinkType", "0"), new("Hyperlink", "https://example.com/" + address)];
        report.Add("", "Picture", "Logo A", (8000, 0, 900, 450), section: section);
        report.Add("", "Picture", "Logo_A", (8000, 240, 900, 450));
        report.SetIn("", "Logo A", Link("hidden")).SetIn("", "Logo_A", Link("shown"));
        report.Suppress("Logo A", section, suppress);
        using var file = PdfDocument.Open(await report.PrintAsync());
        var links = file.GetPages().SelectMany(p => p.GetHyperlinks()).Select(l => l.Uri).Distinct();
        Assert.Equal(["https://example.com/shown"], links);
    }

    [Fact]
    public async Task APictureKeepsItsNameWhenAnotherNeedsANewOne()
    {
        var report = Create();
        foreach (var (name, x) in new[] { ("Logo A", 6900), ("Logo_A", 8000), ("RptStudioPicture1", 9200) }) report.Add("", "Picture", name, (x, 240, 900, 450));
        report.SetIn("", "RptStudioPicture1", new("HyperlinkType", "0"), new("Hyperlink", "https://example.com/own"));
        using var file = PdfDocument.Open(await report.PrintAsync());
        var links = file.GetPage(1).GetHyperlinks();
        Assert.NotEmpty(links);
        Assert.All(links, l => Assert.True(l.Bounds.Left > Margin + 9100 / 20d));
    }

    [Fact]
    public async Task TwoPicturesWithOneRdlNameHaveTheirOwnFormulas()
    {
        var report = Create().Set("LookText", Rule("VerticalAlignment", "crBottomAligned", "crCenteredVertically", atPrint: true));
        foreach (var (name, x) in new[] { ("Logo A", 8000), ("Logo_A", 9200) })
        {
            report.Add("", "Picture", name, (x, 240, 900, 450));
            report.SetIn("", name, [..Box, new("BorderColor", Syntax: "Crystal", Formula: "WhilePrintingRecords; NumberVar seen; seen := 1; " + (x == 8000 ? "crRed" : "crBlue"))]);
        }
        var inks = Inks(await report.PrintAsync()).Where(i => i.Page == 1 && i.Stroke is "FF0000" or "0000FF").ToArray();
        double middle = Margin + 9050 / 20d;
        Assert.Equal(["FF0000"], inks.Where(i => i.Page == 1 && i.Right < middle).Select(i => i.Stroke).Distinct());
        Assert.Equal(["0000FF"], inks.Where(i => i.Page == 1 && i.Left > middle).Select(i => i.Stroke).Distinct());
    }

    // A subreport over several pages prints the page header again on each of them.
    [Fact]
    public async Task AnIndentedFieldStaysInTheRepeatedPageHeader()
    {
        byte[] report = Fixture("SubreportContinuation.rpt");
        int header = ReportDocument.Open(report).Layout.Sections.ToList().FindIndex(s => s.Name == "Page header");
        report = ReportDocument.Open(report).InsertControl(new("", header, "Field", "Repeated", new(5000, 0, 3000, 240)) { Binding = "Item.Name" });
        report = Format(report, "Repeated", new PropertyEdit("CanGrow", "true"));
        var data = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new Dictionary<string, string> { ["Item.Name"] = "Parent", ["Item.Code"] = "K" } },
            subreports = new Dictionary<string, object> { ["Lines"] = Enumerable.Range(1, 40).Select(i => new Dictionary<string, string> { ["Item.Name"] = $"C{i:000}", ["Item.Code"] = "L" }) }
        });
        async Task<Line[]> Headers() => Lines(await PrintAsync(report, data)).Where(l => l.Text == "Parent" && l.X > 250).ToArray();
        var plain = await Headers();
        Assert.Equal([1, 2], plain.Select(l => l.Page));
        report = Format(report, "Repeated", new PropertyEdit("LeftIndent", "200"), new("FirstIndent", "100"));
        var indented = await Headers();
        Assert.Equal(plain.Select(l => (l.Page, Math.Round(l.Y))), indented.Select(l => (l.Page, Math.Round(l.Y))));
        Assert.All(indented, l => Assert.InRange(l.X - plain[0].X, 9.9, 15.1));
    }

    [Fact]
    public async Task AFormulaThatRemovesTheShadowOutlivesOneThatMovesThePicture()
    {
        var report = Create().Set("LookPicture", new PropertyEdit("DropShadow", "true"));
        report.Set("LookPicture", Rule("DropShadow", "False", "True"), Rule("DeltaX", "0", "0", atPrint: true));
        var pdf = await report.PrintAsync();
        var lines = Lines(pdf);
        var inks = Inks(pdf);
        Assert.Empty(Around(inks, 1, Record(lines, "North").Top));
        Assert.Equal(2, Around(inks, 2, Record(lines, "South").Top).Length);
    }

    // Norwegian writes a negative number with a minus sign of its own.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Culture("nb-NO")]
    public async Task AFormulaMovesAPictureToTheLeftInEveryCulture(bool atPrint)
    {
        var report = Create();
        report.SetIn("", "LookPicture", Rule("DeltaX", "-200", "0", atPrint));
        using var file = PdfDocument.Open(await report.PrintAsync());
        var images = file.GetPages().Select(p => p.GetImages().MaxBy(i => i.BoundingBox.Top)!.BoundingBox).ToArray();
        Assert.InRange(images[1].Left - images[0].Left, 9.9, 10.1);
    }

    [Fact]
    public async Task APictureKeepsItsFrameWithoutRecords()
    {
        var report = Create();
        int Pictures(byte[] pdf) { using var file = PdfDocument.Open(pdf); return file.GetPages().Sum(p => p.GetImages().Count()); }
        int count = Pictures(await PrintAsync(report.Bytes, Rows()));
        Assert.True(count > 0);
        report.Set("LookPicture", [..Box, new("BackColor", "#FFFF00"), new("DropShadow", "true")]);
        report.Set("LookPicture", Rule("BorderColor", "crRed", "crBlue"));
        var inks = Inks(await PrintAsync(report.Bytes, Rows()));
        Assert.Equal((4 * count, count, 2 * count), (inks.Count(i => i.Stroke != null), inks.Count(i => i.Fill == "FFFF00"), inks.Count(i => i.Fill == "000000")));
    }

    // A formula that reads no record has a result all the same.
    [Fact]
    public async Task APictureWithoutRecordsTakesTheResultOfAConstantFormula()
    {
        var report = Create().Set("LookPicture", [..Box, new("BackColor", "#FFFF00"), new("DropShadow", "true")]);
        report.Set("LookPicture", new("BackColor", Syntax: "Crystal", Formula: "crRed"), new("DropShadow", Syntax: "Crystal", Formula: "False"));
        var inks = Inks(await PrintAsync(report.Bytes, Rows()));
        Assert.NotEmpty(inks.Where(i => i.Fill == "FF0000"));
        Assert.DoesNotContain(inks, i => i.Fill is "FFFF00" or "000000");
    }

    // Only the records of North have lines in the subreports, so a formula there has a column of results.
    [Fact]
    public async Task AFormulaThatMovesAPictureLeavesItsFrameInAnEmptySubreport()
    {
        var report = Create();
        report.SetIn(report.Child, "LookPicture", [..Box, new("BackColor", "#FFFF00"), new("DropShadow", "true")]);
        report.SetIn(report.Child, "LookPicture", Rule("DeltaX", "200", "0"), Rule("TopLine", "crNoLine", "DefaultAttribute"),
            Rule("BackColor", "crRed", "crBlue"), Rule("DropShadow", "False", "True"));
        var data = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            rows = new[] { Row(1, "North", "Oslo"), Row(2, "South", "Voss") },
            subreports = new { OrderLines = new[] { Row(11, "ANorth", "North"), Row(12, "AOslo", "Oslo") } }
        });
        var pdf = await PrintAsync(report.Bytes, data);
        using var file = PdfDocument.Open(pdf);
        // The main report's own picture has no frame.
        int empty = file.GetPage(2).GetImages().Count() - 1;
        Assert.True(empty > 0);
        var inks = Inks(pdf).Where(i => i.Page == 2).ToArray();
        Assert.Equal((4 * empty, empty, 2 * empty), (inks.Count(i => i.Stroke != null), inks.Count(i => i.Fill == "FFFF00"), inks.Count(i => i.Fill == "000000")));
    }

    // The limit counts the first line, which is shorter, and the lines below it, which hang.
    [Theory]
    [InlineData(300, 0, "one two three four five six seven eight nine ten")]
    [InlineData(-300, 300, "one two three four five six seven eight nine ten")]
    [InlineData(300, 0, "one two\n\nthree  Incomprehensibilities four\nfive six seven")]
    public async Task ALineLimitKeepsTheFirstLinesOfTheWholeText(int first, int left, string text)
    {
        var report = Create(heading: null);
        report.Set("LookField", new("CanGrow", "true"), new("Height", "240"), new("FirstIndent", Twips(first)), new("LeftIndent", Twips(left)));
        var data = Rows((text, "Oslo"));
        // Each line by its place from the top, where a blank line leaves a gap.
        (int Place, string Text)[] Printed(byte[] pdf) => Lines(pdf).Where(l => l.Page == 1 && l.Y is > 90 and < 210 &&
                l.X >= Margin + FieldBox.X / 20d - 0.1 && l.X < Margin + PictureBox.X / 20d && l.Text != "Customers List")
            .GroupBy(l => (int)Math.Round((l.Y - 90) / 11.5)).OrderBy(g => g.Key).Select(g => (g.Key, string.Join(' ', g.OrderBy(l => l.X).Select(l => l.Text)))).ToArray();
        var whole = Printed(await report.PrintAsync(data));
        Assert.True(whole.Length > 4);
        int top = whole[0].Place;
        for (int limit = 1; limit < whole[^1].Place - top + 1; limit++)
        {
            report.Set("LookField", new PropertyEdit("MaxLines", Twips(limit)));
            Assert.Equal(whole.Where(l => l.Place < top + limit), Printed(await report.PrintAsync(data)));
        }
    }

    // Two blank lines take the room of two lines, whatever follows them.
    [Fact]
    public async Task ALineLimitCountsBlankLinesBeforeTheText()
    {
        byte[] report = Format(Fixture("BasicSyntax.rpt"), First, new("CanGrow", "true"), new("FirstIndent", "100"), new("MaxLines", "2"));
        // The next record starts below the field.
        async Task<double> Below(string text) => Assert.Single(await Names(report, text, "Next"), l => l.Text == "Next").Y;
        double one = await Below("one"), two = await Below("one\ntwo");
        Assert.True(two > one + 5);
        Assert.InRange(await Below("\n\nText") - two, -0.1, 0.1);
        Assert.InRange(await Below("\t\nText\nmore") - two, -0.1, 0.1);
    }

    // The value is known only when the page is printed, after the engine has measured the field.
    [Fact]
    public async Task AValueOfThePrintPassKeepsItsIndents()
    {
        var report = Create(heading: null);
        report.Calculate("Seen", $"\"Row \" & ToText(RecordNumber, 0) & \" \" & {{{Name}}}");
        report.Add("", "Field", "Late", (8000, 240, 2500, 240), binding: "@Seen", source: "Formula");
        report.SetIn("", "Late", new("CanGrow", "true"), new("LeftIndent", "100"), new("FirstIndent", "100"));
        var lines = Lines(await report.PrintAsync());
        foreach (var (name, text) in new[] { ("North", "Row 1 North"), ("South", "Row 2 South") })
        {
            var (page, top) = Record(lines, name);
            var box = Place(top, (8000, 240, 2500, 240));
            Assert.InRange(In(lines, page, box, text).X - box.Left, 9.9, 10.1);
        }
    }

    [Fact]
    public async Task AValueOfThePrintPassKeepsItsLineLimit()
    {
        var report = Create(heading: null);
        report.Calculate("Seen", $"\"Row \" & ToText(RecordNumber, 0) & {{{Name}}}");
        report.Add("", "Field", "Late", (8000, 240, 2500, 1200), binding: "@Seen", source: "Formula");
        report.SetIn("", "Late", new("CanGrow", "true"), new("LeftIndent", "100"), new("FirstIndent", "100"), new("MaxLines", "2"));
        var lines = Lines(await report.PrintAsync(Rows(("\nmore\nlast", "Oslo"), ("\nmore\nlast", "Voss"))));
        Assert.Equal(["Row 1", "more", "Row 2", "more"], Late(lines));
        // The limit counts the lines at the width that a formula gives.
        var data = Rows((" one two three four five six seven eight nine ten eleven twelve", "Oslo"));
        string[] narrow = Late(Lines(await report.PrintAsync(data)));
        report.SetIn("", "Late", new PropertyEdit("DeltaWidth", Syntax: "Crystal", Formula: "WhilePrintingRecords; NumberVar n := 1000; n"));
        string[] widened = Late(Lines(await report.PrintAsync(data)));
        report.SetIn("", "Late", new("DeltaWidth", Formula: ""), new("Width", "3500"));
        Assert.Equal(2, narrow.Length);
        Assert.NotEqual(narrow, widened);
        Assert.Equal(Late(Lines(await report.PrintAsync(data))), widened);

        static string[] Late(Line[] lines) => lines.Where(l => l.X > Margin + 8000 / 20d && l.Text is not ("City" or "Oslo" or "Voss")).OrderBy(l => l.Page).ThenBy(l => l.Y).Select(l => l.Text).ToArray();
    }

    // One placement has no lines, so its formulas have no columns. The other must not take its settings.
    [Fact]
    public async Task APlacementWithoutRecordsLeavesTheOtherItsFormulas()
    {
        var report = Create();
        report.SetIn(report.Child, "LookPicture", [..Box, new("HyperlinkType", "1"), new("Hyperlink", Formula: $"\"https://example.com/\" & {{{Name}}}", Syntax: "Crystal")]);
        report.SetIn(report.Child, "LookPicture", new PropertyEdit("BorderColor", Formula: $"If {{{Name}}} = \"ANorth\" Then crRed Else crBlue", Syntax: "Crystal"));
        foreach (string empty in new[] { "ByName", "ByCity" })
        {
            var rows = new[] { Row(11, "ANorth", "North"), Row(12, "AOslo", "Oslo") };
            var data = System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                rows = new[] { Row(1, "North", "Oslo") },
                subreports = new Dictionary<string, object> { ["ByName"] = empty == "ByName" ? [] : rows, ["ByCity"] = empty == "ByCity" ? [] : rows }
            });
            var pdf = await PrintAsync(report.Bytes, data);
            var lines = Lines(pdf);
            string value = empty == "ByName" ? "AOslo" : "ANorth";
            var (page, top) = Record(lines, value);
            Assert.Equal(value == "ANorth" ? "FF0000" : "0000FF", Assert.Single(Around(Inks(pdf), page, top).Select(i => i.Stroke).Distinct()));
            using var file = PdfDocument.Open(pdf);
            Assert.Contains(file.GetPages().SelectMany(p => p.GetHyperlinks()), l => l.Uri == "https://example.com/" + value);
        }
    }

    // A record that can split prints its lines in parts. Each part starts at its own top, on either page.
    [Theory]
    [InlineData("7")]
    [InlineData("8")]
    public async Task ASplitRecordGoesOnAtTheTopOfTheNextPage(string value)
    {
        byte[] report = Fixture("BasicSyntax.rpt");
        var name = Placed(report, "DetName");
        report = ReportDocument.Open(report).SaveDesign(new DesignChanges { Bounds = { [name.Id] = name.Bounds with { Height = 700 } } });
        report = Format(report, "DetName", new PropertyEdit("CanGrow", "false", "{customer.tier} = \"A\"", "Crystal"), new("KeepTogether", "false"));
        byte[] placed = Format(report, "DetName", new PropertyEdit("VerticalAlignment", value));
        // The same setting from a formula that runs when the page is printed.
        byte[] printed = Format(report, "DetName", new PropertyEdit("VerticalAlignment", Formula: "WhilePrintingRecords; NumberVar n := " + value + "; n", Syntax: "Crystal"));
        int split = 0;
        static string[] Long(byte[] pdf) => Drawn(pdf).Split('\n').Where(l => l.Contains(" line", StringComparison.Ordinal)).ToArray();
        static Dictionary<string, object> Record(string text, string tier, int id) => new()
            { ["customer.name"] = text, ["customer.tier"] = tier, ["customer.account_code"] = "C" + id, ["customer.credit_limit"] = 2, ["customer.customer_id"] = id };
        for (int count = 46; count <= 60; count += 2)
        {
            var rows = Enumerable.Range(1, 10).Select(i => Record("short" + i, "B", i)).Append(Record(string.Join('\n', Enumerable.Range(1, count).Select(i => "line" + i)), "A", 11));
            var data = System.Text.Json.JsonSerializer.SerializeToElement(new { rows });
            var pdf = await PrintAsync(report, data);
            split += Lines(pdf).Count(l => l.Page == 2 && l.Text == "line" + count);
            Assert.Equal(Long(pdf), Long(await PrintAsync(placed, data)));
            Assert.Equal(Long(pdf), Long(await PrintAsync(printed, data)));
        }
        Assert.True(split > 2);
    }

    [Fact]
    public async Task AWidenedTurnedTextStandsAtItsNewEdge()
    {
        var report = Create().Set("LookText", new("Rotation", "90"), new("VerticalAlignment", "8")).Set("LookText", Rule("DeltaWidth", "300", "0"));
        var lines = Lines(await report.PrintAsync());
        double X(string record) => lines.First(l => l.Text == "Heading" && l.Page == Record(lines, record).Page && l.Y < Record(lines, record).Top + 75).X;
        Assert.InRange(X("North") - X("South"), 14.9, 15.1);
    }
}
