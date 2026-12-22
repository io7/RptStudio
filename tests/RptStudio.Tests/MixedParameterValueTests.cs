using System.Text.Json;
using System.Text.Json.Nodes;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

// Ranges and single values together in one parameter, from the answer to the printed rows and the
// array that a custom function receives. The names are invented.
public sealed class MixedParameterValueTests
{
    private const string Range = """{"lower":"Bea","upper":"Cia"}""";
    private static readonly string[] People = ["Ada", "Bea", "Cia", "Dag", "Eva"];

    private const string Describe = """
        Function DescribeNames(items() As String Range) As String
            Dim i As Number
            Dim text As String
            For i = 1 To UBound(items)
                If IncludesLowerBound(items(i)) Then
                    text = text & "["
                Else
                    text = text & "("
                End If
                If HasLowerBound(items(i)) Then text = text & Minimum(items(i))
                text = text & "-"
                If HasUpperBound(items(i)) Then text = text & Maximum(items(i))
                If IncludesUpperBound(items(i)) Then
                    text = text & "]"
                Else
                    text = text & ")"
                End If
            Next i
            DescribeNames = text
        End Function
        """;

    private static ReportDocument Report(string type = "String", string kind = "DiscreteAndRange")
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        return ReportDocument.Open(doc.SetParameter(new("", "Create")
        {
            Definition = new() { Name = "Names", Type = type, AllowMultipleValues = true, ValueKind = kind }
        }));
    }

    private static ReportDocument Filter(ReportDocument doc, string kind, string formula)
    {
        if (kind == "Group selection") doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.name", "Ascending")));
        var slot = doc.Layout.Scripts.Single(s => s.Kind == kind);
        return ReportDocument.Open(doc.SetScript(new("", slot.Name, "Crystal", "Boolean", formula) { Kind = slot.Kind, Ordinal = slot.Ordinal }));
    }

    private static ReportDocument Select(ReportDocument doc, string formula) => Filter(doc, "Record selection", formula);

    private static async Task<(PrintedReport Print, string[] Rows)> Print(ReportDocument doc, string answers)
    {
        var data = new JsonObject
        {
            ["rows"] = new JsonArray(People.Select((name, i) => (JsonNode)new JsonObject
                { ["customer.name"] = name, ["customer.tier"] = "Tier", ["customer.credit_limit"] = i + 1 }).ToArray()),
            ["parameters"] = new JsonObject { ["Names"] = JsonNode.Parse(answers) }
        };
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(data));
        Assert.Empty(print.Warnings);
        // A detail row starts with its customer. The formula in the row repeats names from the answer.
        var lines = PrintedReport.ReadPage(print.Pdf, 1).Text.Split('\n', StringSplitOptions.TrimEntries);
        return (print, People.Where(name => lines.Any(line => line.StartsWith(name + " Tier", StringComparison.Ordinal))).ToArray());
    }

    [Theory]
    [InlineData("=", """[{"lower":"Bea","upper":"Cia"},"Ada","Eva"]""", "Ada,Bea,Cia,Eva", "[Bea-Cia][Ada-Ada][Eva-Eva]")]
    [InlineData("In", """[{"lower":"Bea","upper":"Cia"},"Ada","Eva"]""", "Ada,Bea,Cia,Eva", "[Bea-Cia][Ada-Ada][Eva-Eva]")]
    [InlineData("=", """["Eva",{"lower":"Bea","upper":"Cia","includeLower":false},"Ada"]""", "Ada,Cia,Eva", "[Eva-Eva](Bea-Cia][Ada-Ada]")]
    [InlineData("=", """[{"lower":"Cia","upper":null},"Ada"]""", "Ada,Cia,Dag,Eva", "[Cia-)[Ada-Ada]")]
    [InlineData("=", """[{"lower":"Bea","upper":"Cia"},"Bea","Ada"]""", "Ada,Bea,Cia", "[Bea-Cia][Bea-Bea][Ada-Ada]")]
    public async Task RangesAndSingleNamesSelectRowsAndReachACustomFunctionInOrder(string op, string answers, string rows, string described)
    {
        var doc = Report();
        doc = ReportDocument.Open(doc.SetScript(new("", "DescribeNames", "Basic", "Auto", Describe) { Kind = "Custom function" }));
        var field = doc.Layout.Scripts.Single(s => s.Name == "BasicHello");
        doc = ReportDocument.Open(doc.SetScript(new("", field.Name, "Basic", "String", "Formula = DescribeNames({?Names})")
            { Ordinal = field.Ordinal }));
        doc = Select(doc, "{customer.name} " + op + " {?Names}");

        var (print, printed) = await Print(doc, answers);
        Assert.Equal(rows.Split(','), printed);
        Assert.Contains(described, PrintedReport.ReadPage(print.Pdf, 1).Text);
        var preview = doc.PreviewRow("", """{"row":{"customer.name":"Ada","customer.tier":"Tier","customer.credit_limit":1},"parameters":{"Names":"""
            + answers + "}}");
        Assert.Contains(preview.Sections.SelectMany(s => s.Objects), o => o.Text == described);

        // Both print panels add and remove entries, and show a single value as one input.
        var prompt = Assert.Single(print.Ranges);
        Assert.True(prompt.Multiple);
        Assert.True(prompt.Discrete);
    }

    [Theory]
    [InlineData("Record selection")]
    [InlineData("Group selection")]
    public async Task EqualityAcceptsAListOfSingleNames(string kind)
    {
        var (_, printed) = await Print(Filter(Report(kind: "Discrete"), kind, "{customer.name} = {?Names}"), """["Ada","Eva"]""");
        Assert.Equal(["Ada", "Eva"], printed);
    }

    [Theory]
    [InlineData("Discrete", """["Ada","Eva"]""", "Bea,Cia,Dag")]
    [InlineData("Range", """[{"lower":"Bea","upper":"Cia"}]""", "Ada,Dag,Eva")]
    [InlineData("DiscreteAndRange", """[{"lower":"Bea","upper":"Cia"},"Ada"]""", "Dag,Eva")]
    public async Task NegatedMembershipAndEqualityExcludeTheSelection(string kind, string answers, string rows)
    {
        foreach (string where in new[] { "Record selection", "Group selection" })
        foreach (string op in new[] { "In", "=" })
        {
            var doc = Filter(Report(kind: kind), where, "Not ({customer.name} " + op + " {?Names})");
            var (_, printed) = await Print(doc, answers);
            Assert.Equal(rows.Split(','), printed);
        }
    }

    [Theory]
    [InlineData("Record selection", "Discrete", """["Ada","Eva"]""", "Ada,Eva")]
    [InlineData("Record selection", "Range", """[{"lower":"Bea","upper":"Cia"}]""", "Bea,Cia")]
    [InlineData("Record selection", "DiscreteAndRange", """[{"lower":"Bea","upper":"Cia"},"Ada"]""", "Ada,Bea,Cia")]
    [InlineData("Group selection", "Discrete", """["Ada","Eva"]""", "Ada,Eva")]
    [InlineData("Group selection", "DiscreteAndRange", """[{"lower":"Bea","upper":"Cia"},"Ada"]""", "Ada,Bea,Cia")]
    public async Task TheParameterCanBeWrittenFirst(string where, string kind, string answers, string rows)
    {
        var (_, printed) = await Print(Filter(Report(kind: kind), where, "{?Names} = {customer.name}"), answers);
        Assert.Equal(rows.Split(','), printed);
    }

    // `<>` against several values could mean "none of them" or "differs from any of them". A group
    // selection with a range parameter is rewritten before the interpreter and is not covered here.
    [Theory]
    [InlineData("Record selection", "Discrete", """["Ada","Eva"]""")]
    [InlineData("Record selection", "Range", """[{"lower":"Bea","upper":"Cia"}]""")]
    [InlineData("Record selection", "DiscreteAndRange", """[{"lower":"Bea","upper":"Cia"},"Ada"]""")]
    [InlineData("Group selection", "Discrete", """["Ada","Eva"]""")]
    [InlineData("Record selection", "Discrete", """["Ada","Eva"]""", "{?Names} <> {customer.name}")]
    [InlineData("Group selection", "Discrete", """["Ada","Eva"]""", "{?Names} <> {customer.name}")]
    public async Task InequalityWithSeveralValuesIsRefused(string where, string kind, string answers, string formula = "{customer.name} <> {?Names}")
    {
        var doc = Filter(Report(kind: kind), where, formula);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Print(doc, answers));
        Assert.Equal(where + " on row 1: <> with several values is not supported. Write Not ({field} In {?param}) instead.",
            error.Message);
    }

    [Theory]
    [InlineData("Discrete", "[1,4]", "Ada,Dag")]
    [InlineData("Range", """[{"lower":2,"upper":3},{"lower":5,"upper":null}]""", "Bea,Cia,Eva")]
    [InlineData("DiscreteAndRange", """[{"lower":2,"upper":4,"includeUpper":false},5]""", "Bea,Cia,Eva")]
    public async Task EqualityAcceptsNumberListsAndRanges(string kind, string answers, string rows)
    {
        var (_, printed) = await Print(Select(Report("Number", kind), "{customer.credit_limit} = {?Names}"), answers);
        Assert.Equal(rows.Split(','), printed);
    }

    [Theory]
    [InlineData("=")]
    [InlineData("In")]
    public async Task AMissingAnswerStopsThePrint(string op)
    {
        var doc = Select(Report(), "{customer.name} " + op + " {?Names}");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(doc.SaveDesign(new()),
            JsonSerializer.Deserialize<JsonElement>("""{"rows":[{"customer.name":"Ada"}]}""")));
        Assert.Equal("Missing parameter values. Supply 'Names'.", error.Message);
    }

    // The refusal comes when the comparison runs. A branch that no row reaches never runs it.
    [Theory]
    [InlineData("Record selection")]
    [InlineData("Group selection")]
    public async Task InequalityInABranchThatIsNotReachedDoesNotStopThePrint(string where)
    {
        var doc = ReportDocument.Open(Report(kind: "Discrete").SetParameter(new("", "Create")
        {
            Definition = new() { Name = "UseList", Type = "Boolean" }
        }));
        doc = Filter(doc, where, "If {?UseList} Then {customer.name} <> {?Names} Else True");
        var data = new JsonObject
        {
            ["rows"] = new JsonArray(People.Select(name => (JsonNode)new JsonObject
                { ["customer.name"] = name, ["customer.tier"] = "Tier", ["customer.credit_limit"] = 1 }).ToArray()),
            ["parameters"] = new JsonObject { ["Names"] = new JsonArray("Ada", "Eva"), ["UseList"] = false }
        };
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(data));
        string page = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.All(People, name => Assert.Contains(name + " Tier", page, StringComparison.Ordinal));
    }

    // A group on a DateTime field gives the selection midnight as well as any other time.
    [Theory]
    [InlineData(true, "Discrete", "=", """["2024-01-04T00:00:00","2024-01-05T00:00:00"]""")]
    [InlineData(true, "Discrete", "In", """["2024-01-04T00:00:00","2024-01-05T00:00:00"]""")]
    [InlineData(true, "Range", "=", """[{"lower":"2024-01-04T00:00:00","upper":"2024-01-04T00:00:00"},{"lower":"2024-01-04T12:00:00","upper":"2024-01-05T00:00:00"}]""")]
    [InlineData(true, "DiscreteAndRange", "In", """["2024-01-05T00:00:00",{"lower":"2024-01-03T12:00:00","upper":"2024-01-04T08:00:00"}]""")]
    [InlineData(false, "Discrete", "=", "\"2024-01-04T00:00:00\"")]
    public async Task AGroupAtMidnightIsComparedAsADateTime(bool multiple, string kind, string op, string answers)
    {
        const string stamp = "customer.since_date";
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TemporalStamps.rpt")));
        doc = ReportDocument.Open(doc.SetParameter(new("", "Create")
        {
            Definition = new() { Name = "Names", Type = "DateTime", AllowMultipleValues = multiple, ValueKind = kind }
        }));
        doc = ReportDocument.Open(doc.InsertGroup(new("", stamp, "Ascending") { Interval = "BySecond", SumField = "customer.customer_id" }));
        var slot = doc.Layout.Scripts.Single(s => s.Kind == "Group selection");
        doc = ReportDocument.Open(doc.SetScript(new("", slot.Name, "Crystal", "Boolean", "{" + stamp + "} " + op + " {?Names}")
            { Kind = slot.Kind, Ordinal = slot.Ordinal }));
        // Each customer number is a power of two, so a group's subtotal names its record.
        (int Id, string Stamp)[] stamps = [(1, "2024-01-04T00:00:00"), (2, "2024-01-04T09:00:00"), (4, "2024-01-05T00:00:00"), (8, "2024-01-06T00:00:00")];
        var data = new JsonObject
        {
            ["rows"] = new JsonArray(stamps.Select(s => (JsonNode)new JsonObject { ["customer.customer_id"] = s.Id, [stamp] = s.Stamp }).ToArray()),
            ["parameters"] = new JsonObject { ["Names"] = JsonNode.Parse(answers) }
        };
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(data));
        var subtotals = PrintedReport.ReadPage(print.Pdf, 1).Text.Split('\n', StringSplitOptions.TrimEntries)
            .Where(line => System.Text.RegularExpressions.Regex.IsMatch(line, @"^\d+([.,]00)?$")).Select(line => int.Parse(line.Split('.', ',')[0]));
        Assert.Equal(multiple ? [1, 4] : [1], subtotals);
    }

    // An entry without a bound would be a range that holds every value.
    [Theory]
    [InlineData("DiscreteAndRange", "[5,null]", NullEntry)]
    [InlineData("DiscreteAndRange", "[null]", NullEntry)]
    [InlineData("Range", "[null]", NullEntry)]
    [InlineData("Discrete", "[5,null]", NullEntry)]
    [InlineData("DiscreteAndRange", "[5,{}]", "Supply a lower or upper bound for 'Names'.")]
    [InlineData("DiscreteAndRange", """[5,{"lower":null,"upper":null}]""", OpenEntry)]
    [InlineData("DiscreteAndRange", """{"lower":null,"upper":null}""", OpenEntry)]
    [InlineData("Range", """[{"lower":null}]""", OpenEntry)]
    [InlineData("Range", """[{"lower":2,"upper":3},{"lower":null,"upper":null}]""", OpenEntry)]
    public async Task AnEmptyListEntryIsRefused(string kind, string answers, string message)
    {
        var doc = Select(Report("Number", kind), "{customer.credit_limit} = {?Names}");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Print(doc, answers));
        Assert.StartsWith(message, error.Message, StringComparison.Ordinal);
        var preview = Assert.Throws<ArgumentException>(() => doc.PreviewRow("",
            """{"row":{"customer.name":"Ada","customer.tier":"Tier","customer.credit_limit":1},"parameters":{"Names":""" + answers + "}}"));
        Assert.Contains("'Names'", preview.Message, StringComparison.Ordinal);
        var direct = Assert.Throws<ArgumentException>(() => doc.PreviewRow("", """{"customer.name":"Ada","customer.credit_limit":1,"?Names":""" + answers + "}"));
        Assert.Contains("'Names'", direct.Message, StringComparison.Ordinal);
    }

    private const string NullEntry = "'Names' cannot take null as an entry in its list.";
    private const string OpenEntry = "A range for 'Names' needs a lower or upper bound.";

    [Theory]
    [InlineData("L", true)]
    [InlineData("ECHO", true)]
    [InlineData("Z", false)]
    public async Task ASelectionSavedInTheFileFiltersByItsRangeAndItsSingleValue(string name, bool selected)
    {
        // The file stores the range K to N and the single value ECHO.
        var doc = Select(ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "MixedValuePrompt.rpt"))),
            "\"" + name + "\" = {?Pick}");
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.Deserialize<JsonElement>("""{"rows":[{}]}"""));
        Assert.Empty(print.Warnings);
        Assert.Equal(selected, PrintedReport.ReadPage(print.Pdf, 1).Text.Contains("CYES", StringComparison.Ordinal));
        var prompt = Assert.Single(print.Ranges);
        Assert.Equal([new ParameterInterval("K", "N"), new ParameterInterval("ECHO", "ECHO")], prompt.Values);
        Assert.True(prompt.Multiple);
        Assert.True(prompt.Discrete);
    }
}
