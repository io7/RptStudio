using System.Data;
using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class ArchitectureHardeningTests
{
    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    [Fact]
    public void StringRangeValidationIsCultureInvariantUnderNorwegianLocale()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("nb-NO");
            var field = new ParameterField { Name = "CustomerRange", DataType = "String" };
            using var doc = JsonDocument.Parse("""{"lower":"AA","upper":"BB","includeLower":true,"includeUpper":true}""");
            var interval = ParameterInterval.FromJson(field, doc.RootElement, caseInsensitive: true);
            Assert.Equal("AA", interval.Lower);
            Assert.Equal("BB", interval.Upper);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void OptionalParameterFoldingIgnoresParensInsideQuotedStrings()
    {
        var fields = new Dictionary<string, ParameterField>(StringComparer.OrdinalIgnoreCase)
        {
            ["Opt"] = new() { Name = "Opt", DataType = "String" }
        };
        string folded = PrintParameters.FoldOptional(
            """IIf(HasValue({?Opt}), "a)", "b(")""",
            fields,
            _ => false);
        Assert.Equal("""("b(")""", folded);
    }

    [Fact]
    public void SubreportOptionalParameterFoldingIsolatesPlacements()
    {
        // A parameter without a link or a value of its own takes the answer of the same parameter in the report that holds the subreport.
        Assert.Contains("{t.region} = {?Region}", SecondPlacement(new ParameterField { Name = "Region", DataType = "String" }));
        // An answer that the report has no parameter for is not the subreport's.
        Assert.Equal("True", SecondPlacement(new ParameterField { Name = "Other", DataType = "String" }));
    }

    [Theory]
    [InlineData("main.amount", "Mid", true)]
    [InlineData("main.amount", "Cut", true)]
    [InlineData("?Unanswered", "Mid", false)]
    public void LinkedAnswersFollowTheParentBindingThroughTheModel(string source, string middle, bool expected)
    {
        var inner = new SubreportObject
        {
            SubreportName = "Inner",
            Report = new ReportDefinition
            {
                Fields = [new ParameterField { Name = "Cut", DataType = "Float64", DefaultValue = middle == "Cut" ? null : "5" }],
                RecordSelectionFormula = "Not HasValue({?Cut}) Or {t.value} = {?Cut}"
            }
        };
        if (middle != "Cut") inner.Links["Cut"] = "?" + middle;
        var outer = new SubreportObject
        {
            SubreportName = "Outer",
            Report = new ReportDefinition
            {
                Fields = [new ParameterField { Name = middle, DataType = "Float64" }],
                Sections = [new Section { Type = SectionType.Details, Objects = { inner } }]
            }
        };
        outer.Links[middle] = source;
        var report = new ReportDefinition
        {
            Fields = [new ParameterField { Name = "Unanswered", DataType = "Float64" }],
            Sections = [new Section { Type = SectionType.Details, Objects = { outer } }]
        };
        var answers = PrintParameters.RewriteSubreportOptionalParameters(report, new RuntimeOverrides(), new HashSet<string>());
        Assert.Equal(expected, answers[outer][middle]);
        Assert.Equal(expected, answers[inner]["Cut"]);
        Assert.Equal(expected, inner.Report.RecordSelectionFormula!.Contains("{t.value}", StringComparison.Ordinal));
    }

    private static string? SecondPlacement(ParameterField ofMain)
    {
        var sharedChild = new ReportDefinition
        {
            Fields = [new ParameterField { Name = "Region", DataType = "String" }],
            RecordSelectionFormula = """Not HasValue({?Region}) Or {t.region} = {?Region}""",
            Sections = [new Section { Type = SectionType.Details }]
        };
        var placement1 = new SubreportObject { Name = "Sub1", SubreportName = "Child", SubdocumentIndex = 1, Report = sharedChild };
        placement1.ParameterValueOverrides["Region"] = "North";
        var placement2 = new SubreportObject { Name = "Sub2", SubreportName = "Child", SubdocumentIndex = 1, Report = sharedChild };
        var parent = new ReportDefinition
        {
            Fields = [ofMain],
            Sections = [new Section { Type = SectionType.Details, Objects = { placement1, placement2 } }]
        };
        var overrides = new RuntimeOverrides();
        overrides.Parameters["Region"] = "MainOnly";

        var companions = SubreportCompanions.Resolve(parent);
        Assert.NotNull(companions);
        PrintParameters.RewriteSubreportOptionalParameters(companions!.Report, overrides, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var clonedSubs = companions.Report.Sections[0].Objects.OfType<SubreportObject>().ToArray();
        Assert.Equal(2, clonedSubs.Length);
        Assert.NotSame(clonedSubs[0].Report, clonedSubs[1].Report);
        // Placement 1 has explicit override -> HasValue is True -> keeps predicate
        Assert.Contains("{t.region} = {?Region}", clonedSubs[0].Report!.RecordSelectionFormula);
        return clonedSubs[1].Report!.RecordSelectionFormula;
    }

    [Fact]
    public void RecordFormulasProjectPassesDeclaredOptionalParametersToFormulaEngine()
    {
        var layout = new ReportLayout(0, [])
        {
            Formulas = new Dictionary<string, ReportFormula>(StringComparer.OrdinalIgnoreCase)
            {
                ["Tag"] = new("""If HasValue({?Opt}) Then "YES" Else "NO" """)
            },
            Parameters = [new LayoutParameter("Opt", "String", null)]
        };
        using var input = JsonDocument.Parse("""[{"id":1}]""");
        var projected = RecordFormulas.Project(input.RootElement.EnumerateArray(), layout, ["@Tag"], new DateOnly(2026, 12, 4)).ToArray();
        Assert.Single(projected);
        Assert.Equal("NO", projected[0].GetProperty("@Tag").GetString());
    }

    [Fact]
    public async Task GroupSelectionRespectsCalendarIntervalsAndIgnoresBinaryPictureColumns()
    {
        var report = new ReportDefinition
        {
            DataSources = [new DataSource { Tables = [new TableDefinition { Name = "orders" }] }],
            Groups = [new GroupDefinition { TableName = "orders", FieldName = "order_date", Condition = GroupCondition.Monthly }],
            GroupSelectionFormula = "Sum({orders.amount}, {orders.order_date}) >= 100",
            Sections = [new Section { Type = SectionType.Details }]
        };
        var table = new DataTable();
        table.Columns.Add("orders.order_date", typeof(DateTime));
        table.Columns.Add("orders.amount", typeof(decimal));
        table.Columns.Add("RptStudioPicture1", typeof(byte[]));
        byte[] dummyImage = new byte[128 * 1024];
        // Two January rows sum to 110 (>= 100) only when grouped monthly; individually 60 + 50 < 100
        table.Rows.Add(new DateTime(2026, 1, 5), 60m, dummyImage);
        table.Rows.Add(new DateTime(2026, 1, 20), 50m, dummyImage);
        // One February row sums to 40 (< 100)
        table.Rows.Add(new DateTime(2026, 2, 10), 40m, dummyImage);

        var filtered = await PrintGroupSelection.FilterAsync(report, "", table, null, null, new DateOnly(2026, 12, 4));
        Assert.Equal(2, filtered.Rows.Count);
        Assert.All(filtered.Rows.Cast<DataRow>(), row => Assert.Equal(1, ((DateTime)row["orders.order_date"]).Month));
    }

    [Fact]
    public void DeletingLastSubreportPlacementRemovesOrphanedSubdocumentStorage()
    {
        byte[] blank = ReportDocument.CreateBlank();
        var doc = ReportDocument.Open(blank);
        byte[] withChild = doc.InsertControl(new NewControl("", 0, "Subreport", "TempChild", new(0, 0, 2400, 600)) { Report = blank });
        var opened = ReportDocument.Open(withChild);
        var placement = opened.Layout.Sections[0].Objects.Single(o => o.Kind == "Subreport");
        Assert.True(HasSubdocumentStorage(withChild));

        byte[] deleted = opened.DeleteControl(placement.Id);
        Assert.False(HasSubdocumentStorage(deleted));
        Assert.DoesNotContain(ReportDocument.Open(deleted).Layout.Sections[0].Objects, o => o.Kind == "Subreport");
    }

    [Fact]
    public void DeletingOneOfTwoSharedSubreportPlacementsKeepsSubdocumentStorage()
    {
        var doc = ReportDocument.Open(Fixture("LinkedSubreport.rpt"));
        var placements = doc.Layout.Sections.SelectMany(s => s.Objects).Where(o => o.Kind == "Subreport").ToArray();
        Assert.True(placements.Length >= 2);
        byte[] deletedOne = doc.DeleteControl(placements[0].Id);
        Assert.True(HasSubdocumentStorage(deletedOne));
        var reopened = ReportDocument.Open(deletedOne);
        Assert.Single(reopened.Layout.Sections.SelectMany(s => s.Objects), o => o.Kind == "Subreport");
    }

    private static bool HasSubdocumentStorage(byte[] report)
    {
        using var stream = new MemoryStream(report, writable: false);
        using var root = RootStorage.Open(stream);
        return root.EnumerateEntries().Any(e => e.Name.StartsWith("Subdocument ", StringComparison.Ordinal));
    }
}
