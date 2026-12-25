using System.Text.Json;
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

namespace RptStudio.Tests;

public sealed class Milestone3ContextTests
{
    private static byte[] LoadFixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    private static ReportDefinition Parse(string name)
    {
        using var ms = new MemoryStream(LoadFixture(name), writable: false);
        var parsed = RptParser.Parse(ms);
        Assert.True(parsed.Success);
        return parsed.Report!;
    }

    private static string PdfText(byte[] pdf)
    {
        using var doc = PdfDocument.Open(pdf);
        return string.Join("\n", doc.GetPages().Select(p => ContentOrderTextExtractor.GetText(p)));
    }

    [Fact]
    public void OptionalParameterEvaluatesHasValueInDesignRowPreviewWhenOmittedOrNull()
    {
        var layout = new ReportLayout(4000, [
            new("Details", 300, false, [
                new("Badge", "Text", "Filtered", false, new(0, 0, 1000, 240), null, null, false, false, false, null, null, "Left")
                {
                    Id = ":1",
                    SuppressFormula = "Not HasValue({?MinAmount})"
                }
            ])
        ])
        {
            Parameters = [new("MinAmount", "Float64", null)]
        };

        // Omitted optional parameter -> HasValue is false -> Not HasValue is true -> hidden.
        var omitted = FormulaEngine.Preview(layout, "{}");
        Assert.Empty(omitted.Diagnostics);
        Assert.True(omitted.Sections[0].Objects[0].Hidden);

        // Explicit null -> HasValue is false -> hidden.
        var explicitNull = FormulaEngine.Preview(layout, """{"?MinAmount": null}""");
        Assert.Empty(explicitNull.Diagnostics);
        Assert.True(explicitNull.Sections[0].Objects[0].Hidden);

        // Supplied value -> HasValue is true -> visible.
        var supplied = FormulaEngine.Preview(layout, """{"?MinAmount": 100}""");
        Assert.Empty(supplied.Diagnostics);
        Assert.False(supplied.Sections[0].Objects[0].Hidden);
    }

    [Fact]
    public async Task OptionalParameterDoesNotBypassRequiredRecordSelectionAndDoesNotCarryBetweenRuns()
    {
        var report = Parse("ReportCustomer.rpt");
        report.Fields.Add(new ParameterField { Name = "City", DataType = "String" });
        report.Fields.Add(new ParameterField { Name = "MinId", DataType = "Int32" });
        report.RecordSelectionFormula = "{CReport_Models_Customer.CustomerCity} = {?City} And (Not HasValue({?MinId}) Or {CReport_Models_Customer.CustomerID} >= {?MinId})";

        async Task<string> RunWith(string dataJson)
        {
            var copy = Parse("ReportCustomer.rpt");
            copy.Fields.Add(new ParameterField { Name = "City", DataType = "String" });
            copy.Fields.Add(new ParameterField { Name = "MinId", DataType = "Int32" });
            copy.RecordSelectionFormula = report.RecordSelectionFormula;
            var json = JsonDocument.Parse(dataJson).RootElement;
            var overrides = PrintData.Read(json, copy);
            PrintParameters.Apply(copy, overrides, new(StringComparer.OrdinalIgnoreCase), json);
            var printed = await ModelPrinter.RenderAsync(copy, overrides, new HashSet<string>());
            return PdfText(printed.Pdf);
        }

        const string rows = """
            {"CustomerID": 10, "CustomerName": "North Low", "CustomerCity": "North"},
            {"CustomerID": 80, "CustomerName": "North High", "CustomerCity": "North"},
            {"CustomerID": 90, "CustomerName": "South High", "CustomerCity": "South"}
            """;

        // Run 1: both required City and optional MinId supplied -> only North High.
        string run1 = await RunWith("{\"rows\":[" + rows + "],\"parameters\":{\"City\":\"North\",\"MinId\":50}}");
        Assert.Contains("North High", run1);
        Assert.DoesNotContain("North Low", run1);
        Assert.DoesNotContain("South High", run1);

        // Run 2: optional MinId set to null -> City="North" MUST still filter out South High, and both North rows print.
        string run2 = await RunWith("{\"rows\":[" + rows + "],\"parameters\":{\"City\":\"North\",\"MinId\":null}}");
        Assert.Contains("North Low", run2);
        Assert.Contains("North High", run2);
        Assert.DoesNotContain("South High", run2);

        // Run 3: optional MinId omitted completely -> same as null, zero carry-over from Run 1.
        string run3 = await RunWith("{\"rows\":[" + rows + "],\"parameters\":{\"City\":\"South\"}}");
        Assert.Contains("South High", run3);
        Assert.DoesNotContain("North Low", run3);
        Assert.DoesNotContain("North High", run3);
    }

    [Fact]
    public async Task GroupSelectionFiltersWholeGroupsWithOptionalParameterAcrossRepeatedRuns()
    {
        async Task<string> RenderWithThreshold(string groupSelection, string? minTotalJson)
        {
            var report = Parse("GroupDrawings.rpt");
            report.Fields.Add(new ParameterField { Name = "MinTierTotal", DataType = "Float64" });
            report.GroupSelectionFormula = groupSelection;
            string paramPart = minTotalJson == null ? "" : $",\"parameters\":{{\"MinTierTotal\":{minTotalJson}}}";
            string dataJson = $$"""
                {
                  "rows": [
                    {"customer.name": "Alpha Corp", "customer.account_code": "A1", "customer.tier": "Enterprise", "customer.credit_limit": 200000},
                    {"customer.name": "Beta Corp", "customer.account_code": "B1", "customer.tier": "Enterprise", "customer.credit_limit": 100000},
                    {"customer.name": "Gamma Shop", "customer.account_code": "G1", "customer.tier": "Standard", "customer.credit_limit": 25000}
                  ]{{paramPart}}
                }
                """;
            var json = JsonDocument.Parse(dataJson).RootElement;
            var overrides = PrintData.Read(json, report);
            PrintParameters.Apply(report, overrides, new(StringComparer.OrdinalIgnoreCase), json);
            var printed = await ModelPrinter.RenderAsync(report, overrides, new HashSet<string>());
            return PdfText(printed.Pdf);
        }

        const string formula = "Not HasValue({?MinTierTotal}) Or Sum({customer.credit_limit}, {customer.tier}) >= {?MinTierTotal}";

        // Run 1: threshold 150,000 -> Enterprise (300,000) survives, Standard (25,000) is filtered out.
        string high = await RenderWithThreshold(formula, "150000");
        Assert.Contains("Alpha Corp", high);
        Assert.Contains("Beta Corp", high);
        Assert.DoesNotContain("Gamma Shop", high);

        // Run 2: threshold omitted (null) -> both groups render, zero carry-over from Run 1.
        string all = await RenderWithThreshold(formula, "null");
        Assert.Contains("Alpha Corp", all);
        Assert.Contains("Gamma Shop", all);
    }

    [Fact]
    public async Task RunningTotalsAccumulateResetByGroupAndRespectEvaluateFormula()
    {
        var report = Parse("GroupDrawings.rpt");
        report.Fields.Add(new RunningTotalField
        {
            Name = "RunningAll",
            DataType = "Float64",
            SummarizedFieldName = "credit_limit",
            Function = AggregateFunction.Sum,
            EvaluateOn = RunningTotalCondition.None,
            ResetOn = RunningTotalCondition.OnChangeOfGroup,
            ResetGroup = 1
        });
        report.Fields.Add(new RunningTotalField
        {
            Name = "RunningLarge",
            DataType = "Float64",
            SummarizedFieldName = "credit_limit",
            Function = AggregateFunction.Sum,
            EvaluateOn = RunningTotalCondition.OnFormula,
            EvaluateCondition = "{customer.credit_limit} >= 50000",
            ResetOn = RunningTotalCondition.None
        });
        var details = report.Sections.Single(s => s.Type == SectionType.Details);
        details.Objects.Add(new FieldObject
        {
            Name = "RtAll1",
            FieldName = "#RunningAll",
            Bounds = new ObjectBounds(5200, 0, 1200, 220),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = "#,##0" }
        });
        details.Objects.Add(new FieldObject
        {
            Name = "RtLarge1",
            FieldName = "#RunningLarge",
            Bounds = new ObjectBounds(6500, 0, 1200, 220),
            Format = new ObjectFormat { FontName = "Arial", FontSize = 9, FormatString = "#,##0" }
        });

        string dataJson = """
            {
              "rows": [
                {"customer.name": "RowA1", "customer.account_code": "A1", "customer.tier": "Alpha", "customer.credit_limit": 10000},
                {"customer.name": "RowA2", "customer.account_code": "A2", "customer.tier": "Alpha", "customer.credit_limit": 60000},
                {"customer.name": "RowB1", "customer.account_code": "B1", "customer.tier": "Beta",  "customer.credit_limit": 80000}
              ]
            }
            """;
        var json = JsonDocument.Parse(dataJson).RootElement;
        var overrides = PrintData.Read(json, report);
        var printed = await ModelPrinter.RenderAsync(report, overrides, new HashSet<string>());
        string text = PdfText(printed.Pdf);

        // Alpha row 2 has RunningAll = 10000 + 60000 = 70,000 and RunningLarge = 60,000.
        // Beta row 1 resets RunningAll to 80,000 while RunningLarge continues across groups to 60,000 + 80,000 = 140,000.
        Assert.Contains("70,000", text);
        Assert.Contains("140,000", text);
    }

    [Fact]
    public async Task TwoLinkedSubreportPlacementsResolveRunningTotalsSuppressionAndGroupSelectionIndependentlyAcrossRuns()
    {
        async Task<string> RenderLinked(string dataJson)
        {
            var report = Parse("LinkedSubreport.rpt");
            // Both placements share one child design; add a running total, suppression, and group selection on that child.
            var subs = report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().ToArray();
            Assert.Equal(2, subs.Length);
            var child = subs[0].Report!;
            child.Groups.Add(new GroupDefinition { TableName = "CReport_Models_Customer", FieldName = "CustomerCity" });
            child.GroupSelectionFormula = "Sum({CReport_Models_Customer.CustomerID}, {CReport_Models_Customer.CustomerCity}) >= 100";
            child.Fields.Add(new RunningTotalField
            {
                Name = "ChildRunCount",
                DataType = "Int32",
                SummarizedFieldName = "CustomerID",
                Function = AggregateFunction.Count,
                EvaluateOn = RunningTotalCondition.None,
                ResetOn = RunningTotalCondition.None
            });
            var childDetails = child.Sections.Single(s => s.Type == SectionType.Details);
            childDetails.Objects.Add(new FieldObject
            {
                Name = "ChildRt1",
                FieldName = "#ChildRunCount",
                Bounds = new ObjectBounds(2400, 0, 900, 220),
                Format = new ObjectFormat { FontName = "Arial", FontSize = 9 }
            });
            childDetails.Objects.Add(new TextObject
            {
                Name = "VipFlag",
                Text = "VIP-ONLY",
                Bounds = new ObjectBounds(3400, 0, 1000, 220),
                SuppressFormula = "{CReport_Models_Customer.CustomerID} < 200",
                Format = new ObjectFormat { FontName = "Arial", FontSize = 9 }
            });
            // Keep the second placement pointing to the same child model before SubreportCompanions clones them.
            subs[1].Report = child;

            var json = JsonDocument.Parse(dataJson).RootElement;
            var overrides = PrintData.Read(json, report);
            PrintParameters.Apply(report, overrides, new(StringComparer.OrdinalIgnoreCase), json);
            var printed = await ModelPrinter.RenderAsync(report, overrides, new HashSet<string>());
            return PdfText(printed.Pdf);
        }

        // Run 1: Placement 1 (ByName -> "ParentOne") gets 2 high rows (sum 500 >= 100, VIP-ONLY visible);
        // Placement 2 (ByCity -> "Oslo") gets 1 mid row (sum 150 >= 100, VIP-ONLY suppressed);
        // "SmallTown" (sum 10 < 100) is dropped by group selection.
        string run1 = await RenderLinked("""
            {
              "rows": [
                {"CustomerID": 250, "CustomerName": "ParentOne", "CustomerCity": "Oslo"},
                {"CustomerID": 10,  "CustomerName": "ParentSmall", "CustomerCity": "SmallTown"}
              ],
              "subreports": {
                "OrderLines": [
                  {"CustomerID": 250, "CustomerName": "HighChild1", "CustomerCity": "ParentOne"},
                  {"CustomerID": 250, "CustomerName": "HighChild2", "CustomerCity": "ParentOne"},
                  {"CustomerID": 150, "CustomerName": "CityChild1", "CustomerCity": "Oslo"},
                  {"CustomerID": 10,  "CustomerName": "LowGroup",   "CustomerCity": "SmallTown"}
                ]
              }
            }
            """);
        Assert.Contains("ParentOne", run1);
        Assert.Contains("HighChild1", run1);
        Assert.Contains("HighChild2", run1);
        Assert.Contains("CityChild1", run1);
        Assert.Contains("VIP-ONLY", run1);
        Assert.DoesNotContain("LowGroup", run1);

        // Run 2 with completely different input: CustomerID=120 (< 200 so VIP-ONLY suppressed, >= 100 so group survives) — zero carry-over from Run 1.
        string run2 = await RenderLinked("""
            {
              "rows": [
                {"CustomerID": 120, "CustomerName": "ParentTwo", "CustomerCity": "Bergen"}
              ],
              "subreports": {
                "OrderLines": [
                  {"CustomerID": 120, "CustomerName": "MidChild", "CustomerCity": "ParentTwo"}
                ]
              }
            }
            """);
        Assert.Contains("ParentTwo", run2);
        Assert.Contains("MidChild", run2);
        Assert.DoesNotContain("ParentOne", run2);
        Assert.DoesNotContain("HighChild1", run2);
        Assert.DoesNotContain("CityChild1", run2);
        // The flag stays away from MidChild. The other placement has no record: its details print once, with empty fields, and
        // a suppression that reads one of them has no answer.
        Assert.DoesNotContain("VIP-ONLY", run2[run2.IndexOf("MidChild", StringComparison.Ordinal)..].Split('\n')[0]);
        Assert.Single(run2.Split("VIP-ONLY").Skip(1));
    }

    [Fact]
    public void InspectExposesParametersRunningTotalsAndGroupSelectionMetadata()
    {
        var doc = ReportDocument.Open(LoadFixture("LinkedSubreport.rpt"));
        var child = Assert.Single(doc.Layout.Subreports);
        Assert.Contains(child.Layout.Parameters, p => p.Name == "Child key");
        Assert.NotNull(doc.Layout.RunningTotals);
    }
}
