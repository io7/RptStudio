using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Xunit;
using DataSource = Majorsilence.Crystal.Model.DataSource;

namespace RptStudio.Tests;

public sealed class PageBalanceVariablePrintTests
{
    private static byte[] AddPageBalanceSubtotals(byte[] report, string amountFormula, string syntax = "Crystal",
        string? detailReturn = null, bool suppressDetailAdd = false, string detailResultType = "String")
    {
        var doc = ReportDocument.Open(report);
        int pageHeader = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Page header");
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        int pageFooter = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Page footer");

        string resetText = syntax == "Basic"
            ? "WhilePrintingRecords\nGlobal pgTot As Number\npgTot = 0\nFormula = \"\""
            : "WhilePrintingRecords; NumberVar pgTot := 0; \"\"";
        string detailTail = detailReturn ?? (syntax == "Basic" ? "Formula = \"\"" : "\"\"");
        string addText = syntax == "Basic"
            ? $"WhilePrintingRecords\nGlobal pgTot As Number\npgTot = pgTot + {{{amountFormula}}}\n{detailTail}"
            : $"WhilePrintingRecords; NumberVar pgTot; pgTot := pgTot + {{{amountFormula}}}; {detailTail}";
        string footerText = syntax == "Basic"
            ? "WhilePrintingRecords\nGlobal pgTot As Number\nFormula = \"PAGE_SUB=\" & ToText(pgTot, 2)"
            : "WhilePrintingRecords; NumberVar pgTot; \"PAGE_SUB=\" & ToText(pgTot, 2)";

        doc = ReportDocument.Open(doc.SetScript(new("", "PageSubReset", syntax, "String", resetText)));
        doc = ReportDocument.Open(doc.SetScript(new("", "PageSubAdd", syntax, detailResultType, addText)));
        doc = ReportDocument.Open(doc.SetScript(new("", "PageSubShow", syntax, "String", footerText)));

        doc = ReportDocument.Open(doc.InsertControl(new("", pageHeader, "Field", "PhPageSubReset", new(9200, 0, 800, 200))
            { BindingKind = "Formula", Binding = "@PageSubReset" }));
        doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "DetPageSubAdd", new(7200, 0, 2600, 200))
            { BindingKind = "Formula", Binding = "@PageSubAdd" }));
        if (suppressDetailAdd)
        {
            var added = doc.Layout.Sections[details].Objects.Single(o => o.Name == "DetPageSubAdd");
            doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", added.FormatIndex!.Value), [new("Suppress", "true")])));
        }
        return doc.InsertControl(new("", pageFooter, "Field", "PfPageSubShow", new(6200, 0, 3200, 240))
            { BindingKind = "Formula", Binding = "@PageSubShow" });
    }

    private static JsonObject BuildMultiPageStatementData(int invoiceCount, out Dictionary<string, decimal> balanceByInvoice,
        Func<int, (int CustomerId, string CustomerName, decimal Gross, decimal? Paid)>? rowFactory = null,
        int[]? selectedCustomers = null)
    {
        var input = StatementFormulaTests.WithEmptyBreakdown();
        if (selectedCustomers != null)
            input["parameters"]!["Customer"] = new JsonArray(selectedCustomers.Select(c => (JsonNode)JsonValue.Create(c)).ToArray());
        var example = input["rows"]![0]!;
        var rows = new JsonArray();
        balanceByInvoice = new Dictionary<string, decimal>(StringComparer.Ordinal);
        decimal minimum = input["parameters"]!["ReportingCurrency"]!.GetValue<decimal>();

        for (int n = 1; n <= invoiceCount; n++)
        {
            var (custId, custName, gross, paid) = rowFactory != null
                ? rowFactory(n)
                : (417, "Juniper QA", 20m + n * 1.37m, (n % 3) * 2.10m);
            var row = example.DeepClone();
            row["customer.customer_id"] = custId;
            row["customer.name"] = custName;
            row["invoice.customer_id"] = custId;
            row["invoice.invoice_id"] = n;
            row["invoice.amount_gross"] = gross;
            row["invoice_payment_totals.paid_total"] = paid.HasValue ? JsonValue.Create(paid.Value) : null;
            rows.Add(row);

            decimal balance = gross - (paid ?? 0m);
            if (balance >= minimum)
                balanceByInvoice["INV-" + n.ToString("000000", CultureInfo.InvariantCulture)] = balance;
        }
        input["rows"] = rows;
        return input;
    }

    private static decimal ParseCultureNumber(string text, CultureInfo culture) =>
        decimal.Parse(text.Replace('\u00A0', ' '), NumberStyles.Number, culture);

    [Theory]
    [InlineData("Crystal", false)]
    [InlineData("Basic", false)]
    [InlineData("Crystal", true)]
    public async Task CustomerStatementPageSubtotalReadsEvaluatedDetailBalanceAcrossPages(string syntax, bool suppressDetailAdd)
    {
        var source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CustomerStatement.rpt"));
        var report = AddPageBalanceSubtotals(source, "@Balance", syntax, suppressDetailAdd: suppressDetailAdd);
        var data = BuildMultiPageStatementData(85, out var balanceByInvoice);

        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(data));
        Assert.Empty(result.Warnings);

        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.True(pdf.NumberOfPages >= 3, $"Expected at least 3 pages, got {pdf.NumberOfPages}.");

        var seenInvoices = new HashSet<string>(StringComparer.Ordinal);
        decimal grandTotalFromPages = 0m;
        for (int p = 1; p <= pdf.NumberOfPages; p++)
        {
            string text = ContentOrderTextExtractor.GetText(pdf.GetPage(p));
            var pageInvoices = Regex.Matches(text, @"INV-\d{6}").Select(m => m.Value).ToArray();
            foreach (string inv in pageInvoices)
                Assert.True(seenInvoices.Add(inv), $"Invoice {inv} printed on more than one page.");

            decimal expectedPageSum = pageInvoices.Sum(inv => balanceByInvoice[inv]);
            grandTotalFromPages += expectedPageSum;

            var match = Assert.Single(Regex.Matches(text, @"PAGE_SUB=(-?[\d,]+\.\d{2})"));
            decimal actualPageSum = ParseCultureNumber(match.Groups[1].Value, CultureInfo.InvariantCulture);
            Assert.Equal(expectedPageSum, actualPageSum);
        }

        Assert.Equal(balanceByInvoice.Count, seenInvoices.Count);
        Assert.Equal(balanceByInvoice.Values.Sum(), grandTotalFromPages);
    }

    [Fact]
    public async Task PageSubtotalResetsBeforeFirstRowAndAlignsEveryDetailRowAcrossGroupsAndPages()
    {
        var source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CustomerStatement.rpt"));
        // Also emit a per-row running page subtotal in Details to verify exact row alignment and page resets.
        var report = AddPageBalanceSubtotals(source, "@Balance", "Crystal",
            detailReturn: "\"ROW_SUB=\" & ToText(pgTot, 2)");
        var data = BuildMultiPageStatementData(80, out var balanceByInvoice,
            rowFactory: n => n <= 42
                ? (417, "Juniper QA", 30m + n * 1.13m, (n % 4) * 1.25m)
                : (418, "Cedar QA", 50m + n * 0.89m, (n % 5) * 1.50m),
            selectedCustomers: [417, 418]);

        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(data));
        Assert.Empty(result.Warnings);

        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.True(pdf.NumberOfPages >= 3, $"Expected at least 3 pages, got {pdf.NumberOfPages}.");

        var seenInvoices = new HashSet<string>(StringComparer.Ordinal);
        decimal grandTotal = 0m;
        for (int p = 1; p <= pdf.NumberOfPages; p++)
        {
            string text = ContentOrderTextExtractor.GetText(pdf.GetPage(p));
            var pageInvoices = Regex.Matches(text, @"INV-\d{6}").Select(m => m.Value).ToArray();
            var rowSubs = Regex.Matches(text, @"ROW_SUB=(-?[\d,]+\.\d{2})")
                .Select(m => ParseCultureNumber(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();

            Assert.Equal(pageInvoices.Length, rowSubs.Length);
            decimal running = 0m;
            for (int i = 0; i < pageInvoices.Length; i++)
            {
                Assert.True(seenInvoices.Add(pageInvoices[i]), $"Duplicate invoice {pageInvoices[i]} across pages.");
                running += balanceByInvoice[pageInvoices[i]];
                Assert.Equal(running, rowSubs[i]);
            }

            var pageMatch = Assert.Single(Regex.Matches(text, @"PAGE_SUB=(-?[\d,]+\.\d{2})"));
            decimal actualPageSub = ParseCultureNumber(pageMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            Assert.Equal(running, actualPageSub);
            grandTotal += actualPageSub;
        }

        Assert.Equal(balanceByInvoice.Count, seenInvoices.Count);
        Assert.Equal(balanceByInvoice.Values.Sum(), grandTotal);
    }

    [Fact]
    public async Task BareNumericAccumulatorFormulaStillComputesExactPageSubtotals()
    {
        var source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CustomerStatement.rpt"));
        var report = AddPageBalanceSubtotals(source, "@Balance", "Crystal",
            detailReturn: "pgTot", detailResultType: "Number");
        var data = BuildMultiPageStatementData(70, out var balanceByInvoice);

        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(data));
        Assert.Empty(result.Warnings);

        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.True(pdf.NumberOfPages >= 2);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int p = 1; p <= pdf.NumberOfPages; p++)
        {
            string text = ContentOrderTextExtractor.GetText(pdf.GetPage(p));
            var pageInvoices = Regex.Matches(text, @"INV-\d{6}").Select(m => m.Value).ToArray();
            foreach (string inv in pageInvoices) Assert.True(seen.Add(inv));
            decimal expected = pageInvoices.Sum(inv => balanceByInvoice[inv]);
            var match = Assert.Single(Regex.Matches(text, @"PAGE_SUB=(-?[\d,]+\.\d{2})"));
            Assert.Equal(expected, ParseCultureNumber(match.Groups[1].Value, CultureInfo.InvariantCulture));
        }
        Assert.Equal(balanceByInvoice.Count, seen.Count);
    }

    [Fact, Culture("nb-NO")]
    public async Task NorwegianLocalePreservesDecimalPrecisionInPageSubtotals()
    {
        var source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CustomerStatement.rpt"));
        var report = AddPageBalanceSubtotals(source, "@Balance", "Crystal");
        var data = BuildMultiPageStatementData(70, out var balanceByInvoice);

        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(data));
        Assert.Empty(result.Warnings);

        var nb = CultureInfo.GetCultureInfo("nb-NO");
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.True(pdf.NumberOfPages >= 2);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int p = 1; p <= pdf.NumberOfPages; p++)
        {
            string text = ContentOrderTextExtractor.GetText(pdf.GetPage(p));
            var pageInvoices = Regex.Matches(text, @"INV-\d{6}").Select(m => m.Value).ToArray();
            foreach (string inv in pageInvoices) Assert.True(seen.Add(inv));
            decimal expected = pageInvoices.Sum(inv => balanceByInvoice[inv]);
            var match = Assert.Single(Regex.Matches(text, @"PAGE_SUB=([^\r\n]+)"));
            string raw = match.Groups[1].Value.Trim();
            decimal actual = raw.Contains(',') && !raw.Contains('.')
                ? ParseCultureNumber(raw, nb)
                : ParseCultureNumber(raw, CultureInfo.InvariantCulture);
            Assert.Equal(expected, actual);
        }
        Assert.Equal(balanceByInvoice.Count, seen.Count);
    }

    [Fact]
    public async Task NullEvaluatedCalculatedFieldDoesNotSilentlyCoerceToZero()
    {
        var source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var doc = ReportDocument.Open(source);
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        int pageHeader = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Page header");
        int pageFooter = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Page footer");

        // @NetCredit is placed in Details and returns null when credit_limit is null (ConvertDatabaseNulls is false).
        doc = ReportDocument.Open(doc.SetScript(new("", "NetCredit", "Crystal", "Number", "{customer.credit_limit} * 2")));
        doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "DetNetCredit", new(5200, 0, 1200, 200))
            { BindingKind = "Formula", Binding = "@NetCredit" }));
        doc = ReportDocument.Open(doc.SetScript(new("", "PageSubReset", "Crystal", "String",
            "WhilePrintingRecords; NumberVar pgTot := 0; NumberVar nullCnt := 0; \"\"")));
        doc = ReportDocument.Open(doc.SetScript(new("", "PageSubAdd", "Crystal", "String",
            "WhilePrintingRecords; NumberVar pgTot; NumberVar nullCnt; If IsNull({@NetCredit}) Then (nullCnt := nullCnt + 1; \"NULL_ROW\") Else (pgTot := pgTot + {@NetCredit}; \"VAL=\" & ToText({@NetCredit}, 0))")));
        doc = ReportDocument.Open(doc.SetScript(new("", "PageSubShow", "Crystal", "String",
            "WhilePrintingRecords; NumberVar pgTot; NumberVar nullCnt; \"PAGE_SUB=\" & ToText(pgTot, 0) & \"|NULLS=\" & ToText(nullCnt, 0)")));

        doc = ReportDocument.Open(doc.InsertControl(new("", pageHeader, "Field", "PhReset", new(9200, 0, 800, 200))
            { BindingKind = "Formula", Binding = "@PageSubReset" }));
        doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "DetAdd", new(6600, 0, 1800, 200))
            { BindingKind = "Formula", Binding = "@PageSubAdd" }));
        byte[] report = doc.InsertControl(new("", pageFooter, "Field", "PfShow", new(5200, 0, 3600, 240))
            { BindingKind = "Formula", Binding = "@PageSubShow" });

        var rows = JsonNode.Parse("""
            {"rows":[
                {"customer.name":"Alder","customer.tier":"A","customer.credit_limit":10},
                {"customer.name":"Beech","customer.tier":"A","customer.credit_limit":null},
                {"customer.name":"Cedar","customer.tier":"A","customer.credit_limit":25}
            ]}
            """)!;
        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(rows));
        Assert.Empty(result.Warnings);
        string text = PrintedReport.ReadPage(result.Pdf, 1).Text;
        Assert.Contains("VAL=20", text);
        Assert.Contains("NULL_ROW", text);
        Assert.Contains("VAL=50", text);
        Assert.Contains("PAGE_SUB=70|NULLS=1", text);
    }

    private static (ReportDefinition Report, ReportLayout Layout) MakeSyntheticBindingReport(
        Action<ReportDefinition, Dictionary<string, ReportFormula>> configure, bool convertDatabaseNulls = false)
    {
        byte[] blank = ReportDocument.CreateBlank();
        using var input = new MemoryStream(blank, writable: false);
        var parsed = RptParser.Parse(input).Report!;
        var report = convertDatabaseNulls
            ? new ReportDefinition { ConvertDatabaseNulls = true, Page = parsed.Page, Sections = parsed.Sections }
            : parsed;
        (string Column, string Type)[] columns = [("Id", "Int32"), ("Amount", "Double")];
        report.DataSources.Add(new DataSource
        {
            Name = "Items",
            Tables = [new() { Name = "Items", Columns = columns.Select(c => new ColumnDefinition { Name = c.Column, DataType = c.Type }).ToList() }]
        });
        foreach (var (column, type) in columns)
            report.Fields.Add(new DatabaseField { Name = column, TableName = "Items", ColumnName = column, DataType = type });

        var details = report.Sections.Single(s => s.Type == SectionType.Details);
        details.HeightTwips = 260;
        details.Objects.Add(new FieldObject
        {
            Name = "DetId", FieldName = "Id", Bounds = new ObjectBounds(0, 0, 700, 240),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = "0" }
        });

        var formulas = new Dictionary<string, ReportFormula>(StringComparer.OrdinalIgnoreCase);
        configure(report, formulas);

        var types = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["items.id"] = 1, ["id"] = 1, ["items.amount"] = 1, ["amount"] = 1
        };
        var layout = ReportDocument.Open(blank).Layout with
        {
            Formulas = formulas,
            Inputs = new FormulaInputs(report, new FormulaNulls(types, report.ConvertDatabaseNulls))
        };
        return (report, layout);
    }

    private static void AddPlacedFormula(ReportDefinition report, Dictionary<string, ReportFormula> formulas,
        SectionType sectionType, string name, string text, int left, string resultType = "Float64")
    {
        report.Fields.Add(new FormulaField { Name = name, FormulaText = text, ResultType = resultType });
        formulas[name] = new ReportFormula(text);
        report.Sections.Single(s => s.Type == sectionType).Objects.Add(new FieldObject
        {
            Name = "Fld_" + name, FieldName = "@" + name, Bounds = new ObjectBounds(left, 0, 1800, 240),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 9 }
        });
    }

    private static async Task<PrintedReport> RenderSyntheticAsync(ReportDefinition report, ReportLayout layout, int rowCount = 2)
    {
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = Enumerable.Range(1, rowCount).Select(i =>
                new Dictionary<string, object> { ["Items.Id"] = i, ["Items.Amount"] = 10m + i * 1.25m }).ToArray()
        });
        var overrides = PrintData.Read(data, report);
        return await ModelPrinter.RenderAsync(report, overrides, new HashSet<string>(), layout: layout);
    }

    [Fact]
    public async Task TransitiveValidCalculatedFormulaChainComputesExactMultiPageSubtotals()
    {
        var (report, layout) = MakeSyntheticBindingReport((r, f) =>
        {
            f["BaseAmt"] = new ReportFormula("{Items.Amount} * 2");
            r.Fields.Add(new FormulaField { Name = "BaseAmt", FormulaText = "{Items.Amount} * 2", ResultType = "Float64" });
            AddPlacedFormula(r, f, SectionType.Details, "FinalAmt", "{@BaseAmt} - 3.5", 900);
            AddPlacedFormula(r, f, SectionType.PageHeader, "PageReset",
                "WhilePrintingRecords; NumberVar pgTot := 0; \"\"", 0, "String");
            AddPlacedFormula(r, f, SectionType.Details, "PageAdd",
                "WhilePrintingRecords; NumberVar pgTot; pgTot := pgTot + {@FinalAmt}; \"R\" & ToText({Items.Id}, 0) & \"=\" & ToText(pgTot, 2)", 2800, "String");
            AddPlacedFormula(r, f, SectionType.PageFooter, "PageShow",
                "WhilePrintingRecords; NumberVar pgTot; \"PAGE_SUB=\" & ToText(pgTot, 2)", 0, "String");
        });

        var result = await RenderSyntheticAsync(report, layout, rowCount: 70);
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.True(pdf.NumberOfPages >= 2);

        var seenIds = new HashSet<int>();
        for (int p = 1; p <= pdf.NumberOfPages; p++)
        {
            string text = ContentOrderTextExtractor.GetText(pdf.GetPage(p));
            var rowMatches = Regex.Matches(text, @"R(\d+)=([\d,]+\.\d{2})");
            Assert.NotEmpty(rowMatches);
            decimal running = 0m;
            foreach (Match m in rowMatches)
            {
                int id = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                Assert.True(seenIds.Add(id));
                decimal expectedFinal = (10m + id * 1.25m) * 2m - 3.5m;
                running += expectedFinal;
                Assert.Equal(running, ParseCultureNumber(m.Groups[2].Value, CultureInfo.InvariantCulture));
            }
            var pageMatch = Assert.Single(Regex.Matches(text, @"PAGE_SUB=([\d,]+\.\d{2})"));
            Assert.Equal(running, ParseCultureNumber(pageMatch.Groups[1].Value, CultureInfo.InvariantCulture));
        }
        Assert.Equal(70, seenIds.Count);
    }

    [Theory]
    [InlineData("{@Target} + 1", "Circular or excessively nested calculated field @Target.")]
    [InlineData("{@PageAdd} + 1", "@PageAdd refers to @Target, which the report prints or reads separately.")]
    public async Task CyclicCalculatedFormulaReferencesAreRejectedCleanly(string targetText, string expectedWarning)
    {
        var (report, layout) = MakeSyntheticBindingReport((r, f) =>
        {
            AddPlacedFormula(r, f, SectionType.Details, "Target", targetText, 900);
            AddPlacedFormula(r, f, SectionType.Details, "PageAdd",
                "WhilePrintingRecords; NumberVar pgTot; pgTot := pgTot + {@Target}; \"\"", 4700, "String");
            AddPlacedFormula(r, f, SectionType.PageFooter, "PageShow",
                "WhilePrintingRecords; NumberVar pgTot; \"SUB=\" & ToText(pgTot, 2)", 0, "String");
        });

        var result = await RenderSyntheticAsync(report, layout);
        Assert.Contains(result.Warnings, w => w.Contains(expectedWarning, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("MutualCycle")]
    [InlineData("ExcessiveDepth")]
    public void MutualCycleAndExcessiveNestingInCalculatedFormulasAreRejectedAtMarkTime(string kind)
    {
        var (report, layout) = MakeSyntheticBindingReport((r, f) =>
        {
            if (kind == "MutualCycle")
            {
                AddPlacedFormula(r, f, SectionType.Details, "Target", "{@Partner} + 1", 900);
                AddPlacedFormula(r, f, SectionType.Details, "Partner", "{@Target} + 2", 2800);
            }
            else
            {
                // 130-deep linear chain exceeds the 128-level nesting guard.
                for (int i = 0; i < 130; i++)
                {
                    string name = i == 0 ? "Target" : "Link" + i;
                    string body = i == 129 ? "{Items.Amount}" : "{@Link" + (i + 1) + "} + 1";
                    r.Fields.Add(new FormulaField { Name = name, FormulaText = body, ResultType = "Float64" });
                    f[name] = new ReportFormula(body);
                }
                r.Sections.Single(s => s.Type == SectionType.Details).Objects.Add(new FieldObject
                {
                    Name = "Fld_Target", FieldName = "@Target", Bounds = new ObjectBounds(900, 0, 1800, 240),
                    Format = new ObjectFormat { FontName = "Arial", FontSize = 9 }
                });
            }
            AddPlacedFormula(r, f, SectionType.Details, "PageAdd",
                "WhilePrintingRecords; NumberVar pgTot; pgTot := pgTot + {@Target}; \"\"", 4700, "String");
            AddPlacedFormula(r, f, SectionType.PageFooter, "PageShow",
                "WhilePrintingRecords; NumberVar pgTot; \"SUB=\" & ToText(pgTot, 2)", 0, "String");
        });

        var (mainRdl, subreports) = RdlCulture.Convert(() => RenderPrep.ConvertWithSubreports(report, omitConnections: true, keyedDescriptions: true, rowSentinel: true));
        var warnings = new List<string>();
        var plan = PrintVariables.Mark(report, layout, ref mainRdl, subreports, null, warnings, null, null);
        Assert.Null(plan);
        Assert.Contains(warnings, w => w.Contains("Circular or excessively nested calculated field @Target.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Sum({Items.Amount})", "needs a formula calculated before printing.")]
    [InlineData("{#RtAmount} * 2", "needs a formula calculated before printing.")]
    [InlineData("Shared NumberVar s; s := s + 1; s", "needs a formula calculated before printing.")]
    [InlineData("RecordNumber * {Items.Amount}", "needs a formula calculated before printing.")]
    [InlineData("PageNumber * {Items.Amount}", "needs a formula calculated before printing.")]
    [InlineData("Previous({Items.Amount})", "needs a formula calculated before printing.")]
    [InlineData("WhileReadingRecords; {Items.Amount}", "needs a formula calculated before printing.")]
    [InlineData("1 + )", "")]
    public async Task UnsupportedCalculatedFormulaKindsEmitPreciseDiagnostics(string targetText, string expectedSubstring)
    {
        var (report, layout) = MakeSyntheticBindingReport((r, f) =>
        {
            r.Fields.Add(new RunningTotalField
            {
                Name = "RtAmount", DataType = "Float64", SummarizedFieldName = "Amount", Function = AggregateFunction.Sum
            });
            AddPlacedFormula(r, f, SectionType.Details, "Target", targetText, 900);
            AddPlacedFormula(r, f, SectionType.Details, "PageAdd",
                "WhilePrintingRecords; NumberVar pgTot; pgTot := pgTot + {@Target}; \"\"", 2800, "String");
            AddPlacedFormula(r, f, SectionType.PageFooter, "PageShow",
                "WhilePrintingRecords; NumberVar pgTot; \"SUB=\" & ToText(pgTot, 2)", 0, "String");
        });

        var result = await RenderSyntheticAsync(report, layout);
        var warning = Assert.Single(result.Warnings, w => w.StartsWith("Print variables: ", StringComparison.Ordinal));
        if (expectedSubstring.Length > 0)
            Assert.Contains(expectedSubstring, warning, StringComparison.Ordinal);
        else
            Assert.Contains("@Target:", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TransitiveUnsupportedFormulaDependencyIsRejected()
    {
        var (report, layout) = MakeSyntheticBindingReport((r, f) =>
        {
            f["InnerBad"] = new ReportFormula("Sum({Items.Amount})");
            r.Fields.Add(new FormulaField { Name = "InnerBad", FormulaText = "Sum({Items.Amount})", ResultType = "Float64" });
            AddPlacedFormula(r, f, SectionType.Details, "OuterCalc", "{@InnerBad} + 1", 900);
            AddPlacedFormula(r, f, SectionType.Details, "PageAdd",
                "WhilePrintingRecords; NumberVar pgTot; pgTot := pgTot + {@OuterCalc}; \"\"", 2800, "String");
            AddPlacedFormula(r, f, SectionType.PageFooter, "PageShow",
                "WhilePrintingRecords; NumberVar pgTot; \"SUB=\" & ToText(pgTot, 2)", 0, "String");
        });

        var result = await RenderSyntheticAsync(report, layout);
        Assert.Contains(result.Warnings, w => w.Contains("The value of @OuterCalc needs a formula calculated before printing.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SummaryOfCalculatedFieldInsidePrintVariableIsRejected()
    {
        var (report, layout) = MakeSyntheticBindingReport((r, f) =>
        {
            AddPlacedFormula(r, f, SectionType.Details, "LineAmt", "{Items.Amount} * 2", 900);
            AddPlacedFormula(r, f, SectionType.Details, "PageAdd",
                "WhilePrintingRecords; NumberVar pgTot; pgTot := pgTot + Sum({@LineAmt}); \"\"", 2800, "String");
            AddPlacedFormula(r, f, SectionType.PageFooter, "PageShow",
                "WhilePrintingRecords; NumberVar pgTot; \"SUB=\" & ToText(pgTot, 2)", 0, "String");
        });

        var result = await RenderSyntheticAsync(report, layout);
        Assert.Contains(result.Warnings, w => w.StartsWith("Print variables: @PageAdd:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InvalidFieldBindingInsideCalculatedFormulaDoesNotFallBackToZero()
    {
        var (report, layout) = MakeSyntheticBindingReport((r, f) =>
        {
            AddPlacedFormula(r, f, SectionType.Details, "BrokenCalc", "{Items.Amount} + {MissingTable.MissingCol}", 900);
            AddPlacedFormula(r, f, SectionType.Details, "PageAdd",
                "WhilePrintingRecords; NumberVar pgTot; pgTot := pgTot + {@BrokenCalc}; \"\"", 2800, "String");
            AddPlacedFormula(r, f, SectionType.PageFooter, "PageShow",
                "WhilePrintingRecords; NumberVar pgTot; \"SUB=\" & ToText(pgTot, 2)", 0, "String");
        });

        var result = await RenderSyntheticAsync(report, layout);
        Assert.Contains(result.Warnings, w => w.Contains("Cannot resolve MissingTable.MissingCol in calculated field @BrokenCalc", StringComparison.Ordinal));
        string text = PrintedReport.ReadPage(result.Pdf, 1).Text;
        Assert.DoesNotContain("SUB=0.00", text);
    }

    [Fact]
    public async Task MissingCalculatedFormulaBindingIsRejectedWithDiagnostic()
    {
        var (report, layout) = MakeSyntheticBindingReport((r, f) =>
        {
            AddPlacedFormula(r, f, SectionType.Details, "PageAdd",
                "WhilePrintingRecords; NumberVar pgTot; pgTot := pgTot + {@NoSuchFormula}; \"\"", 2800, "String");
            AddPlacedFormula(r, f, SectionType.PageFooter, "PageShow",
                "WhilePrintingRecords; NumberVar pgTot; \"SUB=\" & ToText(pgTot, 2)", 0, "String");
        });

        var result = await RenderSyntheticAsync(report, layout);
        Assert.Contains(result.Warnings, w => w.Contains("Cannot resolve the calculated field @NoSuchFormula in this report.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FormulaNameCollidingWithRunningTotalReadsFormulaValueNotRunningTotal()
    {
        var (report, layout) = MakeSyntheticBindingReport((r, f) =>
        {
            r.Fields.Add(new RunningTotalField
            {
                Name = "SharedName", DataType = "Float64", SummarizedFieldName = "Amount", Function = AggregateFunction.Sum
            });
            AddPlacedFormula(r, f, SectionType.Details, "SharedName", "{Items.Amount} * 10", 900);
            AddPlacedFormula(r, f, SectionType.Details, "PageAdd",
                "WhilePrintingRecords; NumberVar pgTot; pgTot := pgTot + {@SharedName}; \"\"", 2800, "String");
            AddPlacedFormula(r, f, SectionType.PageFooter, "PageShow",
                "WhilePrintingRecords; NumberVar pgTot; \"SUB=\" & ToText(pgTot, 2)", 0, "String");
        });

        // PrintRunningTotalNames renames the running total before RDL conversion, so @SharedName
        // retains its own calculated field (11.25*10 + 12.50*10 = 237.50, not the running total 35.00).
        var result = await RenderSyntheticAsync(report, layout);
        Assert.Empty(result.Warnings);
        string text = PrintedReport.ReadPage(result.Pdf, 1).Text;
        Assert.Contains("SUB=237.50", text);
    }

    [Fact]
    public async Task FormulaNameCollidingWithDatabaseColumnUnderConvertDatabaseNullsReadsFormulaValue()
    {
        var (report, layout) = MakeSyntheticBindingReport((r, f) =>
        {
            // Formula named "Amount" collides with database column Items.Amount.
            // RdlConverter shadows the DB column so @Amount keeps its own formula (11.25*10 + 12.50*10 = 237.50).
            AddPlacedFormula(r, f, SectionType.Details, "Amount", "{Items.Amount} * 10", 900);
            AddPlacedFormula(r, f, SectionType.Details, "PageAdd",
                "WhilePrintingRecords; NumberVar pgTot; pgTot := pgTot + {@Amount}; \"\"", 2800, "String");
            AddPlacedFormula(r, f, SectionType.PageFooter, "PageShow",
                "WhilePrintingRecords; NumberVar pgTot; \"SUB=\" & ToText(pgTot, 2)", 0, "String");
        }, convertDatabaseNulls: true);

        var result = await RenderSyntheticAsync(report, layout);
        Assert.Empty(result.Warnings);
        string text = PrintedReport.ReadPage(result.Pdf, 1).Text;
        Assert.Contains("SUB=237.50", text);
    }

    [Fact]
    public void UnrenamedRunningTotalCollisionInRdlIsRejectedAtMarkTime()
    {
        var (report, layout) = MakeSyntheticBindingReport((r, f) =>
        {
            r.Fields.Add(new RunningTotalField
            {
                Name = "SharedName", DataType = "Float64", SummarizedFieldName = "Amount", Function = AggregateFunction.Sum
            });
            AddPlacedFormula(r, f, SectionType.Details, "SharedName", "{Items.Amount} * 10", 900);
            AddPlacedFormula(r, f, SectionType.Details, "PageAdd",
                "WhilePrintingRecords; NumberVar pgTot; pgTot := pgTot + {@SharedName}; \"\"", 2800, "String");
            AddPlacedFormula(r, f, SectionType.PageFooter, "PageShow",
                "WhilePrintingRecords; NumberVar pgTot; \"SUB=\" & ToText(pgTot, 2)", 0, "String");
        });

        // Without PrintRunningTotalNames.Bind, RdlConverter emits #SharedName's RunningValue under
        // <Field Name="SharedName"> and skips @SharedName. BindCalculatedInput must reject it.
        var (mainRdl, subreports) = RdlCulture.Convert(() => RenderPrep.ConvertWithSubreports(report, omitConnections: true, keyedDescriptions: true, rowSentinel: true));
        var warnings = new List<string>();
        var plan = PrintVariables.Mark(report, layout, ref mainRdl, subreports, null, warnings, null, null);
        Assert.Null(plan);
        Assert.Contains(warnings, w => w.Contains("Cannot resolve the calculated field @SharedName in this report.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BeforeReadingRecordsCannotReadCalculatedRecordFormula()
    {
        var (report, layout) = MakeSyntheticBindingReport((r, f) =>
        {
            AddPlacedFormula(r, f, SectionType.Details, "LineAmt", "{Items.Amount} * 2", 900);
            AddPlacedFormula(r, f, SectionType.ReportHeader, "EarlyInit",
                "BeforeReadingRecords; NumberVar x := {@LineAmt}; \"\"", 900, "String");
        });

        var result = await RenderSyntheticAsync(report, layout);
        Assert.Contains(result.Warnings, w => w.Contains("BeforeReadingRecords needs a value available before the first record.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DirectCalculatedFieldReferenceInPageFooterPrintFormulaIsRejected()
    {
        var (report, layout) = MakeSyntheticBindingReport((r, f) =>
        {
            AddPlacedFormula(r, f, SectionType.Details, "LineAmt", "{Items.Amount} * 2", 900);
            AddPlacedFormula(r, f, SectionType.PageFooter, "PfDirect",
                "WhilePrintingRecords; NumberVar pgTot; \"BAD=\" & ToText(pgTot + {@LineAmt}, 2)", 0, "String");
        });

        var result = await RenderSyntheticAsync(report, layout);
        Assert.Contains(result.Warnings, w => w.Contains("Cannot resolve @LineAmt to one database field in this report.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ArrayReturningCalculatedFormulaIsRejected()
    {
        var (report, layout) = MakeSyntheticBindingReport((r, f) =>
        {
            AddPlacedFormula(r, f, SectionType.Details, "ArrCalc", "[1, 2, 3]", 900, "String");
            AddPlacedFormula(r, f, SectionType.Details, "PageAdd",
                "WhilePrintingRecords; NumberVar pgTot; pgTot := pgTot + {@ArrCalc}[1]; \"\"", 2800, "String");
            AddPlacedFormula(r, f, SectionType.PageFooter, "PageShow",
                "WhilePrintingRecords; NumberVar pgTot; \"SUB=\" & ToText(pgTot, 2)", 0, "String");
        });

        var result = await RenderSyntheticAsync(report, layout);
        Assert.Contains(result.Warnings, w => w.Contains("must return a scalar value.", StringComparison.Ordinal));
    }
}
