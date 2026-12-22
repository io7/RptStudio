using System.Text.Json;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class EmbeddedTextElementTests
{
    // Tests marked InvariantCulture expect a number as en-US prints it. A print-time formula in a text
    // object prints its number in the machine's culture ("1,00" under nb-NO), the same formula in a
    // field object in the report's ("1.00"). Which of the two SP40 does is unmeasured.

    // SP40 wrote two occurrences of customer.account_code. Only the first has three
    // conditional fonts. The adjoining words are plain Arial, 8 points.
    private static readonly byte[] Template = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "MixedTextFields.rpt"));
    private static readonly string[] FontKeys = ["FontName", "FontStyle", "FontSize", "Underline", "Strikeout", "FontColor"];
    private static LayoutObject Owner(ReportDocument doc) => doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "SizeProbe");
    private static FormatTarget Target(ReportDocument doc, int element) => new("", Owner(doc).FormatIndex!.Value) { TextElement = element };
    private static IReadOnlyList<FormatProperty> Fields(ReportDocument doc, int element) => doc.InspectFormat(Target(doc, element)).Properties;
    private static readonly JsonElement SequenceRows = JsonSerializer.SerializeToElement(new
    {
        rows = new[] { new Dictionary<string, object> { ["customer.customer_id"] = 1, ["customer.account_code"] = "AL-1" },
            new Dictionary<string, object> { ["customer.customer_id"] = 2, ["customer.account_code"] = "BI-2" } },
        subreports = new Dictionary<string, object[]> { ["/1"] = [] }
    });

    private static JsonElement SequenceRowsAt(string date, string time) => JsonSerializer.SerializeToElement(new
    {
        reportDate = date, reportTime = time, rows = SequenceRows.GetProperty("rows"), subreports = SequenceRows.GetProperty("subreports")
    });

    private static byte[] PrintSequence(string expression, string type = "Number")
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "EmbeddedPrintCounter.rpt")));
        var field = doc.Layout.Scripts.Single(s => s.Name == "SelectedSequence");
        return doc.SetScript(new("", field.Name, "Crystal", type, expression) { Ordinal = field.Ordinal });
    }

    // The printed number follows the machine's culture (see the class comment).
    [Theory, InvariantCulture]
    [InlineData("WhilePrintingRecords; Global NumberVar PositionCount; PositionCount := PositionCount + 1; PositionCount", true, false, false, "2.00")]
    [InlineData("WhilePrintingRecords; Global NumberVar PositionCount; PositionCount := PositionCount + 1; PositionCount", false, false, false, "2.00")]
    [InlineData("WhilePrintingRecords; RecordNumber", true, false, false, "2.00")]
    [InlineData("WhilePrintingRecords; PageNumber", true, false, false, "1.00")]
    [InlineData("WhilePrintingRecords; PageNumber", true, true, false, "2.00")]
    [InlineData("WhilePrintingRecords; PageNumber", true, true, true, "2.00")]
    [InlineData("{customer.customer_id}", true, false, false, "2.00")]
    public async Task EmbeddedNamedFormulaPrintsOnceAndItsSelectedConditionUsesThatValue(string expression, bool condition, bool pageBreak, bool grow, string secondRow)
    {
        // SP40 saved this report with two instances of the same formula in one paragraph.
        // Its second occurrence tests the raw number for blue (1) or red (>1).
        var bytes = PrintSequence(expression);
        if (!condition)
        {
            var doc = ReportDocument.Open(bytes);
            bytes = doc.SetObjectFormat(new(Target(doc, 3), [new("FontColor", Formula: "")]));
        }
        if (pageBreak)
            bytes = ReportDocument.Open(bytes).SetObjectFormat(new(new("", Section: 2), [new("NewPageAfter", Formula: "Not OnLastRecord")]));
        if (grow)
        {
            var doc = ReportDocument.Open(bytes);
            bytes = doc.SetObjectFormat(new(new("", Owner(doc).FormatIndex!.Value), [new("CanGrow", "true")]));
        }
        var print = await PrintedReport.RenderAsync(bytes, SequenceRows);
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        Assert.Equal(pageBreak ? 2 : 1, pdf.NumberOfPages);
        int row = 0;
        foreach (var page in pdf.GetPages())
        {
            var words = page.GetWords().ToArray();
            for (int i = 0; i < words.Length; i++)
            {
                if (words[i].Text != "SEQLEFT") continue;
                string number = row++ == 0 ? "1.00" : secondRow;
                Assert.Equal(new[] { "SEQLEFT", number, "SEQMIDDLE", number, "SEQEND" }, words.Skip(i).Take(5).Select(w => w.Text));
                Assert.Equal((0d, 0d, 0d), words[i + 1].Letters[0].Color.ToRGBValues());
                Assert.Equal(!condition ? (0d, 0d, 0d) : number == "1.00" ? (0d, 0d, 1d) : (1d, 0d, 0d),
                    words[i + 3].Letters[0].Color.ToRGBValues());
            }
        }
        Assert.Equal(2, row);
    }

    // The printed number follows the machine's culture (see the class comment).
    [Fact, InvariantCulture]
    public async Task EmbeddedPrintTimeFormulaUsesTheReportClockForItsOwnFontCondition()
    {
        var doc = ReportDocument.Open(PrintSequence("WhilePrintingRecords; Hour(PrintTime) + RecordNumber"));
        var bytes = doc.SetObjectFormat(new(Target(doc, 3), [new("FontColor", Formula: "If CurrentFieldValue=24 Then crBlue Else crRed")]));
        var print = await PrintedReport.RenderAsync(bytes, SequenceRowsAt("2033-01-02", "23:04:05"));
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        var words = pdf.GetPage(1).GetWords().ToArray();
        var selected = words.Where((w, i) => i > 0 && words[i - 1].Text == "SEQMIDDLE").ToArray();
        Assert.Equal(new[] { "24.00", "25.00" }, selected.Select(w => w.Text));
        Assert.Equal((0d, 0d, 1d), selected[0].Letters[0].Color.ToRGBValues());
        Assert.Equal((1d, 0d, 0d), selected[1].Letters[0].Color.ToRGBValues());
    }

    [Fact]
    public async Task SelectedFontReadsTheDateAndTimePartsOfAnEmbeddedPrintTimestamp()
    {
        var doc = ReportDocument.Open(PrintSequence("WhilePrintingRecords; CurrentDateTime", "DateTime"));
        const string color = "If Year(CurrentFieldValue)=2004 And Hour(CurrentFieldValue)=13 And Second(CurrentFieldValue)=36 Then crBlue Else crRed";
        var bytes = doc.SetObjectFormat(new(Target(doc, 3), [new("FontColor", Formula: color)]));
        var print = await PrintedReport.RenderAsync(bytes, SequenceRowsAt("2004-07-14", "13:24:36"));
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        var words = pdf.GetPage(1).GetWords().ToArray();
        int occurrences = 0;
        for (int i = 0; i < words.Length; i++)
        {
            if (words[i].Text != "SEQMIDDLE") continue;
            var selected = words.Skip(i + 1).TakeWhile(w => w.Text != "SEQEND").ToArray();
            Assert.Contains("2004", string.Concat(selected.Select(w => w.Text)));
            Assert.All(selected.SelectMany(w => w.Letters), letter => Assert.Equal((0d, 0d, 1d), letter.Color.ToRGBValues()));
            occurrences++;
        }
        Assert.Equal(2, occurrences);
    }

    // The printed number follows the machine's culture (see the class comment).
    [Theory, InvariantCulture]
    [InlineData("Number", "WhilePrintingRecords; RecordNumber + 0.004", "CurrentFieldValue > 1.003 And CurrentFieldValue < 1.005", "1.00", "2.00")]
    [InlineData("String", "WhilePrintingRecords; If RecordNumber = 1 Then \"<&>\" Else \"END&OK\"", "CurrentFieldValue = \"<&>\"", "<&>", "END&OK")]
    public async Task SelectedFontReadsTheTypedValueBeforeFormattingOrHtmlEscaping(string type, string expression, string predicate, string first, string second)
    {
        var doc = ReportDocument.Open(PrintSequence(expression, type));
        var file = doc.SetObjectFormat(new(Target(doc, 3), [new("FontColor", Formula: $"If {predicate} Then crBlue Else crRed")]));
        var print = await PrintedReport.RenderAsync(file, SequenceRows);
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        var words = pdf.GetPage(1).GetWords().ToArray();
        var starts = words.Select((word, index) => (word, index)).Where(w => w.word.Text == "SEQLEFT").Select(w => w.index).ToArray();
        Assert.Equal(2, starts.Length);
        foreach (var (start, index) in starts.Select((start, i) => (start, i)))
        {
            Assert.Equal(index == 0 ? first : second, words[start + 1].Text);
            Assert.Equal(words[start + 1].Text, words[start + 3].Text);
            Assert.Equal((0d, 0d, 0d), words[start + 1].Letters[0].Color.ToRGBValues());
            Assert.Equal(index == 0 ? (0d, 0d, 1d) : (1d, 0d, 0d), words[start + 3].Letters[0].Color.ToRGBValues());
        }
    }

    // The printed number follows the machine's culture (see the class comment).
    [Theory, InvariantCulture]
    [InlineData("WhilePrintingRecords; Global NumberVar PositionCount; PositionCount := PositionCount + 1; PositionCount")]
    [InlineData("WhilePrintingRecords; RecordNumber")]
    [InlineData("WhilePrintingRecords; PageNumber")]
    public async Task EmptyDetailsStillPrintTheNamedValueAndItsSelectedFont(string expression)
    {
        using var empty = JsonDocument.Parse("""{"rows":[],"subreports":{"/1":[]}}""");
        var print = await PrintedReport.RenderAsync(PrintSequence(expression), empty.RootElement);
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        var words = pdf.GetPage(1).GetWords().ToArray();
        int at = Array.FindIndex(words, word => word.Text == "SEQLEFT");
        Assert.InRange(at, 0, words.Length - 5);
        Assert.Equal(new[] { "SEQLEFT", "1.00", "SEQMIDDLE", "1.00", "SEQEND" }, words.Skip(at).Take(5).Select(w => w.Text));
        Assert.Equal((0d, 0d, 0d), words[at + 1].Letters[0].Color.ToRGBValues());
        Assert.Equal((0d, 0d, 1d), words[at + 3].Letters[0].Color.ToRGBValues());
    }

    // The printed number follows the machine's culture (see the class comment).
    [Theory, InvariantCulture]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATextObjectContainingOnlyTheCounterShowsTheValueReadByTheReportFooter(bool empty)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "EmbeddedSingleCounter.rpt")));
        Assert.Equal("{@SelectedSequence}", Assert.Single(Owner(doc).TextElements!).Text);
        doc = ReportDocument.Open(doc.SetObjectFormat(new(Target(doc, 0), [new("FontColor", Formula: "If CurrentFieldValue=1 Then crBlue Else crRed")])));
        doc = ReportDocument.Open(doc.SetScript(new("", "CounterAtFooter", "Crystal", "String",
            """WhilePrintingRecords; Global NumberVar PositionCount; "ONLYEND" & ToText(PositionCount,0,"")""")));
        var bytes = doc.InsertControl(new("", 3, "Field", "FinalCounter", new(1900, 0, 3200, 240)) { BindingKind = "Formula", Binding = "@CounterAtFooter" });
        using var blank = JsonDocument.Parse("""{"rows":[],"subreports":{"/1":[]}}""");
        var print = await PrintedReport.RenderAsync(bytes, empty ? blank.RootElement : SequenceRows);
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        var words = pdf.GetPages().SelectMany(p => p.GetWords()).ToArray();
        Assert.Contains(words, w => w.Text == (empty ? "ONLYEND1" : "ONLYEND2"));
        Assert.Single(words, w => w.Text == "1.00" && w.Letters[0].Color.ToRGBValues() == (0d, 0d, 1d));
        Assert.Equal(empty ? 0 : 1, words.Count(w => w.Text == "2.00" && w.Letters[0].Color.ToRGBValues() == (1d, 0d, 0d)));
    }

    // The printed number follows the machine's culture (see the class comment).
    [Theory, InvariantCulture]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmbeddedPrintFormulaKeepsItsNullTreatmentWhenTheDatabaseHasNoRows(bool defaults)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "EmbeddedSingleCounter.rpt")));
        var formula = doc.Layout.Scripts.Single(s => s.Name == "SelectedSequence");
        doc = ReportDocument.Open(doc.SetScript(new("", formula.Name, "Crystal", "Number",
            "WhilePrintingRecords; {customer.customer_id} * 2") { Ordinal = formula.Ordinal, DefaultValuesForNulls = defaults }));
        var bytes = doc.SetObjectFormat(new(Target(doc, 0), [new("FontColor", Formula: "If CurrentFieldValue=1 Then crBlue Else crRed")]));
        using var empty = JsonDocument.Parse("""{"rows":[],"subreports":{"/1":[]}}""");
        var print = await PrintedReport.RenderAsync(bytes, empty.RootElement);
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        // The report contains a separate grand total to the right. Inspect the selected detail field.
        var printed = pdf.GetPage(1).GetWords().Where(w => w.BoundingBox.Left is > 92 and < 100 && w.Text == "0.00");
        if (defaults) Assert.Equal((1d, 0d, 0d), Assert.Single(printed).Letters[0].Color.ToRGBValues());
        else Assert.Empty(printed);
    }

    // SP40 AccSub prints one empty Details band with the shared read below
    // the absent child. The linked frame does not grow or draw a border.
    [Theory, InvariantCulture]
    [InlineData("[]")]
    [InlineData("[{\"customer.name\":\"NoKey\"}]")]
    [InlineData("[{\"customer.customer_id\":11,\"customer.name\":\"Excluded\"}]")]
    public async Task NoSelectedParentPrintsItsSharedValueWithoutRunningTheLinkedChild(string rows)
    {
        var file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "EmbeddedSingleCounter.rpt"));
        using var data = JsonDocument.Parse("{\"rows\":" + rows + ",\"subreports\":{\"/1\":[]}}");
        var print = await PrintedReport.RenderAsync(file, data.RootElement);
        if (rows.Contains("NoKey", StringComparison.Ordinal)) Assert.Contains("no column for customer.customer_id.", Assert.Single(print.Warnings));
        else Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        var page = Assert.Single(pdf.GetPages());
        var words = page.GetWords().ToArray();
        Assert.DoesNotContain(words, w => w.Text is "NoKey" or "Excluded");
        Assert.Single(words, w => w.Text == "1.00" && w.BoundingBox.Left is > 92 and < 100);
        Assert.Single(words, w => w.Text == "0.00" && w.BoundingBox.Left is > 420 and < 430);
        Assert.Single(words, w => w.Text == "0.00" && w.BoundingBox.Left > 530);
        var caption = Assert.Single(words, w => w.Text == "Grand");
        Assert.InRange(page.Height - caption.Letters[0].StartBaseLine.Y, 186, 188);
        Assert.DoesNotContain(page.Paths, p => p.IsStroked && p.GetBoundingRectangle() is { } box &&
            box.Left is > 270 and < 280 && box.Height > 10);
    }

    [Theory, InvariantCulture]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyParentOmitsTheLinkedFrameEvenWithDuplicateColumnNames(bool duplicate)
    {
        var file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "EmbeddedSingleCounter.rpt"));
        var layout = ReportDocument.Open(file).Layout;
        using var stream = new MemoryStream(file);
        var report = RptParser.Parse(stream).Report!;
        var key = report.Fields.OfType<DatabaseField>().First(f => f.ColumnName == "customer_id");
        if (duplicate)
            report.Fields.Insert(0, new DatabaseField { TableName = "alternate", ColumnName = key.ColumnName,
                Name = key.Name, DataType = key.DataType });
        using var data = JsonDocument.Parse("""{"rows":[],"subreports":{"/1":[]}}""");
        var input = PrintData.Read(data.RootElement, report);
        var print = await ModelPrinter.RenderAsync(report, input, new HashSet<string>(), layout: layout);
        using var pdf = PdfDocument.Open(print.Pdf);
        var page = Assert.Single(pdf.GetPages());
        var caption = Assert.Single(page.GetWords(), w => w.Text == "Grand");
        Assert.InRange(page.Height - caption.Letters[0].StartBaseLine.Y, 186, 188);
        Assert.DoesNotContain(page.Paths, p => p.IsStroked && p.GetBoundingRectangle() is { } box &&
            box.Left is > 270 and < 280 && box.Height > 10);
    }

    [Fact]
    public async Task ARealZeroParentKeyStillPrintsItsLinkedRow()
    {
        var file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "EmbeddedSingleCounter.rpt"));
        using var data = JsonDocument.Parse("""
            {"rows":[{"customer.customer_id":0,"customer.name":"RealZero"}],
             "subreports":{"/1":[{"invoice.customer_id":0,"invoice.invoice_id":742,"invoice.amount_gross":198},
                                 {"invoice.customer_id":1,"invoice.invoice_id":953,"invoice.amount_gross":345}]}}
            """);
        var print = await PrintedReport.RenderAsync(file, data.RootElement);
        Assert.Empty(print.Warnings);
        var text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Contains("RealZero", text);
        Assert.Contains("742", text);
        Assert.DoesNotContain("953", text);
    }

    [Fact]
    public void NativeFontScopeDistinguishesTheTwoOccurrencesAndTheAdjacentWords()
    {
        var report = ReportDocument.Open(Template);
        var obj = Owner(report);
        Assert.Equal(new[] { "LITLEFT ", "{customer.account_code}", " LITRIGHT ", "{customer.account_code}" }, obj.TextElements!.Select(e => e.Text));
        foreach (int index in new[] { 0, 1, 2, 3 })
        {
            var rows = Fields(report, index);
            Assert.Equal(FontKeys, rows.Select(p => p.Key));
            Assert.All(rows, property => Assert.Equal(index is 1 or 3, property.ResultType != null));
            Assert.Equal(index == 1 ? 3 : 0, rows.Count(p => p.Formula != null));
        }
        var wholeFont = report.InspectFormat(new("", obj.FormatIndex!.Value) { FormatDialog = true }).Properties.Where(p => p.Tab == "Font").ToArray();
        Assert.Equal(new[] { "StoredFace", "StoredSize" }, wholeFont.Select(p => p.Key));
        Assert.All(wholeFont, p => Assert.Null(p.ResultType));
        Assert.Throws<ArgumentException>(() => report.SetObjectFormat(new(Target(report, 0), [new("Strikeout", Formula: "True")])));
        Assert.Throws<ArgumentException>(() => report.SetObjectFormat(new(Target(report, 3), [new("ObjectName", "Other")])));
        Assert.Throws<ArgumentException>(() => report.InspectFormat(Target(report, 4)));
    }

    [Fact]
    public void CombinedEditWritesOnlyTheSelectedOccurrenceAndPreservesConditionalDefaults()
    {
        var source = ReportDocument.Open(Template);
        var before = source.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "SizeProbe");
        var edit = new ObjectFormatChange(Target(source, 3), [
            new("FontName", "Courier New", Formula: "\"Arial\""), new("FontStyle", "3", Formula: "1"),
            new("FontSize", "10", Formula: "16"), new("Underline", "true", Formula: "False"),
            new("Strikeout", "true", Formula: "True"), new("FontColor", "#285A71", Formula: "crRed") ]);
        var saved = source.SetObjectFormat(edit);
        var after = ReportDocument.Open(saved);
        for (int i = 0; i < 3; i++) Assert.Equal(JsonSerializer.Serialize(Fields(source, i)), JsonSerializer.Serialize(Fields(after, i)));
        var rows = Fields(after, 3);
        foreach (var setting in edit.Properties)
        {
            var property = Assert.Single(rows, p => p.Key == setting.Key);
            Assert.Equal(setting.Value, property.Value);
            Assert.Equal(setting.Formula, property.Formula);
        }
        Assert.Equal(saved, after.SetObjectFormat(edit));
        var changed = ReportDocument.Open(after.SetObjectFormat(new(Target(after, 2), [new("FontName", "Courier New"), new("Strikeout", "true")])));
        Assert.Equal(JsonSerializer.Serialize(Fields(after, 3)), JsonSerializer.Serialize(Fields(changed, 3)));
        Assert.Equal(before.Text, Owner(changed).Text);
        Assert.True(Owner(changed).TextElements![2].Font.Strikeout);
    }

    [Fact]
    public async Task CenteredAndIndentedMixedParagraphsKeepTheirOwnLineOrigins()
    {
        // In the genuine SP40 PDF the first paragraph is centered and the second starts at
        // 132pt on both records (object at 96pt with a 720-twip indent).
        var report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "MixedTextParagraphs.rpt"));
        using var json = JsonDocument.Parse("""{"rows":[{"customer.customer_id":1,"customer.account_code":"AL-1"},{"customer.customer_id":2,"customer.account_code":"BI-2"}],"subreports":{"/1":[]}}""");
        using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(report, json.RootElement)).Pdf);
        var words = pdf.GetPages().SelectMany(p => p.GetWords()).ToArray();
        var first = words.Where(w => w.Text == "LITLEFT").ToArray();
        var second = words.Where(w => w.Text == "INDENTED").ToArray();
        Assert.Equal(2, first.Length);
        Assert.Equal(2, second.Length);
        Assert.All(first, w => Assert.InRange(w.Letters[0].StartBaseLine.X, 217, 235));
        Assert.All(second, w => Assert.Equal(132, w.Letters[0].StartBaseLine.X, 1));
    }

    [Fact]
    public async Task GrowingRowsMeasureTheSelectedFieldAtItsRecordDependentSize()
    {
        var source = ReportDocument.Open(Template);
        var owner = Owner(source);
        source = ReportDocument.Open(source.SaveDesign(new DesignChanges { Bounds = { [owner.Id] = owner.Bounds with { Width = 1080, Height = 180 } } }));
        source = ReportDocument.Open(source.SetObjectFormat(new(new("", Owner(source).FormatIndex!.Value), [new("CanGrow", "true")])));
        using var json = JsonDocument.Parse("""{"rows":[{"customer.customer_id":1,"customer.account_code":"AL-1"},{"customer.customer_id":2,"customer.account_code":"BI-2"}],"subreports":{"/1":[]}}""");
        async Task<double[]> Baselines(PropertyEdit size)
        {
            var saved = source.SetObjectFormat(new(Target(source, 3), [size]));
            var result = await PrintedReport.RenderAsync(saved, json.RootElement);
            Assert.DoesNotContain(result.Warnings, s => s.StartsWith("Print variables:"));
            using var pdf = PdfDocument.Open(result.Pdf);
            return pdf.GetPages().SelectMany(p => p.GetWords()).Where(w => w.Text == "LITLEFT").Select(w => w.Letters[0].StartBaseLine.Y).ToArray();
        }
        // SP40 lays out these two reports identically, including the record below the growing label.
        var fixedSize = await Baselines(new("FontSize", "28"));
        Assert.Equal(2, fixedSize.Length);
        Assert.Equal(fixedSize, await Baselines(new("FontSize", Formula: "If RecordNumber>0 Then 28 Else 8")));
    }

    [Fact]
    public async Task PrintedWordsKeepTheirOwnSizeWeightAndBothStrokesAcrossRows()
    {
        var source = ReportDocument.Open(Template);
        // The second occurrence has a fixed strike and a row-specific underline. Its
        // sibling's original size/strike/underline must survive this edit and reopen.
        var saved = source.SetObjectFormat(new(Target(source, 3), [
            new("Strikeout", "true"), new("Underline", Formula: "CurrentFieldValue = \"BI-2\"") ]));
        using var json = JsonDocument.Parse("""{"rows":[{"customer.customer_id":1,"customer.account_code":"AL-1"},{"customer.customer_id":2,"customer.account_code":"BI-2"}],"subreports":{"/1":[]}}""");
        var printed = await PrintedReport.RenderAsync(saved, json.RootElement);
        using var pdf = PdfDocument.Open(printed.Pdf, new ParsingOptions { ClipPaths = true });
        int count = 0;
        foreach (var page in pdf.GetPages())
        {
            var words = page.GetWords().ToArray();
            var marks = page.Paths.Where(p => p.IsStroked).Select(p => p.GetBoundingRectangle()).Where(r => r.HasValue && r.Value.Height < 1).ToArray();
            foreach (var marker in words.Where(w => w.Text == "LITLEFT"))
            {
                double y = marker.Letters[0].StartBaseLine.Y;
                var siblings = words.Where(w => (w.Text is "AL-1" or "BI-2") && Math.Abs(w.Letters[0].StartBaseLine.Y - y) < 6 &&
                    w.Letters[0].StartBaseLine.X > marker.BoundingBox.Left).OrderBy(w => w.BoundingBox.Left).ToArray();
                Assert.Equal(2, siblings.Length);
                bool firstRow = siblings[0].Text == "AL-1";
                foreach (var (word, i) in siblings.Select((w, i) => (w, i)))
                {
                    var letter = word.Letters[0];
                    Assert.Equal(i == 0 && firstRow ? 14.3 : 7.15, letter.PointSize, 2);
                    Assert.DoesNotContain("Bold", letter.FontName, StringComparison.OrdinalIgnoreCase);
                    double x = (word.BoundingBox.Left + word.BoundingBox.Right) / 2;
                    var ink = marks.Where(m => m!.Value.Left < x && m.Value.Right > x && Math.Abs(m.Value.Top - letter.StartBaseLine.Y) < letter.PointSize * .6).ToArray();
                    Assert.Equal(i == 1 || firstRow, ink.Any(m => m!.Value.Top > letter.StartBaseLine.Y));
                    Assert.Equal(i == 0 ? firstRow : !firstRow, ink.Any(m => m!.Value.Top < letter.StartBaseLine.Y));
                }
                Assert.Equal(7.15, marker.Letters[0].PointSize, 2);
                count++;
            }
        }
        Assert.Equal(2, count);
    }

    [Theory]
    [InlineData("PageNumber", true)]
    [InlineData("RecordNumber", true)]
    [InlineData("PageNumber", false)]
    [InlineData("RecordNumber", false)]
    public async Task PrintedFieldColorUsesItsPlacementAndPreservesTheRecordFont(string position, bool pageBreak)
    {
        var source = ReportDocument.Open(Template);
        if (pageBreak) source = ReportDocument.Open(source.SetObjectFormat(new(new("", Section: 2), [new("NewPageAfter", Formula: "Not OnLastRecord")])));
        source = ReportDocument.Open(source.SetObjectFormat(new(Target(source, 1), [new("FontColor", Formula: "If RecordNumber=1 Then crBlack Else crYellow")])));
        var saved = source.SetObjectFormat(new(Target(source, 3), [
            new("FontColor", Formula: $"If {position}=1 Then crRed Else crBlue"),
            new("FontName", Formula: "If CurrentFieldValue = \"AL-1\" Then \"Courier New\" Else \"Arial\"") ]));
        using var json = JsonDocument.Parse("""{"rows":[{"customer.customer_id":1,"customer.account_code":"AL-1"},{"customer.customer_id":2,"customer.account_code":"BI-2"}],"subreports":{"/1":[]}}""");
        var printed = await PrintedReport.RenderAsync(saved, json.RootElement);
        Assert.DoesNotContain(printed.Warnings, w => w.StartsWith("Print variables:"));
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.Equal(pageBreak ? 2 : 1, pdf.NumberOfPages);
        int count = 0;
        foreach (var page in pdf.GetPages())
        {
            var words = page.GetWords().ToArray();
            foreach (var marker in words.Where(w => w.Text == "LITLEFT").Select(w => w.Letters[0]))
            {
                var siblings = words.Where(w => (w.Text is "AL-1" or "BI-2") && w.BoundingBox.Left > marker.StartBaseLine.X &&
                    Math.Abs(w.Letters[0].StartBaseLine.Y - marker.StartBaseLine.Y) < 6).OrderBy(w => w.BoundingBox.Left).ToArray();
                Assert.Equal(2, siblings.Length);
                bool firstRecord = siblings[0].Text == "AL-1";
                Assert.Equal(firstRecord ? (0d, 0d, 0d) : (1d, 1d, 0d), siblings[0].Letters[0].Color.ToRGBValues());
                var selected = siblings[1].Letters[0];
                bool red = position == "PageNumber" ? page.Number == 1 : firstRecord;
                Assert.Equal(red ? (1d, 0d, 0d) : (0d, 0d, 1d), selected.Color.ToRGBValues());
                if (firstRecord)
                {
                    string face = Assert.IsType<string>(selected.FontName);
                    Assert.True(face.Contains("Courier", StringComparison.OrdinalIgnoreCase) || face.Contains("Mono", StringComparison.OrdinalIgnoreCase), face);
                }
                else Assert.Equal(siblings[0].Letters[0].FontName, selected.FontName);
                count++;
            }
        }
        Assert.Equal(2, count);
    }
}
