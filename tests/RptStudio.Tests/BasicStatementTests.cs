using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class BasicStatementTests
{
    [Theory]
    [InlineData("Formula = \"a_b\" & _  \r\n \"c\"", "a_bc")]
    [InlineData("Formula = ToText(3 + _\r\n 4 * _\r\n 2, 0)", "11")]
    [InlineData("Dim my_name As Number : my_name = 4\nFormula = CStr((my_name = 7)) & \"/\" & ToText(my_name, 0)", "False/4")]
    [InlineData("Dim x As Number : x=3\nIf ((x=4) _\n Or (x=3)) _\n Then Formula=\"yes\" Else Formula=\"no\"", "yes")]
    [InlineData("Dim n As Number : n=0\nIf True Then If False Then n=1 Else n=2 : n=n+3 Else n=10\nFormula=ToText(n,0)", "5")]
    [InlineData("Dim n As Number : n=0\nIf False Then n=2 : n=n+9\nFormula=ToText(n,0)", "0")]
    [InlineData("Formula=\"ok\" : Rem ignore _\r\nFormula=\"wrong\"", "ok")]
    public void BasicStatementsReturnTheSapValue(string source, string expected)
    {
        var formula = new ReportFormula(source, true);
        var check = FormulaEngine.CheckFormulas([formula], new Dictionary<string, int>())[0];
        Assert.Null(check.Error);
        var answer = FormulaEngine.Evaluate(JsonSerializer.SerializeToElement(new { }), new Dictionary<string, ReportFormula>(), [new("v", formula)])["v"];
        Assert.Null(answer.Error);
        Assert.Equal(expected, answer.Value.GetString());
    }

    [Theory]
    [InlineData("Formula=2 +_\r\n 4")]
    [InlineData("Formula=2 + _ 'comment\r\n 4")]
    [InlineData("Formula=2 _")]
    [InlineData("Formula=\"line _\r\ncontinued\"")]
    [InlineData("Formula=1 Rem continued _\n Formula=2")]
    [InlineData("Formula=1 // ignored")]
    [InlineData("Formula=1; Formula=2")]
    [InlineData("Select Case 2\nCase 2 : Formula=\"two\"\nEnd Select")]
    public void WorkshopRejectsInvalidBasicStatements(string source)
    {
        Assert.NotNull(FormulaEngine.CheckFormulas([new(source, true)], new Dictionary<string, int>())[0].Error);
    }

    [Fact]
    public void ContinuedCommentsHideReferencesAndCallsFromTheWorkshop()
    {
        var formula = new ReportFormula("Formula=\"kept\" ' _\r\n\"unmatched quote & {@Ghost} _\r\nHidden({?Ghost})\r\nFormula = {live}", true);
        var check = FormulaEngine.CheckFormulas([formula], new Dictionary<string, int> { ["live"] = 7 })[0];
        Assert.Null(check.Error);
        Assert.Equal("live", Assert.Single(check.References).Name);
        Assert.DoesNotContain("hidden", check.Calls);
        Assert.DoesNotContain("_", check.Identifiers);
    }

    [Fact]
    public void DiagnosticUsesTheAuthoredLineAndCharacterAfterGroupedEqualities()
    {
        var formula = new ReportFormula("Dim n As Number\nn=2\nFormula=CStr((n=2)) & _\r\n    (2 + )", true);
        var check = FormulaEngine.CheckFormulas([formula], new Dictionary<string, int>())[0];
        Assert.StartsWith("Line 4, column 10:", check.Error);
    }

    [Fact]
    public async Task ArrayEditReopensWithTheSameValueInTheWorkshopAndPrintPreview()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        var field = doc.Layout.Scripts.Single(s => s.Name == "BasicHello");
        const string source = "Dim a() As Number\r\na = Array(5,6,7)\r\na(-2) = 40\r\nReDim Preserve a(4)\r\nFormula = \"Array\" & ToText(a(2) + UBound(a),0)";
        var change = new ScriptChange("", field.Name, "Basic", "String", source) { Ordinal = field.Ordinal };
        Assert.Equal("Formula checked.", doc.CheckScript(change));
        var saved = doc.SetScript(change);
        var reopened = ReportDocument.Open(saved);
        Assert.Equal(source, reopened.Layout.Scripts.Single(s => s.Name == field.Name).Text);
        const string row = """{"customer.name":"Example","customer.tier":"A","customer.credit_limit":1}""";
        Assert.Contains(reopened.PreviewRow("", row).Sections.SelectMany(s => s.Objects), o => o.Text == "Array44");
        using var rows = JsonDocument.Parse("[" + row + "]");
        var print = await PrintedReport.RenderAsync(saved, rows.RootElement);
        Assert.Empty(print.Warnings);
        Assert.Contains("Array44", PrintedReport.ReadPage(print.Pdf, 1).Text);
    }

    [Fact]
    public async Task CrystalFieldReadsTheSharedArrayWrittenByBasicOnEachPrintedRecord()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        var writer = doc.Layout.Scripts.Single(s => s.Name == "BasicHello");
        const string basic = "WhilePrintingRecords\r\nShared hits(2) As Number\r\nhits(1)=hits(1)+1\r\nFormula=\"Write\" & ToText(hits(1),0)";
        doc = ReportDocument.Open(doc.SetScript(new("", writer.Name, "Basic", "String", basic) { Ordinal = writer.Ordinal }));
        var reader = doc.Layout.Scripts.Single(s => s.Name == "BasicTierLabel");
        const string crystal = """WhilePrintingRecords; Shared NumberVar Array hits; "Read" & ToText(hits[1],0)""";
        var saved = doc.SetScript(new("", reader.Name, "Crystal", "String", crystal) { Ordinal = reader.Ordinal });
        var rows = JsonSerializer.SerializeToElement(Enumerable.Range(1, 4).Select(i => new Dictionary<string, object>
            { ["customer.name"] = $"Row{i}", ["customer.tier"] = "B", ["customer.credit_limit"] = i }));
        var print = await PrintedReport.RenderAsync(saved, rows);
        Assert.Empty(print.Warnings);
        var text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Equal(["Write1","Read1","Write2","Read2","Write3","Read3","Write4","Read4"],
            System.Text.RegularExpressions.Regex.Matches(text, @"(?:Write|Read)\d+").Select(m => m.Value));
    }

    [Theory]
    [InlineData("{customer.name}[1] = \"E\"", true)]
    [InlineData("{customer.name}[1 to 3] = \"Exa\"", false)]
    [InlineData("""Local StringVar Array parts := Split({customer.name}, " "); parts[1][1] = "E" """, true)]
    [InlineData("""{customer.name}[-1 to -3] = "ple" """, false)]
    [InlineData("""{customer.name}[UpTo_ 2] = "E" """, true)]
    public async Task CrystalStringSubscriptsSelectTheMatchingRecords(string source, bool includesEast)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.tier", "Ascending")));
        var slot = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        var report = doc.SetScript(new("", slot.Name, "Crystal", "Boolean", source) { Ordinal = slot.Ordinal, Kind = slot.Kind });
        var rows = JsonSerializer.SerializeToElement(new[] { "Example", "Another", "East" }
            .Select(name => new { name, tier = "A", credit_limit = 1 }));
        var print = await PrintedReport.RenderAsync(report, rows);
        Assert.Empty(print.Warnings);
        var text = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Contains("Example", text);
        Assert.Equal(includesEast, text.Contains("East", StringComparison.Ordinal));
        Assert.DoesNotContain("Another", text);
    }

    [Fact]
    public async Task BadRecordSubscriptReportsTheRowAndPreservesGenuineNulls()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.tier", "Ascending")));
        var slot = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        const string source = """{customer.name}[Len({customer.name}) - 4] = "a" """;
        var saved = doc.SetScript(new("", slot.Name, "Crystal", "Boolean", source) { Ordinal = slot.Ordinal, Kind = slot.Kind });
        var rows = new[] { (string?)null, "Example", "East" }
            .Select(name => new { name, tier = "A", credit_limit = 1 }).ToArray();
        var valid = await PrintedReport.RenderAsync(saved, JsonSerializer.SerializeToElement(rows.Take(2)));
        Assert.Empty(valid.Warnings);
        Assert.Contains("Example", PrintedReport.ReadPage(valid.Pdf, 1).Text);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(saved, JsonSerializer.SerializeToElement(rows)));
        Assert.Contains("Record selection on row 3", error.Message);
        Assert.Contains("A subscript must be between 1 and the length of the string.", error.Message);
    }

    [Theory]
    [InlineData("Not ({customer.name}[1] = \"E\")", "MarkBeta")]
    [InlineData("Not (If {customer.name}[1] = \"E\" Then True Else False)", "MarkBeta")]
    [InlineData("IsNull({customer.name}) Or Not ({customer.name}[1] = \"E\")", "MarkBeta,MarkMissing")]
    [InlineData("Not (\"ABCDE\"[1 to Len({customer.tier})] = \"ZZ\")", "MarkBeta,MarkEagle,MarkMissing")]
    [InlineData("\"ABCDE\"[Len({customer.tier}) to 4] = \"ABCD\"", "")]
    public async Task ASubscriptFilterHandlesDatabaseNullsInExpressionOrder(string condition, string included)
    {
        var source = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        var doc = ReportDocument.Open(source.InsertGroup(new("", "customer.tier", "Ascending")));
        var field = doc.Layout.Scripts.Single(s => s.Name == "BasicHello");
        doc = ReportDocument.Open(doc.SetScript(new("", field.Name, "Crystal", "String", "\"Mark\" & {customer.account_code}") { Ordinal = field.Ordinal }));
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        var bytes = doc.SetScript(new("", selection.Name, "Crystal", "Boolean", condition) { Ordinal = selection.Ordinal, Kind = selection.Kind });
        var result = await PrintedReport.RenderAsync(bytes, SubscriptRows());
        Assert.Empty(result.Warnings);
        var text = PrintedReport.ReadPage(result.Pdf, 1).Text;
        var names = System.Text.RegularExpressions.Regex.Matches(text, @"Mark\w+").Select(m => m.Value).Order(StringComparer.Ordinal);
        Assert.Equal(included, string.Join(",", names));
    }

    [Theory]
    [InlineData("Crystal", """CStr(Not ({customer.name}[1] = "E"))""", "MarkMissing", "MarkBetaTrue")]
    [InlineData("Basic", """CStr(Not ({customer.name}(1) = "E"))""", "MarkMissing", "MarkBetaTrue")]
    [InlineData("Crystal", "\"ABCDE\"[1 to Len({customer.tier})]", "MarkBound", "MarkBetaABC")]
    [InlineData("Basic", "\"ABCDE\"(1 To Len({customer.tier}))", "MarkBound", "MarkBetaABC")]
    public async Task APrintedFormulaWithANullSubscriptOperandProducesNoCaption(string syntax, string expression, string absent, string present)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        var field = doc.Layout.Scripts.Single(s => s.Name == "BasicHello");
        string source = (syntax == "Basic" ? "Formula = " : "") + "\"Mark\" & {customer.account_code} & " + expression;
        var bytes = doc.SetScript(new("", field.Name, syntax, "String", source) { Ordinal = field.Ordinal });
        var result = await PrintedReport.RenderAsync(bytes, SubscriptRows());
        Assert.Empty(result.Warnings);
        string text = PrintedReport.ReadPage(result.Pdf, 1).Text;
        Assert.Contains(present, text);
        Assert.DoesNotContain(absent, text);
    }

    private static JsonElement SubscriptRows() => JsonSerializer.SerializeToElement(new[] {
        new { name = (string?)"Eagle", account_code = "Eagle", tier = (string?)"TT", credit_limit = 1 },
        new { name = (string?)"Beta", account_code = "Beta", tier = (string?)"TTT", credit_limit = 1 },
        new { name = (string?)null, account_code = "Missing", tier = (string?)"TT", credit_limit = 1 },
        new { name = (string?)"East", account_code = "Bound", tier = (string?)null, credit_limit = 1 }
    });

    [Theory]
    [InlineData("Basic", "Formula=\"Token\" & {customer.name}(-1)", "Tokene")]
    [InlineData("Crystal", """Local StringVar Array p := Split({customer.name}, " "); "Token" & p[1][1 to 2]""", "TokenEx")]
    [InlineData("Basic", "Dim a() As String\na=Array(\"A\",\"B\",\"C\")\nFormula=\"Token\" & Join(a(-1 To -2),\"\")", "TokenBC")]
    [InlineData("Crystal", """Local StringVar Array a := ["A", "B", "C"]; a[2] := (a[1] := "Z"); Join(a,",")""", "Z,Z,C")]
    public async Task SubscriptedFieldReopensAndPrintsTheWorkshopValue(string syntax, string source, string expected)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        var field = doc.Layout.Scripts.Single(f => f.Name == "BasicHello");
        source = source.ReplaceLineEndings("\r\n");
        var change = new ScriptChange("", field.Name, syntax, "String", source) { Ordinal = field.Ordinal };
        Assert.Equal("Formula checked.", doc.CheckScript(change));
        var bytes = doc.SetScript(change);
        var reopened = ReportDocument.Open(bytes);
        Assert.Equal(source, reopened.Layout.Scripts.Single(f => f.Name == field.Name).Text);
        const string data = """{"customer.name":"Example","customer.tier":"A","customer.credit_limit":1}""";
        Assert.Contains(reopened.PreviewRow("", data).Sections.SelectMany(s => s.Objects), o => o.Text == expected);
        using var rows = JsonDocument.Parse("[" + data + "]");
        var result = await PrintedReport.RenderAsync(bytes, rows.RootElement);
        Assert.Empty(result.Warnings);
        Assert.Contains(expected, PrintedReport.ReadPage(result.Pdf, 1).Text);
    }

    [Fact]
    public void BasicArrayReadChecksItsSubscriptInTheWorkshop()
    {
        var formula = new ReportFormula("Dim a(3) As Number\nFormula=a(\"x\")", true);
        Assert.Equal("A number is required here.", FormulaEngine.CheckFormulas([formula])[0].Error);
    }

    [Fact]
    public async Task ContinuedCustomFunctionPersistsAndPrintsFromACrystalCaller()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt")));
        string source = string.Join("\r\n",
            "Function DispatchLabel(value As Number, _", "    cutoff As Number) As String",
            "Dim band As String", "If ((value = cutoff) Or _", "    (value = 0)) Then",
            "    band = \"review\"", "Else", "    band = \"release\"", "End If",
            "DispatchLabel = band & \"/\" & _", "    ToText(value,0)", "End Function");
        doc = ReportDocument.Open(doc.SetScript(new("", "DispatchLabel", "Basic", "Auto", source) { Kind = "Custom function" }));
        var field = doc.Layout.Scripts.Single(s => s.Name == "BasicHello");
        var bytes = doc.SetScript(new("", field.Name, "Crystal", "String", "DispatchLabel(4,4) + \" | \" + DispatchLabel(7,4)") { Ordinal = field.Ordinal });
        doc = ReportDocument.Open(bytes);
        Assert.Equal(source, doc.Layout.Scripts.Single(s => s.Name == "DispatchLabel").Text);
        const string row = """{"customer.name":"Example","customer.tier":"Strategic","customer.credit_limit":1}""";
        const string expected = "review/4 | release/7";
        Assert.Contains(doc.PreviewRow("", row).Sections.SelectMany(s => s.Objects), o => o.Text == expected);
        using var rows = JsonDocument.Parse("[" + row + "]");
        var print = await PrintedReport.RenderAsync(bytes, rows.RootElement);
        Assert.Empty(print.Warnings);
        Assert.Contains(expected, PrintedReport.ReadPage(print.Pdf, 1).Text);
    }
}
