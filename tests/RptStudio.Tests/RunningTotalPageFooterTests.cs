using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
            Assert.Equal(new[] { "60.00", "60.00", "300.00" }, doubles.Skip(1).Select(t => t.Text));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
