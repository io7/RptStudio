using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class OneCurrencySymbolPerPageTests
{
    private static readonly byte[] Sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
    private const string ThreeRows = """
        [{"customer.name":"R1","customer.tier":"A","customer.credit_limit":100.50,"customer.account_code":"A1"},
         {"customer.name":"R2","customer.tier":"A","customer.credit_limit":200.25,"customer.account_code":"A2"},
         {"customer.name":"R3","customer.tier":"A","customer.credit_limit":300.75,"customer.account_code":"A3"}]
        """;

    private static FormatTarget Target(ReportDocument doc, string name) => new("",
        doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value);

    [Fact]
    public async Task StaticAndSystemDefaultsOneCurrencySymbolPerPageMatchSap()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");
        using var input = JsonDocument.Parse(ThreeRows);

        foreach (bool sysDef in new[] { false, true })
        {
            var bytes = doc.SetObjectFormat(new(target, [
                new("SystemDefaults", sysDef ? "true" : "false"),
                new("CurrencySymbolType", "2"),
                new("CurrencySymbol", "$"),
                new("CurrencyPosition", "0"),
                new("OneCurrencySymbolPerPage", "true")
            ]));
            var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
            Assert.Empty(printed.Warnings);
            string text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
            Assert.Contains("$100.50", text);
            Assert.DoesNotContain("$200.25", text);
            Assert.Contains("200.25", text);
            Assert.DoesNotContain("$300.75", text);
            Assert.Contains("300.75", text);
        }
    }

    [Fact]
    public async Task ConditionalOneCurrencySymbolPerPageWritesSapSlot7AndEvaluatesPerRowAndPerPage()
    {
        var doc = ReportDocument.Open(Sample);
        var target = Target(doc, "DetCreditLimit");

        // Exact SAP SP40 Case float_cond_row: R1=$100.50, R2=200.25 (suppressed), R3=$300.75 (false -> kept).
        var condBytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("CurrencySymbolType", "2"),
            new("CurrencySymbol", "$"),
            new("CurrencyPosition", "0"),
            new("OneCurrencySymbolPerPage", Value: "false", Formula: "If {customer.account_code} = \"A2\" Then\n  Formula = True\nElse\n  Formula = False\nEnd If", Syntax: "Basic")
        ]));

        var records = TslvReader.ReadAll(NativeReportFixture.Payload(condBytes));
        var hooks = records.Where(r => r.Tag == 249).SelectMany(r => NativeConditions.Hooks(r, 248, formulaPoolOnly: true)).ToArray();
        Assert.Equal(7, Assert.Single(hooks, h => h.Name == "Use_One_Currency_Symbol_Per_Page").Entry);

        var reopened = ReportDocument.Open(condBytes);
        Assert.Equal("Basic", reopened.InspectFormat(target).Properties.Single(p => p.Key == "OneCurrencySymbolPerPage").Syntax);

        using var input = JsonDocument.Parse(ThreeRows);
        var printed = await PrintedReport.RenderAsync(condBytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        string text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Contains("$100.50", text);
        Assert.DoesNotContain("$200.25", text);
        Assert.Contains("200.25", text);
        Assert.Contains("$300.75", text);

        // Multi-page reset: break after row 2 -> Page 1 has $100.50 & 200.25; Page 2 resets and shows $300.75 & 400.00.
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var pagedBytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("CurrencySymbolType", "2"),
            new("CurrencySymbol", "$"),
            new("CurrencyPosition", "0"),
            new("OneCurrencySymbolPerPage", "true")
        ]));
        pagedBytes = ReportDocument.Open(pagedBytes).SetObjectFormat(new(new("", Section: details), [
            new("NewPageAfter", Formula: "{customer.account_code} = \"A2\"", Syntax: "Crystal")
        ]));
        const string fourRows = """
            [{"customer.name":"R1","customer.tier":"A","customer.credit_limit":100.50,"customer.account_code":"A1"},
             {"customer.name":"R2","customer.tier":"A","customer.credit_limit":200.25,"customer.account_code":"A2"},
             {"customer.name":"R3","customer.tier":"A","customer.credit_limit":300.75,"customer.account_code":"A3"},
             {"customer.name":"R4","customer.tier":"A","customer.credit_limit":400.00,"customer.account_code":"A4"}]
            """;
        using var fourInput = JsonDocument.Parse(fourRows);
        var paged = await PrintedReport.RenderAsync(pagedBytes, fourInput.RootElement);
        Assert.Empty(paged.Warnings);
        string p1 = PrintedReport.ReadPage(paged.Pdf, 1).Text;
        string p2 = PrintedReport.ReadPage(paged.Pdf, 2).Text;
        Assert.Contains("$100.50", p1);
        Assert.DoesNotContain("$200.25", p1);
        Assert.Contains("200.25", p1);
        Assert.Contains("$300.75", p2);
        Assert.DoesNotContain("$400.00", p2);
        Assert.Contains("400.00", p2);
    }

    // What licensed SAP SP40 prints (case names of the SAP probes). BasicSyntax.rpt gets a floating "$" in front of
    // DetCreditLimit, "Use system defaults" off and One symbol per page on, plus one change per case. The expected text is
    // SAP's PDF: each row's name and the amounts on that row (DetCreditLimit, then DetBasicDoubleFn).
    // The first value on a page uses up the page's symbol even when it shows none: zero suppressed, suppressed, null or
    // symbol type None. Two fields with the option each print their own symbol.
    [Theory]
    [InlineData("base_static", "R1: $100.50 100.50 | R2: 200.25 200.25 | R3: 300.75 300.75")]
    [InlineData("newpage_static", "R1: $100.50 100.50 | R2: 200.25 200.25 || R3: $300.75 300.75 | R4: 400.00 400.00")]
    [InlineData("two_fields", "R1: $100.50 $100.50 | R2: 200.25 200.25 | R3: 300.75 300.75")]
    [InlineData("zero_suppress_first", "R1: 0.00 | R2: 200.25 200.25 | R3: 300.75 300.75")]
    [InlineData("obj_suppress_first", "R1: 100.50 | R2: 200.25 200.25 | R3: 300.75 300.75")]
    [InlineData("zero_string_first", "R1: $- 0.00 | R2: 200.25 200.25 | R3: 300.75 300.75")]
    [InlineData("null_first", "R1: | R2: 200.25 200.25 | R3: 300.75 300.75")]
    [InlineData("cond_row", "R1: $100.50 100.50 | R2: 200.25 200.25 | R3: $300.75 300.75")]
    [InlineData("symtype_none_first", "R1: 100.50 100.50 | R2: 200.25 200.25 | R3: 300.75 300.75")]
    public async Task DetailsRowsPrintWhatSapSp40Prints(string sapCase, string sapRows)
    {
        PropertyEdit symbolType = sapCase == "symtype_none_first"
            ? new("CurrencySymbolType", Value: "2", Formula: "if {customer.account_code} = \"A1\" then crNoCurrencySymbol else crFloatingCurrencySymbol", Syntax: "Crystal")
            : new("CurrencySymbolType", "2");
        PropertyEdit onePerPage = sapCase == "cond_row"
            ? new("OneCurrencySymbolPerPage", Value: "false", Formula: "if {customer.account_code} = \"A2\" then true else false", Syntax: "Crystal")
            : new("OneCurrencySymbolPerPage", "true");
        List<PropertyEdit> edits = [new("SystemDefaults", "false"), symbolType, new("CurrencySymbol", "$"), new("CurrencyPosition", "0"), onePerPage];
        if (sapCase == "zero_suppress_first") edits.Add(new("Zero", "true"));
        if (sapCase == "zero_string_first") edits.Add(new("ZeroValueString", "-"));
        if (sapCase == "obj_suppress_first") edits.Add(new("Suppress", Value: "false", Formula: "{customer.account_code} = \"A1\"", Syntax: "Crystal"));

        byte[] bytes = Sample;
        foreach (string field in sapCase == "two_fields" ? new[] { "DetCreditLimit", "DetBasicDoubleFn" } : ["DetCreditLimit"])
        {
            var doc = ReportDocument.Open(bytes);
            bytes = doc.SetObjectFormat(new(Target(doc, field), edits));
        }
        if (sapCase == "newpage_static")
        {
            var doc = ReportDocument.Open(bytes);
            int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
            bytes = doc.SetObjectFormat(new(new("", Section: details), [new("NewPageAfter", Formula: "{customer.account_code} = \"A2\"", Syntax: "Crystal")]));
        }
        string first = sapCase switch { "zero_suppress_first" or "zero_string_first" => "0", "null_first" => "null", _ => "100.50" };
        using var input = JsonDocument.Parse(Rows("R", first, sapCase == "newpage_static" ? 4 : 3));
        var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        Assert.Equal(sapRows, PrintedRows(printed.Pdf));
    }

    // The stored option is applied without the formula engine. With three flagged columns on a long report, every other
    // print-time format still applies: here a print-time Suppress formula hides every second name.
    [Fact]
    public async Task TheStoredOptionKeepsOtherPrintTimeFormatsOnALongReport()
    {
        const int count = 4000;
        var doc = ReportDocument.Open(Sample);
        doc = ReportDocument.Open(doc.SetObjectFormat(new(Target(doc, "DetName"),
            [new("Suppress", Value: "false", Formula: "RecordNumber Mod 2 = 0", Syntax: "Crystal")])));
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        string[] columns = ["DetCreditLimit", "DetAmount2", "DetAmount3"];
        foreach (var (name, left) in columns.Skip(1).Zip([7400, 8800]))
            doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", name, new(left, 20, 1300, 200)) { Binding = "customer.credit_limit" }));
        byte[] bytes = [];
        foreach (string name in columns)
        {
            bytes = doc.SetObjectFormat(new(Target(doc, name), Floating(new("OneCurrencySymbolPerPage", "true"))));
            doc = ReportDocument.Open(bytes);
        }
        string rows = "[" + string.Join(",", Enumerable.Range(1, count).Select(i =>
            $$"""{"customer.name":"R{{i}}","customer.tier":"A","customer.credit_limit":{{i}}.25,"customer.account_code":"A{{i}}"}""")) + "]";
        using var input = JsonDocument.Parse(rows);
        var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
        var names = pdf.GetPages().SelectMany(page => page.GetWords()).Select(w => w.Text).Where(w => NameWord.IsMatch(w)).ToArray();
        Assert.Equal(Enumerable.Range(0, count / 2).Select(i => "R" + (2 * i + 1)), names);
        Assert.True(pdf.NumberOfPages > 40);
        Assert.All(pdf.GetPages(), page => Assert.Equal(3, page.Letters.Count(l => l.Value == "$")));
    }

    // What licensed SAP SP40 prints for the SAP probe "subreport": subreport Sub1 is BasicSyntax.rpt with One symbol per page
    // on DetCreditLimit, placed in the Details section of an unchanged BasicSyntax.rpt. Two main rows give two instances on
    // one page. SAP starts each instance with its own symbol.
    [Fact]
    public async Task EachSubreportInstanceStartsItsOwnRunAsInSapSp40()
    {
        var child = ReportDocument.Open(Sample);
        byte[] inner = child.SetObjectFormat(new(Target(child, "DetCreditLimit"), [
            new("SystemDefaults", "false"),
            new("CurrencySymbolType", "2"),
            new("CurrencySymbol", "$"),
            new("CurrencyPosition", "0"),
            new("OneCurrencySymbolPerPage", "true")
        ]));
        var parent = ReportDocument.Open(Sample);
        int details = parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        byte[] bytes = parent.InsertControl(new("", details, "Subreport", "Sub1", new(0, 240, 10400, 300)) { Report = inner, ReportName = "Sub1" });
        // SAP printed the main rows in each instance too, so both reports get the same two rows.
        string rows = Rows("M", "1.00", 2);
        using var input = JsonDocument.Parse("{\"rows\":" + rows + ",\"subreports\":{\"Sub1\":" + rows + "}}");
        var printed = await PrintedReport.RenderAsync(bytes, input.RootElement);
        Assert.Empty(printed.Warnings);
        Assert.Equal("M1: 1.00 1.00 | M1: $1.00 1.00 | M2: 2.00 2.00 | M2: 2.00 2.00 | M1: $1.00 1.00 | M2: 2.00 2.00", PrintedRows(printed.Pdf));
    }

    // A floating "$" in front of the value, "Use system defaults" off, and the given One symbol per page edit.
    private static List<PropertyEdit> Floating(PropertyEdit option) =>
        [new("SystemDefaults", "false"), new("CurrencySymbolType", "2"), new("CurrencySymbol", "$"), new("CurrencyPosition", "0"), option];

    private static readonly Regex NameWord = new(@"^R\d+$");
    private static readonly string[] Amounts = ["100.50", "200.25", "300.75", "400.00"];

    // Rows R1..Rn (account codes A1..An) or M1..Mn (B1..Bn, amounts 1.00, 2.00, ...) as in the SAP probes.
    private static string Rows(string prefix, string firstAmount, int count) => "[" + string.Join(",", Enumerable.Range(1, count).Select(i =>
    {
        string amount = prefix == "R" ? Amounts[i - 1] : $"{i}.00";
        if (i == 1) amount = firstAmount;
        string code = (prefix == "R" ? "A" : "B") + i;
        return $$"""{"customer.name":"{{prefix}}{{i}}","customer.tier":"A","customer.credit_limit":{{amount}},"customer.account_code":"{{code}}"}""";
    })) + "]";

    private static readonly Regex RowLine = new(@"^([RM]\d) ");
    // The amount pattern used to read SAP's PDFs.
    private static readonly Regex Amount = new(@"\$?-?[\d,]*\d\.\d\d|\$-|(?<!\S)-(?!\S)");

    // Read the PDF as SAP's PDFs were read: one line of text per baseline, top to bottom, and for each line that starts with
    // a row name, the amounts on it from left to right. Rows are separated by " | " and pages by " || ".
    private static string PrintedRows(byte[] pdf)
    {
        using var document = UglyToad.PdfPig.PdfDocument.Open(pdf);
        return string.Join(" || ", document.GetPages().Select(page =>
        {
            var lines = new List<List<UglyToad.PdfPig.Content.Letter>>();
            foreach (var letter in page.Letters.Where(l => !string.IsNullOrWhiteSpace(l.Value)).OrderByDescending(l => l.StartBaseLine.Y))
            {
                if (lines.Count == 0 || Math.Abs(lines[^1][0].StartBaseLine.Y - letter.StartBaseLine.Y) > 2) lines.Add([]);
                lines[^1].Add(letter);
            }
            var rows = new List<string>();
            foreach (var line in lines)
            {
                // Letters of one text run touch. A gap wider than 1 pt separates two words or two fields.
                var text = new StringBuilder();
                double end = double.NegativeInfinity;
                foreach (var letter in line.OrderBy(l => l.StartBaseLine.X))
                {
                    if (letter.StartBaseLine.X - end > 1) text.Append(' ');
                    text.Append(letter.Value);
                    end = letter.EndBaseLine.X;
                }
                var row = RowLine.Match(text.ToString().TrimStart());
                if (row.Success)
                    rows.Add(row.Groups[1].Value + ":" + string.Concat(Amount.Matches(text.ToString()).Select(m => " " + m.Value)));
            }
            return string.Join(" | ", rows);
        }));
    }
}
