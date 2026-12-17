using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class PrintFormulaCallTests
{
    private static ReportLayout Layout(params (string Name, string Text)[] items) => new(1000, [])
    {
        Formulas = items.ToDictionary(i => i.Name, i => new ReportFormula(i.Text), StringComparer.OrdinalIgnoreCase)
    };

    private static FormulaEngine.Check Check(string text)
    {
        var check = FormulaEngine.CheckFormulas([new(text)])[0];
        Assert.Null(check.Error);
        return check;
    }

    private static FormulaEngine.Check Analyze(ReportLayout layout, FormulaEngine.Check own, params ReportObject[] fields)
    {
        var report = new ReportDefinition { Sections = [new Section { Objects = [..fields] }] };
        return new PrintFormulaCalls(layout, PrintFormulaCalls.PlacedSources(report), null).ForFormatting(own);
    }

    [Fact]
    public void TwoRoutesToOneHelperBringInItsStateOnceInSourceOrder()
    {
        var layout = Layout(("LeftPath", "RecordNumber + {@Counter}"),
            ("RightPath", "PageNumber + {@COUNTER}"),
            ("Counter", "Shared NumberVar balance; balance := balance + 1"));
        var own = Check("{@RightPath} + {@LeftPath}");
        var result = Analyze(layout, own);
        Assert.Equal(["pagenumber", "recordnumber"],
            result.Identifiers.Where(s => s == "pagenumber" || s == "recordnumber"));
        Assert.Single(result.Variables, v => v.Assigned);
        Assert.Same(own.References, result.References);
        Assert.Empty(own.Variables);
    }

    [Theory]
    [InlineData("WhileReadingRecords; 1")]
    [InlineData("BeforeReadingRecords; 1")]
    [InlineData("Previous({Orders.Price})")]
    [InlineData("Sum({Orders.Price})")]
    [InlineData("{@Missing}")]
    [InlineData("1 + )")]
    public void AnUnsupportedNestedCallLeavesTheOriginalFormattingDecision(string nested)
    {
        var layout = Layout(("Valid", "PageNumber"), ("Link", "{@Inner}"), ("Inner", nested));
        var own = Check("{@Valid} + {@Link}");
        Assert.Same(own, Analyze(layout, own));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APlacedFieldOrCaptionNeedsAnExplicitPrintPass(bool caption)
    {
        ReportObject obj = caption
            ? new SubreportObject { OnDemand = true, OnDemandCaptionFormula = "@Other" }
            : new FieldObject { FieldName = "@Other" };
        var own = Check("{@Other}");
        Assert.Same(own, Analyze(Layout(("Other", "PageNumber")), own, obj));
        var print = Layout(("Other", "WhilePrintingRecords; PageNumber"));
        Assert.Contains("pagenumber", Analyze(print, own, obj).Identifiers);
    }

    [Theory]
    [InlineData("Previous({@Other})")]
    [InlineData("Next({@Other})")]
    [InlineData("GroupName({@Other})")]
    [InlineData("Sum({@Other})")]
    [InlineData("EvaluateAfter({@Other}); 1")]
    public void NonValueReferencesDoNotEvaluateTheNamedFormula(string text)
    {
        var own = Check(text);
        Assert.Same(own, Analyze(Layout(("Other", "PageNumber")), own));
    }

    [Fact]
    public void AnOrdinaryReferenceStillCountsAlongsideAnAdjacentReference()
    {
        var own = Check("Previous({@Other}) + {@Other}");
        var result = Analyze(Layout(("Other", "PageNumber")), own);
        Assert.Contains("pagenumber", result.Identifiers);
    }

    [Fact]
    public void RenderingVisitsEachDependencyFirstAndKeepsTheCallersSourceOrder()
    {
        var layout = Layout(("One", "{@Inner}"), ("Inner", "RecordNumber"), ("Two", "{@INNER}"));
        var analyzer = new PrintFormulaCalls(layout, new HashSet<string>(), null);
        var own = Check("{@Two} + {@One} + {@Two}");
        var plan = analyzer.ForPrinting([own]);
        var result = Assert.NotNull(plan.Resolve(own));
        Assert.Equal(["Two", "One"], result.Direct);
        Assert.Equal(["INNER", "Two", "One"], result.Ordered.Select(x => x.Name));
        Assert.Null(result.Error);
    }

    [Fact]
    public void FailedCallsRetainDependenciesForTheOtherWriters()
    {
        var layout = Layout(("Bad", "{@Absent}"), ("Other", "Shared NumberVar counter; counter := counter + 1"));
        var analyzer = new PrintFormulaCalls(layout, new HashSet<string>(), null);
        var own = Check("{@Bad} + {@Other}");
        Assert.Same(own, analyzer.ForFormatting(own));
        var result = Assert.NotNull(analyzer.ForPrinting([own]).Resolve(own));
        Assert.StartsWith("@Bad refers to @Absent,", result.Error);
        Assert.Equal(["Bad", "Other"], result.Ordered.Select(x => x.Name));
        Assert.Contains(result.Ordered.Last().Check.Variables, v => v.Assigned);
        Assert.Contains(result.Check.Variables, v => v.Assigned);
    }

    [Fact]
    public void ReadTimeColumnsAndDrilldownCaptionsKeepTheirOwnPass()
    {
        var layout = Layout(("Visible", "{@Named} + {@Price} + {@Tab}"),
            ("Price", "1"), ("Tab", "WhilePrintingRecords; PageNumber"), ("Named", "RecordNumber"));
        var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["@price"] = "priceColumn" };
        var caller = Check("{@Visible}");
        var scope = new PrintFormulaCalls(layout, new HashSet<string>(), columns, [new("@tab", "caption", 0)]);
        var result = Assert.NotNull(scope.ForPrinting([caller]).Resolve(caller));
        Assert.Equal(["Named", "Visible"], result.Ordered.Select(x => x.Name));
        Assert.StartsWith("@Visible refers to @Tab,", result.Error);
        var otherScope = new PrintFormulaCalls(layout, new HashSet<string>(), columns);
        var other = Assert.NotNull(otherScope.ForPrinting([caller]).Resolve(caller));
        Assert.Null(other.Error);
        Assert.Equal(["Named", "Tab", "Visible"], other.Ordered.Select(x => x.Name));
    }

    [Fact]
    public void OnlyThePrintPlanInheritsTheHelpersInputColumns()
    {
        var layout = Layout(("Gross", "{Orders.Price} + {@Tax}"), ("Tax", "{Orders.Tax} + PageNumber"));
        var own = Check("{Orders.Quantity} * {@Gross}");
        var analyzer = new PrintFormulaCalls(layout, new HashSet<string>(), null);
        var format = analyzer.ForFormatting(own);
        var print = Assert.NotNull(analyzer.ForPrinting([own]).Resolve(own));
        Assert.Contains("pagenumber", format.Identifiers);
        Assert.Contains("pagenumber", print.Check.Identifiers);
        Assert.Equal(["Orders.Quantity", "@Gross"], format.References.Select(r => r.Name));
        Assert.Equal(["Orders.Quantity", "Orders.Tax", "Orders.Price"], print.Check.References.Select(r => r.Name));
    }

    [Fact]
    public void RenderingReportsACycleButRetainsBothDependencies()
    {
        var layout = Layout(("One", "{@Two} + PageNumber"), ("Two", "{@ONE} + RecordNumber"));
        var own = Check("{@One}");
        var analyzer = new PrintFormulaCalls(layout, new HashSet<string>(), null);
        var result = Assert.NotNull(analyzer.ForPrinting([own]).Resolve(own));
        Assert.Equal("@One refers to itself through another formula.", result.Error);
        Assert.Equal(["Two", "One"], result.Ordered.Select(x => x.Name));
    }

    [Fact]
    public void FormattingTerminatesAtACycleAndKeepsTheReachableIdentifiers()
    {
        var layout = Layout(("One", "{@Two} + PageNumber"), ("Two", "{@ONE} + RecordNumber"));
        var result = Analyze(layout, Check("{@One}"));
        Assert.Contains("pagenumber", result.Identifiers);
        Assert.Contains("recordnumber", result.Identifiers);
    }
}
