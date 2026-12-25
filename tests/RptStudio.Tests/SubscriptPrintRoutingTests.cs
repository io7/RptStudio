using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class SubscriptPrintRoutingTests
{
    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    private static byte[] ChangePlacedFormula(byte[] report, string scope, string name, string syntax, string source)
    {
        var doc = ReportDocument.Open(report);
        var layout = scope.Length == 0 ? doc.Layout : doc.Layout.Subreports.Single().Layout;
        var slot = layout.Scripts.Single(s => s.Name == name);
        return doc.SetScript(new(scope, name, syntax, "String", source) { Ordinal = slot.Ordinal });
    }

    [Theory]
    [InlineData("Crystal", "StringVar Array a := [\"A\",\"B\"]; a[2] := \"Z\"; \"Value\" & Join(a,\"\")", "ValueAZ")]
    [InlineData("Crystal", "Global StringVar Array a := [\"A\",\"B\"]; a[2] := \"Z\"; \"Value\" & Join(a,\"\")", "ValueAZ")]
    [InlineData("Crystal", "StringVar Array a := [\"A\",\"B\"]; a[2] := (a[1] := \"Z\"); \"Value\" & Join(a,\"\")", "ValueZZ")]
    [InlineData("Basic", "Global a(2) As String\na(1)=\"A\"\na(2)=\"Z\"\nFormula=\"Value\" & a(1) & a(2)", "ValueAZ")]
    public async Task PlacedGlobalArrayAssignmentsPrintTheirResult(string syntax, string source, string expected)
    {
        var report = ChangePlacedFormula(Fixture("BasicSyntax.rpt"), "", "BasicHello", syntax, source);
        using var data = JsonDocument.Parse("""[{"customer.name":"A","customer.tier":"A"}]""");
        var printed = await PrintedReport.RenderAsync(report, data.RootElement);
        Assert.Empty(printed.Warnings);
        Assert.Contains(expected, PrintedReport.ReadPage(printed.Pdf, 1).Text);
    }

    [Theory]
    [InlineData("Crystal", "Global", false, "Read", "Read")]
    [InlineData("Crystal", "Global", true, "ReadAA", "ReadABB")]
    [InlineData("Basic", "Global", false, "Read", "Read")]
    [InlineData("Basic", "Global", true, "ReadAA", "ReadABB")]
    [InlineData("Crystal", "Shared", false, "ReadA", "ReadAB")]
    public async Task ArrayReadersRunInTheirScopesEvaluationPhase(string syntax, string scope, bool readsRow, string first, string second)
    {
        string writer = syntax == "Basic" ? "Global a(1) As String\na(1) = a(1) & {customer.name}\nFormula = \"Write\" & a(1)"
            : scope + " StringVar Array a; a := [Join(a,\"\") & {customer.name}]; \"Write\" & a[1]";
        string reader = syntax == "Basic" ? "Global a(1) As String\nFormula = \"Read\" & a(1)" : scope + " StringVar Array a; \"Read\" & Join(a,\"\")";
        if (readsRow) reader += " & {customer.name}";
        var report = ChangePlacedFormula(Fixture("BasicSyntax.rpt"), "", "BasicHello", syntax, writer);
        report = ChangePlacedFormula(report, "", "BasicTierLabel", syntax, reader);
        using var data = JsonDocument.Parse("""[{"customer.name":"A","customer.tier":"A"},{"customer.name":"B","customer.tier":"A"}]""");
        var printed = await PrintedReport.RenderAsync(report, data.RootElement);
        Assert.Empty(printed.Warnings);
        var values = Regex.Matches(PrintedReport.ReadPage(printed.Pdf, 1).Text, @"(?:Write|Read)[A-Z]*").Select(m => m.Value);
        Assert.Equal(["WriteA", first, "WriteAB", second], values);
    }

    [Theory]
    [InlineData("Global", "Child11", "Child1112", "Child21", "EndX")]
    [InlineData("Shared", "ChildX11", "ChildX1112", "ChildX111221", "EndX111221")]
    public async Task GlobalArraysBelongToEachLinkedChildAndSharedArraysCrossReports(string scope, string first, string next, string last, string final)
    {
        var report = ChangePlacedFormula(Fixture("SharedInvoices.rpt"), "", "SharedInit", "Crystal", scope + " StringVar Array a := [\"X\"]; \"Init\" & a[1]");
        report = ChangePlacedFormula(report, "/1", "SharedAccumulate", "Crystal", scope + " StringVar Array a; a := [Join(a,\"\") & ToText({invoice.invoice_id},0,\"\")]; \"Child\" & a[1]");
        report = ChangePlacedFormula(report, "", "SharedRead", "Crystal", scope + " StringVar Array a; \"End\" & Join(a,\"\")");
        using var rows = JsonDocument.Parse(Fixture("SharedInvoices.json"));
        var printed = await PrintedReport.RenderAsync(report, rows.RootElement);
        Assert.Empty(printed.Warnings);
        var values = Regex.Matches(PrintedReport.ReadPage(printed.Pdf, 1).Text, @"(?:Init|Child|End)[X0-9]*").Select(m => m.Value);
        Assert.Equal(["InitX", first, next, last, final], values);
    }

    [Fact]
    public async Task PlacedSubscriptUsesTheValueOfAnUnplacedGlobalFormula()
    {
        var doc = ReportDocument.Open(Fixture("BasicSyntax.rpt"));
        byte[] report = doc.SetScript(new("", "Word", "Crystal", "String", """StringVar Array a := ["A","Z"]; Join(a,"")"""));
        report = ChangePlacedFormula(report, "", "BasicHello", "Crystal", "\"Write\" & {@Word}[-1]");
        using var data = JsonDocument.Parse("""[{"customer.name":"A","customer.tier":"A"},{"customer.name":"B","customer.tier":"A"}]""");
        var printed = await PrintedReport.RenderAsync(report, data.RootElement);
        Assert.Empty(printed.Warnings);
        Assert.Equal(2, Regex.Matches(PrintedReport.ReadPage(printed.Pdf, 1).Text, "WriteZ").Count);
    }

    [Fact]
    public async Task EmptyReportPrintsItsConstantGlobalArrayInTheHeadingAndFooter()
    {
        var report = ChangePlacedFormula(Fixture("SharedInvoices.rpt"), "", "SharedInit", "Crystal", """StringVar Array a := ["X"]; "Init" & a[1]""");
        report = ChangePlacedFormula(report, "", "SharedRead", "Crystal", """Global StringVar Array a; "End" & Join(a,"")""");
        using var rows = JsonDocument.Parse("""{"rows":[],"subreports":{"/1":[]}}""");
        var printed = await PrintedReport.RenderAsync(report, rows.RootElement);
        Assert.Empty(printed.Warnings);
        var values = Regex.Matches(PrintedReport.ReadPage(printed.Pdf, 1).Text, @"(?:Init|End)[X0-9]*").Select(m => m.Value);
        Assert.Equal(["InitX", "EndX"], values);
    }

    [Theory]
    [InlineData("Crystal", "\"Key\" & {@LinkedAlias}[1 to 2]", "Key1x", "Key2x")]
    [InlineData("Crystal", "\"Key\" & {@LinkedAlias}[-2]", "Key1", "Key2")]
    [InlineData("Basic", "Formula = \"Key\" & {@LinkedAlias}(1)", "Key1", "Key2")]
    public async Task NestedFormulaSlicesUseTheCurrentLinkedCustomer(string dialect, string formula, string first, string second)
    {
        var doc = ReportDocument.Open(Fixture("SharedInvoices.rpt"));
        doc = ReportDocument.Open(doc.SetScript(new("/1", "LinkedKey", "Crystal", "String", """ToText({?Pm-customer.customer_id}, 0, "") & "x" """)));
        doc = ReportDocument.Open(doc.SetScript(new("/1", "LinkedAlias", "Crystal", "String", "{@LinkedKey}")));
        var placed = doc.Layout.Subreports.Single().Layout.Scripts.Single(s => s.Name == "SharedAccumulate");
        byte[] saved = doc.SetScript(new("/1", placed.Name, dialect, "String", formula) { Ordinal = placed.Ordinal });
        using var rows = JsonDocument.Parse(Fixture("SharedInvoices.json"));
        var result = await PrintedReport.RenderAsync(saved, rows.RootElement);
        Assert.Empty(result.Warnings);
        var text = PrintedReport.ReadPage(result.Pdf, 1).Text;
        Assert.Equal([first, first, second], Regex.Matches(text, @"Key\w+").Select(m => m.Value));
    }

    private static byte[] Selection(bool named, string source)
    {
        var doc = ReportDocument.Open(Fixture("BasicSyntax.rpt"));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.tier", "Ascending")));
        if (named)
        {
            doc = ReportDocument.Open(doc.SetScript(new("", "ChooseRow", "Crystal", "Boolean", source)));
            doc = ReportDocument.Open(doc.SetScript(new("", "Chosen", "Crystal", "Boolean", "{@ChooseRow}")));
            source = "{@Chosen}";
        }
        var slot = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        return doc.SetScript(new("", slot.Name, "Crystal", "Boolean", source) { Ordinal = slot.Ordinal, Kind = slot.Kind });
    }

    [Theory]
    [InlineData("Basic", "Formula = \"Token\" & {customer.name}(-1)")]
    [InlineData("Crystal", "\"Token\" & {customer.name}[-1]")]
    public async Task PlacedSubscriptTreatsAnOmittedDeclaredFieldAsDatabaseNull(string dialect, string source)
    {
        var report = ChangePlacedFormula(Fixture("BasicSyntax.rpt"), "", "BasicHello", dialect, source);
        using var rows = JsonDocument.Parse("""
            [{"tier":"A"},{"customer.name":null,"tier":"A"},{"name":"Example","tier":"A"}]
            """);
        var result = await PrintedReport.RenderAsync(report, rows.RootElement);
        Assert.Empty(result.Warnings);
        Assert.Equal(["Tokene"], Regex.Matches(PrintedReport.ReadPage(result.Pdf, 1).Text, @"Token\w*").Select(m => m.Value));
    }

    [Theory]
    [InlineData("Basic", "Formula = \"Token\" & {customer.name}(Len({customer.name}) - 4)")]
    [InlineData("Crystal", "\"Token\" & {customer.name}[Len({customer.name}) - 4]")]
    public async Task PlacedSubscriptReportsItsFailingOriginalRecordOnlyWhenSelected(string dialect, string source)
    {
        var report = ChangePlacedFormula(Fixture("BasicSyntax.rpt"), "", "BasicHello", dialect, source);
        using var rows = JsonDocument.Parse("""[{"name":"Example","tier":"A"},{"name":"East","tier":"A"}]""");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(report, rows.RootElement));
        Assert.Equal("@BasicHello on row 2: A subscript must be between 1 and the length of the string.", error.Message);

        var doc = ReportDocument.Open(report);
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        report = doc.SetScript(new("", selection.Name, "Crystal", "Boolean", """{customer.name} <> "East" """)
            { Ordinal = selection.Ordinal, Kind = selection.Kind });
        var result = await PrintedReport.RenderAsync(report, rows.RootElement);
        Assert.Empty(result.Warnings);
        Assert.Equal(["Tokena"], Regex.Matches(PrintedReport.ReadPage(result.Pdf, 1).Text, @"Token\w*").Select(m => m.Value));
    }

    [Theory]
    [InlineData("Basic", "Formula = {customer.name}(0)")]
    [InlineData("Crystal", "{customer.name}[0]")]
    public async Task UnreferencedSubscriptDoesNotStopPrinting(string dialect, string source)
    {
        var doc = ReportDocument.Open(ChangePlacedFormula(Fixture("BasicSyntax.rpt"), "", "BasicHello", "Crystal", "\"TokenOK\""));
        var report = doc.SetScript(new("", "Unused", dialect, "String", source));
        using var rows = JsonDocument.Parse("""[{"name":"Example","tier":"A"}]""");
        var result = await PrintedReport.RenderAsync(report, rows.RootElement);
        Assert.Empty(result.Warnings);
        Assert.Contains("TokenOK", PrintedReport.ReadPage(result.Pdf, 1).Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JoinedTablesKeepTheirOwnFieldsForSelectionAndPlacedSubscripts(bool explicitNull)
    {
        var doc = ReportDocument.Open(Fixture("SummaryFunctions.rpt"));
        doc = ReportDocument.Open(doc.SetScript(new("", "JoinedToken", "Basic", "String",
            """Formula = "Token" & {shipment.currency_code}(1) & {shipment_mode.name}(1)""")));
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        doc = ReportDocument.Open(doc.SetScript(new("", selection.Name, "Crystal", "Boolean",
            """{shipment_mode.code}[1] = "R" And {shipment.currency_code}[1] = "U" """)
            { Ordinal = selection.Ordinal, Kind = selection.Kind }));
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var report = doc.InsertControl(new("", details, "Field", "TokenField", new(7000, 0, 2100, 200))
            { BindingKind = "Formula", Binding = "@JoinedToken" });
        var data = JsonNode.Parse("""
            {"tables":{"shipment":[{"shipment_id":101,"mode_id":1,"currency_code":"USD","carrier_id":null,"freight_cost":null,"weight_kg":null},
                                   {"shipment_id":102,"mode_id":2,"currency_code":"USD"},
                                   {"shipment_id":103,"mode_id":1,"currency_code":"EUR"},{"shipment_id":104,"mode_id":3,"currency_code":"USD"}],
                       "shipment_mode":[{"mode_id":1,"name":"Train","code":"Rail"},{"mode_id":2,"code":"Road"},{"mode_id":3,"name":"Air","code":"Air"}]}}
            """)!;
        if (explicitNull) data["tables"]!["shipment_mode"]![1]!["name"] = null;
        var result = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(data));
        Assert.Empty(result.Warnings);
        var text = PrintedReport.ReadPage(result.Pdf, 1).Text;
        Assert.Equal(["TokenUT"], Regex.Matches(text, @"Token\w*").Select(m => m.Value));
        Assert.Matches(@"\b101\b", text);
        Assert.Matches(@"\b102\b", text);
        Assert.DoesNotMatch(@"\b10[34]\b", text);
    }

    [Fact]
    public async Task LinkedChildReportsOnlyErrorsFromRowsKeptByItsParent()
    {
        var report = ChangePlacedFormula(Fixture("SharedInvoices.rpt"), "/1", "SharedAccumulate", "Crystal",
            """If {invoice.invoice_id} >= 80 Then "Token"[{invoice.invoice_id}-{invoice.invoice_id}] Else "TokenOK" """);
        var data = JsonNode.Parse(Fixture("SharedInvoices.json"))!;
        var printed = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(data));
        Assert.Empty(printed.Warnings);
        Assert.Equal(3, Regex.Matches(PrintedReport.ReadPage(printed.Pdf, 1).Text, "TokenOK").Count);

        data["subreports"]!["/1"]![3]!["invoice.customer_id"] = 1;
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(data)));
        Assert.Equal("Subreport InvoiceAccSub: @SharedAccumulate on row 4: A subscript must be between 1 and the length of the string.", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObjectSuppressionRunsAfterThePlacedFormula(bool conditional)
    {
        var doc = ReportDocument.Open(ChangePlacedFormula(Fixture("BasicSyntax.rpt"), "", "BasicHello", "Crystal",
            """ "Token" & {customer.name}[Len({customer.name}) - 4] """));
        var site = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetBasicHello");
        var property = conditional ? new PropertyEdit("Suppress", Formula: """{customer.name} = "East" """, Syntax: "Crystal")
            : new PropertyEdit("Suppress", "true");
        var report = doc.SetObjectFormat(new(new("", site.FormatIndex!.Value), [property]));
        using var rows = JsonDocument.Parse("""[{"name":"Example","tier":"A"},{"name":"East","tier":"A"}]""");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(report, rows.RootElement));
        Assert.Equal("@BasicHello on row 2: A subscript must be between 1 and the length of the string.", error.Message);

        doc = ReportDocument.Open(report);
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        report = doc.SetScript(new("", selection.Name, "Crystal", "Boolean", """{customer.name} <> "East" """)
            { Kind = selection.Kind, Ordinal = selection.Ordinal });
        var printed = await PrintedReport.RenderAsync(report, rows.RootElement);
        Assert.Empty(printed.Warnings);
        Assert.Equal(conditional, PrintedReport.ReadPage(printed.Pdf, 1).Text.Contains("Tokena", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Report header", true)]
    [InlineData("Page header", true)]
    [InlineData("Report footer", false)]
    [InlineData("Page footer", false)]
    public async Task AnInvalidSubscriptStopsOnlyTheRecordUsedByTheBand(string band, bool usesFirst)
    {
        var doc = ReportDocument.Open(Fixture("BasicSyntax.rpt"));
        doc = ReportDocument.Open(doc.SetScript(new("", "BandToken", "Crystal", "String",
            """ "Token" & {customer.name}[Len({customer.name}) - 4] """)));
        int section = doc.Layout.Sections.ToList().FindIndex(s => s.Name == band);
        var report = doc.InsertControl(new("", section, "Field", "TokenField", new(0, 0, 2000, 200))
            { BindingKind = "Formula", Binding = "@BandToken" });
        var rows = new[] { new { name = "Example", tier = "A" }, new { name = "East", tier = "A" } };
        if (!usesFirst) Array.Reverse(rows);
        var printed = await PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(rows));
        Assert.Empty(printed.Warnings);
        Assert.Contains("Tokena", PrintedReport.ReadPage(printed.Pdf, 1).Text);

        Array.Reverse(rows);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(report, JsonSerializer.SerializeToElement(rows)));
        Assert.Equal($"@BandToken on row {(usesFirst ? 1 : 2)}: A subscript must be between 1 and the length of the string.", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SparseAndExplicitNullFieldsHaveTheSameSelectionResult(bool named)
    {
        byte[] report = Selection(named, """{customer.name}[1] = "E" """);
        using var data = JsonDocument.Parse("""
            [{"tier":"A","account_code":"Missing"},{"name":null,"tier":"A","account_code":"Explicit"},
             {"customer.name":"Example","tier":"A","account_code":"FirstMatch"},{"name":"East","tier":"A","account_code":"NextMatch"}]
            """);
        var result = await PrintedReport.RenderAsync(report, data.RootElement);
        Assert.Empty(result.Warnings);
        var text = PrintedReport.ReadPage(result.Pdf, 1).Text;
        Assert.Contains("FirstMatch", text);
        Assert.Contains("NextMatch", text);
        Assert.DoesNotContain("Missing", text);
        Assert.DoesNotContain("Explicit", text);

        // The report declares the column even when every input row omits it.
        using var empty = JsonDocument.Parse("""[{"tier":"A","account_code":"Missing"}]""");
        result = await PrintedReport.RenderAsync(report, empty.RootElement);
        Assert.Contains("no column for customer.name.", Assert.Single(result.Warnings));
        Assert.DoesNotContain("Missing", PrintedReport.ReadPage(result.Pdf, 1).Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASelectionFailureReportsTheOriginalRecordNumber(bool named)
    {
        byte[] report = Selection(named, """{customer.name}[Len({customer.name}) - 4] = "a" """);
        using var data = JsonDocument.Parse("""[{"tier":"A"},{"name":"Example","tier":"A"},{"name":"East","tier":"A"}]""");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(report, data.RootElement));
        Assert.Contains("Record selection on row 3", error.Message);
        Assert.Contains("A subscript must be between 1 and the length of the string.", error.Message);
    }

    [Theory]
    [InlineData("Formula = Abs({Orders.Amount})", false)]
    [InlineData("Formula = Left(\"(value)\",1) & {Orders.Name}", false)]
    [InlineData("Formula = Left(\"(value)\",1) & {Orders.Amount}", true)]
    [InlineData("Formula = {Orders.Name}(-1)", true)]
    [InlineData("Formula = \"example\" (2)", true)]
    [InlineData("Dim item As String\nitem={Orders.Name}\nFormula=item(2)", true)]
    public void BasicFunctionArgumentsAndSubscriptsUseTheirOwnPrintRoutes(string source, bool interpreted)
    {
        const string other = "Formula = Abs({Orders.Amount})";
        var definition = new ReportDefinition { Fields = [
            new FormulaField { Name = "Show", FormulaText = source }, new FormulaField { Name = "Amount", FormulaText = other }] };
        var layout = new ReportLayout(1000, [])
        {
            Formulas = new Dictionary<string, ReportFormula> { ["Show"] = new(source, true), ["Amount"] = new(other, true) },
            Inputs = new FormulaInputs(definition, new FormulaNulls(new Dictionary<string, int> { ["orders.amount"] = 2, ["orders.name"] = 7 }, false))
        };
        var scripts = PrintScripts.Configure(definition, layout, false);
        scripts.TryGetValue(definition, out var names);
        Assert.Equal(interpreted, names?.Contains("Show") == true);
        // A declared local already requests record interpretation in older reports.
        if (!source.StartsWith("Dim", StringComparison.Ordinal)) Assert.False(names?.Contains("Amount") == true);
    }
}
