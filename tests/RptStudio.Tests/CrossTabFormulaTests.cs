using System.Globalization;
using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class CrossTabFormulaTests
{
    private static readonly byte[] Template = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));
    private static readonly string Invoices = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "AgingInvoices.json"));

    private static CrossTabPreview Preview(string data)
    {
        var report = ReportDocument.Open(Template);
        var grid = Assert.Single(report.Layout.Sections.SelectMany(s => s.Objects), o => o.CrossTab != null);
        return report.PreviewCrossTab(grid.Id, data);
    }

    [Fact]
    public void StoredAgingFormulaGroupsRawInvoicesAtTheReportDate()
    {
        var preview = Preview(Invoices);
        Assert.Equal(new[] { "@AgingBucket", "East", "West", "Total" }, preview.Headers);
        Assert.Collection(preview.Rows,
            r => Assert.Equal(new[] { "31-60", "0.00", "1,234.50", "1,234.50" }, r),
            r => Assert.Equal(new[] { "Current", "-2.25", "0.00", "-2.25" }, r),
            r => Assert.Equal(new[] { "Total", "-2.25", "1,234.50", "1,232.25" }, r));
    }

    [Theory]
    [InlineData(-1, "Current")]
    [InlineData(0, "Current")]
    [InlineData(1, "1-30")]
    [InlineData(30, "1-30")]
    [InlineData(31, "31-60")]
    [InlineData(60, "31-60")]
    [InlineData(61, "61-90")]
    [InlineData(90, "61-90")]
    [InlineData(91, "90+")]
    public void StoredCaseBoundariesFollowTheSuppliedClock(int daysLate, string label)
    {
        var date = new DateOnly(2024, 3, 1);
        var data = JsonSerializer.Serialize(new { reportDate = date.AddDays(daysLate), rows = new[] {
            new { due_date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), name = "East", amount_gross = 1 } } });
        Assert.Equal(label, Preview(data).Rows[0][0]);
    }

    [Fact]
    public async Task MissingInputNamesTheFieldInGridAndPdf()
    {
        var data = Invoices.Replace("invoice.due_date", "other_date");
        Assert.Contains("invoice.due_date", Assert.Throws<ArgumentException>(() => Preview(data)).Message);
        using var json = JsonDocument.Parse(data);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(Template, json.RootElement));
        Assert.Contains("invoice.due_date", error.Message);
    }

    [Fact]
    public async Task ExportedPdfContainsBothFormulaGroupsAndTheirFormattedIntersections()
    {
        using var json = JsonDocument.Parse(Invoices);
        var printed = await PrintedReport.RenderAsync(Template, json.RootElement);
        string page = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        foreach (string row in new[] { "East West Total", "31-60 0.00 1,234.50 1,234.50",
            "Current -2.25 0.00 -2.25", "Total -2.25 1,234.50 1,232.25" })
            Assert.Contains(row, Regex.Replace(page, @"\s+", " "));
    }

    private static byte[] WithBucket(ParameterDefinition definition, string formula)
    {
        var report = ReportDocument.Open(Template);
        report = ReportDocument.Open(report.SetParameter(new("", "Create", Definition: definition)));
        var bucket = report.Layout.Scripts.Single(s => s.Name == "AgingBucket");
        return report.SetScript(new("", bucket.Name, "Crystal", "String", formula) { Ordinal = bucket.Ordinal });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStoredGroupingFormulaReadsTheSuppliedPromptInGridAndPrint(bool list)
    {
        var definition = new ParameterDefinition { Name = "Area", Type = "String", AllowMultipleValues = list };
        var changed = WithBucket(definition, list ? """If {region.name} In {?Area} Then "Local" Else "Other" """
            : """If {region.name} = {?Area} Then "Local" Else "Other" """);
        var saved = ReportDocument.Open(changed);
        var grid = saved.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        using var source = JsonDocument.Parse(Invoices);
        foreach (string area in new[] { "West", "East" })
        {
            object answer = list ? new[] { "North", area } : area;
            var input = JsonSerializer.SerializeToElement(new { rows = source.RootElement.GetProperty("rows"), parameters = new { Area = answer } });
            var pdf = await PrintedReport.RenderAsync(changed, input);
            Assert.Empty(pdf.Warnings);
            var text = Regex.Replace(PrintedReport.ReadPage(pdf.Pdf, 1).Text, @"\s+", " ");
            string[] expected = area == "East" ? ["Local", "-2.25", "0.00", "-2.25"] : ["Local", "0.00", "1,234.50", "1,234.50"];
            Assert.Contains(string.Join(" ", expected), text);
            var preview = saved.PreviewCrossTab(grid.Id, input.GetRawText());
            Assert.Equal(expected, preview.Rows[0]);
            Assert.All(preview.Rows, row => Assert.Contains(string.Join(" ", row), text));
        }
    }

    // The rows of a cross-tab are ready before its subreport opens. The parameter has the answer of the main report.
    [Fact]
    public async Task AGroupingFormulaOfASubreportReadsTheAnswerOfTheMainReport()
    {
        var child = WithBucket(new() { Name = "Area", Type = "String" }, """If {region.name} = {?Area} Then "Local" Else "Other" """);
        var main = ReportDocument.Open(ReportDocument.CreateFromTable("main", [new("id", TableColumnType.Number)]));
        main = ReportDocument.Open(main.SetParameter(new("", "Create", Definition: new() { Name = "Area", Type = "String" })));
        int details = main.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var report = main.InsertControl(new("", details, "Subreport", "Aging", new(0, 0, 11000, 3000)) { ReportName = "Aging.rpt", Report = child });
        using var source = JsonDocument.Parse(Invoices);
        foreach (var (area, expected) in new[] { ("West", "Local 0.00 1,234.50 1,234.50"), ("East", "Local -2.25 0.00 -2.25") })
        {
            var input = JsonSerializer.SerializeToElement(new { rows = new[] { new { id = 1 } }, subreports = new { Aging = source.RootElement.GetProperty("rows") }, parameters = new { Area = area } });
            var printed = await PrintedReport.RenderAsync(report, input);
            var text = Regex.Replace(PrintedReport.ReadPage(printed.Pdf, 1).Text, @"\s+", " ");
            Assert.Contains(expected, text);
            Assert.Contains("Other", text);
        }
    }

    // A row can give the value of a formula itself, whenever the formula is calculated.
    [Theory]
    [InlineData("")]
    [InlineData("WhileReadingRecords; ")]
    public async Task ACrossTabTakesTheValueOfAFormulaFromTheRow(string time)
    {
        byte[] report = WithBucket(new() { Name = "Area", Type = "String" }, time + """If {region.name} = "East" Then "Local" Else "Other" """);
        var rows = JsonNode.Parse(Invoices)!["rows"]!.AsArray();
        rows[0]!["@AgingBucket"] = "Historic";
        var input = JsonSerializer.SerializeToElement(new { rows });
        Assert.Contains("Historic", PrintedReport.ReadPage((await PrintedReport.RenderAsync(report, input)).Pdf, 1).Text);
    }

    // The records of a linked subreport get the value of a formula that is calculated while they are read when the link is known.
    [Theory]
    [InlineData("")]
    [InlineData("WhileReadingRecords; ")]
    public async Task AGridInALinkedSubreportGroupsOnAFormulaWithTheLinkedValue(string time)
    {
        byte[] child = WithBucket(new() { Name = "Area", Type = "String" }, time + """If {region.name} = {?Area} Then "Local" Else "Other" """);
        var parent = ReportDocument.Open(ReportDocument.CreateFromTable("area", [new("name", TableColumnType.Text)]));
        int details = parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        parent = ReportDocument.Open(parent.InsertControl(new("", details, "Subreport", "Sub", new(0, 0, 11000, 300)) { Report = child, ReportName = "Sub.rpt" }));
        byte[] report = parent.SetSubreportLink(new(parent.Layout.Sections[details].Objects.Single(o => o.Name == "Sub").Id, "Area", "area.name", "Add"));
        using var source = JsonDocument.Parse(Invoices);
        var input = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["rows"] = new[] { "East", "West" }.Select(area => new Dictionary<string, string> { ["area.name"] = area }), ["reportDate"] = "2024-03-01",
            ["subreports"] = new Dictionary<string, object> { ["Sub.rpt"] = source.RootElement.GetProperty("rows") }
        });
        var pdf = await PrintedReport.RenderAsync(report, input);
        Assert.Empty(pdf.Warnings);
        var text = Regex.Replace(string.Join(" ", RunningTotalPrintTests.Lines(pdf.Pdf)), @"\s+", " ");
        Assert.Contains("Local -2.25 0.00 -2.25", text);
        Assert.Contains("Local 0.00 1,234.50 1,234.50", text);
    }

    // Main has no answer for this parameter: the data gives it to the subreport alone.
    [Theory]
    [InlineData("""If {region.name} = {?Area} Then "Local" Else "Other" """, "String", "East")]
    [InlineData("""If {invoice.invoice_id} = {?Area} Then "Local" Else "Other" """, "Number", "1")]
    public async Task AGridInASubreportReadsTheAnswerOfTheSubreport(string formula, string type, string answer)
    {
        byte[] child = WithBucket(new() { Name = "Area", Type = type }, formula);
        string text = await PrintInParent(child, JsonNode.Parse(Invoices)!["rows"]!.AsArray(), answer, linked: false, own: true);
        Assert.Contains("Local -2.25 0.00 -2.25", text);
        Assert.Contains("Other 0.00 1,234.50 1,234.50", text);
    }

    [Fact]
    public async Task AGridInALinkedSubreportComparesANumber()
    {
        byte[] child = WithBucket(new() { Name = "Area", Type = "Number" }, """If {invoice.invoice_id} = {?Area} Then "Local" Else "Other" """);
        string text = await PrintInParent(child, JsonNode.Parse(Invoices)!["rows"]!.AsArray(), "2", linked: true);
        Assert.Contains("Local 0.00 1,234.50 1,234.50", text);
        Assert.Contains("Other -2.25 0.00 -2.25", text);
    }

    [Fact]
    public async Task AGridInALinkedSubreportTakesTheValueOfAFormulaFromTheRow()
    {
        byte[] child = WithBucket(new() { Name = "Area", Type = "String" }, """If {region.name} = {?Area} Then "Local" Else "Other" """);
        var rows = JsonNode.Parse(Invoices)!["rows"]!.AsArray();
        rows[1]!["@AgingBucket"] = "Historic";
        string text = await PrintInParent(child, rows, "East", linked: true);
        Assert.Contains("Historic 0.00 1,234.50 1,234.50", text);
        Assert.Contains("Local -2.25 0.00 -2.25", text);
    }

    // Lets the second of two places show the stored subreport of the first.
    internal static byte[] ShareSubreport(byte[] report)
    {
        report = NativeReportFixture.ReplaceContents(report, "", stored =>
        {
            byte[] payload = ContentsCodec.Decode(stored);
            var records = TslvReader.ReadAll(payload);
            var places = records.Where(r => r.Tag == 163).ToArray();
            var links = records.Where(r => r.Tag == 262).ToArray();
            // The number of the stored subreport follows the header of the object.
            int Number(TslvRecord place) => place.StreamOffset + 8 + 8 + place.ParseChildren()[0].Data.Length;
            Assert.Equal(2, places.Length);
            payload.AsSpan(Number(places[0]), 4).CopyTo(payload.AsSpan(Number(places[1])));
            // The number of the parameter starts each link.
            if (links.Length == 2) payload.AsSpan(links[0].StreamOffset + 8, 2).CopyTo(payload.AsSpan(links[1].StreamOffset + 8));
            return ContentsCodec.Encode(payload, stored);
        });
        Assert.Single(ReportDocument.Open(report).Layout.Subreports);
        return report;
    }

    // Both places show one stored subreport, each with its own link. They share its rows, or each has rows of its own.
    [Theory]
    [InlineData("String", "East", "West", "{region.name} = {?Area}", @"Local -2\.25 0\.00 -2\.25.*Local 0\.00 1,234\.50 1,234\.50")]
    [InlineData("Date", "2025-10-01", "2020-01-01", "Date({invoice.due_date}) > {?Area}", @"Local -2\.25 0\.00 -2\.25.*Local -2\.25 1,234\.50 1,232\.25")]
    [InlineData("Date", "2025-10-01", "2020-01-01", "Date({invoice.due_date}) > {?Area}", @"Local -2\.25 0\.00 -2\.25.*Local -2\.25 1,234\.50 1,232\.25", true)]
    public async Task EachPlaceOfOneSubreportGroupsItsGridByItsOwnLink(string type, string first, string second, string condition, string expected, bool own = false)
    {
        byte[] child = WithBucket(new() { Name = "Area", Type = type }, $"""If {condition} Then "Local" Else "Other" """);
        var parent = ReportDocument.Open(ReportDocument.CreateFromTable("area", [new("first", TableColumnType.Text), new("second", TableColumnType.Text)]));
        int details = parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        foreach (var (field, top) in new[] { ("first", 0), ("second", 3000) })
        {
            if (type == "Date") parent = ReportDocument.Open(parent.SetScript(new("", "Day " + field, "Crystal", "Date", "CDate({area." + field + "})")));
            parent = ReportDocument.Open(parent.InsertControl(new("", details, "Subreport", field, new(0, top, 11000, 300)) { Report = child, ReportName = "Sub.rpt" }));
            parent = ReportDocument.Open(parent.SetSubreportLink(new(parent.Layout.Sections[details].Objects.Single(o => o.Name == field).Id, "Area", type == "Date" ? "@Day " + field : "area." + field, "Add")));
        }
        byte[] report = ShareSubreport(parent.SaveDesign(new()));
        var pdf = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["rows"] = new[] { new Dictionary<string, string> { ["area.first"] = first, ["area.second"] = second } }, ["reportDate"] = "2024-03-01",
            ["subreports"] = (own ? new[] { "first", "second" } : ["Sub.rpt"]).ToDictionary(key => key, _ => JsonNode.Parse(Invoices)!["rows"]!)
        }));
        Assert.Empty(pdf.Warnings);
        string text = Regex.Replace(string.Join(" ", RunningTotalPrintTests.Lines(pdf.Pdf)), @"\s+", " ");
        Assert.Matches(expected, text);
    }

    // The formula of the read pass takes the names of the prompts away. The answer of the main report still counts.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGridInASubreportReadsTheRangeOfTheMainReport(bool readPass)
    {
        var range = new ParameterDefinition { Name = "Area", Type = "String", ValueKind = "Range" };
        byte[] child = WithBucket(range, (readPass ? "WhileReadingRecords; " : "") + """If {region.name} In {?Area} Then "Local" Else "Other" """);
        var parent = ReportDocument.Open(ReportDocument.CreateFromTable("area", [new("name", TableColumnType.Text)]));
        parent = ReportDocument.Open(parent.SetParameter(new("", "Create", Definition: range)));
        byte[] report = parent.InsertControl(new("", parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Subreport", "Sub", new(0, 0, 11000, 300)) { Report = child, ReportName = "Sub.rpt" });
        var pdf = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["rows"] = new[] { new Dictionary<string, string> { ["area.name"] = "x" } }, ["reportDate"] = "2024-03-01",
            ["parameters"] = new { Area = new { lower = "Alpha", upper = "Gamma" } },
            ["subreports"] = new Dictionary<string, object> { ["Sub.rpt"] = JsonNode.Parse(Invoices)!["rows"]! }
        }));
        string text = Regex.Replace(string.Join(" ", RunningTotalPrintTests.Lines(pdf.Pdf)), @"\s+", " ");
        Assert.Contains("Local -2.25 0.00 -2.25", text);
        Assert.Contains("Other 0.00 1,234.50 1,234.50", text);
    }

    // Nobody can answer the list of the subreport: the main report has no parameter with its name.
    [Theory]
    [InlineData("If {region.name} In {?Areas} Then \"Local\" Else \"Other\"", "Other -2.25 1,234.50 1,232.25")]
    [InlineData("\"Areas \" & Join({?Areas}, \", \")", "Areas -2.25 1,234.50 1,232.25")]
    public async Task ARequiredListWithoutAnAnswerDoesNotStopTheSubreport(string formula, string expected)
    {
        byte[] child = WithBucket(new() { Name = "Areas", Type = "String", AllowMultipleValues = true }, formula);
        var parent = ReportDocument.Open(ReportDocument.CreateFromTable("area", [new("name", TableColumnType.Text)]));
        parent = ReportDocument.Open(parent.SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Regions", Type = "String", AllowMultipleValues = true })));
        byte[] report = parent.InsertControl(new("", parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Subreport", "Sub", new(0, 0, 11000, 300)) { Report = child, ReportName = "Sub.rpt" });
        var pdf = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["rows"] = new[] { new Dictionary<string, string> { ["area.name"] = "x" } }, ["reportDate"] = "2024-03-01",
            ["parameters"] = new { Regions = new[] { "East" } },
            ["subreports"] = new Dictionary<string, object> { ["Sub.rpt"] = JsonNode.Parse(Invoices)!["rows"]! }
        }));
        Assert.Contains(expected, Regex.Replace(string.Join(" ", RunningTotalPrintTests.Lines(pdf.Pdf)), @"\s+", " "));
    }

    // The subreport has a parameter of its own, which has no answer.
    [Theory]
    [InlineData("String")]
    [InlineData("Number")]
    public async Task AGridInASubreportSeesThatAnOptionalParameterHasNoValue(string type)
    {
        string field = type == "String" ? "{region.name}" : "{invoice.invoice_id}";
        byte[] child = WithBucket(new() { Name = "Area", Type = type, Optional = true }, $$"""If Not HasValue({?Area}) Or {{field}} = {?Area} Then "Selected" Else "Other" """);
        string text = await PrintInParent(child, JsonNode.Parse(Invoices)!["rows"]!.AsArray(), "", linked: false, own: true);
        Assert.Contains("Selected -2.25 1,234.50 1,232.25", text);
        Assert.DoesNotContain("Other", text);
    }

    // {@Rate} fails for an invoice without units. The first formula asks for it only when there are some.
    [Fact]
    public async Task AGridInALinkedSubreportCalculatesOnlyTheFormulasThatItReads()
    {
        byte[] child = WithBucket(new() { Name = "Area", Type = "Number" }, "\"\"");
        child = ReportDocument.Open(child).SetScript(new("", "Rate", "Crystal", "Number", "{invoice.amount_gross} / ({invoice.invoice_id} - 1)"));
        var bucket = ReportDocument.Open(child).Layout.Scripts.Single(s => s.Name == "AgingBucket");
        child = ReportDocument.Open(child).SetScript(new("", bucket.Name, "Crystal", "String",
            """If {invoice.invoice_id} = 1 Then "Adjustment" Else If {@Rate} > {?Area} Then "High" Else "Low" """) { Ordinal = bucket.Ordinal });
        string text = await PrintInParent(child, JsonNode.Parse(Invoices)!["rows"]!.AsArray(), "10", linked: true);
        Assert.Contains("Adjustment -2.25 0.00 -2.25", text);
        Assert.Contains("High 0.00 1,234.50 1,234.50", text);
    }

    [Theory]
    [InlineData("Historic", "Historic -2.25 0.00 -2.25")]
    [InlineData(null, "Total 1 -2.25 0.00 -2.25")]
    public async Task AGridInALinkedSubreportTakesTheValueOfADateFormulaFromTheRow(string? value, string expected)
    {
        byte[] child = WithBucket(new() { Name = "Area", Type = "Date" }, """If Date({invoice.due_date}) > {?Area} Then "Later" Else "Earlier" """);
        var rows = JsonNode.Parse(Invoices)!["rows"]!.AsArray();
        rows[0]!["@AgingBucket"] = value;
        string text = await PrintInParent(child, rows, "2025-10-01", linked: true);
        Assert.Contains(expected, text);
        Assert.DoesNotContain("Later", text);
        Assert.Contains("Earlier 0.00 1,234.50 1,234.50", text);
    }

    // The formula fails for both invoices. The data has a value for the first, and says that the second has none.
    [Fact]
    public async Task AGridInALinkedSubreportDoesNotCalculateWhatTheRowsSupply()
    {
        byte[] child = WithBucket(new() { Name = "Area", Type = "Number" }, """If 1 / ({invoice.invoice_id} - {invoice.invoice_id}) > {?Area} Then "High" Else "Low" """);
        var rows = JsonNode.Parse(Invoices)!["rows"]!.AsArray();
        rows[0]!["@AgingBucket"] = "Historic";
        rows[1]!["@AgingBucket"] = null;
        string text = await PrintInParent(child, rows, "10", linked: true);
        Assert.Contains("Historic -2.25 0.00 -2.25", text);
        Assert.DoesNotContain("High", text);
        Assert.DoesNotContain("Low", text);
    }

    [Fact]
    public async Task AGridInALinkedSubreportComparesADateAndReadsAFormulaOfTheReadPass()
    {
        byte[] child = WithBucket(new() { Name = "Area", Type = "Date" }, "\"\"");
        child = ReportDocument.Open(child).SetScript(new("", "Seen", "Crystal", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n"));
        var bucket = ReportDocument.Open(child).Layout.Scripts.Single(s => s.Name == "AgingBucket");
        child = ReportDocument.Open(child).SetScript(new("", bucket.Name, "Crystal", "String",
            """If Date({invoice.due_date}) > {?Area} Then "Later" & ToText({@Seen}, 0) Else "Earlier" & ToText({@Seen}, 0) """) { Ordinal = bucket.Ordinal });
        string text = await PrintInParent(child, JsonNode.Parse(Invoices)!["rows"]!.AsArray(), "2025-10-01", linked: true);
        Assert.Contains("Later1 -2.25 0.00 -2.25", text);
        Assert.Contains("Earlier2 0.00 1,234.50 1,234.50", text);
    }

    // The first invoice has no units left. The selection leaves it out before a group needs its value.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARecordThatTheSelectionLeavesOutNeedsNoGroupInASubreport(bool linked)
    {
        byte[] child = WithBucket(new() { Name = "Area", Type = "String" }, "{?Area}");
        child = ReportDocument.Open(child).SetScript(new("", "Units", "Crystal", "Number", "{invoice.invoice_id} - 1"));
        var bucket = ReportDocument.Open(child).Layout.Scripts.Single(s => s.Name == "AgingBucket");
        child = ReportDocument.Open(child).SetScript(new("", bucket.Name, "Crystal", "String",
            """If {region.name} = {?Area} Then (If {invoice.amount_gross} / {@Units} > 40 Then "High" Else "Low") Else "Other" """) { Ordinal = bucket.Ordinal });
        var selection = ReportDocument.Open(child).Layout.Scripts.Single(s => s.Kind == "Record selection");
        child = ReportDocument.Open(child).SetScript(new("", selection.Name, "Crystal", "Boolean", "{@Units} > 0") { Kind = selection.Kind, Ordinal = selection.Ordinal });
        var rows = JsonNode.Parse(Invoices)!["rows"]!.AsArray();
        rows.Add(JsonNode.Parse("""{ "invoice.invoice_id": 3, "invoice.due_date": "2025-11-01", "region.name": "East", "invoice.amount_gross": 100 }"""));
        string text = await PrintInParent(child, rows, "East", linked);
        Assert.Contains("High", text);
        Assert.Contains("Other", text);
        Assert.DoesNotContain("-2.25", text);
        // An invoice that the selection keeps still stops the print.
        rows[0]!["invoice.invoice_id"] = 3;
        rows[0]!["region.name"] = "East";
        var printed = ReportDocument.Open(child).SetScript(new("", "Units", "Crystal", "Number", "{invoice.invoice_id} - 3") { Ordinal = ReportDocument.Open(child).Layout.Scripts.Single(s => s.Name == "Units").Ordinal });
        printed = ReportDocument.Open(printed).SetScript(new("", selection.Name, "Crystal", "Boolean", "{@Units} >= 0") { Kind = selection.Kind, Ordinal = selection.Ordinal });
        var error = await Assert.ThrowsAnyAsync<Exception>(() => PrintInParent(printed, rows, "East", linked));
        Assert.Contains("Division by zero", error.Message);
    }

    private static async Task<string> PrintInParent(byte[] child, JsonArray rows, string area, bool linked, bool own = false)
    {
        bool number = int.TryParse(area, out int id);
        bool date = DateOnly.TryParse(area, out _);
        var parent = ReportDocument.Open(ReportDocument.CreateFromTable("area", [new("name", number ? TableColumnType.Number : TableColumnType.Text)]));
        if (date) parent = ReportDocument.Open(parent.SetScript(new("", "Day", "Crystal", "Date", "CDate({area.name})")));
        if (!linked && !own) parent = ReportDocument.Open(parent.SetParameter(new("", "Create", Definition: new() { Name = "Area", Type = "String" })));
        int details = parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        byte[] report = parent.InsertControl(new("", details, "Subreport", "Sub", new(0, 0, 11000, 300)) { Report = child, ReportName = "Sub.rpt" });
        parent = ReportDocument.Open(report);
        if (linked) report = parent.SetSubreportLink(new(parent.Layout.Sections[details].Objects.Single(o => o.Name == "Sub").Id, "Area", date ? "@Day" : "area.name", "Add"));
        var pdf = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["rows"] = new[] { new Dictionary<string, object> { ["area.name"] = number ? id : area } }, ["reportDate"] = "2024-03-01",
            ["parameters"] = linked || own ? new Dictionary<string, string>() : new() { ["Area"] = area },
            ["subreportParameters"] = own && area.Length > 0 ? new Dictionary<string, object> { ["Sub.rpt"] = new { Area = area } } : [],
            ["subreports"] = new Dictionary<string, object> { ["Sub.rpt"] = rows }
        }));
        Assert.Empty(pdf.Warnings);
        return Regex.Replace(string.Join(" ", RunningTotalPrintTests.Lines(pdf.Pdf)), @"\s+", " ");
    }

    [Fact]
    public async Task GridUsesTheSavedCityUntilOverriddenWithoutLeakingItToTheNextPreview()
    {
        var source = WithBucket(new() { Name = "City", Type = "String" },
            """If {region.name} = "West" Then {?City} Else "Fixed" """);
        var prompt = ReportDocument.Open(source).Layout.Inputs!.Prompts["City"];
        var bytes = SubreportImportTests.WithSavedCity(source, prompt.Id);
        var saved = ReportDocument.Open(bytes);
        var grid = saved.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        foreach (string city in new[] { "LIMA", "PORTO", "LIMA" })
        {
            var json = city == "LIMA" ? Invoices : Invoices.Replace("\"rows\"", "\"parameters\":{\"City\":\"PORTO\"},\"rows\"");
            using var rows = JsonDocument.Parse(json);
            var pdf = await PrintedReport.RenderAsync(bytes, rows.RootElement);
            var text = Regex.Replace(PrintedReport.ReadPage(pdf.Pdf, 1).Text, @"\s+", " ");
            Assert.Contains(city + " 0.00 1,234.50 1,234.50", text);
            var preview = saved.PreviewCrossTab(grid.Id, json);
            Assert.Equal(new[] { "Fixed", city, "Total" }, preview.Rows.Select(r => r[0]));
        }
        Assert.Equal(bytes, saved.SaveDesign(new()));
    }

    [Theory]
    [InlineData("[]", "JSON object")]
    [InlineData("""{"Place":"East"}""", "Unknown preview parameter")]
    [InlineData("""{"Area":"East","?area":"West"}""", "Duplicate preview parameter")]
    [InlineData("""{"Area":["East"]}""", "accepts one String value")]
    public void InvalidGridAnswersAreRejectedBeforeProjectingRows(string parameters, string reason)
    {
        var doc = ReportDocument.Open(WithBucket(new() { Name = "Area", Type = "String" }, "{?Area}"));
        var grid = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        var json = $$"""{"rows":[],"parameters":{{parameters}}}""";
        Assert.Contains(reason, Assert.Throws<ArgumentException>(() => doc.PreviewCrossTab(grid.Id, json)).Message);
    }

    [Fact]
    public async Task AnOmittedListIsNotTheSameAsAnExplicitNoValueInAGroupingFormula()
    {
        var bytes = WithBucket(new() { Name = "Area", Type = "String", AllowMultipleValues = true, Optional = true },
            """If HasValue({?Area}) Then "Selected" Else "All" """);
        var saved = ReportDocument.Open(bytes);
        var grid = saved.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        using var source = JsonDocument.Parse(Invoices);
        var empty = JsonSerializer.SerializeToElement(new { rows = source.RootElement.GetProperty("rows"), parameters = new { Area = (string?)null } });
        var preview = saved.PreviewCrossTab(grid.Id, empty.GetRawText());
        Assert.Equal("All", preview.Rows[0][0]);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(bytes, source.RootElement));
        Assert.Contains("Supply 'Area'", error.Message);
        Assert.Equal(error.Message, Assert.Throws<ArgumentException>(() => saved.PreviewCrossTab(grid.Id, Invoices)).Message);
    }

    [Fact]
    public void AnExplicitBucketDoesNotNeedThePromptOrLeakIntoTheNextBatch()
    {
        var bytes = WithBucket(new() { Name = "Area", Type = "String" }, "{?Area}");
        var saved = ReportDocument.Open(bytes);
        var grid = saved.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        var rows = Enumerable.Range(0, 130).Select(i =>
        {
            var row = new Dictionary<string, object> { ["name"] = "West", ["amount_gross"] = 1, ["invoice_id"] = i };
            if (i is 0 or 63 or 64 or 129) row["@AgingBucket"] = "Fixed";
            return row;
        }).ToArray();
        var json = JsonSerializer.Serialize(new { rows, parameters = new { Area = "Dynamic" } });
        var preview = saved.PreviewCrossTab(grid.Id, json);
        Assert.Equal(new[] { "Dynamic", "Fixed", "Total" }, preview.Rows.Select(r => r[0]));
        Assert.Equal(new[] { "126.00", "4.00", "130.00" }, preview.Rows.Select(r => r[1]));
        var fixedRows = JsonSerializer.Serialize(rows.Where(r => r.ContainsKey("@AgingBucket")));
        Assert.Equal("Fixed", saved.PreviewCrossTab(grid.Id, fixedRows).Rows[0][0]);
    }

    [Fact]
    public async Task CrossTabOnlyReadsItsGroupingFormulaForSelectedRecords()
    {
        var report = ReportDocument.Open(Template);
        const string formula = """If {invoice.invoice_id} = 2 Then "Token"[{invoice.invoice_id} - 2] Else "Current" """;
        var bucket = report.Layout.Scripts.Single(s => s.Name == "AgingBucket");
        var changed = report.SetScript(new("", bucket.Name, "Crystal", "String", formula) { Ordinal = bucket.Ordinal });
        using var rows = JsonDocument.Parse(Invoices);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(changed, rows.RootElement));
        Assert.Equal("@AgingBucket on row 2: A subscript must be between 1 and the length of the string.", error.Message);

        report = ReportDocument.Open(changed);
        var selection = report.Layout.Scripts.Single(s => s.Kind == "Record selection");
        var filtered = report.SetScript(new("", selection.Name, "Crystal", "Boolean", "{invoice.invoice_id} <> 2")
            { Kind = selection.Kind, Ordinal = selection.Ordinal });
        var pdf = await PrintedReport.RenderAsync(filtered, rows.RootElement);
        Assert.Empty(pdf.Warnings);
        var text = PrintedReport.ReadPage(pdf.Pdf, 1).Text;
        Assert.Contains("Current", text);
        Assert.Contains("-2.25", text);
        Assert.DoesNotContain("1,234.50", text);
    }

    [Fact]
    public async Task SuppliedAndCalculatedGroupsCanShareOneDataset()
    {
        const string data = """
          {"reportDate":"2025-10-31","rows":[
            {"@AgingBucket":"Historic","name":"East","amount_gross":3,"invoice_id":1},
            {"due_date":"2025-09-16","name":"East","amount_gross":4,"invoice_id":2}]}
          """;
        Assert.Equal(new[] { "31-60", "Historic", "Total" }, Preview(data).Rows.Select(r => r[0]));
        using var json = JsonDocument.Parse(data);
        var pdf = await PrintedReport.RenderAsync(Template, json.RootElement);
        var text = Regex.Replace(PrintedReport.ReadPage(pdf.Pdf, 1).Text, @"\s+", " ");
        Assert.Contains("Historic 3.00 3.00", text);
        Assert.Contains("31-60 4.00 4.00", text);
    }

    [Fact]
    public void NamedFormulasResolveInTheirOwnScopeForRowsColumnsAndMeasures()
    {
        var layout = new ReportLayout(0, []) { Formulas = new Dictionary<string, ReportFormula> {
            ["Group"] = new("""Uppercase({item.group})"""), ["Units"] = new("{item.units} * 2"),
            ["Amount"] = new("{@Units} + 1"), ["Column"] = new("""Left({item.column}, 1)""") } };
        var grid = new CrossTabDefinition([new("@Group", null)], [new("@Column", null)], [new("@Amount", "Sum")], new(true,true,true));
        const string rows = """[{"item.group":"west","item.units":3,"item.column":"Sales"},{"item.group":"west","@Units":10,"item.column":"Sales"}]""";
        var result = CrossTabPreview.Build(grid, rows, 0, layout);
        Assert.Equal(new[] { "@Group", "S", "Total" }, result.Headers);
        Assert.Equal(new[] { "WEST", "18", "18" }, result.Rows[0]);
    }

    [Fact]
    public async Task InvalidReportDateIsRejectedByBothPreviews()
    {
        string data = Invoices.Replace("2025-10-31", "2025-02-29");
        Assert.Contains("reportDate", Assert.Throws<ArgumentException>(() => Preview(data)).Message);
        using var json = JsonDocument.Parse(data);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(Template, json.RootElement));
        Assert.Contains("reportDate", error.Message);
    }

    [Fact]
    public void RowSuppressionUsesTheSameDateAndKeepsColumnNamesDistinct()
    {
        var layout = ReportDocument.Open(Template).Layout with { Sections = [
            new LayoutSection("Details", 100, false, []) {
                SuppressFormula = """{@AgingBucket} = "31-60" And {CurrentDate} = "field value" """ }] };
        const string data = """{"row":{"due_date":"2025-09-16","CurrentDate":"field value"},"reportDate":"2025-10-31"}""";
        var result = FormulaEngine.Preview(layout, data);
        Assert.Empty(result.Diagnostics);
        Assert.True(result.Sections[0].Hidden);
        Assert.False(FormulaEngine.Preview(layout, data.Replace("2025-10-31", "2025-09-17")).Sections[0].Hidden);
    }

    [Fact]
    public void ParentAndChildCrossTabsUseTheirOwnStoredFormulaAndRows()
    {
        using var parentStream = new MemoryStream(Template);
        using var childStream = new MemoryStream(Template);
        var parent = RptParser.Parse(parentStream).Report!;
        var child = RptParser.Parse(childStream).Report!;
        parent.Sections[0].Objects.Add(new SubreportObject { SubreportName = "Orders", Report = child, SubdocumentIndex = 0 });
        var layout = ReportDocument.Open(Template).Layout;
        var childLayout = layout with { Formulas = new Dictionary<string,ReportFormula> {
            ["AgingBucket"] = new("""Formula = "Child " & {region.name}""", Basic: true) } };
        layout = layout with { Subreports = [new("/0", "Orders", childLayout)] };
        var input = JsonSerializer.SerializeToElement(new { reportDate = new DateOnly(2025,10,31),
            rows = new[] { new { due_date = "2025-09-16" } },
            subreports = new { Orders = new[] { new { name = "East" } } } });
        var sources = new Dictionary<DataRow, JsonElement>();
        var data = PrintData.Read(input, parent, sources);
        PrintRecordFormulas.Apply(parent, layout, data, sources, PrintClock.Read(input));
        static string Group(ReportDefinition report) =>
            report.Sections.SelectMany(s => s.Objects).OfType<CrossTabObject>().Single().RowGroupFields.Single();
        Assert.Equal("31-60", data.Data!.Rows[0][Group(parent)]);
        Assert.Equal("Child East", data.SubreportData["Orders"].Rows[0][Group(child)]);
    }

    [Fact]
    public async Task SelectedInvoicesKeepTheirPromptAndSuppliedBucketsInBothInputOrders()
    {
        var template = WithBucket(new() { Name = "Area", Type = "String" },
            """If {region.name} = {?Area} Then "Local" Else "Remote" """);
        var doc = ReportDocument.Open(template);
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        var filtered = doc.SetScript(new("", selection.Name, "Crystal", "Boolean", "{invoice.invoice_id} <= 130")
            { Kind = selection.Kind, Ordinal = selection.Ordinal });
        var reopened = ReportDocument.Open(filtered);
        var grid = reopened.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        // Interleave discarded rows on both sides of the projection window.
        var invoices = Enumerable.Range(1, 130).SelectMany(n => new[] { n + 130, n }).Select(n =>
        {
            var row = new Dictionary<string, object>
            {
                ["invoice_id"] = n, ["amount_gross"] = n, ["name"] = n % 2 == 1 ? "East" : "West"
            };
            if (n is 1 or 64 or 65 or 128 or 129 or 130) row["@AgingBucket"] = "Fixed";
            return row;
        }).ToArray();
        string[][] expected = [
            ["Fixed", "195.00", "322.00", "517.00"],
            ["Local", "4,030.00", "0.00", "4,030.00"],
            ["Remote", "0.00", "3,968.00", "3,968.00"],
            ["Total", "4,225.00", "4,290.00", "8,515.00"]];
        var parameters = new { Area = "East" };
        foreach (var rows in new[] { invoices, invoices.Reverse().ToArray() })
        {
            // Grid preview takes selected rows. Printing applies the stored selection itself.
            string supplied = JsonSerializer.Serialize(new { rows = rows.Where(r => (int)r["invoice_id"] <= 130), parameters });
            var preview = reopened.PreviewCrossTab(grid.Id, supplied);
            Assert.Equal(expected, preview.Rows.ToArray());
            var printed = await PrintedReport.RenderAsync(filtered, JsonSerializer.SerializeToElement(new { rows, parameters }));
            Assert.Empty(printed.Warnings);
            var text = Regex.Replace(PrintedReport.ReadPage(printed.Pdf, 1).Text, @"\s+", " ");
            Assert.All(expected, row => Assert.Contains(string.Join(" ", row), text));
        }
    }

    // A formula with WhileReadingRecords reads the bucket too, so the cross-tab groups by the column of the read pass. That takes
    // a field that a row leaves out for a null.
    [Fact]
    public async Task ACrossTabKeepsTheColumnOfTheReadPassInTheMainReport()
    {
        var doc = ReportDocument.Open(WithBucket(new() { Name = "Area", Type = "String" }, """If IsNull({invoice.due_date}) Then "Unknown" Else "Dated" """));
        doc = ReportDocument.Open(doc.SetScript(new("", "Seen", "Crystal", "String", "WhileReadingRecords; {@AgingBucket}")));
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var report = doc.InsertControl(new("", details, "Field", "SeenField", new(0, 0, 1900, 240)) { Binding = "@Seen", BindingKind = "Formula" });
        var rows = new object[] { new { due_date = "2025-09-16", name = "East", amount_gross = 4, invoice_id = 1 }, new { name = "East", amount_gross = 3, invoice_id = 2 } };
        var printed = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(new { rows, parameters = new { Area = "East" } }));
        var text = Regex.Replace(PrintedReport.ReadPage(printed.Pdf, 1).Text, @"\s+", " ");
        Assert.Contains("Dated 4.00 4.00", text);
        Assert.Contains("Unknown 3.00 3.00", text);
    }

    [Fact]
    public void FilteringAnInvoiceDoesNotAssignItsBucketToTheNextRecord()
    {
        using var stream = new MemoryStream(Template);
        var report = RptParser.Parse(stream).Report!;
        var input = JsonSerializer.Deserialize<JsonElement>(Invoices);
        var sources = new Dictionary<DataRow, JsonElement>();
        var data = PrintData.Read(input, report, sources);
        data.Data!.Rows.RemoveAt(0);
        PrintRecordFormulas.Apply(report, ReportDocument.Open(Template).Layout, data, sources, PrintClock.Read(input));
        var group = report.Sections.SelectMany(s => s.Objects).OfType<CrossTabObject>().Single().RowGroupFields.Single();
        Assert.Equal("31-60", data.Data.Rows[0][group]);
    }

    [Fact]
    public async Task FlatAndSixTableInvoicesProduceIdenticalPdfRows()
    {
        const string joined = """
          {"reportDate":"2025-10-31","tables":{
            "invoice":[{"invoice_id":1,"customer_id":1,"due_date":"2025-11-01T00:00:00","amount_gross":-2.25},
                       {"invoice_id":2,"customer_id":2,"due_date":"2025-09-16","amount_gross":1234.50}],
            "customer":[{"customer_id":1,"city_id":10},{"customer_id":2,"city_id":20}],
            "city":[{"city_id":20,"province_id":200},{"city_id":10,"province_id":100}],
            "province":[{"province_id":100,"country_id":11},{"province_id":200,"country_id":12}],
            "country":[{"country_id":12,"region_id":22},{"country_id":11,"region_id":21}],
            "region":[{"region_id":22,"name":"West"},{"region_id":21,"name":"East"}]}}
          """;
        async Task<string> Page(string json)
        {
            var result = await PrintedReport.RenderAsync(Template, JsonSerializer.Deserialize<JsonElement>(json));
            return PrintedReport.ReadPage(result.Pdf, 1).Text;
        }
        Assert.Equal(await Page(Invoices), await Page(joined));
    }

    private static byte[] WithRecordSelection(byte[] template, string formula)
    {
        var doc = ReportDocument.Open(template);
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        return doc.SetScript(new("", selection.Name, "Crystal", "Boolean", formula)
            { Kind = selection.Kind, Ordinal = selection.Ordinal });
    }

    [Fact]
    public async Task MissingInputOnExcludedRowDoesNotPreventPrintingWhileIncludedRowFails()
    {
        var filtered = WithRecordSelection(Template, "{invoice.invoice_id} <> 1");
        const string excludedMissing = """
          {"reportDate":"2025-10-31","rows":[
            {"invoice.invoice_id":1,"region.name":"East","invoice.amount_gross":500.00},
            {"invoice.invoice_id":2,"invoice.due_date":"2025-11-01","region.name":"East","invoice.amount_gross":10.00},
            {"invoice.invoice_id":3,"invoice.due_date":"2025-09-16","region.name":"West","invoice.amount_gross":25.50}]}
          """;
        using (var json = JsonDocument.Parse(excludedMissing))
        {
            var pdf = await PrintedReport.RenderAsync(filtered, json.RootElement);
            Assert.Empty(pdf.Warnings);
            var text = Regex.Replace(PrintedReport.ReadPage(pdf.Pdf, 1).Text, @"\s+", " ");
            Assert.Contains("East West Total", text);
            Assert.Contains("31-60 0.00 25.50 25.50 0 1 1", text);
            Assert.Contains("Current 10.00 0.00 10.00 1 0 1", text);
            Assert.Contains("Total 10.00 25.50 35.50 1 1 2", text);
            Assert.DoesNotContain("500.00", text);
        }

        const string includedMissing = """
          {"reportDate":"2025-10-31","rows":[
            {"invoice.invoice_id":1,"invoice.due_date":"2025-11-01","region.name":"East","invoice.amount_gross":500.00},
            {"invoice.invoice_id":2,"region.name":"East","invoice.amount_gross":10.00}]}
          """;
        using (var json = JsonDocument.Parse(includedMissing))
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(filtered, json.RootElement));
            Assert.Contains("@AgingBucket", error.Message);
            Assert.Contains("invoice.due_date", error.Message);
        }

        const string bothMissing = """
          {"reportDate":"2025-10-31","rows":[
            {"invoice.invoice_id":1,"region.name":"East","invoice.amount_gross":500.00},
            {"invoice.invoice_id":2,"region.name":"East","invoice.amount_gross":10.00}]}
          """;
        using (var json = JsonDocument.Parse(bothMissing))
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(filtered, json.RootElement));
            Assert.Contains("@AgingBucket", error.Message);
            Assert.Contains("invoice.due_date", error.Message);
        }

        // Excluding every row (even when the only row omits due_date) still renders cleanly.
        const string onlyExcluded = """
          {"reportDate":"2025-10-31","rows":[
            {"invoice.invoice_id":1,"region.name":"East","invoice.amount_gross":500.00}]}
          """;
        using (var json = JsonDocument.Parse(onlyExcluded))
        {
            var pdf = await PrintedReport.RenderAsync(filtered, json.RootElement);
            Assert.Contains("no column for invoice.due_date.", Assert.Single(pdf.Warnings));
            Assert.DoesNotContain("500.00", PrintedReport.ReadPage(pdf.Pdf, 1).Text);
        }

        // Excluding sparse missing dates with Not IsNull also renders only the surviving rows.
        var notNullFiltered = WithRecordSelection(Template, "Not IsNull({invoice.due_date})");
        using (var json = JsonDocument.Parse(excludedMissing))
        {
            var pdf = await PrintedReport.RenderAsync(notNullFiltered, json.RootElement);
            Assert.Empty(pdf.Warnings);
            var text = Regex.Replace(PrintedReport.ReadPage(pdf.Pdf, 1).Text, @"\s+", " ");
            Assert.Contains("Total 10.00 25.50 35.50 1 1 2", text);
            Assert.DoesNotContain("500.00", text);
        }
    }

    [Fact]
    public async Task MissingInputOnExcludedRowsAcrossBatchesPreservesSurvivingBucketsAndTotals()
    {
        var filtered = WithRecordSelection(Template, "{invoice.invoice_id} Mod 2 = 0");
        var rows = Enumerable.Range(1, 70).Select(id =>
        {
            var row = new Dictionary<string, object>
            {
                ["invoice.invoice_id"] = id,
                ["region.name"] = id % 4 == 0 ? "West" : "East",
                ["invoice.amount_gross"] = id % 2 == 1 ? 9999.00m : id
            };
            if (id % 2 == 0)
                row["invoice.due_date"] = id % 4 == 0 ? "2025-09-16" : "2025-11-01";
            return row;
        }).ToArray();
        // Surviving even IDs in 1..70:
        // - id % 4 == 2 (East, Current): 2, 6, ..., 70 -> 18 rows, sum = 18 * 36 = 648.00
        // - id % 4 == 0 (West, 31-60):   4, 8, ..., 68 -> 17 rows, sum = 17 * 36 = 612.00
        // - Grand total: 35 rows, sum = 1,260.00
        var input = JsonSerializer.SerializeToElement(new { reportDate = "2025-10-31", rows });
        var pdf = await PrintedReport.RenderAsync(filtered, input);
        Assert.Empty(pdf.Warnings);
        var text = Regex.Replace(PrintedReport.ReadPage(pdf.Pdf, 1).Text, @"\s+", " ");
        Assert.Contains("31-60 0.00 612.00 612.00 0 17 17", text);
        Assert.Contains("Current 648.00 0.00 648.00 18 0 18", text);
        Assert.Contains("Total 648.00 612.00 1,260.00 18 17 35", text);
        Assert.DoesNotContain("9,999.00", text);
    }

    [Fact]
    public async Task FormulaBasedRecordSelectionDefersMissingGridInputToSelectedRows()
    {
        var scriptFiltered = WithRecordSelection(Template, "{invoice.invoice_id} <> 1 And CurrentDate >= Date(2020, 1, 1)");
        const string excludedMissing = """
          {"reportDate":"2025-10-31","rows":[
            {"invoice.invoice_id":1,"region.name":"East","invoice.amount_gross":500.00},
            {"invoice.invoice_id":2,"invoice.due_date":"2025-11-01","region.name":"East","invoice.amount_gross":10.00}]}
          """;
        using (var json = JsonDocument.Parse(excludedMissing))
        {
            var pdf = await PrintedReport.RenderAsync(scriptFiltered, json.RootElement);
            Assert.Empty(pdf.Warnings);
            var text = Regex.Replace(PrintedReport.ReadPage(pdf.Pdf, 1).Text, @"\s+", " ");
            Assert.Contains("Current 10.00 10.00 1 1", text);
            Assert.Contains("Total 10.00 10.00 1 1", text);
            Assert.DoesNotContain("500.00", text);
        }

        const string includedMissing = """
          {"reportDate":"2025-10-31","rows":[
            {"invoice.invoice_id":1,"invoice.due_date":"2025-11-01","region.name":"East","invoice.amount_gross":500.00},
            {"invoice.invoice_id":2,"region.name":"East","invoice.amount_gross":10.00}]}
          """;
        using (var json = JsonDocument.Parse(includedMissing))
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(scriptFiltered, json.RootElement));
            Assert.Contains("@AgingBucket", error.Message);
            Assert.Contains("invoice.due_date", error.Message);
        }

        // Formula-based selection referencing the grid key itself remains unaffected for valid rows
        // and still diagnoses a row selected by an explicit null-matching predicate.
        var bucketFiltered = WithRecordSelection(Template, """{@AgingBucket} <> "1-30" """);
        const string validBuckets = """
          {"reportDate":"2025-10-31","rows":[
            {"invoice.invoice_id":1,"invoice.due_date":"2025-10-15","region.name":"East","invoice.amount_gross":500.00},
            {"invoice.invoice_id":2,"invoice.due_date":"2025-11-01","region.name":"East","invoice.amount_gross":10.00}]}
          """;
        using (var json = JsonDocument.Parse(validBuckets))
        {
            var pdf = await PrintedReport.RenderAsync(bucketFiltered, json.RootElement);
            Assert.Empty(pdf.Warnings);
            var text = Regex.Replace(PrintedReport.ReadPage(pdf.Pdf, 1).Text, @"\s+", " ");
            Assert.Contains("Current 10.00 10.00 1 1", text);
            Assert.Contains("Total 10.00 10.00 1 1", text);
            Assert.DoesNotContain("500.00", text);
            Assert.DoesNotContain("1-30", text);
        }

        var nullSelecting = WithRecordSelection(Template, "IsNull({invoice.due_date}) Or {invoice.invoice_id} = 2");
        using (var json = JsonDocument.Parse(excludedMissing))
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(nullSelecting, json.RootElement));
            Assert.Contains("@AgingBucket", error.Message);
            Assert.Contains("invoice.due_date", error.Message);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkedSubreportCrossTabOnlyRequiresInputsOnParentMatchedRows(bool withFormulaSelection)
    {
        var child = ReportDocument.Open(Template).SetParameter(new("", "Create", Definition: new()
        {
            Name = "RegionKey", Type = "String", PromptText = "Region"
        }));
        string childSelection = withFormulaSelection
            ? "({region.name} = {?RegionKey}) And (CurrentDate >= Date(2020, 1, 1))"
            : "{region.name} = {?RegionKey}";
        child = WithRecordSelection(child, childSelection);

        var parentBytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var parentDoc = ReportDocument.Open(parentBytes);
        int details = parentDoc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var combined = parentDoc.InsertControl(new("", details, "Subreport", "AgingSub", new(0, 300, 9000, 1500))
            { Report = child, ReportName = "AgingSub.rpt" });
        var preLink = ReportDocument.Open(combined);
        var subObj = preLink.Layout.Sections[details].Objects.Single(o => o.Name == "AgingSub");
        combined = preLink.SetSubreportLink(new(subObj.Id, "RegionKey", "customer.name", "Add"));
        string childScope = ReportDocument.Open(combined).Layout.Subreports.Single().Id;

        var childRows = new object[]
        {
            new Dictionary<string, object>
            {
                ["invoice.invoice_id"] = 1, ["region.name"] = "East", ["invoice.amount_gross"] = 500.00m
            },
            new Dictionary<string, object>
            {
                ["invoice.invoice_id"] = 2, ["invoice.due_date"] = "2025-11-01", ["region.name"] = "West", ["invoice.amount_gross"] = 10.00m
            }
        };

        // Parent selects West only: child row 0 (East, missing due_date) is excluded by the parent link.
        var matched = JsonSerializer.SerializeToElement(new
        {
            reportDate = "2025-10-31",
            rows = new[] { new Dictionary<string, object> { ["customer.name"] = "West", ["customer.tier"] = "A" } },
            subreports = new Dictionary<string, object> { [childScope] = childRows }
        });
        var pdf = await PrintedReport.RenderAsync(combined, matched);
        Assert.Empty(pdf.Warnings);
        var text = Regex.Replace(PrintedReport.ReadPage(pdf.Pdf, 1).Text, @"\s+", " ");
        Assert.Contains("Current 10.00 10.00 1 1", text);
        Assert.Contains("Total 10.00 10.00 1 1", text);
        Assert.DoesNotContain("500.00", text);

        // Parent selects East: child row 0 IS included and must report the missing input.
        var unmatched = JsonSerializer.SerializeToElement(new
        {
            reportDate = "2025-10-31",
            rows = new[] { new Dictionary<string, object> { ["customer.name"] = "East", ["customer.tier"] = "A" } },
            subreports = new Dictionary<string, object> { [childScope] = childRows }
        });
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(combined, unmatched));
        Assert.Contains("@AgingBucket", error.Message);
        Assert.Contains("invoice.due_date", error.Message);
    }
}
