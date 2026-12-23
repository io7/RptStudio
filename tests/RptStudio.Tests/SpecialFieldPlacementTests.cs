using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.EditorHost;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;
using Host = RptStudio.VisualStudio;

namespace RptStudio.Tests;

[InvariantCulture]
public sealed class SpecialFieldPlacementTests
{
    private static byte[] Sample(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
    private static readonly string[] Added = ["Record Number", "Report Comments", "Total Page Count"];

    private static IEnumerable<string> Specials(ReportLayout layout) =>
        layout.ReportFields.Where(f => f.Kind == "Special").Select(f => f.Source);

    private static int Section(ReportLayout layout, string name) =>
        layout.Sections.Select((s, i) => (s.Name, Index: i)).First(s => s.Name == name).Index;

    private static byte[] Place(byte[] report, string scope, string section, string source, ObjectBounds bounds, string? name = null)
    {
        var document = ReportDocument.Open(report);
        var layout = scope.Length == 0 ? document.Layout : document.Layout.Subreports.Single(s => s.Id == scope).Layout;
        return document.InsertControl(new(scope, Section(layout, section), "Field", name ?? source.Replace(" ", ""), bounds)
            { BindingKind = "Special", Binding = source });
    }

    // Crystal keeps the report comments in the file's summary information, as property 6.
    private static byte[] WithComments(byte[] report, string comments)
    {
        byte[] text = Encoding.Unicode.GetBytes(comments + "\0");
        byte[] set = new byte[48 + 24 + text.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(set, 0xfffe);
        BinaryPrimitives.WriteUInt32LittleEndian(set.AsSpan(24), 1);
        new Guid("f29f85e0-4ff9-1068-ab91-08002b27b3d9").TryWriteBytes(set.AsSpan(28));
        BinaryPrimitives.WriteUInt32LittleEndian(set.AsSpan(44), 48);
        var body = set.AsSpan(48);
        foreach (var (at, value) in new[] { (0, 24 + text.Length), (4, 1), (8, 6), (12, 16), (16, 0x1f), (20, comments.Length + 1) })
            BinaryPrimitives.WriteInt32LittleEndian(body[at..], value);
        text.CopyTo(body[24..]);
        using var file = new MemoryStream();
        file.Write(report); file.Position = 0;
        using (var root = RootStorage.Open(file, StorageModeFlags.LeaveOpen))
        {
            using var stream = root.TryOpenStream("\u0005SummaryInformation", out var existing) ? existing : root.CreateStream("\u0005SummaryInformation");
            stream.SetLength(set.Length); stream.Position = 0; stream.Write(set);
        }
        return file.ToArray();
    }

    // The placement's name, pool and two copies of the slot, checked against the declaration in that slot.
    private static void AssertNativePlacement(byte[] report, string scope, string name, string source, byte code)
    {
        var records = TslvReader.ReadAll(ContentsCodec.Decode(StreamBytes(report, scope)));
        var placed = Assert.Single(records, r => r.Tag == 159 && r.ParseChildren()[0].ReadMutf8String(16, out _) == name);
        int at = 8 + placed.ParseChildren()[0].Data.Length;
        Assert.Equal(source, placed.ReadMutf8String(at, out int used));
        byte[] tail = placed.Data[(at + used)..];
        byte slot = tail[2];
        Assert.Equal(new byte[] { 3, 0, slot, 0, 0, 0, 0, 0, 0, 0, slot, 3 }, tail);
        var declared = records.SkipWhile(r => r.Tag != 111).TakeWhile(r => r.Tag != 112).Where(r => r.Tag == 120).ToArray();
        Assert.Equal(code, declared[slot].Data[^1]);
    }

    [Fact]
    public void OffersEachAddedFieldWhereItsValueIsRight()
    {
        var stored = ReportDocument.Open(Sample("CustomerStatement.rpt")).Layout;
        var blank = ReportDocument.Open(ReportDocument.CreateBlank()).Layout;
        foreach (var main in new[] { stored, blank }) Assert.Superset(Added.ToHashSet(), Specials(main).ToHashSet());

        var child = Specials(Assert.Single(stored.Subreports).Layout).ToArray();
        Assert.Contains("Record Number", child);
        Assert.DoesNotContain("Total Page Count", child);
        Assert.DoesNotContain("Report Comments", child);

        // Crystal declares these too. RptStudio has no right value, or no stored name, for them yet.
        foreach (var source in new[] { "Data Date", "Data Time", "Group Number", "Record Selection Formula",
            "Group Selection Formula", "File Path and Name", "File Author", "File Creation Date" })
            Assert.DoesNotContain(source, Specials(stored));
    }

    [Fact]
    public void RecordNumberGoesOnlyWherePrintingNumbersTheRecords()
    {
        var original = Sample("CustomerStatement.rpt");
        var bounds = new ObjectBounds(0, 0, 900, 240);
        foreach (string section in new[] { "Report header", "Page header", "Group footer 1", "Report footer", "Page footer" })
        {
            var names = ReportDocument.Open(original).Layout.Sections.Select(s => s.Name).ToArray();
            if (!names.Contains(section)) continue;
            Assert.Contains("Details", Assert.Throws<ArgumentException>(() =>
                Place(original, "", section, "Record Number", bounds)).Message);
        }
        Assert.Throws<ArgumentException>(() => Place(original, "/1", "Report header", "Record Number", bounds));
    }

    [Fact]
    public void RecordNumberKeepsItsPlacesWhenTheNameIsSpelledInAnotherCase()
    {
        var original = Sample("CustomerStatement.rpt");
        var bounds = new ObjectBounds(0, 0, 900, 240);
        Assert.Contains("Details", Assert.Throws<ArgumentException>(() =>
            Place(original, "", "Page footer", "record number", bounds)).Message);
        Assert.Contains("Details", Assert.Throws<ArgumentException>(() =>
            Place(original, "/1", "Report header", "RECORD NUMBER", bounds)).Message);
        AssertNativePlacement(Place(original, "", "Details", "record number", bounds, "Lower"), "", "Lower", "Record Number", 6);
    }

    private static byte[] WithParameter(byte[] report, string scope, string name) =>
        ReportDocument.Open(report).SetParameter(new(scope, "Create", Definition: new ParameterDefinition { Name = name, Type = "String" }));

    [Fact]
    public void AFieldOfTheSameNameDoesNotStopAPlacement()
    {
        var bounds = new ObjectBounds(0, 0, 900, 240);
        byte[] report = WithParameter(ReportDocument.CreateBlank(), "", "PAGE NUMBER");
        AssertNativePlacement(Place(report, "", "Details", "Page Number", bounds), "", "PageNumber", "Page Number", 7);
        report = ReportDocument.Open(ReportDocument.CreateBlank()).SetScript(new("", "Total Page Count", "Crystal", "Number", "7"));
        AssertNativePlacement(Place(report, "", "Details", "Total Page Count", bounds), "", "TotalPageCount", "Total Page Count", 9);
        report = WithParameter(Sample("CustomerStatement.rpt"), "/1", "Record Number");
        AssertNativePlacement(Place(report, "/1", "Details", "Record Number", bounds), "Subdocument 1", "RecordNumber", "Record Number", 6);
    }

    [Fact]
    public async Task ADateFieldPrintsItsDateBesideAParameterOfItsName()
    {
        byte[] report = Place(WithParameter(ReportDocument.CreateBlank(), "", "Print Date"), "", "Page footer",
            "Print Date", new(0, 0, 4000, 240));
        using var rows = JsonDocument.Parse("""{"rows":[],"reportDate":"2025-10-31","parameters":{"Print Date":"typed answer"}}""");
        string text = PrintedReport.ReadPage((await PrintedReport.RenderAsync(report, rows.RootElement)).Pdf, 1).Text;
        Assert.Contains("10/31/2025", text);
        Assert.DoesNotContain("typed answer", text);
    }

    private static readonly string[] Printed = ["Page Number", "Total Page Count", "Page N of M", "Report Title", "Report Comments", "Record Number", "Print Date"];

    private static System.Text.Json.Nodes.JsonArray ChildRows(params int[] ids) => new(ids.Select(id => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
    {
        ["invoice.customer_id"] = 417, ["payment_status.code"] = "OPEN",
        ["invoice.invoice_id"] = id, ["invoice.invoice_date"] = "2025-10-10", ["invoice.due_date"] = "2025-11-20",
        ["invoice.currency_code"] = "EUR", ["payment_status.name"] = "Open", ["invoice.amount_gross"] = id + 0.5
    }).ToArray());

    private static System.Text.Json.Nodes.JsonNode Statement(int rows)
    {
        var data = System.Text.Json.Nodes.JsonNode.Parse(Sample("StatementFields.json"))!;
        var first = data["rows"]![0]!;
        data["rows"] = new System.Text.Json.Nodes.JsonArray(Enumerable.Range(0, rows).Select(_ => first.DeepClone()).ToArray());
        data["subreports"] = new System.Text.Json.Nodes.JsonObject { ["/1"] = ChildRows(rows == 0 ? [] : [71, 72, 73]) };
        return data;
    }

    private static async Task<UglyToad.PdfPig.Content.Page[]> Pages(byte[] report, System.Text.Json.Nodes.JsonNode data)
    {
        using var input = JsonDocument.Parse(data.ToJsonString());
        var print = await PrintedReport.RenderAsync(report, input.RootElement);
        Assert.Empty(print.Warnings);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(print.Pdf);
        return pdf.GetPages().ToArray();
    }

    private static string Letters(UglyToad.PdfPig.Content.Page page) => string.Join("\n", page.Letters.Select(l =>
        FormattableString.Invariant($"{l.Value} {l.StartBaseLine.X:0.##} {l.StartBaseLine.Y:0.##} {l.FontName} {l.PointSize:0.#}")));

    // One report with every special field in every section, and in a subreport.
    private static byte[] WithEverySpecialField()
    {
        byte[] report = WithComments(Sample("CustomerStatement.rpt"), "Own \"comments\"");
        foreach (string section in ReportDocument.Open(report).Layout.Sections.Select(s => s.Name).Distinct().ToArray())
            for (int i = 0; i < Printed.Length; i++)
                if (Printed[i] != "Record Number" || section == "Details" || section.StartsWith("Group header ", StringComparison.Ordinal))
                    report = Place(report, "", section, Printed[i], new(1500 * i, 30, 1400, 240), $"{section} {i}");
        report = Place(report, "/1", "Details", "Record Number", new(0, 30, 900, 240), "ChildRecord");
        return Place(report, "/1", "Details", "Page Number", new(1000, 30, 900, 240), "ChildPage");
    }

    [Theory]
    [InlineData("parameter", 130)]
    [InlineData("parameter", 0)]
    [InlineData("formula", 130)]
    [InlineData("formula", 0)]
    [InlineData("running total", 130)]
    public async Task SpecialFieldsPrintTheSameWhenOtherFieldsTakeTheirNamesLater(string kind, int count)
    {
        byte[] placed = WithEverySpecialField(), report = placed;
        var data = Statement(count);
        var expected = await Pages(placed, data);
        foreach (string name in Printed)
        {
            foreach (string scope in kind == "running total" ? [""] : new[] { "", "/1" })
                report = kind switch
                {
                    "parameter" => WithParameter(report, scope, name),
                    "formula" => ReportDocument.Open(report).SetScript(new(scope, name, "Crystal", "String", "\"other value\"")),
                    _ => ReportDocument.Open(report).InsertRunningTotal(new("", name, "invoice.amount_gross", "Sum"))
                };
            if (kind == "parameter") data["parameters"]![name] = "other value";
        }
        Assert.Equal(expected.Select(Letters), (await Pages(report, data)).Select(Letters));
    }

    [Fact]
    public async Task PageFieldsPrintTheirFinalValuesInEverySection()
    {
        var before = await Pages(Sample("CustomerStatement.rpt"), Statement(130));
        foreach (string source in new[] { "Page Number", "Total Page Count", "Page N of M" })
        {
            byte[] report = Sample("CustomerStatement.rpt");
            // Each section has its own column of 75 points, inside a left margin of 36 points and 10 more.
            var sections = ReportDocument.Open(report).Layout.Sections.Select(s => s.Name).Distinct().ToArray();
            for (int i = 0; i < sections.Length; i++) report = Place(report, "", sections[i], source, new(200 + 1500 * i, 0, 1400, 240), "Special" + i);
            var pages = await Pages(report, Statement(130));
            Assert.True(pages.Length > 2);
            var counts = new int[sections.Length];
            foreach (var page in pages)
            {
                string value = source == "Page Number" ? $"{page.Number}" : source == "Total Page Count" ? $"{pages.Length}" : $"Page {page.Number} of {pages.Length}";
                var known = pages.Length == before.Length ? before[page.Number - 1].Letters.Select(l => (l.Value, l.StartBaseLine)).ToHashSet() : [];
                foreach (var column in page.Letters.Where(l => !known.Contains((l.Value, l.StartBaseLine)))
                    .GroupBy(l => (Column: (int)((l.StartBaseLine.X - 45) / 75), l.StartBaseLine.Y)))
                    if (column.Key.Column < sections.Length)
                    {
                        Assert.Equal((sections[column.Key.Column], value), (sections[column.Key.Column], string.Concat(column.Select(l => l.Value))));
                        counts[column.Key.Column]++;
                    }
            }
            Assert.Equal((source, 130), (source, counts[Array.IndexOf(sections, "Details")]));
        }
    }

    // The report has one text object with two occurrences of customer.account_code. Name the special fields there instead.
    private static byte[] TextWith(params string[] names)
    {
        byte[] file = Sample("MixedTextFields.rpt");
        return ReplaceContents(file, "", contents =>
        {
            byte[] payload = ContentsCodec.Decode(contents);
            var fields = TslvReader.ReadAll(payload).Where(r => r.Tag == 196).ToArray();
            Assert.Equal(names.Length, fields.Length);
            return ContentsCodec.Encode(NativeFieldPool.Splice(payload, fields.Select((r, i) =>
            {
                var text = TextRecord.AtString(payload, r, 0, "")!;
                Assert.Equal("customer.account_code", text.Text);
                using var output = new MemoryStream();
                text.Write(output, payload, names[i]);
                return (text.Offset, text.End, output.ToArray());
            })), contents);
        });
    }

    [Theory]
    [InlineData("Page Number", "Total Page Count")]
    [InlineData("Total Page Count", "Print Date")]
    [InlineData("Page N of M", "Record Number")]
    [InlineData("Modification Date", "Print Time")]
    public async Task SpecialFieldsInTextKeepTheirValuesBesideFieldsWithTheirNames(string first, string second)
    {
        var data = System.Text.Json.Nodes.JsonNode.Parse("""{"reportDate":"2025-10-31","reportTime":"23:04:05","rows":[],"parameters":{},"subreports":{"/1":[]}}""")!;
        // The report's own record selection keeps the first 11 customers.
        for (int i = 0; i < 20; i++)
            data["rows"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["customer.customer_id"] = i, ["customer.account_code"] = "AL-1", ["customer.name"] = "Marker" });
        byte[] report = TextWith(first, second);
        var expected = await Pages(report, data);
        Assert.True(expected.Length > 1);
        string Value(string name, int page, int row) => name switch
        {
            "Page Number" => $"{page}", "Total Page Count" => $"{expected.Length}", "Page N of M" => $"Page {page} of {expected.Length}",
            "Record Number" => $"{row}", "Print Date" => "10/31/2025", "Print Time" => "23:04:05",
            _ => DateOnly.Parse(PrintDateAndTime.From(Clock(report)).Date!, System.Globalization.CultureInfo.InvariantCulture).ToString("d")
        };
        int row = 0;
        foreach (var page in expected)
            foreach (var line in page.GetWords().GroupBy(w => Math.Round(w.BoundingBox.Bottom)).OrderByDescending(g => g.Key).Select(g => string.Join(" ", g.Select(w => w.Text))))
                if (line.Contains("LEFT", StringComparison.OrdinalIgnoreCase))
                {
                    row++;
                    Assert.Contains(Value(first, page.Number, row), line);
                    Assert.Contains(Value(second, page.Number, row), line);
                }
        Assert.Equal(11, row);

        foreach (string name in new[] { first, second })
        {
            report = WithParameter(report, "", name);
            data["parameters"]![name] = "other value";
        }
        Assert.Equal(expected.Select(Letters), (await Pages(report, data)).Select(Letters));
    }

    [Fact]
    public async Task OnlyThePrintDateTakesTheReportsClock()
    {
        // The data was read today, and the text around the fields can hold anything.
        var data = System.Text.Json.Nodes.JsonNode.Parse("""{"reportDate":"2025-10-31","rows":[{"customer.customer_id":1,"customer.name":"Marker"}],"subreports":{"/1":[]}}""")!;
        byte[] report = TextWith("Data Date", "Print Date");
        report = ReportDocument.Open(report).InsertControl(new("", 0, "Text", "Literal", new(0, 0, 5000, 240), "Globals!ExecutionTime"));
        string before = DateTime.Today.ToString("d");
        string text = string.Join(" ", (await Pages(report, data)).SelectMany(p => p.GetWords()).Select(w => w.Text));
        Assert.Contains("Globals!ExecutionTime", text);
        Assert.Contains("10/31/2025", text);
        Assert.True(text.Contains(before) || text.Contains(DateTime.Today.ToString("d")), text);
    }

    // Text in two styles prints as HTML, which the engine lays out when it measures the height. The
    // report's conditional fonts would lay it out again, so leave them out.
    private static byte[] Growing(byte[] report, bool twoStyles)
    {
        var text = ReportDocument.Open(report).Layout.Sections.SelectMany(s => s.Objects).Single(o => o.TextElements?.Any(e => e.IsField) == true);
        report = ReportDocument.Open(report).SetObjectFormat(new(new FormatTarget("", text.FormatIndex!.Value), [new PropertyEdit("CanGrow", "true")]));
        for (int i = 0; i < text.TextElements!.Count; i++)
        {
            var element = new FormatTarget("", text.FormatIndex!.Value) { TextElement = i };
            var edits = ReportDocument.Open(report).InspectFormat(element).Properties.Where(p => !string.IsNullOrEmpty(p.Formula))
                .Select(p => new PropertyEdit(p.Key, Formula: "")).ToList();
            if (i == 0 && twoStyles) edits.Add(new("FontStyle", "1"));
            if (edits.Count > 0) report = ReportDocument.Open(report).SetObjectFormat(new(element, edits));
        }
        return report;
    }

    [Fact]
    public async Task ATextThatCanGrowPrintsTheFinalPageCount()
    {
        byte[] report = Growing(TextWith("Page Number", "Total Page Count"), twoStyles: true);
        var data = System.Text.Json.Nodes.JsonNode.Parse("""{"rows":[],"subreports":{"/1":[]}}""")!;
        for (int i = 0; i < 20; i++)
            data["rows"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["customer.customer_id"] = i, ["customer.account_code"] = "AL-1", ["customer.name"] = "Marker" });
        var pages = await Pages(report, data);
        Assert.True(pages.Length > 1);
        var lines = pages.SelectMany(p => p.GetWords().GroupBy(w => Math.Round(w.BoundingBox.Bottom)).Select(g => (Page: p.Number, Text: string.Join(" ", g.Select(w => w.Text)))))
            .Where(l => l.Text.Contains("LEFT", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Equal(11, lines.Length);
        Assert.All(lines, l => Assert.Matches($@"RIGHT {pages.Length}\b", l.Text));
    }

    [Fact]
    public async Task ATextWithThePageCountKeepsItsLineLimit()
    {
        var document = ReportDocument.Open(Sample("BasicSyntax.rpt"));
        int header = Section(document.Layout, "Report header");
        byte[] report = document.InsertControl(new("", header, "Text", "Caption", new(0, 0, 9000, 240),
            "Of {Total Page Count} pages " + string.Join(" ", Enumerable.Range(1, 200).Select(i => $"w{i}"))));
        var text = ReportDocument.Open(report).Layout.Sections[header].Objects.Single(o => o.Name == "Caption");
        report = ReportDocument.Open(report).SetObjectFormat(new(new FormatTarget("", text.FormatIndex!.Value), [new PropertyEdit("CanGrow", "true"), new PropertyEdit("MaxLines", "2")]));
        var rows = new System.Text.Json.Nodes.JsonArray(Enumerable.Range(0, 130).Select(i => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            { ["name"] = "Alder", ["tier"] = "Key", ["credit_limit"] = i }).ToArray());
        var pages = await Pages(report, rows);
        Assert.True(pages.Length > 1);
        Assert.Matches(@"Of \d+ pages w1 w2 ", string.Join(" ", pages.SelectMany(p => p.GetWords()).Select(w => w.Text)));
        Assert.Equal(2, pages.SelectMany(p => p.GetWords()).Where(w => w.Text.Length > 1 && w.Text[0] == 'w' && w.Text[1..].All(char.IsAsciiDigit))
            .Select(w => Math.Round(w.BoundingBox.Bottom)).Distinct().Count());
    }

    [Theory]
    [InlineData("{?Prefix} {Page Number} of {Total Page Count}", "false")]
    [InlineData("Page {Page Number} of {Total Page Count}", "true")]
    public async Task ATextThatOnlyReadsLikePageNOfMKeepsItsLineLimit(string caption, string struck)
    {
        byte[] report = WithParameter(Sample("BasicSyntax.rpt"), "", "Prefix");
        int header = Section(ReportDocument.Open(report).Layout, "Report header");
        report = ReportDocument.Open(report).InsertControl(new("", header, "Text", "Caption", new(0, 0, 800, 480), caption));
        var text = ReportDocument.Open(report).Layout.Sections[header].Objects.Single(o => o.Name == "Caption");
        report = ReportDocument.Open(report).SetObjectFormat(new(new FormatTarget("", text.FormatIndex!.Value), [new PropertyEdit("CanGrow", "true"), new PropertyEdit("MaxLines", "1"), new PropertyEdit("Strikeout", struck),
            .. new[] { "LeftLine", "RightLine", "TopLine", "BottomLine" }.Select(side => new PropertyEdit(side, "1"))]));
        var page = Assert.Single(await Pages(report, System.Text.Json.Nodes.JsonNode.Parse("""{"rows":[{"name":"Alder","tier":"Key","credit_limit":1}],"parameters":{"Prefix":"Page"}}""")!));
        var words = page.GetWords().Select(w => w.Text).ToArray();
        Assert.Contains("Page", words);
        Assert.DoesNotContain("of", words);
    }

    // A conditional Can Grow in a Details row prints a text cut to its frame, or in pieces of one line each.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACutOrDividedTextWithThePageCountPrintsEachLineOnce(bool own)
    {
        var document = ReportDocument.Open(Sample("BasicSyntax.rpt"));
        var name = document.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Binding == "customer.name");
        int details = document.Layout.Sections.ToList().FindIndex(s => s.Objects.Contains(name));
        // With one other field in the row, the text gets a table cell of its own.
        byte[] report = document.InsertControl(new("", details, "Text", "Caption", new(name.Bounds.Left + name.Bounds.Width + 200, name.Bounds.Top, 2500, name.Bounds.Height), "Of {Total Page Count} pages\nAlpha\nBeta"));
        while (ReportDocument.Open(report).Layout.Sections[details].Objects.FirstOrDefault(o => o.Name != "Caption" && o.Name != name.Name) is { } other)
            report = ReportDocument.Open(report).DeleteControl(other.Id);
        FormatTarget Target(string control) => new("", ReportDocument.Open(report).Layout.Sections[details].Objects.Single(o => o.Name == control).FormatIndex!.Value);
        const string condition = "{customer.tier} = \"A\"";
        report = ReportDocument.Open(report).SetObjectFormat(new(Target("Caption"), own ? [new("CanGrow", "false", condition, "Crystal")] : [new("CanGrow", "true"), new("KeepTogether", "false")]));
        if (!own) report = ReportDocument.Open(report).SetObjectFormat(new(Target(name.Name), [new("CanGrow", "false", condition, "Crystal")]));
        var rows = new System.Text.Json.Nodes.JsonArray(Enumerable.Range(0, 60).Select(i => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            { ["customer.name"] = "Alder", ["customer.tier"] = i % 2 == 0 ? "A" : "B", ["customer.account_code"] = "C1", ["customer.customer_id"] = i, ["customer.credit_limit"] = 1 }).ToArray());
        var pages = await Pages(report, new System.Text.Json.Nodes.JsonObject { ["rows"] = rows });
        Assert.True(pages.Length > 1);
        var words = pages.SelectMany(p => p.GetWords()).Select(w => w.Text).ToArray();
        Assert.Equal((60, own ? 30 : 60, own ? 30 : 60), (words.Count(w => w == "pages"), words.Count(w => w == "Alpha"), words.Count(w => w == "Beta")));
    }

    // The converter prints each line of such a text in its own font when the lines fit the box. It measures
    // them with the field names in the text.
    [Theory]
    [InlineData("Print Date", "Arial", true, true)]
    [InlineData("Print Time", "Arial", true, false)]
    [InlineData("Modification Date", "Arial", false, true)]
    [InlineData("Print Date", "Courier New", true, false)]
    [InlineData("Modification Time", "Times New Roman", true, false)]
    [InlineData("Print Time", "Verdana", false, true)]
    [InlineData("Print Date", "Verdana", false, false)]
    [InlineData("PRINT DATE", "Arial Rounded MT Bold", false, false)]
    public void ATextInTwoFontsKeepsItsLinesBesideTheReportsClock(string source, string font, bool bold, bool printer)
    {
        var differ = new List<int>();
        var boxes = new HashSet<int>();
        for (int width = 1500; width <= 6000; width += 15)
        {
            var text = new Majorsilence.Crystal.Model.Objects.TextObject
            {
                Name = "Head", Text = $"Statement {{{source}}}\nSecond line", Bounds = new(0, 0, width, 700),
                Format = new() { FontName = font, FontSize = 10 },
                // The converter measures a line in the font of its first run.
                Runs = [new("Statement ", font, 12, true, false, false), new($"{{{source}}}\n", font, 12, bold, false, false), new("Second line", "Arial", 9, false, false, false)]
            };
            var report = new ReportDefinition { Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 700, Objects = [text] }], PrinterName = printer ? "Printer" : null };
            var layout = new ReportLayout(9000, []) { Inputs = ReportDocument.Open(Sample("CustomerStatement.rpt")).Layout.Inputs };
            int Boxes(bool named)
            {
                using var specials = new PrintSpecialFields(report, [report]);
                if (named) specials.Mark(report, layout, new(2026, 12, 23));
                string rdl = new Majorsilence.Crystal.Converter.RdlConverter().Convert(report);
                Assert.Equal(named, !rdl.Contains("ExecutionTime", StringComparison.Ordinal));
                return rdl.Split("<Textbox ").Length;
            }
            int plain = Boxes(named: false);
            boxes.Add(plain);
            if (plain != Boxes(named: true)) differ.Add(width);
        }
        Assert.Empty(differ);
        Assert.Equal(2, boxes.Count);
    }

    [Fact]
    public void ATextInTwoFontsWithoutHeightKeepsThePrint()
    {
        var text = new Majorsilence.Crystal.Model.Objects.TextObject
        {
            Name = "Flat", Text = "Printed {Print Date}\nSecond", Bounds = new(0, 0, 9000, 0), Format = new() { FontName = "Arial", FontSize = 10 },
            Runs = [new("Printed {Print Date}\n", "Arial", 12, false, false, false), new("Second", "Arial", 9, false, false, false)]
        };
        var report = new ReportDefinition { Sections = [new Section { Type = SectionType.ReportHeader, HeightTwips = 300, Objects = [text] }] };
        using var specials = new PrintSpecialFields(report, [report]);
        specials.Mark(report, new ReportLayout(9000, []), new(2026, 12, 23));
        Assert.DoesNotContain("{Print Date}", ((Majorsilence.Crystal.Model.Objects.TextObject)report.Sections[0].Objects[0]).Text);
    }

    // The converter keeps a page footer out of the table only when it knows that no field in it reads data.
    [Theory]
    [InlineData("Print Date")]
    [InlineData("Modification Time")]
    public void ADateInPageFooterTextStaysInThePageFooter(string source)
    {
        var text = new Majorsilence.Crystal.Model.Objects.TextObject
        {
            Name = "Foot", Text = $"Printed {{{source}}}", Bounds = new(0, 0, 4000, 300), Format = new() { FontName = "Arial", FontSize = 10 }
        };
        var report = new ReportDefinition { Sections = [new Section { Type = SectionType.PageFooter, HeightTwips = 300, Objects = [text] }] };
        using var specials = new PrintSpecialFields(report, [report]);
        specials.Mark(report, new ReportLayout(9000, []) { Inputs = ReportDocument.Open(Sample("CustomerStatement.rpt")).Layout.Inputs }, new(2026, 12, 23));
        string rdl = new Majorsilence.Crystal.Converter.RdlConverter().Convert(report);
        specials.Rewrite(ref rdl, []);
        var footer = System.Xml.Linq.XDocument.Parse(rdl).Descendants().Where(e => e.Name.LocalName == "PageFooter").ToArray();
        Assert.Contains("PrintSpecialFields.At(", Assert.Single(footer).Value);
    }

    [Theory]
    [InlineData("th-TH")]
    [InlineData("fa-IR")]
    public async Task TheReportsClockInTextIsTheSameMomentInEveryCalendar(string culture)
    {
        var data = System.Text.Json.Nodes.JsonNode.Parse("""{"reportDate":"2026-12-23","reportTime":"23:04:05","rows":[{"customer.customer_id":1,"customer.name":"Marker"}],"subreports":{"/1":[]}}""")!;
        byte[] report = TextWith("Print Date", "Print Time");
        var moment = new DateTime(2026, 12, 23, 23, 4, 5);
        System.Globalization.CultureInfo.CurrentCulture = new(culture);
        string text = string.Concat((await Pages(report, data)).SelectMany(p => p.Letters).Select(l => l.Value).Where(v => !string.IsNullOrWhiteSpace(v)));
        // The year is 2569 in Thailand and 1405 in Iran.
        Assert.DoesNotContain("2026", moment.ToString("d"));
        Assert.Contains(moment.ToString("d"), text);
    }

    [Theory]
    [InlineData("Page Number", "Record Number")]
    [InlineData("Record Number", "Print Date")]
    public async Task TextPrintsTheSameWithoutRowsBesideFieldsWithTheirNames(string first, string second)
    {
        var data = System.Text.Json.Nodes.JsonNode.Parse("""{"reportDate":"2025-10-31","rows":[],"parameters":{},"subreports":{"/1":[]}}""")!;
        byte[] report = TextWith(first, second);
        var expected = await Pages(report, data);
        foreach (string name in new[] { first, second })
        {
            report = WithParameter(report, "", name);
            data["parameters"]![name] = "other value";
        }
        Assert.Equal(expected.Select(Letters), (await Pages(report, data)).Select(Letters));
    }

    [Fact]
    public async Task ADateInAGroupFooterOfCellsPrintsItsValue()
    {
        // A text under each column of the details makes the footer a row of cells.
        byte[] report = Sample("GroupDrawingsSpan.rpt");
        report = ReportDocument.Open(report).DeleteControl(ReportDocument.Open(report).Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "GroupSum1").Id);
        int footer = Section(ReportDocument.Open(report).Layout, "Group footer 0");
        (int Left, int Width)[] columns = [(0, 1800), (1800, 1000), (2800, 900), (3700, 1100), (4800, 1900), (6700, 1400), (8100, 1100), (9200, 1267)];
        for (int i = 0; i < columns.Length; i++)
            report = ReportDocument.Open(report).InsertControl(new("", footer, "Text", "Foot" + i, new(columns[i].Left, 0, columns[i].Width, 240), i == 4 ? "On {Print Date}" : "F" + i));
        var pages = await Pages(report, System.Text.Json.Nodes.JsonNode.Parse(
            """{"reportDate":"2025-10-31","rows":[{"name":"Alder","tier":"Key","account_code":"A","credit_limit":1}]}""")!);
        string text = string.Join(" ", pages.SelectMany(p => p.GetWords()).Select(w => w.Text));
        Assert.DoesNotContain("RptStudioSpecial", text);
        Assert.Contains("On 10/31/2025", text);
    }

    [Fact]
    public async Task ASubreportInThePageFooterKeepsItsOwnPageNumber()
    {
        byte[] child = Place(Sample("BasicSyntax.rpt"), "", "Report header", "Page N of M", new(4000, 0, 2400, 240));
        async Task<UglyToad.PdfPig.Content.Page[]> Print(byte[] embedded)
        {
            var parent = ReportDocument.Open(Sample("BasicSyntax.rpt"));
            byte[] report = parent.InsertControl(new("", Section(parent.Layout, "Page footer"), "Subreport", "Foot", new(0, 0, 10000, 580)) { Report = embedded, ReportName = "Foot.rpt" });
            var rows = Enumerable.Range(1, 130).Select(i => new { name = "Row" + i, tier = "Key", account_code = "A", credit_limit = i });
            var pages = await Pages(report, JsonSerializer.SerializeToNode(new { rows, subreports = new { Foot = new[] { new { name = "Child", tier = "Key", account_code = "A", credit_limit = 1 } } } })!);
            Assert.True(pages.Length > 1);
            return pages;
        }
        var expected = await Print(child);
        Assert.All(expected, page => Assert.Contains("Page1of1", string.Concat(page.Letters.Select(l => l.Value)).Replace(" ", "")));
        Assert.Equal(expected.Select(Letters), (await Print(WithParameter(child, "", "Page N of M"))).Select(Letters));
    }

    [Fact]
    public async Task EditorsPlaceMoveAndReopenTheAddedFields()
    {
        static async Task<byte[]> Run(string command, byte[] file, byte[]? request = null)
        {
            using var input = new MemoryStream();
            await Host.EngineTransport.WriteInputAsync(input, file, request, null);
            input.Position = 0;
            using var output = new MemoryStream();
            using var error = new StringWriter();
            Assert.True(await EditorWorker.Run([command], input, output, error) == 0, error.ToString());
            return output.ToArray();
        }
        static async Task<Host.TemplateLayout> Inspect(byte[] file) =>
            Host.EngineJson.Deserialize<Host.TemplateLayout>(await Run("inspect", file));

        var fields = new (string Source, string Section, byte Code)[] {
            ("Record Number", "Details", 6), ("Total Page Count", "Page footer", 9), ("Report Comments", "Report header", 11) };
        foreach (var original in new[] { Sample("CustomerStatement.rpt"), ReportDocument.CreateBlank() })
        {
            byte[] current = original;
            for (int i = 0; i < fields.Length; i++)
            {
                var (source, section, _) = fields[i];
                var layout = await Inspect(current);
                Assert.Contains(layout.ReportFields!, f => f.Kind == "Special" && f.Source == source);
                current = await Run("edit-v1", current, Host.EngineJson.Serialize(new Host.TemplateWrite
                {
                    Revision = layout.Revision!,
                    Changes = new() { Revision = layout.Revision, WriteVersion = layout.WriteVersion },
                    Insert = new Host.TemplateInsertion { Section = Array.FindIndex(layout.Sections, s => s.Name == section),
                        Kind = "Field", Name = "Added" + i, Binding = source, BindingKind = "Special", Bounds = new() { Width = 900, Height = 240 } }
                }));
                layout = await Inspect(current);
                var placed = layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Added" + i);
                var changes = new Host.TemplateChanges { Revision = layout.Revision, WriteVersion = layout.WriteVersion };
                changes.Bounds[placed.Id] = new() { Left = 1500, Top = 15, Width = 1800, Height = 225 };
                current = await Run("edit-v1", current, Host.EngineJson.Serialize(new Host.TemplateWrite { Revision = layout.Revision!, Changes = changes }));
            }
            var reopened = ReportDocument.Open(current).Layout;
            for (int i = 0; i < fields.Length; i++)
            {
                var (source, section, code) = fields[i];
                var placed = reopened.Sections[Section(reopened, section)].Objects.Single(o => o.Name == "Added" + i);
                Assert.Equal((source, new ObjectBounds(1500, 15, 1800, 225)), (placed.Binding, placed.Bounds));
                AssertNativePlacement(current, "", "Added" + i, source, code);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordNumberIsStoredInItsOwnSubreport(bool newDocument)
    {
        byte[] original = Sample("CustomerStatement.rpt");
        if (newDocument)
            original = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(
                new("", 0, "Subreport", "NewChild", new(0, 0, 3600, 720)) { CreateSubreport = true, ReportName = "Child" });
        var child = Assert.Single(ReportDocument.Open(original).Layout.Subreports);
        byte[] saved = Place(original, child.Id, "Details", "Record Number", new(0, 0, 900, 240));

        var document = ReportDocument.Open(saved);
        var layout = Assert.Single(document.Layout.Subreports).Layout;
        var placed = layout.Sections[Section(layout, "Details")].Objects.Single(o => o.Name == "RecordNumber");
        var changes = new DesignChanges();
        changes.Bounds[placed.Id] = new(1500, 15, 900, 225);
        byte[] moved = document.SaveDesign(changes);

        layout = Assert.Single(ReportDocument.Open(moved).Layout.Subreports).Layout;
        placed = layout.Sections[Section(layout, "Details")].Objects.Single(o => o.Name == "RecordNumber");
        Assert.Equal(("Record Number", new ObjectBounds(1500, 15, 900, 225)), (placed.Binding, placed.Bounds));
        AssertNativePlacement(moved, "Subdocument " + child.Id.TrimStart('/'), "RecordNumber", "Record Number", 6);
        Assert.DoesNotContain(ReportDocument.Open(moved).Layout.Sections.SelectMany(s => s.Objects), o => o.Name == "RecordNumber");
    }

    [Fact]
    public async Task EveryPagePrintsItsCountCommentsAndTheRecordNumbersOfEachReport()
    {
        byte[] current = WithComments(Sample("CustomerStatement.rpt"), "Draft \"B\" for review");
        current = Place(current, "", "Page footer", "Total Page Count", new(0, 0, 900, 240));
        current = Place(current, "", "Page footer", "Report Comments", new(1200, 0, 4000, 240));
        // Existing fields beside them keep their own values.
        current = Place(current, "", "Page footer", "Print Date", new(5600, 0, 2000, 240));
        current = Place(current, "", "Page footer", "Page Number", new(8000, 0, 900, 240));
        current = Place(current, "", "Details", "Record Number", new(0, 480, 900, 240));
        current = Place(current, "/1", "Details", "Record Number", new(0, 260, 900, 240), "ChildRecord");

        var data = System.Text.Json.Nodes.JsonNode.Parse(Sample("StatementFields.json"))!;
        data["subreports"] = new System.Text.Json.Nodes.JsonObject { ["/1"] = ChildRows(71, 72, 73) };
        using var rows = JsonDocument.Parse(data.ToJsonString());
        var print = await PrintedReport.RenderAsync(current, rows.RootElement);

        int count = PrintedReport.ReadPage(print.Pdf, 1).Count;
        Assert.True(count >= 2);
        var pages = Enumerable.Range(1, count).Select(n => PrintedReport.ReadPage(print.Pdf, n).Text.ReplaceLineEndings("\n")).ToArray();
        for (int i = 0; i < count; i++)
            Assert.Contains($"{count} Draft \"B\" for review 10/31/2025 {i + 1}", pages[i]);
        string text = string.Join("\n", pages);
        // Two statement rows in the main report and three in its subreport, each numbered from one.
        Assert.Matches(@"81\.25 0\.00 81\.25\n1\n", text);
        Assert.Matches(@"93\.50 0\.00 93\.50\n2\n", text);
        Assert.Matches(@"71\.50\n1\n", text);
        Assert.Matches(@"72\.50\n2\n", text);
        Assert.Matches(@"73\.50\n3\n", text);
    }

    [Fact]
    public async Task ANewReportPrintsItsOwnCountAndComments()
    {
        byte[] current = WithComments(ReportDocument.CreateBlank(), "New draft");
        current = Place(current, "", "Page footer", "Total Page Count", new(0, 0, 900, 240));
        current = Place(current, "", "Page footer", "Report Comments", new(1200, 0, 4000, 240));
        using var rows = JsonDocument.Parse("""{"rows":[],"reportDate":"2025-10-31"}""");
        var page = PrintedReport.ReadPage((await PrintedReport.RenderAsync(current, rows.RootElement)).Pdf, 1);
        Assert.Contains($"{page.Count} New draft", page.Text);
    }
}
