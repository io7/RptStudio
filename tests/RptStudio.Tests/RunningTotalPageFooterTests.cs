using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using DataSource = Majorsilence.Crystal.Model.DataSource;

namespace RptStudio.Tests;

/// <summary>
/// Running totals evaluated in a page footer through text objects, formulas or dynamic format
/// rules must stop at the last record printed on that page, not include the record that opens
/// the next page. Also exercises valid numeric rows across nulls, empty sets, group resets,
/// reverse order, cultures and preserved warnings on unreadable inputs. Every report is invented
/// from RptStudio's blank template (no SP40 prints).
/// </summary>
public sealed class RunningTotalPageFooterTests
{
    private sealed record Row(int Id, string Group, double? Qty);

    private static Row[] MakeRows(int count, bool includeNulls = false, bool reverse = false)
    {
        var list = Enumerable.Range(1, count).Select(i =>
        {
            string group = i <= count / 2 ? "Alpha" : "Beta";
            double? qty = includeNulls && i % 10 == 0 ? null : i * 10d;
            return new Row(i, group, qty);
        }).ToArray();
        return reverse ? list.Reverse().ToArray() : list;
    }

    private static (ReportDefinition Report, ReportLayout Layout) MakePageFooterReport(
        bool includeText = true,
        bool includeFormula = true,
        bool includeSymbolFormula = false,
        double symbolThreshold = 0,
        bool groupByBand = false,
        bool sortDescending = false,
        bool resetOnGroup = false)
    {
        byte[] blank = ReportDocument.CreateBlank();
        using var input = new MemoryStream(blank, writable: false);
        var report = RptParser.Parse(input).Report!;
        (string Column, string Type)[] columns = [("Id", "Int32"), ("Grp", "String"), ("Qty", "Double")];
        report.DataSources.Add(new DataSource
        {
            Name = "Items",
            Tables = [new() { Name = "Items", Columns = columns.Select(c => new ColumnDefinition { Name = c.Column, DataType = c.Type }).ToList() }]
        });
        foreach (var (column, type) in columns)
            report.Fields.Add(new DatabaseField { Name = column, TableName = "Items", ColumnName = column, DataType = type });

        if (groupByBand)
        {
            report.Groups.Add(new GroupDefinition { Level = 1, TableName = "Items", FieldName = "Grp" });
            int detPos = report.Sections.FindIndex(s => s.Type == SectionType.Details);
            report.Sections.Insert(detPos, new Section { Type = SectionType.GroupHeader, GroupLevel = 1, HeightTwips = 200 });
            report.Sections.Insert(detPos + 2, new Section { Type = SectionType.GroupFooter, GroupLevel = 1, HeightTwips = 200 });
        }
        if (sortDescending)
            report.SortFields.Add(new SortField { TableName = "Items", FieldName = "Id", Direction = SortDirection.Descending });

        report.Fields.Add(new RunningTotalField
        {
            Name = "QtySum", DataType = "Float64", SummarizedFieldName = "Qty", Function = AggregateFunction.Sum,
            ResetOn = resetOnGroup ? RunningTotalCondition.OnChangeOfGroup : (RunningTotalCondition)0,
            ResetGroup = resetOnGroup ? 1 : 0
        });
        report.Fields.Add(new RunningTotalField
        {
            Name = "QtyCnt", DataType = "Int32", SummarizedFieldName = "Qty", Function = AggregateFunction.Count,
            ResetOn = resetOnGroup ? RunningTotalCondition.OnChangeOfGroup : (RunningTotalCondition)0,
            ResetGroup = resetOnGroup ? 1 : 0
        });

        var formulas = new Dictionary<string, ReportFormula>(StringComparer.OrdinalIgnoreCase);
        if (includeFormula)
        {
            report.Fields.Add(new FormulaField { Name = "PageDouble", FormulaText = "{#QtySum} * 2" });
            formulas["PageDouble"] = new("{#QtySum} * 2");
        }

        var details = report.Sections.Single(s => s.Type == SectionType.Details);
        details.HeightTwips = 260;
        details.Objects.Add(Field("DetId", "Id", 0, 700, "0"));
        details.Objects.Add(Field("DetGrp", "Grp", 800, 1000, null));
        details.Objects.Add(Field("DetQty", "Qty", 1900, 1100, "#,##0.00"));
        details.Objects.Add(Field("DetSum", "#QtySum", 3100, 1400, "#,##0.00"));

        var pageFooter = report.Sections.Single(s => s.Type == SectionType.PageFooter);
        pageFooter.HeightTwips = 300;
        var bareSum = Field("PfBareSum", "#QtySum", 0, 1600, "#,##0.00");
        if (includeSymbolFormula)
        {
            string symFmt = "\"" + ObjectFormat.CurrencySymbolStandIn + "\"#,##0.00";
            bareSum.Format = bareSum.Format with
            {
                CurrencySymbolType = 2,
                FormatsBySymbolType = ["#,##0.00", symFmt, symFmt],
                CurrencySymbolFormula = $"If {{#QtySum}} > {symbolThreshold.ToString(CultureInfo.InvariantCulture)} Then \"H\" Else \"L\""
            };
        }
        pageFooter.Objects.Add(bareSum);
        pageFooter.Objects.Add(Field("PfBareCnt", "#QtyCnt", 1700, 800, "0"));
        if (includeText)
        {
            pageFooter.Objects.Add(new TextObject
            {
                Name = "PfCaption",
                Bounds = new ObjectBounds(2600, 0, 3800, 240),
                Text = "PF:{#QtySum}|{#QtyCnt}",
                Format = new ObjectFormat { FontName = "Arial", FontSize = 9 }
            });
        }
        if (includeFormula)
            pageFooter.Objects.Add(Field("PfDouble", "@PageDouble", 6500, 2200, "#,##0.00"));

        var types = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["items.id"] = 1, ["id"] = 1, ["items.grp"] = 7, ["grp"] = 7, ["items.qty"] = 1, ["qty"] = 1
        };
        var triggerReset = resetOnGroup ? new RunningTotalTrigger(2, Group: 1) : new RunningTotalTrigger(0);
        var layout = ReportDocument.Open(blank).Layout with
        {
            Formulas = formulas,
            Inputs = new FormulaInputs(report, new FormulaNulls(types, report.ConvertDatabaseNulls)),
            RunningTotalDefinitions =
            [
                new NativeRunningTotal("QtySum", 0, 0, "Items.Qty", "Items.Qty", triggerReset, new(0)),
                new NativeRunningTotal("QtyCnt", 6, 0, "Items.Qty", "Items.Qty", triggerReset, new(0))
            ]
        };
        return (report, layout);

        static FieldObject Field(string name, string binding, int left, int width, string? format) => new()
        {
            Name = name, FieldName = binding, Bounds = new ObjectBounds(left, 0, width, 240),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = format }
        };
    }

    private static JsonObject ToJson(IEnumerable<Row> rows, Func<Row, JsonNode?>? qtyOverride = null) => new()
    {
        ["rows"] = new JsonArray(rows.Select(r => (JsonNode)new JsonObject
        {
            ["Items.Id"] = r.Id,
            ["Items.Grp"] = r.Group,
            ["Items.Qty"] = qtyOverride != null ? qtyOverride(r) : r.Qty == null ? null : JsonValue.Create(r.Qty.Value)
        }).ToArray())
    };

    private static async Task<(string[] Lines, IReadOnlyList<string> Warnings)> PrintAsync(
        ReportDefinition report, ReportLayout layout, JsonObject data, string cultureName = "en-US")
    {
        var previous = CultureInfo.CurrentCulture;
        var previousUi = CultureInfo.CurrentUICulture;
        var culture = CultureInfo.GetCultureInfo(cultureName);
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        try
        {
            var overrides = PrintData.Read(JsonSerializer.SerializeToElement(data), report);
            var printed = await ModelPrinter.RenderAsync(report, overrides, new HashSet<string>(), layout: layout);
            return (RunningTotalPrintTests.Lines(printed.Pdf), printed.Warnings);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            CultureInfo.CurrentUICulture = previousUi;
        }
    }

    private static (int LastId, double ExpectedSum, int ExpectedCount) Page1Expectation(string[] lines, Row[] rows)
    {
        // Detail lines start with "<page> <id> Alpha|Beta ..."
        var page1Details = lines
            .Where(l => l.StartsWith("1 ", StringComparison.Ordinal) && (l.Contains(" Alpha ", StringComparison.Ordinal) || l.Contains(" Beta ", StringComparison.Ordinal)))
            .ToArray();
        Assert.NotEmpty(page1Details);
        var byId = rows.ToDictionary(r => r.Id);
        double sum = 0;
        int cnt = 0;
        int lastId = 0;
        foreach (var line in page1Details)
        {
            int id = int.Parse(line.Split(' ')[1], CultureInfo.InvariantCulture);
            lastId = id;
            if (byId[id].Qty is { } q) { sum += q; cnt++; }
        }
        return (lastId, sum, cnt);
    }

    [Fact]
    public async Task PageFooterTextAndFormulaStopAtTheLastRecordOnThePage()
    {
        var rows = MakeRows(70);
        var (report, layout) = MakePageFooterReport(includeText: true, includeFormula: true);
        var (lines, warnings) = await PrintAsync(report, layout, ToJson(rows));
        Assert.Empty(warnings);

        // Must span at least 2 pages so page 1 has a following record on page 2.
        Assert.Contains(lines, l => l.StartsWith("2 ", StringComparison.Ordinal));
        var (_, expectedSum, expectedCnt) = Page1Expectation(lines, rows);
        Assert.True(expectedCnt > 0 && expectedCnt < rows.Length, "Page 1 should contain a strict subset of rows.");

        string page1Footer = lines.Last(l => l.StartsWith("1 ", StringComparison.Ordinal));
        string bareSum = expectedSum.ToString("#,##0.00", CultureInfo.InvariantCulture);
        string doubled = (expectedSum * 2).ToString("#,##0.00", CultureInfo.InvariantCulture);
        Assert.Contains(bareSum, page1Footer);
        Assert.Contains($"PF:{expectedSum.ToString("0", CultureInfo.InvariantCulture)}|{expectedCnt}", page1Footer);
        Assert.Contains(doubled, page1Footer);

        double totalSum = rows.Sum(r => r.Qty ?? 0);
        string lastPage = lines.Select(l => l.Split(' ')[0]).Last();
        string lastFooter = lines.Last(l => l.StartsWith(lastPage + " ", StringComparison.Ordinal));
        Assert.Contains(totalSum.ToString("#,##0.00", CultureInfo.InvariantCulture), lastFooter);
        Assert.Contains($"PF:{totalSum.ToString("0", CultureInfo.InvariantCulture)}|{rows.Length}", lastFooter);
        Assert.Contains((totalSum * 2).ToString("#,##0.00", CultureInfo.InvariantCulture), lastFooter);
    }

    [Fact]
    public async Task PageFooterCurrencySymbolFormulaUsesTheLastRecordOnThePage()
    {
        var rows = MakeRows(70);
        // Probe page 1's natural last record sum first, then set threshold right between page 1's sum and page 2's first sum.
        var (probeRep, probeLay) = MakePageFooterReport(includeText: false, includeFormula: false);
        var (probeLines, _) = await PrintAsync(probeRep, probeLay, ToJson(rows));
        var (_, page1Sum, page1Cnt) = Page1Expectation(probeLines, rows);
        double page2FirstSum = page1Sum + rows[page1Cnt].Qty!.Value;
        double threshold = (page1Sum + page2FirstSum) / 2d;

        var (report, layout) = MakePageFooterReport(includeText: false, includeFormula: false, includeSymbolFormula: true, symbolThreshold: threshold);
        var (lines, warnings) = await PrintAsync(report, layout, ToJson(rows));
        Assert.Empty(warnings);

        string page1Footer = lines.Last(l => l.StartsWith("1 ", StringComparison.Ordinal));
        Assert.Contains("L" + page1Sum.ToString("#,##0.00", CultureInfo.InvariantCulture), page1Footer);
        Assert.DoesNotContain("H" + page1Sum.ToString("#,##0.00", CultureInfo.InvariantCulture), page1Footer);

        double totalSum = rows.Sum(r => r.Qty ?? 0);
        string lastPage = lines.Select(l => l.Split(' ')[0]).Last();
        string lastFooter = lines.Last(l => l.StartsWith(lastPage + " ", StringComparison.Ordinal));
        Assert.Contains("H" + totalSum.ToString("#,##0.00", CultureInfo.InvariantCulture), lastFooter);
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("nb-NO")]
    [InlineData("de-DE")]
    public async Task PageFooterExpressionsWorkAcrossCulturesNullsAndReverseOrder(string cultureName)
    {
        var rows = MakeRows(70, includeNulls: true, reverse: true);
        var (report, layout) = MakePageFooterReport(includeText: true, includeFormula: true, sortDescending: true);
        var (lines, warnings) = await PrintAsync(report, layout, ToJson(rows), cultureName);
        Assert.Empty(warnings);

        var culture = CultureInfo.GetCultureInfo(cultureName);
        var (_, expectedSum, expectedCnt) = Page1Expectation(lines, rows);
        string page1Footer = lines.Last(l => l.StartsWith("1 ", StringComparison.Ordinal));
        static string Norm(string s) => s.Replace('\u00A0', ' ');
        Assert.Contains(Norm(expectedSum.ToString("#,##0.00", culture)), Norm(page1Footer));
        Assert.Contains(Norm((expectedSum * 2).ToString("#,##0.00", culture)), Norm(page1Footer));
        Assert.Contains($"|{expectedCnt}", page1Footer);
    }

    [Fact]
    public async Task PageFooterExpressionsPreserveGroupResetAndHonestWarningsOnInvalidInput()
    {
        // 1. Group reset across multiple pages: page 1 ends inside Alpha or Beta; verify exact per-group sum.
        var rows = MakeRows(70, includeNulls: true);
        var (report, layout) = MakePageFooterReport(includeText: true, includeFormula: true, groupByBand: true, resetOnGroup: true);
        var (lines, warnings) = await PrintAsync(report, layout, ToJson(rows));
        Assert.Empty(warnings);

        double betaSum = rows.Where(r => r.Group == "Beta").Sum(r => r.Qty ?? 0);
        int betaCnt = rows.Count(r => r.Group == "Beta" && r.Qty != null);
        string lastPage = lines.Select(l => l.Split(' ')[0]).Last();
        string lastFooter = lines.Last(l => l.StartsWith(lastPage + " ", StringComparison.Ordinal));
        Assert.Contains(betaSum.ToString("#,##0.00", CultureInfo.InvariantCulture), lastFooter);
        Assert.Contains($"PF:{betaSum.ToString("0", CultureInfo.InvariantCulture)}|{betaCnt}", lastFooter);
        Assert.Contains((betaSum * 2).ToString("#,##0.00", CultureInfo.InvariantCulture), lastFooter);

        // 2. Empty rows print without error or warning.
        var (emptyRep, emptyLay) = MakePageFooterReport(includeText: true, includeFormula: true);
        var (_, emptyWarnings) = await PrintAsync(emptyRep, emptyLay, ToJson([]));
        Assert.Empty(emptyWarnings);

        // 3. Unreadable numeric text still produces honest running-total warnings.
        var (badRep, badLay) = MakePageFooterReport(includeText: true, includeFormula: true);
        var badData = ToJson(MakeRows(5), r => r.Id == 2
            ? JsonValue.Create("1.200,00")
            : JsonValue.Create((r.Qty ?? 0).ToString("0.00", CultureInfo.InvariantCulture)));
        var (_, badWarnings) = await PrintAsync(badRep, badLay, badData);
        Assert.Contains("#QtySum: print preview cannot compute this running total from a value it cannot read or a formula that fails.", badWarnings);
        Assert.Contains("#QtyCnt: print preview cannot compute this running total from a value it cannot read or a formula that fails.", badWarnings);
    }

    [Fact]
    public async Task PageFooterExpressionKeepsPage1ValueWhenPage2OpensWithNullGroupReset()
    {
        var probeRows = MakeRows(70);
        var (probeRep, probeLay) = MakePageFooterReport(includeText: true, includeFormula: true, groupByBand: true, resetOnGroup: true);
        var (probeLines, _) = await PrintAsync(probeRep, probeLay, ToJson(probeRows));
        var (lastId, _, _) = Page1Expectation(probeLines, probeRows);
        Assert.True(lastId > 0 && lastId < probeRows.Length);

        // Place a group boundary right at the first record of page 2, with a null Qty so the
        // engine's lookahead row has a null running sum while page 1's last record is non-null.
        var rows = Enumerable.Range(1, 70).Select(i =>
            new Row(i, i <= lastId ? "Alpha" : "Beta", i == lastId + 1 ? null : i * 10d)).ToArray();
        var (report, layout) = MakePageFooterReport(includeText: true, includeFormula: true, groupByBand: true, resetOnGroup: true);
        var (lines, warnings) = await PrintAsync(report, layout, ToJson(rows));
        Assert.Empty(warnings);

        var (_, page1Sum, page1Cnt) = Page1Expectation(lines, rows);
        string page1Footer = lines.Last(l => l.StartsWith("1 ", StringComparison.Ordinal));
        Assert.Contains(page1Sum.ToString("#,##0.00", CultureInfo.InvariantCulture), page1Footer);
        Assert.Contains($"PF:{page1Sum.ToString("0", CultureInfo.InvariantCulture)}|{page1Cnt}", page1Footer);
        Assert.Contains((page1Sum * 2).ToString("#,##0.00", CultureInfo.InvariantCulture), page1Footer);
    }

    [Fact]
    public async Task PageFooterExpressionCarriesAcrossBlankPagesAndUsesInitialValueBeforeFirstRecord()
    {
        var rows = MakeRows(5);
        var (report, layout) = MakePageFooterReport(includeText: true, includeFormula: true);
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            var data = PrintData.Read(JsonSerializer.SerializeToElement(ToJson(rows)), report);
            var clock = PrintClock.Read();
            var (rdl, _) = RdlCulture.Convert(() => RenderPrep.ConvertWithSubreports(report, omitConnections: true, keyedDescriptions: true, rowSentinel: true));
            var plan = Assert.IsType<PrintRunningTotals>(PrintRunningTotals.Plan(report, layout));
            var prepared = await PrintGroupSelection.PrepareRowsAsync(report, rdl, TableJoiner.QualifyColumns(report, data.Data!), null, data.Parameters, clock, layout, null);
            var warnings = new List<string>();
            prepared = await plan.ApplyAsync(report, rdl, prepared, null, data.Parameters, clock, warnings);
            Assert.Empty(warnings);
            string marked = await plan.RewriteAsync(rdl);
            Assert.True(plan.HasPageFooters);
            string prefix = Assert.Single(Regex.Matches(marked, @"RptStudioRunningTotal[0-9a-f]{32}\|").Select(m => m.Value).Distinct());

            var pages = new Majorsilence.Reporting.Rdl.Pages(null!);
            var captions = new List<Majorsilence.Reporting.Rdl.PageText>();
            var doubles = new List<Majorsilence.Reporting.Rdl.PageText>();
            foreach (int[] records in new[] { Array.Empty<int>(), [1, 2], [], [3, 4, 5] })
            {
                var page = new Majorsilence.Reporting.Rdl.Page(pages.Count + 1);
                foreach (int record in records)
                    page.AddObject(new Majorsilence.Reporting.Rdl.PageText("") { Tooltip = prefix + "r|" + record.ToString(CultureInfo.InvariantCulture) });
                var cap = new Majorsilence.Reporting.Rdl.PageText("") { Tooltip = prefix + "e|0" };
                var dbl = new Majorsilence.Reporting.Rdl.PageText("") { Tooltip = prefix + "e|1" };
                page.AddObject(cap);
                page.AddObject(dbl);
                captions.Add(cap);
                doubles.Add(dbl);
                pages.AddPage(page);
            }
            plan.ReadMarks(pages);
            plan.ApplyPages(pages);
            // Rows 1..5 have Qty = 10, 20, 30, 40, 50 -> after 2 rows: sum=30, cnt=2, double=60.00; after 5 rows: sum=150, cnt=5, double=300.00.
            Assert.Equal(new[] { "PF:|0", "PF:30|2", "PF:30|2", "PF:150|5" }, captions.Select(t => t.Text));
            Assert.Equal(new[] { "", "60.00", "60.00", "300.00" }, doubles.Select(t => t.Text));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private static (ReportDefinition Report, ReportLayout Layout) MakeCustomPageFooterReport(
        Action<ReportDefinition, Dictionary<string, ReportFormula>, List<LayoutObject>> configure,
        int pageFooterHeightTwips = 900)
    {
        var (report, baseLayout) = MakePageFooterReport(includeText: false, includeFormula: false);
        var pageFooter = report.Sections.Single(s => s.Type == SectionType.PageFooter);
        pageFooter.Objects.Clear();
        pageFooter.HeightTwips = pageFooterHeightTwips;

        var formulas = new Dictionary<string, ReportFormula>(StringComparer.OrdinalIgnoreCase);
        var pfLayoutObjects = new List<LayoutObject>();
        configure(report, formulas, pfLayoutObjects);

        int pfIdx = report.Sections.FindIndex(s => s.Type == SectionType.PageFooter);
        var updatedSections = baseLayout.Sections.Select(s => s.FileIndex == pfIdx
            ? s with { Objects = pfLayoutObjects.ToArray() }
            : s).ToArray();
        var layout = baseLayout with
        {
            Sections = updatedSections,
            Formulas = formulas
        };
        return (report, layout);
    }

    internal static async Task<(string[] Lines, IReadOnlyList<string> Warnings)> PrintPipelineAsync(
        ReportDefinition report, ReportLayout layout, JsonObject data, string cultureName = "en-US")
    {
        var (pdf, warnings) = await RenderPipelineAsync(report, layout, data, cultureName);
        return (RunningTotalPrintTests.Lines(pdf), warnings);
    }

    internal static async Task<(byte[] Pdf, IReadOnlyList<string> Warnings)> RenderPipelineAsync(
        ReportDefinition report, ReportLayout layout, JsonObject data, string cultureName = "en-US")
    {
        var previous = CultureInfo.CurrentCulture;
        var previousUi = CultureInfo.CurrentUICulture;
        var culture = CultureInfo.GetCultureInfo(cultureName);
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        try
        {
            var json = JsonSerializer.SerializeToElement(data);
            var originals = new Dictionary<System.Data.DataRow, JsonElement>();
            var overrides = PrintData.Read(json, report, originals);
            var clock = PrintClock.Read(json);
            var scripts = PrintScripts.Configure(report, layout, false);
            var civil = new Dictionary<FieldObject, string>();
            var groups = PrintGroupOrders.Begin(report, layout, overrides, scripts);
            if (scripts.Count > 0 || PrintRecordFormulas.HasFormulas(report))
                PrintRecordFormulas.Apply(report, layout, overrides, originals, clock, scripts, civil);
            Assert.Empty(PrintGroupOrders.Finish(groups));
            var formats = PrintConditionalFormats.HasRules(layout, report)
                ? PrintConditionalFormats.Apply(report, layout, overrides, originals, clock)
                : null;
            foreach (var (site, text) in civil) (formats ??= new()).Target(site).LiteralText = text;
            PrintLineLimits.Mark(report, ref formats);
            var printed = await ModelPrinter.RenderAsync(report, overrides, new HashSet<string>(), formats: formats, printClock: clock, layout: layout);
            return (printed.Pdf, printed.Warnings);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            CultureInfo.CurrentUICulture = previousUi;
        }
    }

    // The last record is the last that prints, also when a top N leaves the other groups out.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APageFooterFormatKnowsTheLastRecordThatPrints(bool ranked)
    {
        var rows = MakeRows(20);
        var (report, layout) = MakeCustomPageFooterReport((r, _, footer) =>
        {
            r.Groups.Add(new GroupDefinition { Level = 1, TableName = "Items", FieldName = "Grp",
                TopN = ranked ? new() { Count = 1, DiscardOthers = true, TableName = "Items", FieldName = "Qty" } : null });
            int details = r.Sections.FindIndex(s => s.Type == SectionType.Details);
            r.Sections.Insert(details, new Section { Type = SectionType.GroupHeader, GroupLevel = 1, HeightTwips = 200 });
            r.Sections.Insert(details + 2, new Section { Type = SectionType.GroupFooter, GroupLevel = 1, HeightTwips = 200 });
            var total = new FieldObject { Name = "PfLast", FieldName = "#QtySum", Bounds = new ObjectBounds(0, 0, 4000, 240), Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = "0" } };
            r.Sections.Single(s => s.Type == SectionType.PageFooter).Objects.Add(total);
            footer.Add(new LayoutObject("PfLast", "Field", "", false, total.Bounds, "Arial", 9, false, false, false, null, null, "Left")
            {
                Binding = "#QtySum", NumberDisplay = new NumberDisplay(2, null, 0), NumberPattern = "0",
                StoredFormatRules = [new FormatRule("", "DisplayString", "Display string", "WhilePrintingRecords; If OnLastRecord Then \"LAST:\" & ToText(CurrentFieldValue, 0, \"\") Else \"MORE\"", "Crystal")]
            });
        });
        var (lines, warnings) = await PrintPipelineAsync(report, layout, ToJson(rows));
        Assert.Empty(warnings);
        double expected = ranked ? rows.GroupBy(r => r.Group).Max(g => g.Sum(r => r.Qty ?? 0)) : rows.Sum(r => r.Qty ?? 0);
        Assert.Contains($"LAST:{expected.ToString("0", CultureInfo.InvariantCulture)}", lines[^1]);
    }

    private static string[] NonDetailLines(string[] lines, string pagePrefix) =>
        lines.Where(l => l.StartsWith(pagePrefix, StringComparison.Ordinal) &&
            !l.Contains(" Alpha ", StringComparison.Ordinal) &&
            !l.Contains(" Beta ", StringComparison.Ordinal)).ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WrappedPageFooterRunningTotalPreservesPerLineRenderingWithoutDuplication(bool canGrow)
    {
        var rows = MakeRows(70);
        var (report, layout) = MakeCustomPageFooterReport((r, _, _) =>
        {
            var pf = r.Sections.Single(s => s.Type == SectionType.PageFooter);
            pf.Objects.Add(new TextObject
            {
                Name = "PfWrap",
                Bounds = new ObjectBounds(0, 0, 1400, canGrow ? 240 : 720),
                Text = "Total on this page is {#QtySum} over {#QtyCnt} rows",
                Format = new ObjectFormat { FontName = "Arial", FontSize = 9, CanGrow = canGrow }
            });
        });

        var (lines, warnings) = await PrintPipelineAsync(report, layout, ToJson(rows));
        Assert.Empty(warnings);

        var (_, page1Sum, page1Cnt) = Page1Expectation(lines, rows);
        string[] p1Footer = NonDetailLines(lines, "1 ");
        Assert.Equal(3, p1Footer.Length);
        Assert.Equal(new[]
        {
            "1 Total on this",
            $"1 page is {page1Sum.ToString("0", CultureInfo.InvariantCulture)}",
            $"1 over {page1Cnt} rows"
        }, p1Footer);

        double totalSum = rows.Sum(r => r.Qty ?? 0);
        string lastPage = lines.Select(l => l.Split(' ')[0]).Last();
        string[] lastFooter = NonDetailLines(lines, lastPage + " ");
        Assert.Equal(3, lastFooter.Length);
        Assert.Equal(new[]
        {
            $"{lastPage} Total on this",
            $"{lastPage} page is {totalSum.ToString("0", CultureInfo.InvariantCulture)}",
            $"{lastPage} over {rows.Length} rows"
        }, lastFooter);
    }

    [Fact]
    public async Task WrappedPageFooterRunningTotalWithMaxLinesAndMultilineHtmlRendersExactLines()
    {
        var rows = MakeRows(70);

        // 1. CanGrow + MaxLines = 2 invokes PrintLineLimits.Limit inside the running-total probe.
        var (capReport, capLayout) = MakeCustomPageFooterReport((r, _, _) =>
        {
            var pf = r.Sections.Single(s => s.Type == SectionType.PageFooter);
            pf.Objects.Add(new TextObject
            {
                Name = "PfMaxLines",
                Bounds = new ObjectBounds(0, 0, 1400, 240),
                Text = "Line one {#QtySum} line two {#QtyCnt} line three extra tail words",
                Format = new ObjectFormat { FontName = "Arial", FontSize = 9, CanGrow = true, MaxLines = 2 }
            });
        });
        var (capLines, capWarnings) = await PrintPipelineAsync(capReport, capLayout, ToJson(rows));
        Assert.Empty(capWarnings);
        var (_, capSum, capCnt) = Page1Expectation(capLines, rows);
        string[] capFooter = NonDetailLines(capLines, "1 ");
        Assert.Equal(2, capFooter.Length);
        Assert.Contains(capSum.ToString("0", CultureInfo.InvariantCulture), capFooter[0]);
        Assert.Contains(capCnt.ToString(CultureInfo.InvariantCulture), capFooter[1]);
        Assert.DoesNotContain(capFooter, l => l.Contains("tail", StringComparison.Ordinal));

        var (_, emptyCapWarnings) = await PrintPipelineAsync(capReport, capLayout, ToJson([]));
        Assert.Empty(emptyCapWarnings);

        // 2. Wrapped multiline styled HTML TextObject (<Format>html</Format>) preserves per-line rendering.
        var (htmlReport, htmlLayout) = MakeCustomPageFooterReport((r, _, _) =>
        {
            var pf = r.Sections.Single(s => s.Type == SectionType.PageFooter);
            pf.Objects.Add(new TextObject
            {
                Name = "PfHtmlWrap",
                Bounds = new ObjectBounds(0, 0, 1400, 800),
                Text = "BoldTotal on page: {#QtySum}\nItalicCnt: {#QtyCnt}",
                Format = new ObjectFormat { FontName = "Arial", FontSize = 9, CanGrow = false },
                Runs =
                [
                    new TextRun("BoldTotal on page: ", "Arial", 9, true, false, false),
                    new TextRun("{#QtySum}\n", "Arial", 9, false, true, false),
                    new TextRun("ItalicCnt: {#QtyCnt}", "Arial", 9, false, true, true)
                ]
            });
        });
        var (htmlLines, htmlWarnings) = await PrintPipelineAsync(htmlReport, htmlLayout, ToJson(rows));
        Assert.Empty(htmlWarnings);
        var (_, htmlSum, htmlCnt) = Page1Expectation(htmlLines, rows);
        string[] htmlFooter = NonDetailLines(htmlLines, "1 ");
        Assert.Equal(new[]
        {
            "1 BoldTotal on",
            $"1 page: {htmlSum.ToString("0", CultureInfo.InvariantCulture)}",
            $"1 ItalicCnt: {htmlCnt}"
        }, htmlFooter);
    }

    [Fact]
    public async Task PageFooterPrintTimeFunctionsAndFixedClockWorkWithRunningTotals()
    {
        var rows = MakeRows(70);
        var data = ToJson(rows);
        data["reportDate"] = "2026-03-14";
        data["reportTime"] = "09:26:53";

        // 1. Crystal Time() and Basic TimeSerial() combined with running totals in the full pipeline.
        var (timeReport, timeLayout) = MakeCustomPageFooterReport((r, formulas, _) =>
        {
            r.Fields.Add(new FormulaField { Name = "PfTime", FormulaText = "ToText(Time(10, 30, 0)) & \" | \" & ToText({#QtySum}, 2)" });
            formulas["PfTime"] = new("ToText(Time(10, 30, 0)) & \" | \" & ToText({#QtySum}, 2)");
            r.Fields.Add(new FormulaField { Name = "PfTimeBasic", Syntax = FormulaSyntax.Basic, FormulaText = "Formula = ToText(TimeSerial(10, 30, 0)) & \" | \" & ToText({#QtyCnt}, 0)" });
            formulas["PfTimeBasic"] = new("Formula = ToText(TimeSerial(10, 30, 0)) & \" | \" & ToText({#QtyCnt}, 0)", Basic: true);
            var pf = r.Sections.Single(s => s.Type == SectionType.PageFooter);
            pf.Objects.Add(new FieldObject { Name = "PfTimeFld", FieldName = "@PfTime", Bounds = new ObjectBounds(0, 0, 3500, 240), Format = new ObjectFormat { FontName = "Arial", FontSize = 9 } });
            pf.Objects.Add(new FieldObject { Name = "PfTimeBasicFld", FieldName = "@PfTimeBasic", Bounds = new ObjectBounds(3600, 0, 3500, 240), Format = new ObjectFormat { FontName = "Arial", FontSize = 9 } });
        });
        var (timeLines, timeWarnings) = await PrintPipelineAsync(timeReport, timeLayout, data);
        Assert.Empty(timeWarnings);
        var (_, page1Sum, page1Cnt) = Page1Expectation(timeLines, rows);
        string p1Time = Assert.Single(NonDetailLines(timeLines, "1 "));
        Assert.DoesNotContain("Function Time is not known", p1Time, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"10:30:00AM | {page1Sum.ToString("#,##0.00", CultureInfo.InvariantCulture)}", p1Time);
        Assert.Contains($"10:30:00AM | {page1Cnt}", p1Time);

        // 2. Direct PrintRunningTotals.RewriteAsync on un-rewritten RDL still rewrites Time() inside its probe.
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            var directData = PrintData.Read(JsonSerializer.SerializeToElement(ToJson(MakeRows(5))), timeReport);
            var clock = PrintClock.Read();
            var (rawRdl, _) = RdlCulture.Convert(() => RenderPrep.ConvertWithSubreports(timeReport, omitConnections: true, keyedDescriptions: true, rowSentinel: true));
            Assert.Contains("Time(", rawRdl, StringComparison.Ordinal);
            var plan = Assert.IsType<PrintRunningTotals>(PrintRunningTotals.Plan(timeReport, timeLayout));
            var prepared = await PrintGroupSelection.PrepareRowsAsync(timeReport, rawRdl, TableJoiner.QualifyColumns(timeReport, directData.Data!), null, directData.Parameters, clock, timeLayout, null);
            var directWarnings = new List<string>();
            prepared = await plan.ApplyAsync(timeReport, rawRdl, prepared, null, directData.Parameters, clock, directWarnings);
            Assert.Empty(directWarnings);
            string marked = await plan.RewriteAsync(rawRdl);
            string prefix = Assert.Single(Regex.Matches(marked, @"RptStudioRunningTotal[0-9a-f]{32}\|").Select(m => m.Value).Distinct());

            var pages = new Majorsilence.Reporting.Rdl.Pages(null!);
            var p1 = new Majorsilence.Reporting.Rdl.Page(1);
            p1.AddObject(new Majorsilence.Reporting.Rdl.PageText("") { Tooltip = prefix + "r|2" });
            var pt1 = new Majorsilence.Reporting.Rdl.PageText("") { Tooltip = prefix + "e|0" };
            p1.AddObject(pt1);
            pages.AddPage(p1);
            var p2 = new Majorsilence.Reporting.Rdl.Page(2);
            p2.AddObject(new Majorsilence.Reporting.Rdl.PageText("") { Tooltip = prefix + "r|5" });
            var pt2 = new Majorsilence.Reporting.Rdl.PageText("") { Tooltip = prefix + "e|0" };
            p2.AddObject(pt2);
            pages.AddPage(p2);
            plan.ReadMarks(pages);
            plan.ApplyPages(pages);
            Assert.DoesNotContain("not known", pt1.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("10:30:00", pt1.Text);
            Assert.Contains("30.00", pt1.Text);
            Assert.Contains("150.00", pt2.Text);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }

        // 3. TextObject combining WhilePrintingRecords fixed-clock PrintDate with {#QtySum} keeps both.
        var (clockReport, clockLayout) = MakeCustomPageFooterReport((r, formulas, pfLay) =>
        {
            r.Fields.Add(new FormulaField { Name = "WprDate", FormulaText = "WhilePrintingRecords; ToText(PrintDate, \"yyyy-MM-dd\")" });
            formulas["WprDate"] = new("WhilePrintingRecords; ToText(PrintDate, \"yyyy-MM-dd\")");
            var pf = r.Sections.Single(s => s.Type == SectionType.PageFooter);
            var txt = new TextObject { Name = "PfWprDateTxt", Bounds = new ObjectBounds(0, 0, 5000, 240), Text = "D={@WprDate}|S={#QtySum}", Format = new ObjectFormat { FontName = "Arial", FontSize = 9 } };
            pf.Objects.Add(txt);
            pfLay.Add(new LayoutObject("PfWprDateTxt", "Text", txt.Text, true, txt.Bounds, "Arial", 9, false, false, false, null, null, "Left")
            {
                TextElements =
                [
                    new LayoutTextElement(0, 0, "D=", false, new ReportFont("Arial", 9, false, false, false, false), "#000000"),
                    new LayoutTextElement(1, 0, "{@WprDate}", true, new ReportFont("Arial", 9, false, false, false, false), "#000000"),
                    new LayoutTextElement(2, 0, "|S=", false, new ReportFont("Arial", 9, false, false, false, false), "#000000"),
                    new LayoutTextElement(3, 0, "{#QtySum}", true, new ReportFont("Arial", 9, false, false, false, false), "#000000")
                ]
            });
        });
        var (clockLines, clockWarnings) = await PrintPipelineAsync(clockReport, clockLayout, data);
        Assert.Empty(clockWarnings);
        var (_, clockP1Sum, _) = Page1Expectation(clockLines, rows);
        string p1Clock = Assert.Single(NonDetailLines(clockLines, "1 "));
        Assert.Equal($"1 D=2026-03-14|S={clockP1Sum.ToString("0", CultureInfo.InvariantCulture)}", p1Clock);
        string lastPage = clockLines.Select(l => l.Split(' ')[0]).Last();
        string lastClock = Assert.Single(NonDetailLines(clockLines, lastPage + " "));
        Assert.Equal($"{lastPage} D=2026-03-14|S={rows.Sum(r => r.Qty ?? 0).ToString("0", CultureInfo.InvariantCulture)}", lastClock);
    }

    [Fact]
    public async Task PageFooterSharedAndWhilePrintingVariablesAreNotClobberedByRunningTotals()
    {
        var rows = MakeRows(70);
        var data = ToJson(rows);

        static void AddDetailAccumulator(ReportDefinition r, Dictionary<string, ReportFormula> formulas)
        {
            r.Fields.Add(new FormulaField { Name = "DetAcc", FormulaText = "WhilePrintingRecords; Shared NumberVar acc; acc := acc + 1; acc" });
            formulas["DetAcc"] = new("WhilePrintingRecords; Shared NumberVar acc; acc := acc + 1; acc");
            var det = r.Sections.Single(s => s.Type == SectionType.Details);
            det.Objects.Add(new FieldObject { Name = "DetAccFld", FieldName = "@DetAcc", Bounds = new ObjectBounds(4600, 0, 800, 240), Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = "0" } });
        }

        // 1. Embedded Shared variable formula alongside running total in one TextObject keeps both at page end.
        var (combRep, combLay) = MakeCustomPageFooterReport((r, formulas, pfLay) =>
        {
            AddDetailAccumulator(r, formulas);
            r.Fields.Add(new FormulaField { Name = "ShowAcc", FormulaText = "WhilePrintingRecords; Shared NumberVar acc; ToText(acc, 0)" });
            formulas["ShowAcc"] = new("WhilePrintingRecords; Shared NumberVar acc; ToText(acc, 0)");
            var pf = r.Sections.Single(s => s.Type == SectionType.PageFooter);
            var txt = new TextObject { Name = "PfCombTxt", Bounds = new ObjectBounds(0, 0, 5000, 240), Text = "ACC={@ShowAcc}|SUM={#QtySum}", Format = new ObjectFormat { FontName = "Arial", FontSize = 9 } };
            pf.Objects.Add(txt);
            pfLay.Add(new LayoutObject("PfCombTxt", "Text", txt.Text, true, txt.Bounds, "Arial", 9, false, false, false, null, null, "Left")
            {
                TextElements =
                [
                    new LayoutTextElement(0, 0, "ACC=", false, new ReportFont("Arial", 9, false, false, false, false), "#000000"),
                    new LayoutTextElement(1, 0, "{@ShowAcc}", true, new ReportFont("Arial", 9, false, false, false, false), "#000000"),
                    new LayoutTextElement(2, 0, "|SUM=", false, new ReportFont("Arial", 9, false, false, false, false), "#000000"),
                    new LayoutTextElement(3, 0, "{#QtySum}", true, new ReportFont("Arial", 9, false, false, false, false), "#000000")
                ]
            });
        });
        var (combLines, combWarnings) = await PrintPipelineAsync(combRep, combLay, data);
        Assert.Empty(combWarnings);
        var (_, combP1Sum, combP1Cnt) = Page1Expectation(combLines, rows);
        Assert.Equal($"1 ACC={combP1Cnt}|SUM={combP1Sum.ToString("0", CultureInfo.InvariantCulture)}", Assert.Single(NonDetailLines(combLines, "1 ")));
        string combLast = combLines.Select(l => l.Split(' ')[0]).Last();
        Assert.Equal($"{combLast} ACC={rows.Length}|SUM={rows.Sum(r => r.Qty ?? 0).ToString("0", CultureInfo.InvariantCulture)}", Assert.Single(NonDetailLines(combLines, combLast + " ")));

        var (_, emptyCombWarnings) = await PrintPipelineAsync(combRep, combLay, ToJson([]));
        Assert.Empty(emptyCombWarnings);

        // 2. DisplayString and CurrencySymbol rules reading Shared/WhilePrintingRecords variables on running-total boxes are preserved.
        var (rulesRep, rulesLay) = MakeCustomPageFooterReport((r, formulas, pfLay) =>
        {
            AddDetailAccumulator(r, formulas);
            r.Fields.Add(new FormulaField { Name = "PfDouble", FormulaText = "{#QtySum} * 2" });
            formulas["PfDouble"] = new("{#QtySum} * 2");
            var pf = r.Sections.Single(s => s.Type == SectionType.PageFooter);

            var bareDisp = new FieldObject { Name = "PfBareDisp", FieldName = "#QtySum", Bounds = new ObjectBounds(0, 0, 1800, 240), Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = "#,##0.00" } };
            pf.Objects.Add(bareDisp);
            pfLay.Add(new LayoutObject("PfBareDisp", "Field", "", false, bareDisp.Bounds, "Arial", 9, false, false, false, null, null, "Left")
            {
                Binding = "#QtySum",
                StoredFormatRules = [new FormatRule("", "DisplayString", "Display string", "WhilePrintingRecords; Shared NumberVar acc; \"BARE=\" & ToText(acc, 0)", "Crystal")]
            });

            var dblDisp = new FieldObject { Name = "PfDblDisp", FieldName = "@PfDouble", Bounds = new ObjectBounds(1900, 0, 1800, 240), Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = "#,##0.00" } };
            pf.Objects.Add(dblDisp);
            pfLay.Add(new LayoutObject("PfDblDisp", "Field", "", false, dblDisp.Bounds, "Arial", 9, false, false, false, null, null, "Left")
            {
                Binding = "@PfDouble",
                StoredFormatRules = [new FormatRule("", "DisplayString", "Display string", "WhilePrintingRecords; Local NumberVar p := PageNumber; \"PG=\" & ToText(p, 0)", "Crystal")]
            });

            var decFld = new FieldObject { Name = "PfDec", FieldName = "@PfDouble", Bounds = new ObjectBounds(3800, 0, 2400, 240), Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = "#,##0.00" } };
            pf.Objects.Add(decFld);
            pfLay.Add(new LayoutObject("PfDec", "Field", "", false, decFld.Bounds, "Arial", 9, false, false, false, null, null, "Left")
            {
                Binding = "@PfDouble",
                NumberDisplay = new NumberDisplay(2, null, 3),
                NumberPattern = "#,##0.00",
                StoredFormatRules =
                [
                    new FormatRule("", "DecimalPlaces", "Decimal places", "WhilePrintingRecords; Shared NumberVar acc; If acc > 60 Then 0 Else 3", "Crystal")
                ]
            });

            var supFld = new FieldObject { Name = "PfSup", FieldName = "@PfDouble", Bounds = new ObjectBounds(6300, 0, 1400, 240), Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = "\"SUP:\"#,##0.00" } };
            pf.Objects.Add(supFld);
            pfLay.Add(new LayoutObject("PfSup", "Field", "", false, supFld.Bounds, "Arial", 9, false, false, false, null, null, "Left")
            {
                Binding = "@PfDouble",
                StoredSuppression = new ReportFormula("WhilePrintingRecords; Shared NumberVar acc; acc < 60")
            });

            var plainRt = new FieldObject { Name = "PfPlain", FieldName = "@PfDouble", Bounds = new ObjectBounds(7800, 0, 1800, 240), Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = "#,##0.00" } };
            pf.Objects.Add(plainRt);
        });
        var (rulesLines, rulesWarnings) = await PrintPipelineAsync(rulesRep, rulesLay, data);
        Assert.Empty(rulesWarnings);
        var (_, rulesP1Sum, rulesP1Cnt) = Page1Expectation(rulesLines, rows);
        string rulesP1Footer = Assert.Single(NonDetailLines(rulesLines, "1 "));
        Assert.Contains($"BARE={rulesP1Cnt}", rulesP1Footer);
        Assert.Contains("PG=1", rulesP1Footer);
        Assert.Contains((rulesP1Sum * 2).ToString("#,##0.000", CultureInfo.InvariantCulture), rulesP1Footer);
        Assert.DoesNotContain("SUP:", rulesP1Footer);
        Assert.Contains((rulesP1Sum * 2).ToString("#,##0.00", CultureInfo.InvariantCulture), rulesP1Footer);
        string rulesLast = rulesLines.Select(l => l.Split(' ')[0]).Last();
        string rulesLastFooter = Assert.Single(NonDetailLines(rulesLines, rulesLast + " "));
        double doubledTotal = rows.Sum(r => r.Qty ?? 0) * 2;
        Assert.Contains($"BARE={rows.Length}", rulesLastFooter);
        Assert.Contains($"PG={rulesLast}", rulesLastFooter);
        Assert.Contains($" {doubledTotal.ToString("#,##0", CultureInfo.InvariantCulture)} ", " " + rulesLastFooter + " ");
        Assert.Contains("SUP:" + doubledTotal.ToString("#,##0.00", CultureInfo.InvariantCulture), rulesLastFooter);
        Assert.Contains(doubledTotal.ToString("#,##0.00", CultureInfo.InvariantCulture), rulesLastFooter);

        // 3. Direct single-formula combination of Shared variable and {#QtySum} still preserves its honest PrintVariables warning.
        var (warnRep, warnLay) = MakeCustomPageFooterReport((r, formulas, _) =>
        {
            AddDetailAccumulator(r, formulas);
            r.Fields.Add(new FormulaField { Name = "PfSharedDirect", FormulaText = "WhilePrintingRecords; Shared NumberVar acc; \"ACC=\" & ToText(acc, 0) & \"|SUM=\" & ToText({#QtySum}, 0)" });
            formulas["PfSharedDirect"] = new("WhilePrintingRecords; Shared NumberVar acc; \"ACC=\" & ToText(acc, 0) & \"|SUM=\" & ToText({#QtySum}, 0)");
            var pf = r.Sections.Single(s => s.Type == SectionType.PageFooter);
            pf.Objects.Add(new FieldObject { Name = "PfSharedDirectFld", FieldName = "@PfSharedDirect", Bounds = new ObjectBounds(0, 0, 5000, 240), Format = new ObjectFormat { FontName = "Arial", FontSize = 9 } });
        });
        var (_, directWarnings) = await PrintPipelineAsync(warnRep, warnLay, data);
        Assert.Contains("Print variables: Cannot resolve #QtySum to one database field in this report.", directWarnings);
    }

    [Fact]
    public async Task PageFooterNumericDisplayRulesAndCurrentFieldValueUsePageEndValue()
    {
        var rows = MakeRows(70);
        var data = ToJson(rows);

        static void AddDetailAccumulator(ReportDefinition r, Dictionary<string, ReportFormula> formulas)
        {
            r.Fields.Add(new FormulaField { Name = "DetAcc", FormulaText = "WhilePrintingRecords; Shared NumberVar acc; acc := acc + 1; acc" });
            formulas["DetAcc"] = new("WhilePrintingRecords; Shared NumberVar acc; acc := acc + 1; acc");
            var det = r.Sections.Single(s => s.Type == SectionType.Details);
            det.Objects.Add(new FieldObject { Name = "DetAccFld", FieldName = "@DetAcc", Bounds = new ObjectBounds(4600, 0, 800, 240), Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = "0" } });
        }

        // Compare with the exact page-end sum so either neighboring record fails the check.
        var (probeRep, probeLay) = MakeCustomPageFooterReport((r, formulas, _) =>
        {
            AddDetailAccumulator(r, formulas);
            r.Sections.Single(s => s.Type == SectionType.PageFooter).Objects.Add(
                new FieldObject { Name = "PfProbe", FieldName = "#QtySum", Bounds = new ObjectBounds(0, 0, 1800, 240), Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = "#,##0.00" } });
        });
        var (probeLines, probeWarnings) = await PrintPipelineAsync(probeRep, probeLay, data);
        Assert.Empty(probeWarnings);
        var (p1LastId, p1Sum, p1Cnt) = Page1Expectation(probeLines, rows);
        double nextRowQty = rows.Single(r => r.Id == p1LastId + 1).Qty!.Value;
        Assert.True(nextRowQty > 0);
        string expectedSum = p1Sum.ToString(CultureInfo.InvariantCulture);
        string expectedDouble = (p1Sum * 2).ToString(CultureInfo.InvariantCulture);

        // 1. Variable-driven DecimalPlaces, Rounding, and CurrentFieldValue on both bare #QtySum and formula @PfDouble.
        var (rep, lay) = MakeCustomPageFooterReport((r, formulas, pfLay) =>
        {
            AddDetailAccumulator(r, formulas);
            r.Fields.Add(new FormulaField { Name = "PfDouble", FormulaText = "{#QtySum} * 2" });
            formulas["PfDouble"] = new("{#QtySum} * 2");
            var pf = r.Sections.Single(s => s.Type == SectionType.PageFooter);

            var bareDec = new FieldObject { Name = "PfBareDec", FieldName = "#QtySum", Bounds = new ObjectBounds(0, 0, 2000, 240), Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = "#,##0.00" } };
            pf.Objects.Add(bareDec);
            pfLay.Add(new LayoutObject("PfBareDec", "Field", "", false, bareDec.Bounds, "Arial", 9, false, false, false, null, null, "Left")
            {
                Binding = "#QtySum",
                NumberDisplay = new NumberDisplay(2, null, 3),
                NumberPattern = "#,##0.00",
                StoredFormatRules =
                [
                    new FormatRule("", "DecimalPlaces", "Decimal places", "WhilePrintingRecords; Shared NumberVar acc; If acc > 60 Then 0 Else 3", "Crystal")
                ]
            });

            var dblDec = new FieldObject { Name = "PfDblDec", FieldName = "@PfDouble", Bounds = new ObjectBounds(2100, 0, 2000, 240), Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = "#,##0.00" } };
            pf.Objects.Add(dblDec);
            pfLay.Add(new LayoutObject("PfDblDec", "Field", "", false, dblDec.Bounds, "Arial", 9, false, false, false, null, null, "Left")
            {
                Binding = "@PfDouble",
                NumberDisplay = new NumberDisplay(2, null, 3),
                NumberPattern = "#,##0.00",
                StoredFormatRules =
                [
                    new FormatRule("", "DecimalPlaces", "Decimal places", "WhilePrintingRecords; Shared NumberVar acc; If acc > 60 Then 0 Else 3", "Crystal")
                ]
            });

            var bareCfv = new FieldObject { Name = "PfBareCfv", FieldName = "#QtySum", Bounds = new ObjectBounds(4200, 0, 2000, 240), Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = "#,##0.00" } };
            pf.Objects.Add(bareCfv);
            pfLay.Add(new LayoutObject("PfBareCfv", "Field", "", false, bareCfv.Bounds, "Arial", 9, false, false, false, null, null, "Left")
            {
                Binding = "#QtySum",
                NumberDisplay = new NumberDisplay(2, null, 4),
                NumberPattern = "#,##0.00",
                StoredFormatRules =
                [
                    new FormatRule("", "DecimalPlaces", "Decimal places", $"If CurrentFieldValue = {expectedSum} Then 4 Else 1", "Crystal")
                ]
            });

            var dblCfvDisp = new FieldObject { Name = "PfDblCfvDisp", FieldName = "@PfDouble", Bounds = new ObjectBounds(6300, 0, 2400, 240), Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = "#,##0.00" } };
            pf.Objects.Add(dblCfvDisp);
            pfLay.Add(new LayoutObject("PfDblCfvDisp", "Field", "", false, dblCfvDisp.Bounds, "Arial", 9, false, false, false, null, null, "Left")
            {
                Binding = "@PfDouble",
                NumberDisplay = new NumberDisplay(2, null, 2),
                NumberPattern = "#,##0.00",
                StoredFormatRules =
                [
                    new FormatRule("", "DisplayString", "Display string", $"WhilePrintingRecords; Shared NumberVar acc; If CurrentFieldValue = {expectedDouble} Then \"MATCH:\" & ToText(acc, 0) Else \"OTHER:\" & ToText(acc, 0)", "Crystal")
                ]
            });
        });

        var (lines, warnings) = await PrintPipelineAsync(rep, lay, data);
        Assert.Empty(warnings);
        string p1Footer = Assert.Single(NonDetailLines(lines, "1 "));
        Assert.Contains(" " + p1Sum.ToString("#,##0.000", CultureInfo.InvariantCulture) + " ", " " + p1Footer + " ");
        Assert.Contains(" " + (p1Sum * 2).ToString("#,##0.000", CultureInfo.InvariantCulture) + " ", " " + p1Footer + " ");
        Assert.Contains(" " + p1Sum.ToString("#,##0.0000", CultureInfo.InvariantCulture) + " ", " " + p1Footer + " ");
        Assert.Contains($"MATCH:{p1Cnt}", p1Footer);
        Assert.DoesNotContain((p1Sum + nextRowQty).ToString("#,##0.000", CultureInfo.InvariantCulture), p1Footer);
        Assert.DoesNotContain(((p1Sum + nextRowQty) * 2).ToString("#,##0.000", CultureInfo.InvariantCulture), p1Footer);
        Assert.DoesNotContain("OTHER:", p1Footer);

        double totalSum = rows.Sum(r => r.Qty ?? 0);
        string lastPage = lines.Select(l => l.Split(' ')[0]).Last();
        string lastFooter = Assert.Single(NonDetailLines(lines, lastPage + " "));
        Assert.Contains(" " + totalSum.ToString("#,##0", CultureInfo.InvariantCulture) + " ", " " + lastFooter + " ");
        Assert.Contains(" " + (totalSum * 2).ToString("#,##0", CultureInfo.InvariantCulture) + " ", " " + lastFooter + " ");
        Assert.Contains(" " + totalSum.ToString("#,##0.0", CultureInfo.InvariantCulture) + " ", " " + lastFooter + " ");
        Assert.Contains($"OTHER:{rows.Length}", lastFooter);

        // 2. Same DecimalPlaces tooltip probe under a comma-decimal culture (nb-NO).
        var (noLines, noWarnings) = await PrintPipelineAsync(rep, lay, data, "nb-NO");
        Assert.Empty(noWarnings);
        var nbNo = CultureInfo.GetCultureInfo("nb-NO");
        string noP1Footer = Assert.Single(NonDetailLines(noLines, "1 "));
        static string NormSpaces(string s) => s.Replace('\u00A0', ' ');
        Assert.Contains(" " + NormSpaces(p1Sum.ToString("#,##0.000", nbNo)) + " ", " " + NormSpaces(noP1Footer) + " ");
        Assert.Contains(" " + NormSpaces((p1Sum * 2).ToString("#,##0.000", nbNo)) + " ", " " + NormSpaces(noP1Footer) + " ");
        Assert.Contains(" " + NormSpaces(p1Sum.ToString("#,##0.0000", nbNo)) + " ", " " + NormSpaces(noP1Footer) + " ");
        Assert.Contains($"MATCH:{p1Cnt}", noP1Footer);
        Assert.DoesNotContain(NormSpaces(((p1Sum + nextRowQty) * 2).ToString("#,##0.000", nbNo)), NormSpaces(noP1Footer));

        // 3. Variable-driven Rounding rule: page 1 sum (13,260) rounds to 13,300.00 (-2), whereas
        // page 2 row 1 (13,780) would round to 13,800.00; last page switches to exact rounding (0).
        var (roundRep, roundLay) = MakeCustomPageFooterReport((r, formulas, pfLay) =>
        {
            AddDetailAccumulator(r, formulas);
            var pf = r.Sections.Single(s => s.Type == SectionType.PageFooter);
            var fld = new FieldObject { Name = "PfRound", FieldName = "#QtySum", Bounds = new ObjectBounds(0, 0, 2200, 240), Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = "#,##0.00" } };
            pf.Objects.Add(fld);
            pfLay.Add(new LayoutObject("PfRound", "Field", "", false, fld.Bounds, "Arial", 9, false, false, false, null, null, "Left")
            {
                Binding = "#QtySum",
                NumberDisplay = new NumberDisplay(2, null, 2),
                NumberPattern = "#,##0.00",
                StoredFormatRules =
                [
                    new FormatRule("", "Rounding", "Rounding", "WhilePrintingRecords; Shared NumberVar acc; If acc > 60 Then 0 Else -2", "Crystal")
                ]
            });
        });
        var (roundLines, roundWarnings) = await PrintPipelineAsync(roundRep, roundLay, data);
        Assert.Empty(roundWarnings);
        decimal expectedP1Rounded = Math.Round((decimal)p1Sum / 100m, 0, MidpointRounding.AwayFromZero) * 100m;
        decimal wrongP2Rounded = Math.Round((decimal)(p1Sum + nextRowQty) / 100m, 0, MidpointRounding.AwayFromZero) * 100m;
        Assert.NotEqual(expectedP1Rounded, wrongP2Rounded);
        string roundP1Footer = Assert.Single(NonDetailLines(roundLines, "1 "));
        Assert.Contains(expectedP1Rounded.ToString("#,##0.00", CultureInfo.InvariantCulture), roundP1Footer);
        Assert.DoesNotContain(wrongP2Rounded.ToString("#,##0.00", CultureInfo.InvariantCulture), roundP1Footer);
        string roundLast = roundLines.Select(l => l.Split(' ')[0]).Last();
        Assert.Contains(totalSum.ToString("#,##0.00", CultureInfo.InvariantCulture), Assert.Single(NonDetailLines(roundLines, roundLast + " ")));

        // 4. Zero running total at page 1 end with non-zero page 2 row 1: DecimalPlaces rule sees 0.000, not 100.000.
        var zeroRows = Enumerable.Range(1, 70).Select(i => new Row(i, i <= 35 ? "Alpha" : "Beta", i <= p1LastId ? 0d : 100d)).ToArray();
        var (zeroRep, zeroLay) = MakeCustomPageFooterReport((r, formulas, pfLay) =>
        {
            AddDetailAccumulator(r, formulas);
            var pf = r.Sections.Single(s => s.Type == SectionType.PageFooter);
            var fld = new FieldObject { Name = "PfZeroBoundary", FieldName = "#QtySum", Bounds = new ObjectBounds(0, 0, 2200, 240), Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = "#,##0.00" } };
            pf.Objects.Add(fld);
            pfLay.Add(new LayoutObject("PfZeroBoundary", "Field", "", false, fld.Bounds, "Arial", 9, false, false, false, null, null, "Left")
            {
                Binding = "#QtySum",
                NumberDisplay = new NumberDisplay(2, null, 3),
                NumberPattern = "#,##0.00",
                StoredFormatRules =
                [
                    new FormatRule("", "DecimalPlaces", "Decimal places", "WhilePrintingRecords; Shared NumberVar acc; If acc > 60 Then 0 Else 3", "Crystal")
                ]
            });
        });
        var (zeroLines, zeroWarnings) = await PrintPipelineAsync(zeroRep, zeroLay, ToJson(zeroRows));
        Assert.Empty(zeroWarnings);
        string zeroP1 = Assert.Single(NonDetailLines(zeroLines, "1 "));
        Assert.Contains("0.000", zeroP1);
        Assert.DoesNotContain("100.000", zeroP1);
        string zeroLast = zeroLines.Select(l => l.Split(' ')[0]).Last();
        double zeroTotal = zeroRows.Sum(r => r.Qty ?? 0);
        Assert.Contains(zeroTotal.ToString("#,##0", CultureInfo.InvariantCulture), Assert.Single(NonDetailLines(zeroLines, zeroLast + " ")));
    }

    [Fact]
    public async Task CaptionsWithQuotedNamesAndAggregateWordsUseThePageEndTotal()
    {
        const string caption = "Sum (USD) \"Globals!\"";
        var rows = MakeRows(70);
        var (report, layout) = MakeCustomPageFooterReport((r, _, _) =>
        {
            r.Sections.Single(s => s.Type == SectionType.PageFooter).Objects.Add(new TextObject
            {
                Name = "PfCaption", Text = caption + " {#QtySum}",
                Bounds = new ObjectBounds(0, 0, 6200, 240),
                Format = new ObjectFormat { FontName = "Arial", FontSize = 9 }
            });
        });
        var (lines, warnings) = await PrintAsync(report, layout, ToJson(rows));
        var (last, sum, _) = Page1Expectation(lines, rows);
        Assert.InRange(last, 1, rows.Length - 1);
        Assert.Equal($"1 {caption} {sum.ToString("0", CultureInfo.InvariantCulture)}", Assert.Single(NonDetailLines(lines, "1 ")));
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task UnsupportedNumberRuleCannotReplaceThePageEndAmountWithTheNextRecord()
    {
        var rows = MakeRows(70);
        var (report, layout) = MakeCustomPageFooterReport((r, _, objects) =>
        {
            var amount = new FieldObject
            {
                Name = "PfTotal", FieldName = "#QtySum", Bounds = new ObjectBounds(0, 0, 2000, 240),
                Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = "#,##0.00" }
            };
            r.Sections.Single(s => s.Type == SectionType.PageFooter).Objects.Add(amount);
            objects.Add(new LayoutObject(amount.Name, "Field", "", false, amount.Bounds, "Arial", 9, false, false, false, null, null, "Left")
            {
                Binding = "#QtySum",
                NumberDisplay = new NumberDisplay(2, null, 3),
                NumberPattern = "#,##0.00",
                StoredFormatRules =
                [
                    new FormatRule("", "DecimalPlaces", "Decimal places",
                        "WhilePrintingRecords; Shared NumberVar acc; If Previous({Items.Id}) > acc Then 3 Else 1", "Crystal")
                ]
            });
        });
        var (lines, warnings) = await PrintPipelineAsync(report, layout, ToJson(rows));
        var (last, amount, _) = Page1Expectation(lines, rows);
        Assert.InRange(last, 1, rows.Length - 1);
        Assert.Contains(warnings, w => w.Contains("#QtySum") && w.Contains("page-footer"));
        var footer = Assert.Single(NonDetailLines(lines, "1 "));
        Assert.Equal(amount, double.Parse(footer[2..], CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task PageDependentFormatKeepsTheBareTotalAtThePageEnd()
    {
        var (report, layout) = MakePageFooterReport(includeText: false, includeFormula: false);
        var data = PrintData.Read(JsonSerializer.SerializeToElement(ToJson(MakeRows(5))), report);
        var clock = PrintClock.Read();
        var (rdl, _) = RdlCulture.Convert(() => RenderPrep.ConvertWithSubreports(report, omitConnections: true, keyedDescriptions: true, rowSentinel: true));
        var plan = Assert.IsType<PrintRunningTotals>(PrintRunningTotals.Plan(report, layout));
        var rows = await PrintGroupSelection.PrepareRowsAsync(report, rdl, TableJoiner.QualifyColumns(report, data.Data!), null, data.Parameters, clock, layout, null);
        var warnings = new List<string>();
        await plan.ApplyAsync(report, rdl, rows, null, data.Parameters, clock, warnings);

        var doc = XDocument.Parse(rdl);
        XNamespace ns = doc.Root!.Name.Namespace;
        var box = doc.Descendants(ns + "Footer").Descendants(ns + "Textbox")
            .Single(t => t.Element(ns + "Value")?.Value == "=Fields!QtySum.Value");
        box.Element(ns + "Style")!.SetElementValue(ns + "Format", "=IIf(Globals!PageNumber = 1, \"0.00\", \"0\")");
        var marked = XDocument.Parse(await plan.RewriteAsync(doc.ToString(), warnings));
        Assert.Contains(warnings, w => w.Contains("#QtySum") && w.Contains("page-level"));
        var footer = marked.Descendants(ns + "Footer").Descendants(ns + "Textbox")
            .Single(t => t.Element(ns + "Value")?.Value == "=Fields!QtySum.Value");
        string prefix = Assert.Single(Regex.Matches(marked.ToString(), @"RptStudioRunningTotal[0-9a-f]{32}\|").Select(m => m.Value).Distinct());
        var pages = new Majorsilence.Reporting.Rdl.Pages(null!);
        var page = new Majorsilence.Reporting.Rdl.Page(1);
        page.AddObject(new Majorsilence.Reporting.Rdl.PageText("") { Tooltip = prefix + "r|2" });
        var text = new Majorsilence.Reporting.Rdl.PageText("60.00")
        {
            Tooltip = footer.Element(ns + "ToolTip")?.Value.Trim('=', '"') ?? "",
            SI = new Majorsilence.Reporting.Rdl.StyleInfo { _Format = "0.00", Language = "en-US" }
        };
        page.AddObject(text);
        pages.AddPage(page);
        pages.AddPage(new Majorsilence.Reporting.Rdl.Page(2));
        plan.ReadMarks(pages);
        plan.ApplyPages(pages);
        Assert.Equal("30.00", text.Text);
    }

    [Fact]
    public async Task UnhandledPageFooterProbeExpressionsWarnHonestlyAndMethodCallsAreNotSkipped()
    {
        var rows = MakeRows(70);
        var data = ToJson(rows);

        // 1. Page Number (Globals!PageNumber) combined with {#QtySum} cannot be probed -> honest warning naming #QtySum.
        var (pageRep, pageLay) = MakeCustomPageFooterReport((r, _, _) =>
        {
            r.Sections.Single(s => s.Type == SectionType.PageFooter).Objects.Add(new TextObject
            {
                Name = "PfPageNumRt",
                Bounds = new ObjectBounds(0, 0, 4000, 240),
                Text = "Page {Page Number}: {#QtySum}",
                Format = new ObjectFormat { FontName = "Arial", FontSize = 9 }
            });
        });
        var (_, pageWarnings) = await PrintPipelineAsync(pageRep, pageLay, data);
        Assert.Contains(pageWarnings, w => w.Contains("#QtySum", StringComparison.Ordinal) && w.Contains("page-footer", StringComparison.OrdinalIgnoreCase));

        // 2. Page Number without any running total produces no warning.
        var (plainPageRep, plainPageLay) = MakeCustomPageFooterReport((r, _, _) =>
        {
            r.Sections.Single(s => s.Type == SectionType.PageFooter).Objects.Add(new TextObject
            {
                Name = "PfPlainPageNum",
                Bounds = new ObjectBounds(0, 0, 3000, 240),
                Text = "Page {Page Number}",
                Format = new ObjectFormat { FontName = "Arial", FontSize = 9 }
            });
        });
        var (_, plainWarnings) = await PrintPipelineAsync(plainPageRep, plainPageLay, data);
        Assert.Empty(plainWarnings);

        // 3. Expression mixing a computed running total with a skipped running total warns for both.
        var (mixRep, mixLay) = MakeCustomPageFooterReport((r, formulas, _) =>
        {
            r.Fields.Add(new RunningTotalField
            {
                Name = "BadGroupRt", DataType = "Float64", SummarizedFieldName = "Qty", Function = AggregateFunction.Sum,
                ResetOn = RunningTotalCondition.OnChangeOfGroup, ResetGroup = 2
            });
            r.Fields.Add(new FormulaField { Name = "MixPf", FormulaText = "{#QtySum} + {#BadGroupRt}" });
            formulas["MixPf"] = new("{#QtySum} + {#BadGroupRt}");
            r.Sections.Single(s => s.Type == SectionType.PageFooter).Objects.Add(new FieldObject
            {
                Name = "PfMix", FieldName = "@MixPf", Bounds = new ObjectBounds(0, 0, 3000, 240),
                Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = "#,##0.00" }
            });
        });
        mixLay = mixLay with
        {
            RunningTotalDefinitions =
            [
                .. mixLay.RunningTotalDefinitions,
                new NativeRunningTotal("BadGroupRt", 0, 0, "Items.Qty", "Items.Qty", new(2, Group: 2), new(0))
            ]
        };
        var (_, mixWarnings) = await PrintPipelineAsync(mixRep, mixLay, data);
        Assert.Contains(mixWarnings, w => w.Contains("#BadGroupRt", StringComparison.Ordinal));
        Assert.Contains(mixWarnings, w => w.Contains("#QtySum", StringComparison.Ordinal) && w.Contains("page-footer", StringComparison.OrdinalIgnoreCase));

        // 4. Method call Math.Max(...) must not be falsely matched as the RDL Max(...) aggregate.
        var (mathRep, mathLay) = MakePageFooterReport(includeText: false, includeFormula: true);
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            var directData = PrintData.Read(JsonSerializer.SerializeToElement(ToJson(MakeRows(5))), mathRep);
            var clock = PrintClock.Read();
            var (rdl, _) = RdlCulture.Convert(() => RenderPrep.ConvertWithSubreports(mathRep, omitConnections: true, keyedDescriptions: true, rowSentinel: true));
            rdl = rdl.Replace("=Fields!PageDouble.Value", "=System.Math.Max(Fields!QtySum.Value, 1)", StringComparison.Ordinal);
            var plan = Assert.IsType<PrintRunningTotals>(PrintRunningTotals.Plan(mathRep, mathLay));
            var prepared = await PrintGroupSelection.PrepareRowsAsync(mathRep, rdl, TableJoiner.QualifyColumns(mathRep, directData.Data!), null, directData.Parameters, clock, mathLay, null);
            var directWarnings = new List<string>();
            prepared = await plan.ApplyAsync(mathRep, rdl, prepared, null, directData.Parameters, clock, directWarnings);
            string marked = await plan.RewriteAsync(rdl, directWarnings);
            Assert.Empty(directWarnings);
            Assert.Contains("|e|0", marked, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // Unmeasured against SP40 (no SP40 print on disk covers a page footer before any detail record).
    // Verifies the probe's before-first-record row keeps the first printed record's non-total columns instead of
    // replacing them with DBNull, while keeping running totals at their initial before-first-record values.
    [Fact]
    public async Task PageFooterBeforeFirstRecordKeepsFirstRecordFieldsAndInitialTotals()
    {
        var rows = MakeRows(5);
        var (report, layout) = MakeCustomPageFooterReport((r, _, _) =>
        {
            var pf = r.Sections.Single(s => s.Type == SectionType.PageFooter);
            pf.Objects.Add(new TextObject
            {
                Name = "PfGrpAndRt",
                Bounds = new ObjectBounds(0, 0, 4000, 240),
                Text = "{Items.Grp}:{#QtySum}|{#QtyCnt}",
                Format = new ObjectFormat { FontName = "Arial", FontSize = 9 }
            });
        });

        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            var data = PrintData.Read(JsonSerializer.SerializeToElement(ToJson(rows)), report);
            var clock = PrintClock.Read();
            var (rdl, _) = RdlCulture.Convert(() => RenderPrep.ConvertWithSubreports(report, omitConnections: true, keyedDescriptions: true, rowSentinel: true));
            var plan = Assert.IsType<PrintRunningTotals>(PrintRunningTotals.Plan(report, layout));
            var prepared = await PrintGroupSelection.PrepareRowsAsync(report, rdl, TableJoiner.QualifyColumns(report, data.Data!), null, data.Parameters, clock, layout, null);
            var warnings = new List<string>();
            prepared = await plan.ApplyAsync(report, rdl, prepared, null, data.Parameters, clock, warnings);
            Assert.Empty(warnings);
            string marked = await plan.RewriteAsync(rdl, warnings);
            Assert.Empty(warnings);
            string prefix = Assert.Single(Regex.Matches(marked, @"RptStudioRunningTotal[0-9a-f]{32}\|").Select(m => m.Value).Distinct());

            var pages = new Majorsilence.Reporting.Rdl.Pages(null!);
            var texts = new List<Majorsilence.Reporting.Rdl.PageText>();
            foreach (int[] records in new[] { Array.Empty<int>(), [1, 2], [3, 4, 5] })
            {
                var page = new Majorsilence.Reporting.Rdl.Page(pages.Count + 1);
                foreach (int record in records)
                    page.AddObject(new Majorsilence.Reporting.Rdl.PageText("") { Tooltip = prefix + "r|" + record.ToString(CultureInfo.InvariantCulture) });
                var item = new Majorsilence.Reporting.Rdl.PageText("") { Tooltip = prefix + "e|0" };
                page.AddObject(item);
                texts.Add(item);
                pages.AddPage(page);
            }
            plan.ReadMarks(pages);
            plan.ApplyPages(pages);
            Assert.Equal(new[] { "Alpha:|0", "Alpha:30|2", "Beta:150|5" }, texts.Select(t => t.Text));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public async Task PageFooterProbeHandlesWideDatasetWithUnusedColumnsAndFormulas()
    {
        var (report, layout) = MakePageFooterReport(includeText: true, includeFormula: true);
        var table = report.DataSources[0].Tables[0];
        var formulas = new Dictionary<string, ReportFormula>(layout.Formulas, StringComparer.OrdinalIgnoreCase);
        for (int c = 0; c < 20; c++)
        {
            string colName = $"ExtraText{c}";
            table.Columns.Add(new ColumnDefinition { Name = colName, DataType = "String" });
            report.Fields.Add(new DatabaseField { Name = colName, TableName = "Items", ColumnName = colName, DataType = "String" });
        }
        for (int f = 0; f < 8; f++)
        {
            string fname = $"UnusedCalc{f}";
            string expr = $"{{Items.ExtraText{f}}} & \"-\" & {{Items.ExtraText{f + 1}}}";
            report.Fields.Add(new FormulaField { Name = fname, FormulaText = expr });
            formulas[fname] = new(expr);
        }
        layout = layout with { Formulas = formulas };

        var tableData = new System.Data.DataTable("Items");
        tableData.Columns.Add("Items.Id", typeof(int));
        tableData.Columns.Add("Items.Grp", typeof(string));
        tableData.Columns.Add("Items.Qty", typeof(double));
        for (int c = 0; c < 20; c++) tableData.Columns.Add($"Items.ExtraText{c}", typeof(string));
        string payload = new string('X', 256);
        for (int i = 1; i <= 2000; i++)
        {
            var r = tableData.NewRow();
            r[0] = i;
            r[1] = i <= 1000 ? "Alpha" : "Beta";
            r[2] = (double)(i * 10);
            for (int c = 0; c < 20; c++) r[3 + c] = payload + i;
            tableData.Rows.Add(r);
        }

        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            var clock = PrintClock.Read();
            var (rdl, _) = RdlCulture.Convert(() => RenderPrep.ConvertWithSubreports(report, omitConnections: true, keyedDescriptions: true, rowSentinel: true));
            var plan = Assert.IsType<PrintRunningTotals>(PrintRunningTotals.Plan(report, layout));
            var emptyParams = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            var prepared = await PrintGroupSelection.PrepareRowsAsync(report, rdl, tableData, null, emptyParams, clock, layout, null);
            var warnings = new List<string>();
            prepared = await plan.ApplyAsync(report, rdl, prepared, null, emptyParams, clock, warnings);
            Assert.Empty(warnings);

            string marked = await plan.RewriteAsync(rdl, warnings);
            Assert.Empty(warnings);
            string prefix = Assert.Single(Regex.Matches(marked, @"RptStudioRunningTotal[0-9a-f]{32}\|").Select(m => m.Value).Distinct());
            var pages = new Majorsilence.Reporting.Rdl.Pages(null!);
            var p1 = new Majorsilence.Reporting.Rdl.Page(1);
            p1.AddObject(new Majorsilence.Reporting.Rdl.PageText("") { Tooltip = prefix + "r|500" });
            var cap1 = new Majorsilence.Reporting.Rdl.PageText("") { Tooltip = prefix + "e|0" };
            var dbl1 = new Majorsilence.Reporting.Rdl.PageText("") { Tooltip = prefix + "e|1" };
            p1.AddObject(cap1);
            p1.AddObject(dbl1);
            pages.AddPage(p1);
            var p2 = new Majorsilence.Reporting.Rdl.Page(2);
            p2.AddObject(new Majorsilence.Reporting.Rdl.PageText("") { Tooltip = prefix + "r|2000" });
            var cap2 = new Majorsilence.Reporting.Rdl.PageText("") { Tooltip = prefix + "e|0" };
            var dbl2 = new Majorsilence.Reporting.Rdl.PageText("") { Tooltip = prefix + "e|1" };
            p2.AddObject(cap2);
            p2.AddObject(dbl2);
            pages.AddPage(p2);
            plan.ReadMarks(pages);
            plan.ApplyPages(pages);
            Assert.Equal("PF:1252500|500", cap1.Text);
            Assert.Equal("2,505,000.00", dbl1.Text);
            Assert.Equal("PF:20010000|2000", cap2.Text);
            Assert.Equal("40,020,000.00", dbl2.Text);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
