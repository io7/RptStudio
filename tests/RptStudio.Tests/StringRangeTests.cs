using System.Text.Json;
using Majorsilence.Crystal.Model.Fields;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class StringRangeTests
{
    private static readonly ParameterField Field = new() { Name = "Customer interval", DataType = "String" };

    public static byte[] CreateSample() => ControlTests.CreateRangeSample("Alder Cycles", "Beech Sports", upperKind: "Inclusive", textRange: true);

    [Fact]
    public async Task NativeStringRangeSelectsItsBoundaryRowsAndPreservesTheOriginalOnReset()
    {
        var report = CreateSample();
        Assert.Equal(report, File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "StringRangeCustomers.rpt")));
        var rows = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "StringRangeCustomers.json")));
        var native = await PrintedReport.RenderAsync(report, rows);
        var prompt = Assert.Single(native.Ranges);
        Assert.Equal("String", prompt.Type);
        Assert.Equal(new ParameterInterval("Alder Cycles", "Beech Sports"), Assert.Single(prompt.Values));
        string first = PrintedReport.ReadPage(native.Pdf, 1).Text;
        Assert.Contains("ALDER CYCLES", first);
        Assert.Contains("Aster & Wheel", first);
        Assert.Contains("Beech Sports", first);
        Assert.DoesNotContain("Aardvark", first);
        Assert.DoesNotContain("Cedar Trail", first);
        var edit = JsonSerializer.Deserialize<JsonElement>("""{"Customer interval":[{"lower":"Aster & Wheel","upper":"Beech Sports","includeUpper":false},{"lower":"Cedar Trail","upper":"Cedar Trail"}]}""");
        var altered = await PrintedReport.RenderAsync(report, rows, edit);
        string changed = PrintedReport.ReadPage(altered.Pdf, 1).Text;
        Assert.Contains("Aster & Wheel", changed);
        Assert.Contains("Cedar Trail", changed);
        Assert.DoesNotContain("ALDER CYCLES", changed);
        Assert.DoesNotContain("Beech Sports", changed);
        var reset = await PrintedReport.RenderAsync(report, rows);
        Assert.Equal(first, PrintedReport.ReadPage(reset.Pdf, 1).Text);
    }

    [Fact]
    public async Task NativeIntervalAndTwoDiscreteNamesAllContributeToTheSelection()
    {
        var report = ControlTests.CreateRangeSample("Aster", "Beech", "Inclusive", "Inclusive", true, "Dune", "Elder");
        var names = new[] { "Aster", "Beech", "Cedar", "Dune", "Elder", "Fir" };
        var rows = JsonSerializer.SerializeToElement(names.Select((name, i) => new { CustomerID = i + 1, CustomerName = name }));
        var result = await PrintedReport.RenderAsync(report, rows);
        var intervals = Assert.Single(result.Ranges).Values;
        Assert.Equal([new("Aster", "Beech"), new("Dune", "Dune"), new("Elder", "Elder")], intervals);
        string text = PrintedReport.ReadPage(result.Pdf, 1).Text;
        foreach (string name in new[] { "Aster", "Beech", "Dune", "Elder" }) Assert.Contains(name, text);
        foreach (string name in new[] { "Cedar", "Fir" }) Assert.DoesNotContain(name, text);
    }

    [Fact]
    public async Task LiteralQuotesBracesAndAmpersandsRemainPartOfTheCustomerName()
    {
        const string quoted = "A \"North\" & {?City}";
        var file = ControlTests.CreateRangeSample(quoted, quoted, upperKind: "Inclusive", textRange: true);
        var rows = JsonSerializer.SerializeToElement(new[] { new { CustomerID = 1, CustomerName = quoted }, new { CustomerID = 2, CustomerName = "Zebra" } });
        var printed = await PrintedReport.RenderAsync(file, rows);
        Assert.Equal(new ParameterInterval(quoted, quoted), Assert.Single(printed.Ranges.Single().Values));
        var text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Contains(quoted, text);
        Assert.DoesNotContain("Zebra", text);
    }

    [Fact]
    public async Task OpenBoundAndEmptyStringProduceDifferentPrintedSelections()
    {
        var report = CreateSample();
        var input = JsonSerializer.Deserialize<JsonElement>("""
            [{"CustomerID":1,"CustomerName":"","CustomerCity":"EmptyMarker"},
             {"CustomerID":2,"CustomerName":"Beech","CustomerCity":"OrdinaryMarker"}]
            """);
        async Task<string> Page(string ends)
        {
            var edits = JsonSerializer.Deserialize<JsonElement>("""{"Customer interval":""" + ends + "}");
            var result = await PrintedReport.RenderAsync(report, input, edits);
            return PrintedReport.ReadPage(result.Pdf, 1).Text;
        }
        string point = await Page("""{"lower":"","upper":""}""");
        Assert.Contains("EmptyMarker", point);
        Assert.DoesNotContain("OrdinaryMarker", point);
        string unbounded = await Page("""{"lower":null,"upper":null}""");
        Assert.Contains("EmptyMarker", unbounded);
        Assert.Contains("OrdinaryMarker", unbounded);
    }

    [Theory]
    [InlineData("""{"lower":null,"upper":""}""", null, "")]
    [InlineData("""{"lower":"  ","upper":null}""", "  ", null)]
    [InlineData("""{"lower":"007","upper":"09"}""", "007", "09")]
    public void EmptyWhitespaceAndDigitStringsStayDistinctFromUnboundedEnds(string json, string? lower, string? upper)
    {
        var range = ParameterInterval.FromJson(Field, JsonSerializer.Deserialize<JsonElement>(json), true);
        Assert.Equal(lower, range.Lower);
        Assert.Equal(upper, range.Upper);
    }

    [Fact]
    public void NamesTheRangeAndItsConsumerIfAFunctionNeedsTheWholeArray()
    {
        var fields = new Dictionary<string, ParameterField> { ["Customer interval"] = Field };
        var ranges = new Dictionary<string, List<ParameterInterval>> { ["Customer interval"] = [new("A","B")] };
        var error = Assert.Throws<ArgumentException>(() => PrintParameters.Rewrite(
            """DisplaySelectedNames({?Customer interval},"Customers")""", fields, ranges));
        Assert.Contains("Customer interval", error.Message);
        Assert.Contains("DisplaySelectedNames", error.Message);
    }

    [Theory]
    [InlineData("""{"lower":"Zebra","upper":"Alder"}""")]
    [InlineData("""{"lower":7,"upper":"9"}""")]
    public void ReversedOrNumericStringBoundsAreRejected(string json)
    {
        Assert.Throws<ArgumentException>(() => ParameterInterval.FromJson(Field, JsonSerializer.Deserialize<JsonElement>(json), true));
    }
}
