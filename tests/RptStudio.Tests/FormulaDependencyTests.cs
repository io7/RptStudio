using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class FormulaDependencyTests
{
    [Theory]
    [InlineData("PageNumber", true, false, false)]
    [InlineData("TotalPageCount", true, false, false)]
    [InlineData("PageNofM", true, false, false)]
    [InlineData("RecordNumber", false, true, false)]
    [InlineData("OnFirstRecord", false, true, false)]
    [InlineData("OnLastRecord", false, true, false)]
    [InlineData("GroupNumber", false, true, false)]
    [InlineData("RecordSelection", false, false, true)]
    [InlineData("GroupSelection", false, false, true)]
    [InlineData("PageNumber + RecordNumber", true, true, false)]
    [InlineData("42", false, false, false)]
    public void ParsedDependenciesComeFromTheFormulaInEitherDialect(string text, bool page, bool record, bool selection)
    {
        var checks = FormulaEngine.CheckFormulas([new(text), new("Formula = " + text, true)]);
        Assert.Equal(2, checks.Length);
        foreach (var check in checks)
        {
            Assert.Null(check.Error);
            Assert.Equal(page, FormulaDependencies.UsesPage(check));
            Assert.Equal(record, FormulaDependencies.UsesRecord(check));
            Assert.Equal(selection, FormulaDependencies.UsesSelectionText(check));
            Assert.Equal(page, check.Identifiers.Any(FormulaDependencies.RequiresPrintPass));
            Assert.Equal(record, check.Identifiers.Any(FormulaDependencies.IsRecordIdentifier));
        }
    }

    [Theory]
    [InlineData("GroupName({customer.tier})")]
    [InlineData("Previous({customer.tier})")]
    [InlineData("Next({customer.tier})")]
    public void AdjacentValuesAndGroupFieldsNeedARecord(string source)
    {
        var check = Assert.Single(FormulaEngine.CheckFormulas([new(source)]));
        Assert.Null(check.Error);
        Assert.True(check.Groups.Count != 0 || check.Adjacent.Count != 0);
        Assert.True(FormulaDependencies.UsesRecord(check));
        Assert.False(FormulaDependencies.UsesPage(check));
        Assert.False(FormulaDependencies.UsesSelectionText(check));
    }

    [Theory]
    [InlineData("\"pAgENumber\"", false)]
    [InlineData("\"previous customer\"", false)]
    [InlineData("\"GroupSelection\"", true)]
    [InlineData("// RECORDSELECTION\n1", true)]
    public void ATextMatchAloneDoesNotMakeAPrintDependency(string source, bool selectionCandidate)
    {
        Assert.True(FormulaDependencies.MayUsePrintState(source));
        Assert.Equal(selectionCandidate, FormulaDependencies.MayUseSelectionText(source));
        var check = Assert.Single(FormulaEngine.CheckFormulas([new(source)]));
        Assert.Null(check.Error);
        Assert.False(FormulaDependencies.UsesPage(check));
        Assert.False(FormulaDependencies.UsesRecord(check));
        Assert.False(FormulaDependencies.UsesSelectionText(check));
    }

    [Theory]
    [InlineData("WhilePrintingRecords; 1")]
    [InlineData("BeforeReadingRecords; 1")]
    [InlineData("EvaluateAfter({@Earlier}); 1")]
    [InlineData("NumberVar n; n")]
    [InlineData("Shared Amount As Number")]
    [InlineData("Global Amount As Number")]
    public void TheEarlyScanAlsoKeepsSchedulingAndVariableHints(string source)
    {
        Assert.True(FormulaDependencies.MayUsePrintState(source));
        Assert.False(FormulaDependencies.MayUseSelectionText(source));
    }

    [Fact]
    public void AnExplicitPrintPassDoesNotRequireAPageNumber()
    {
        var check = Assert.Single(FormulaEngine.CheckFormulas([new("WhilePrintingRecords; 1")]));
        Assert.Null(check.Error);
        Assert.Contains(check.Identifiers, FormulaDependencies.RequiresPrintPass);
        Assert.False(FormulaDependencies.UsesPage(check));
        Assert.False(FormulaDependencies.UsesRecord(check));
    }

    [Fact]
    public void APlainFormulaReferenceNeedsASeparateLookup()
    {
        Assert.False(FormulaDependencies.MayUsePrintState("{@Calculated} + {invoice.amount}"));
    }
}
